// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace NekoDrop;

public sealed class App : Application
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--localization-selftest")) return L.SelfTest();
        if (args.Length == 2 && args[0] == "--export-locale-source") return L.ExportSource(args[1]);
        if (args.Contains("--wifi-portal-selftest")) return WifiPortalSelfTest.Run();
        if (args.Contains("--quick-mode-selftest")) return QuickModeSelectionSelfTest.Run();
        if (args.Contains("--device-roster-selftest")) return DeviceRosterSelfTest.Run();
        if (args.Contains("--drag-float-selftest")) return DragFloatSelfTest.Run();
        if (args.Contains("--drop-data-selftest")) return DropData.SelfTest();
        if (args.Contains("--theme-selftest")) return ThemeSelfTest.Run();
        if (args.Length == 2 && args[0] == "--validate-theme") return ThemeSelfTest.ValidateFile(args[1]);
        if (args.Contains("--clipboard-selftest")) return ClipboardData.SelfTest();
        if (args.Contains("--shell-selftest")) return ShellSelfTest.Run();
        if (args.Contains("--adi-reset-selftest")) return AppleId.AdiSelfTest();
        if (args.Length > 0 && args[0] == "--tray-glyph-selftest") return TrayGlyph.SelfTest(args.Length > 1 ? args[1] : null);
        if (args.Contains("--mta-receive-selftest")) return MtaReceiveSelfTest.RunAsync().GetAwaiter().GetResult();
        if (args.Contains("--localsend-cancel-selftest")) return LocalSendCancelSelfTest.RunAsync().GetAwaiter().GetResult();
        if (args.Contains("--quickshare-selftest")) return QuickShareSelfTest.Run();
        if (args.Contains("--quickshare-fixture-worker")) return QuickShareSelfTest.RunFixtureWorker();
        if (args.Contains("--unregister")) { Shell.Unregister(); try { AppleId.SignOut(); } catch (Exception) { } return 0; }
        // Chosen in the Share sheet: send what was shared, like Explorer's verb.
        if (args.Length == 0 && Shell.SharedFiles() is { Length: > 0 } shared) args = ["--send", .. shared];
        var pipeName = "nekodrop-ui-" + WindowsIdentity.GetCurrent().User?.Value;
        using var single = new Mutex(true, @"Local\nekodrop-ui", out var first);
        if (!first && !args.Contains("--snapshot") && !args.Contains("--panel-selftest") && !args.Contains("--update-selftest"))
        {
            // Hand the arguments (files to send, a notification's answer) to the running copy.
            // Explorer or the notification gave this short-lived process the right to
            // come to the front; pass it on, or the running copy's window opens behind
            // Explorer and the click looks like it did nothing (#45).
            AllowSetForegroundWindow(-1 /* ASFW_ANY */);
            Exception? why = null;
            // A copy that is just starting (signed in a moment ago, or busy) gets a
            // few tries instead of losing the files or the answer silently.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
                    client.Connect(4000);
                    using var w = new StreamWriter(client, new UTF8Encoding(false));
                    w.WriteLine(string.Join("\u001f", args));
                    return 0;
                }
                catch (Exception e) { why = e; Thread.Sleep(500); }
            }
            EngineLog($"ui: could not hand {DescribeArgs(args)} to the running nekodrop: {why?.GetType().Name}: {why?.Message}");
            return 0;
        }
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app._pipeName = pipeName;
        app._startArgs = args;
        return app.Run();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool AllowSetForegroundWindow(int processId);

    /// <summary>What the arguments ask for, for the log (no file names: they go into reports).</summary>
    static string DescribeArgs(string[] args) =>
        args.Length > 0 && args[0].StartsWith("nekodrop:", StringComparison.OrdinalIgnoreCase)
            ? args[0].Split('?')[0]
            : args.Contains("--send") ? $"--send ({args.SkipWhile(a => a != "--send").Count() - 1} items)" : string.Join(" ", args);

    string _pipeName = "";
    string[] _startArgs = [];
    public static App Instance => (App)Current;
    public AppModel Model { get; } = new();
    public Settings Settings { get; } = Settings.Load();
    public ServiceLink Service { get; } = new();
    QuickModeSelection? _quickModes;
    internal QuickModeSelection QuickModes => _quickModes ??= new(Service.SetModeAsync, Service.RequestStatus);
    public Engine Engine { get; } = new();
    public MtaEngine Mta { get; } = new();
    public LocalSendEngine LocalSend { get; } = new();
    public QuickShareEngine QuickShare { get; } = new();
    public HuaweiShareEngine Huawei { get; } = new();
    /// <summary>The out-of-process LAN engine a peer ID belongs to, if any.</summary>
    IBridgeEngine? BridgeForPeer(string id) =>
        QuickShareEngine.IsPeer(id) ? QuickShare : HuaweiShareEngine.IsPeer(id) ? Huawei : null;
    IBridgeEngine? BridgeForRequest(string id) =>
        QuickShareEngine.IsRequest(id) ? QuickShare : HuaweiShareEngine.IsRequest(id) ? Huawei : null;
    readonly Wake _wake = new();
    Forms.NotifyIcon? _tray;
    TrayReceiveState _trayReceiveState;
    MainWindow? _window;
    HistoryWindow? _history;
    readonly Dictionary<string, Request> _requests = [];
    readonly Dictionary<string, string> _askSender = [];
    readonly Dictionary<string, string> _askIcon = [];
    readonly Dictionary<string, List<string>> _recentBatches = [];
    readonly Dictionary<string, (string DeviceId, string DeviceName, List<string> Files)> _sendInfo = [];
    readonly Dictionary<string, (string FromName, List<string> TempPaths)> _relayOrigin = [];
    /// <summary>Incoming requests from a relay end, and the other end their files go to.</summary>
    readonly Dictionary<string, RelayEnd> _relayTo = [];
    /// <summary>Active AirDrop send/receive IDs; while non-empty, MTA BLE active scanning yields to AWDL.</summary>
    readonly HashSet<string> _airDropActive = new(StringComparer.Ordinal);

    static bool IsAirDropRequestId(string id) => !MtaEngine.IsMtaRequest(id) && !LocalSendEngine.IsRequest(id) &&
                                                  !QuickShareEngine.IsRequest(id) && !HuaweiShareEngine.IsRequest(id);
    static bool IsAirDropPeer(string id) => !MtaEngine.IsMtaPeer(id) && !LocalSendEngine.IsPeer(id) &&
                                            !QuickShareEngine.IsPeer(id) && !HuaweiShareEngine.IsPeer(id);

    void SyncMtaRadioYield()
    {
        var needsMtaRelay = _relayTo.Values.Any(r => r.Protocol == RelayEnd.Mta);
        Mta.SetRadioYield(_airDropActive.Count > 0 && !needsMtaRelay);
        QuickShare.SetRadioYield(_airDropActive.Count > 0);
    }

    public List<RelayRule> RelayRules => Relay.Load(Settings.RelayRules);
    /// <summary>The rules that work now, or none while the relay is off.</summary>
    public List<RelayRule> WorkingRelayRules => Settings.RelayOn ? Relay.Working(RelayRules, Settings) : [];

    List<DefaultTarget> _defaultTargets = [];
    /// <summary>User-pinned default send devices across all protocols.</summary>
    public IReadOnlyList<DefaultTarget> DefaultTargets => _defaultTargets;
    public event Action? DefaultTargetsChanged;

    public bool IsDefaultDevice(Device d) => DefaultDevices.Contains(_defaultTargets, d);

    public bool ToggleDefaultDevice(Device d)
    {
        var list = DefaultDevices.Load(Settings.DefaultDevices);
        var added = DefaultDevices.Toggle(list, d);
        Settings.DefaultDevices = DefaultDevices.Save(list);
        Settings.Save();
        ReloadDefaultTargets();
        return added;
    }

    public void SetDefaultTargets(IEnumerable<DefaultTarget> targets)
    {
        Settings.DefaultDevices = DefaultDevices.Save(targets);
        Settings.Save();
        ReloadDefaultTargets();
    }

    public void ReloadDefaultTargets()
    {
        _defaultTargets = DefaultDevices.Load(Settings.DefaultDevices);
        foreach (var d in Model.Devices) d.IsDefault = IsDefaultDevice(d);
        DefaultTargetsChanged?.Invoke();
    }

    void AttachDefaultDeviceSync()
    {
        ReloadDefaultTargets();
        Model.Devices.CollectionChanged += (_, e) =>
        {
            if (e.OldItems is not null)
                foreach (Device d in e.OldItems) d.PropertyChanged -= OnDeviceIdentityChanged;
            if (e.NewItems is not null)
                foreach (Device d in e.NewItems)
                {
                    d.IsDefault = IsDefaultDevice(d);
                    d.PropertyChanged += OnDeviceIdentityChanged;
                }
        };
    }

    void OnDeviceIdentityChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is Device d && e.PropertyName is nameof(Device.Name) or nameof(Device.Protocol))
            d.IsDefault = IsDefaultDevice(d);
    }

    /// <summary>Builds a theme-aware right-click context menu for toggling a device's default-send status.</summary>
    public System.Windows.Controls.ContextMenu CreateDeviceContextMenu(Device d)
    {
        var isDefault = IsDefaultDevice(d);
        var item = new System.Windows.Controls.MenuItem
        {
            Header = L.T(isDefault ? "def.unsetMenu" : "def.setMenu"),
            Icon = new System.Windows.Controls.TextBlock
            {
                Text = isDefault ? "\uE734" : "\uE735",
                FontFamily = (System.Windows.Media.FontFamily)Resources["IconFont"],
                FontSize = 12,
                Foreground = (System.Windows.Media.Brush)Resources[isDefault ? "Text2" : "Accent"],
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
            },
        };
        if (Resources["WinMenuItem"] is Style itemStyle) item.Style = itemStyle;
        item.Click += (_, _) => ToggleDefaultDevice(d);
        var menu = new System.Windows.Controls.ContextMenu();
        if (Resources["WinContextMenu"] is Style menuStyle) menu.Style = menuStyle;
        menu.Items.Add(item);
        return menu;
    }

    /// <summary>Look for devices of one protocol (wakes Apple devices for AirDrop).</summary>
    public void LookOn(string protocol)
    {
        switch (protocol)
        {
            case RelayEnd.Mta: Mta.Look(true); break;
            case RelayEnd.LocalSend: LocalSend.Look(true); break;
            default: Service.Wake(); LookForAirDrop(true); break;
        }
    }
    readonly Dictionary<string, SpeedMeter> _rxSpeed = [];
    readonly Dictionary<string, SpeedMeter> _txSpeed = [];

    sealed class SpeedMeter
    {
        readonly long _startMs;
        long _lastMs;
        double _lastBytes;
        double _smoothedBps;
        bool _hasRate;

        public SpeedMeter(double initialBytes, long nowMs)
        {
            _startMs = nowMs;
            _lastMs = nowMs;
            _lastBytes = initialBytes;
        }

        public double? Sample(double doneBytes, long nowMs)
        {
            var dt = nowMs - _lastMs;
            if (doneBytes > _lastBytes && dt >= 250)
            {
                var inst = (doneBytes - _lastBytes) * 1000.0 / dt;
                _smoothedBps = _hasRate ? _smoothedBps * 0.65 + inst * 0.35 : inst;
                _hasRate = true;
                _lastBytes = doneBytes;
                _lastMs = nowMs;
            }
            if (_hasRate) return _smoothedBps;
            var totalDt = nowMs - _startMs;
            return doneBytes > 0 && totalDt >= 250 ? doneBytes * 1000.0 / totalDt : null;
        }
    }

    static string? UpdateSpeed(Dictionary<string, SpeedMeter> map, string id, double doneBytes)
    {
        var now = Environment.TickCount64;
        if (!map.TryGetValue(id, out var meter))
        {
            meter = new SpeedMeter(doneBytes, now);
            map[id] = meter;
        }
        var bps = meter.Sample(doneBytes, now);
        if (bps is null || bps.Value < 1024) return null;
        return bps.Value >= 1024 * 1024
            ? $"{bps.Value / (1024.0 * 1024.0):0.0} MB/s"
            : $"{bps.Value / 1024.0:0.0} KB/s";
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        L.Use(Settings.Language);
        var snap = Array.IndexOf(_startArgs, "--snapshot");
        if (snap >= 0 && snap + 1 < _startArgs.Length) { Snapshot(_startArgs[snap + 1]); return; }
        if (_startArgs.Contains("--panel-selftest")) { ApplyTheme(); Shutdown(PanelLifecycleSelfTest.Run(this)); return; }
        if (_startArgs.Contains("--update-selftest")) { Shutdown(UpdateSourceSelfTest.Run()); return; }
        foreach (var rec in TransferHistory.Load()) Model.History.Add(rec);
        Shell.SetIdentity();
        Shell.Log = EngineLog;
        SmoothScroll.Register();
        try { Shell.Register(Settings.StartWithWindows); } catch (Exception) { }
        ApplyTheme();
        CreateTray();
        ApplyHotkey();
        ApplyDragFloat();
        KeepAppleIdFresh();
        Service.State += o => Dispatcher.BeginInvoke(() => OnServiceState(o));
        Service.Connected += up => Dispatcher.BeginInvoke(() =>
        {
            if (up) return;
            Model.Status = L.T("status.noService");
            Model.ModeChanging = false;
            Model.ModeNotice = "";
            _quickModes?.Disconnected();
            Model.Air = "service_stopped";
            Model.RadioOn = false;
            RefreshTrayStatus();
        });
        Model.Allow = Settings.Discoverable;
        Model.MtaOn = Settings.MtaOn;
        Model.RelayOn = Settings.RelayOn;
        Service.Connected += up => { if (up) Dispatcher.BeginInvoke(ReportPanelVisibility); };
        Service.Start();
        Engine.Event += (source, o) => Dispatcher.BeginInvoke(() =>
        {
            if (_quitting) return;
            if (Engine.IsCurrent(source) && !_restartEngine) OnEngine(o);
            else if (Engine.IsRetiring(source) && ((string?)o["event"] is "stored" or "lost" ||
                     (string?)o["event"] == "send" && (string?)o["state"] is "done" or "sent" or "failed" or "declined" or "cancelled"))
                OnEngine(o);
        });
        Engine.Event += (_, o) => { if (!ProgressTooSoon(o)) EngineLog(o.ToJsonString()); };
        Engine.Log += EngineLog;
        Mta.Event += o => Dispatcher.BeginInvoke(() => OnEngine(o));
        Mta.Event += o =>
        {
            var ev = (string?)o["event"];
            if (ev == "incoming" || (ev == "send" && (string?)o["state"] == "sending")) return;
            EngineLog(o.ToJsonString());
        };
        Mta.Log += EngineLog;
        LocalSend.Event += o => Dispatcher.BeginInvoke(() => OnEngine(o));
        LocalSend.Event += o =>
        {
            var ev = (string?)o["event"];
            if (ev == "incoming" || (ev == "send" && (string?)o["state"] == "sending")) return;
            EngineLog(o.ToJsonString());
        };
        LocalSend.Log += EngineLog;
        QuickShare.Event += o => Dispatcher.BeginInvoke(() => OnEngine(o));
        QuickShare.Event += o =>
        {
            var ev = (string?)o["event"];
            if (ev == "incoming" || (ev == "send" && (string?)o["state"] == "sending")) return;
            EngineLog(o.ToJsonString());
        };
        QuickShare.Log += EngineLog;
        Huawei.Event += o => Dispatcher.BeginInvoke(() => OnEngine(o));
        Huawei.Log += EngineLog;
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnQuickShareNetworkChanged;
        Model.LocalSendOn = Settings.LocalSendOn;
        Mta.IncomingHandshake += () => Dispatcher.BeginInvoke(() =>
        {
            /* An Android phone starts a transfer: if it may be a relay end, wake the other end's protocol early. */
            foreach (var protocol in WorkingRelayRules.Where(r => r.From.Protocol == RelayEnd.Mta).Select(r => r.To.Protocol).Distinct())
                LookOn(protocol);
        });
        Mta.Apply(Settings);
        LocalSend.Apply(Settings);
        QuickShare.Apply(Settings);
        Huawei.Apply(Settings);
        if (Settings.Discoverable) StartEngine();
        _wake.AirDropNearby += () => Dispatcher.BeginInvoke(() =>
        {
            // effectiveMode (0.1.36+): a card that runs on demand although Concurrent is
            // chosen (RTL8852CE) was never woken by a nearby iPhone (#32).
            var mode = (string?)Service.Last?["effectiveMode"] ?? (string?)Service.Last?["mode"];
            if (mode == "ondemand") Service.Wake(fromBle: true);
        });
        _wake.Start();
        var watchdog = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        watchdog.Tick += (_, _) => EngineWatchdog();
        watchdog.Start();
        // Peers kept from an earlier browse age out on their own clock (SweepStale).
        var staleSweep = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        staleSweep.Tick += (_, _) => { if (Model.Devices.Any(d => d.Stale)) SweepStale(); };
        staleSweep.Start();
        // Updates: a look a minute after start, then every 6 hours.
        var updates = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        updates.Tick += (_, _) => { updates.Interval = TimeSpan.FromHours(6); _ = CheckForUpdate(false); };
        updates.Start();
        AttachDefaultDeviceSync();
        _ = Task.Run(ListenForArgs);
        HandleArgs(_startArgs, fromStart: true);
    }

    void StartEngine()
    {
        if (!Engine.Running && !_quitting) _ = UpdateEngine();
    }

    // The dispatcher owns the desired state. Requests during an exit share the
    // same wait; once the child has exited we read the latest user choices.
    bool _restartEngine, _engineBusy, _quitting, _checkingEngine;
    bool? _pendingLook;
    int _engineRevision;
    Task _engineWork = Task.CompletedTask;
    int _engineIf = -1;

    Task UpdateEngine(bool restart = false)
    {
        _restartEngine |= restart || _quitting || !Settings.Discoverable;
        if (_engineBusy) return _engineWork;
        _engineBusy = true;
        _engineRevision++;
        return _engineWork = RunEngine();
    }

    async Task RunEngine()
    {
        try
        {
            do
            {
                if (!_restartEngine && Engine.Running) return;
                if (await Engine.StopAsync() && !_quitting) OnEngine(new() { ["event"] = "airdrop-stopped" });
                if (_quitting || !Settings.Discoverable) return;

                var (index, identityError) = await Task.Run(() =>
                {
                    string? error = null;
                    try { Identity.Ensure(); } catch (Exception e) { error = e.Message; }
                    return (AwdlIndex(), error);
                });
                if (_quitting || !Settings.Discoverable) return;
                if (identityError is not null) Model.Detail = L.T("err.identity") + identityError;
                _engineIf = index;
                _notReceivingSince = null;
                _restartEngine = false;
                try { await Engine.StartAsync(Settings); }
                catch (Exception) when (_restartEngine) { /* a newer request superseded this launch */ }
            } while (_restartEngine);
            if (_pendingLook is bool look) Engine.Look(look);
        }
        catch (Exception e) { Model.Detail = L.T("err.engine") + e.Message; }
        finally { _engineBusy = false; _pendingLook = null; }
    }

    void LookForAirDrop(bool on)
    {
        if (_engineBusy && !Engine.Running) _pendingLook = on;
        else Engine.Look(on);
    }

    static readonly object EngineLogLock = new();
    static readonly Dictionary<string, DateTime> ProgressLogged = [];

    /// AirDrop progress ("send" while sending, "incoming") arrives about ten times a
    /// second per transfer and pushed everything else out of the 1 MB engine.log;
    /// keep the first one and then one every two seconds per transfer.
    static bool ProgressTooSoon(JsonObject o)
    {
        var ev = (string?)o["event"];
        if (ev != "incoming" && !(ev == "send" && (string?)o["state"] == "sending")) return false;
        var key = ev + ":" + (string?)o["id"];
        var now = DateTime.UtcNow;
        lock (ProgressLogged)
        {
            if (ProgressLogged.TryGetValue(key, out var last) && now - last < TimeSpan.FromSeconds(2)) return true;
            if (ProgressLogged.Count > 64) ProgressLogged.Clear();
            ProgressLogged[key] = now;
        }
        return false;
    }


    /// <summary>The engine's events and stderr, kept in %LocalAppData%\nekodrop\engine.log (1 MB, one old copy).</summary>
    internal static void EngineLog(string line)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "nekodrop");
            var path = Path.Combine(dir, "engine.log");
            lock (EngineLogLock)
            {
                Directory.CreateDirectory(dir);
                if (File.Exists(path) && new FileInfo(path).Length > 1024 * 1024) File.Move(path, path + ".old", true);
                File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss.fff ") + line + Environment.NewLine);
            }
        }
        catch (Exception) { }
    }

    /// <summary>awdl0's interface index (-1 when absent): a new one means awdld re-created it.</summary>
    static int AwdlIndex()
    {
        try
        {
            foreach (var n in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                if (n.Name == "awdl0" && n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
                    return n.GetIPProperties().GetIPv6Properties().Index;
        }
        catch (Exception) { }
        return -1;
    }

    /// <summary>
    /// Keeps AirDrop discoverable without anyone restarting anything: the engine
    /// comes back if it exits, and starts over when awdl0 is re-created (a radio
    /// restart gives it a new interface the old sockets do not belong to).
    /// </summary>
    async void EngineWatchdog()
    {
        if (_engineBusy || _checkingEngine || _quitting || !Settings.Discoverable || (string?)Service.Last?["radio"] != "on") return;
        var revision = _engineRevision;
        _checkingEngine = true;
        int now;
        try { now = await Task.Run(AwdlIndex); }
        finally { _checkingEngine = false; }
        if (_quitting || revision != _engineRevision || !Settings.Discoverable || (string?)Service.Last?["radio"] != "on") return;
        if (now < 0) return; /* no awdl0 yet: wait for awdld */
        if (!Engine.Running)
        {
            StartEngine();
        }
        else if (_engineIf < 0)
        {
            // The engine started before awdl0 existed and binds to it by itself (its
            // link watcher polls every second). Restarting it here killed it just as
            // the iPhone that woke the card had found it: the PC dropped out of the
            // share sheet until it was reopened (#32, #35).
            _engineIf = now;
        }
        else if (now != _engineIf
                 || _notReceivingSince is { } since && DateTime.UtcNow - since > TimeSpan.FromSeconds(30))
        {
            _ = UpdateEngine(restart: true);
        }
    }

    DateTime? _notReceivingSince;

    void CreateTray()
    {
        _tray = new Forms.NotifyIcon
        {
            Text = "nekodrop",
            Icon = TrayIcon(),
            Visible = true,
        };
        RefreshTrayStatus();
        // The glyph follows the taskbar's light or dark theme (#207).
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is not (Microsoft.Win32.UserPreferenceCategory.General or Microsoft.Win32.UserPreferenceCategory.Color)) return;
            if (TrayGlyph.Chosen(Settings.TrayIcon)) Dispatcher.BeginInvoke(RefreshTrayIcon);
        };
        // Left: the main window. Right: the design's menu at the pointer.
        _tray.MouseClick += (_, a) =>
        {
            // This runs inside the WinForms message loop, which has no handler of
            // its own: anything that escapes it ends the tray app in a .NET crash
            // dialog and leaves no tray icon (#272). Keep the click harmless.
            try
            {
                if (a.Button == Forms.MouseButtons.Right) ShowTrayMenu();
                else if (a.Button != Forms.MouseButtons.Left) return;
                // A click on the icon of an open panel closes it (a double click keeps it open).
                else if (_window is { IsVisible: true } w && DateTime.UtcNow - w.ShownAt > NekoDrop.MainWindow.Grace) w.Shut();
                else ShowWindow();
            }
            catch (Exception e)
            {
                EngineLog($"tray: the click failed ({e.GetType().Name}: {e.Message})");
            }
        };
    }

    /// <summary>The icon the setting chose again: after a change in the settings or of the taskbar's theme.</summary>
    public void RefreshTrayIcon()
    {
        if (_tray is null || _quitting) return;
        var old = _tray.Icon;
        _tray.Icon = TrayIcon();
        old?.Dispose();
    }

    internal static (TrayReceiveState State, string Label) TrayReceiveStatus(IEnumerable<Request> requests, string air)
    {
        var receiving = requests.Where(r => r.Receiving).Take(2).ToArray();
        if (receiving.Length > 0)
        {
            var request = receiving[0];
            var label = receiving.Length == 1 && request.ReceiveProgressKnown
                ? L.F("req.receivingPct", request.Progress) : L.T("req.receiving");
            return (TrayReceiveState.Receiving, label);
        }
        return requests.Any()
            ? (TrayReceiveState.Waiting, L.T("req.waiting"))
            : (TrayReceiveState.Idle, NekoDrop.MainWindow.Status(air).Label);
    }

    void RefreshTrayStatus()
    {
        if (_tray is null || _quitting) return;
        var (state, label) = TrayReceiveStatus(_requests.Values, Model.Air);
        if (_trayReceiveState != state)
        {
            _trayReceiveState = state;
            RefreshTrayIcon();
        }
        var text = "nekodrop — " + label;
        if (_tray.Text != text) _tray.Text = text;
    }

    /// <summary>The receive state icon, or the chosen app icon while idle.</summary>
    System.Drawing.Icon TrayIcon()
    {
        var monochrome = TrayGlyph.Chosen(Settings.TrayIcon);
        if (monochrome || _trayReceiveState != TrayReceiveState.Idle)
        {
            try { return TrayGlyph.Create(_trayReceiveState, monochrome); }
            catch (Exception e) { EngineLog($"tray: glyph not drawn ({e.GetType().Name}); using the app icon"); }
        }
        return System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ??
               (System.Drawing.Icon)System.Drawing.SystemIcons.Application.Clone();
    }

    void ShowTrayMenu()
    {
        var at = Forms.Cursor.Position;
        // The pointer is in device pixels; WPF places windows in 96-dpi units.
        double scale;
        using (var g = System.Drawing.Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96.0;
        new TrayMenu().ShowAt(new Point(at.X / scale, at.Y / scale));
    }

    public void QuitApp() => Quit();

    /// <summary>
    /// The diagnostic report (report.ps1 beside the app): it asks for
    /// administrator rights itself and writes the redacted report and logs to
    /// the Desktop, so it also works when the service does not.
    /// </summary>
    public static void RunReport()
    {
        var script = Path.Combine(AppContext.BaseDirectory, "report.ps1");
        if (!File.Exists(script))
        {
            MessageBox.Show(L.T("report.missing"), "nekodrop");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\"") { UseShellExecute = true });
        }
        catch (Exception e) { MessageBox.Show(e.Message, "nekodrop"); }
    }

    public MainWindow? Window => _window;

    /// <summary>For --panel-selftest: the same open path a tray click takes.</summary>
    internal bool OpenPanelForTest() => OpenPanel();

    /// <summary>For --panel-selftest: the idle release that closes the hidden window.</summary>
    internal void ReleasePanelForTest() => ReleaseHiddenWindow();

    async Task LiveSnapshot(string dir, (string Name, Window W)[] windows)
    {
        foreach (var (name, w) in windows)
        {
            w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            w.Topmost = true;
            w.Show();
            w.Activate();
            await Task.Delay(1500);
            var src = PresentationSource.FromVisual(w);
            var m = src?.CompositionTarget?.TransformToDevice ?? System.Windows.Media.Matrix.Identity;
            int x = (int)(w.Left * m.M11), y = (int)(w.Top * m.M22);
            int cw = (int)(w.ActualWidth * m.M11), ch = (int)(w.ActualHeight * m.M22);
            using (var bmp = new System.Drawing.Bitmap(cw, ch))
            {
                using (var g = System.Drawing.Graphics.FromImage(bmp)) g.CopyFromScreen(x, y, 0, 0, bmp.Size);
                bmp.Save(Path.Combine(dir, name + "-live.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
            w.Close();
        }
        Shutdown();
    }

    /// <summary>
    /// --snapshot DIR [--lang code]: renders the send, main and settings windows
    /// with sample devices to DIR\*.png off screen and exits. For checking the
    /// UI without the service, the radio or a visible window.
    /// </summary>
    void Snapshot(string dir)
    {
        var lang = Array.IndexOf(_startArgs, "--lang");
        if (lang >= 0 && lang + 1 < _startArgs.Length) L.Use(_startArgs[lang + 1]);
        var accentIdx = Array.IndexOf(_startArgs, "--accent");
        var accent = accentIdx >= 0 && accentIdx + 1 < _startArgs.Length ? _startArgs[accentIdx + 1] : Settings.Accent;
        var themeIdx = Array.IndexOf(_startArgs, "--theme");
        var themeArg = themeIdx >= 0 && themeIdx + 1 < _startArgs.Length ? _startArgs[themeIdx + 1] : null;
        // --view radar|list|grid: which device view the main window draws.
        var viewIdx = Array.IndexOf(_startArgs, "--view");
        if (viewIdx >= 0 && viewIdx + 1 < _startArgs.Length) Settings.DeviceView = _startArgs[viewIdx + 1];
        bool? forceDark = _startArgs.Contains("--dark") ? true : _startArgs.Contains("--light") ? false : null;
        var colourful = _startArgs.Contains("--colourful");
        if (themeArg is not null && File.Exists(themeArg) && Theme.TryPreviewFile(themeArg, out var fileTheme, out _) && fileTheme is not null)
            _theme = Theme.Build(fileTheme, forceDark, colourful);
        else
            _theme = Theme.Build(themeArg ?? accent, forceDark, colourful);
        Resources.MergedDictionaries.Add(_theme);
        EnsureStyles();
        Directory.CreateDirectory(dir);
        Model.Status = L.F("status.on", 149);
        Model.RadioOn = true;
        Model.Air = "ready";
        Model.Mode = "concurrent";
        Model.Channel = 149;
        Model.Ssid = "Office-5G";
        Model.Update = "0.1.40";
        Motion.ForceOn = true;
        Model.Devices.Add(new Device { Id = "a", Name = "iPhone", Model = "iPhone15,2" });
        Model.Devices.Add(new Device { Id = "b", Name = "MacBook Air", Model = "Mac14,2", Busy = true, Progress = 0.42, State = "sending", Status = $"{L.F("send.sending", 0.42)} · 48.5 MB/s" });
        Model.Devices.Add(new Device { Id = "c", Name = "iPad Pro", Model = "iPad14,5", State = "sent", Status = L.T("send.sent") });
        Model.Devices.Add(new Device { Id = "d", Name = "iPhone 15 Pro Max", Model = "iPhone16,2", State = "declined", Status = L.T("send.declined") });
        var asking = new Request { Id = "r", Sender = "iPhone", Model = "iPhone15,2", What = L.F("what.photos", 3) };
        Model.Requests.Add(asking);
        Model.Devices[0].Ask = asking; // the bubble under its icon
        Model.History.Add(new TransferRecord { Direction = "received", Name = "IMG_0042.jpg", Paths = [@"C:\Users\me\Downloads\nekodrop\IMG_0042.jpg"], Peer = "iPhone", LivePhoto = true, Bytes = 3_420_000 });
        Model.History.Add(new TransferRecord { Direction = "received", Name = "b23.tv/BV1xx411c7mD", Url = "https://b23.tv/BV1xx411c7mD", Peer = "iPhone" });
        Model.History.Add(new TransferRecord { Direction = "received", Name = L.F("what.videos", 1), Peer = "MacBook Air", Status = "failed" });
        Model.History.Add(new TransferRecord { Direction = "sent", Name = "Plan.pdf", Paths = [@"C:\Users\me\Documents\Plan.pdf"], Peer = "iPad Pro", Bytes = 1_240_000 });
        Model.Files.Add(@"C:\Users\me\Pictures\IMG_2048.HEIC");
        Model.Files.Add(@"C:\Users\me\Documents\Plan.pdf");
        var wifiState = new JsonObject
        {
            ["radio"] = "on", ["mode"] = "concurrent", ["wifi"] = "connected", ["ssid"] = "Office-5G",
            ["networks"] = new JsonArray(
                new JsonObject { ["ssid"] = "Office-5G", ["dbm"] = -48, ["security"] = "wpa2-psk", ["saved"] = true, ["connected"] = true },
                new JsonObject { ["ssid"] = "Home-WiFi", ["dbm"] = -61, ["security"] = "wpa2/3-psk", ["saved"] = true },
                new JsonObject { ["ssid"] = "Guest-5G", ["dbm"] = -70, ["security"] = "wpa2-psk" },
                new JsonObject { ["ssid"] = "CoffeeShop-Free", ["dbm"] = -80, ["security"] = "open" }),
            ["known"] = new JsonArray(
                new JsonObject { ["ssid"] = "Office-5G", ["auto"] = true },
                new JsonObject { ["ssid"] = "Home-WiFi", ["auto"] = false }),
        };
        Window Main(string air, string detail = "") { Model.Air = air; Model.Detail = detail; return new MainWindow(); }
        // Each window is built just before it is drawn, so a variant can change the
        // settings and the model first. A height draws more than fits on the build
        // machine's screen (the main window's whole content).
        var windows = new (string Name, Func<Window> Make, double Height)[]
        {
            ("send", () => new SendWindow(), 0),
            ("drag-float-pill", () => DragFloatWindow.ForSnapshot("pill"), 0),
            ("drag-float-pill-default", () =>
            {
                Settings.DefaultDevices = [new DefaultTarget(DefaultTarget.AirDrop, "iPhone 15 Pro", "iPhone 15 Pro").Serialize()];
                ReloadDefaultTargets();
                return DragFloatWindow.ForSnapshot("pill");
            }, 0),
            ("drag-float-expand", () =>
            {
                Settings.DefaultDevices = [];
                ReloadDefaultTargets();
                return DragFloatWindow.ForSnapshot("expand");
            }, 0),
            ("drag-float-staged", () => DragFloatWindow.ForSnapshot("staged"), 0),
            ("drag-float-pinned", () => DragFloatWindow.ForSnapshot("staged-pinned"), 0),
            ("warning", () => new WarningWindow(L.T("send.folderTitle"), L.F("send.folderLead", "规则"), L.T("send.unsupportedType")), 0),
            ("confirm", () => new ConfirmWindow(L.T("hist.heading"), L.T("hist.clearAsk"), L.T("hist.clear")), 0),
            ("appleid", () => new AppleIdWindow(), 0),
            ("finder", () => { Settings.FinderLook = true; return new FinderWindow(chrome: false); }, 0),
            ("main", () => Main("ready"), 1000),
            ("main-list", () => { Settings.DeviceView = "list"; return Main("ready"); }, 1000),
            ("settings-general", () => new SettingsWindow("general"), 0),
            ("settings-general-drag", () =>
            {
                Settings.DefaultDevices = [new DefaultTarget(DefaultTarget.AirDrop, "iPhone 15 Pro", "iPhone 15 Pro").Serialize()];
                ReloadDefaultTargets();
                return new SettingsWindow("general");
            }, 1300),
            ("settings-network", () =>
            {
                Settings.DefaultDevices = [];
                ReloadDefaultTargets();
                return new SettingsWindow("network");
            }, 0),
            ("settings-appleid", () => new SettingsWindow("appleid"), 0),
            ("settings-mta", () =>
            {
                Settings.MtaOn = true;
                Settings.RelayOn = true;
                // Sample rules: two sources to one Android phone, and the phone back to the iPhone.
                var iphone = new RelayEnd(RelayEnd.AirDrop, "Zhe’s iPhone", "Zhe’s iPhone");
                var ipad = new RelayEnd(RelayEnd.AirDrop, "iPad", "iPad");
                var phone = new RelayEnd(RelayEnd.Mta, "OnePlus 12", "OnePlus 12");
                Settings.RelayRules = Relay.Save([new RelayRule(iphone, phone), new RelayRule(ipad, phone), new RelayRule(phone, iphone)]);
                return new SettingsWindow("mta");
            }, 1250),
            ("settings-mta-empty", () =>
            {
                Settings.MtaOn = true;
                Settings.RelayOn = true;
                Settings.RelayRules = [];
                return new SettingsWindow("mta");
            }, 0),
            ("settings-hardware", () => new SettingsWindow("hardware"), 0),
            ("settings-updates", () => new SettingsWindow("updates"), 0),
            ("history", () => new HistoryWindow(), 0),
            ("wifi", () => { var w = new WifiWindow(); w.Render(wifiState); return w; }, 0),
            ("wifi-windows", () => { var w = new WifiWindow(); wifiState["mode"] = "ondemand"; w.Render(wifiState); return w; }, 0),
            ("wifi-rtl", () =>
            {
                var w = new WifiWindow();
                w.Render(new JsonObject
                {
                    ["rtlWifiAvailable"] = true, ["rtlWifiState"] = "idle", ["radio"] = "off",
                    ["rtlWifiNetworks"] = new JsonArray(
                        new JsonObject { ["ssid"] = "Home-5G", ["bssid"] = "02:00:00:00:00:01", ["channel"] = 36, ["dbm"] = -48, ["current"] = true },
                        new JsonObject { ["ssid"] = "Office", ["bssid"] = "02:00:00:00:00:02", ["channel"] = 44, ["dbm"] = -60 },
                        new JsonObject { ["ssid"] = "Guest", ["bssid"] = "02:00:00:00:00:03", ["channel"] = 6, ["dbm"] = -73 }),
                });
                if (w.RtlEntry.Visibility != Visibility.Visible || w.RtlPanel.Visibility == Visibility.Visible)
                    throw new InvalidOperationException("C852 entry must be visible before Wi-Fi opt-in");
                w.RtlEntry.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                if (w.RtlPanel.Visibility != Visibility.Visible || w.RtlNetworks.Items.Count != 3)
                    throw new InvalidOperationException("C852 entry did not open the network picker");
                return w;
            }, 0),
            ("tray", () => { var m = new TrayMenu(); m.Loaded += (_, _) => m.OpenModes(); return m; }, 0),
            ("main-receiving", () => { Settings.DeviceView = "radar"; asking.Receiving = true; asking.Progress = 0.6; asking.Status = $"{L.F("req.receivingPct", 0.6)} · 46.2 MB/s"; return Main("ready"); }, 0),
            ("main-done", () => { asking.Receiving = false; var w = Main("ready"); w.Loaded += (_, _) => Dispatcher.BeginInvoke(Model.RaiseStored); return w; }, 0),
            ("main-empty", () => { Settings.DeviceView = "radar"; Model.Devices.Clear(); Model.Requests.Clear(); return Main("ready"); }, 0),
            ("main-starting", () => Main("starting"), 0),
            ("main-standby", () => Main("standby"), 0),
            ("main-off", () => Main("off"), 0),
            ("main-error", () => Main("error", "bring-up failed: out of DMA memory for the firmware image"), 0),
            ("main-noservice", () => Main("service_stopped"), 0),
            ("main-nocard", () => Main("no_adapter"), 0),
        };
        if (_startArgs.Contains("--live"))
        {
            // On screen, captured from the screen: shows the real backdrop (Mica).
            _ = LiveSnapshot(dir, windows.Select(x => (x.Name, x.Make())).ToArray());
            return;
        }
        foreach (var (name, make, tall) in windows)
        {
            var w = make();
            w.WindowStartupLocation = WindowStartupLocation.Manual;
            w.Left = -20000; w.Top = -20000; w.ShowActivated = false; w.ShowInTaskbar = false;
            w.Show();
            w.UpdateLayout();
            // Let the radar's first ripple grow out from behind the hub, so the
            // picture shows where it is centered.
            Pump(TimeSpan.FromMilliseconds(1200));
            if (w.Content is not FrameworkElement root) continue;
            var width = root.ActualWidth;
            var height = tall > 0 ? tall : root.ActualHeight;
            if (tall > 0)
            {
                w.Height = tall;
                w.UpdateLayout();
                root.Measure(new Size(width, height));
                root.Arrange(new Rect(0, 0, width, height));
                root.UpdateLayout();
            }
            Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            // The background, then the content as laid out (a VisualBrush would stretch
            // it to the picture when the layout is taller than the window).
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)width, (int)height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            if (w is not TrayMenu && w is not DragFloatWindow && w is not WarningWindow && w is not ConfirmWindow)
            {
                var back = new System.Windows.Media.DrawingVisual();
                using (var dc = back.RenderOpen())
                {
                    dc.DrawRectangle((System.Windows.Media.Brush)Resources[Theme.Current.WindowBackgroundKey], null, new Rect(0, 0, width, height));
                    if (Resources["WindowOverlay"] is System.Windows.Media.Brush overlay && overlay != System.Windows.Media.Brushes.Transparent)
                        dc.DrawRectangle(overlay, null, new Rect(0, 0, width, height));
                }
                bmp.Render(back);
            }
            bmp.Render(root);
            var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
            png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using (var fs = File.Create(Path.Combine(dir, name + ".png"))) png.Save(fs);
            w.Close();
        }
        MotionStrips(dir);
        Shutdown();
    }

    /// <summary>
    /// For --snapshot: the send and receive animations as strips of frames (the
    /// radar only, every ~80 ms), so a build shows the motion without a screen.
    /// </summary>
    void MotionStrips(string dir)
    {
        Settings.DeviceView = "radar";
        Model.Requests.Clear();
        Model.Devices.Clear();
        var mac = new Device { Id = "m", Name = "MacBook Air", Model = "Mac14,2", State = "sending", Busy = true, Progress = 0.3, Status = L.F("send.sending", 0.3) };
        var phone = new Device { Id = "p", Name = "iPhone", Model = "iPhone15,2" };
        Model.Devices.Add(phone);
        Model.Devices.Add(mac);
        var ask = new Request { Id = "q", Sender = "iPhone", Model = "iPhone15,2", What = L.F("what.photos", 3), Receiving = true, Progress = 0.4, Status = L.F("req.receivingPct", 0.4) };
        Model.Requests.Add(ask);
        phone.Ask = ask;
        Model.Air = "ready";

        Strip(dir, "motion-send", () => { mac.Progress = 1; },
              (360, () => { mac.State = "sent"; mac.Status = L.T("send.sent"); }),
              [0, 120, 240, 360, 440, 520, 600, 700, 820, 1000]);
        Strip(dir, "motion-receive", () => { ask.Progress = 1; },
              (360, () => { Model.Requests.Remove(ask); phone.Ask = null; Model.RaiseStored(); }),
              [0, 120, 240, 360, 440, 520, 600, 700, 820, 1000]);
    }

    void Strip(string dir, string name, Action start, (int At, Action Do) then, int[] times)
    {
        var w = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
        w.Show();
        w.UpdateLayout();
        Pump(TimeSpan.FromMilliseconds(1200));
        var radar = FindChild<RadarView>(w);
        if (radar is null) { w.Close(); return; }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        start();
        var done = false;
        var frames = new List<System.Windows.Media.Imaging.RenderTargetBitmap>();
        foreach (var t in times)
        {
            if (!done && t >= then.At) { while (clock.ElapsedMilliseconds < then.At) Pump(TimeSpan.FromMilliseconds(5)); then.Do(); done = true; }
            while (clock.ElapsedMilliseconds < t) Pump(TimeSpan.FromMilliseconds(5));
            int fw = (int)radar.ActualWidth, fh = (int)radar.ActualHeight;
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(fw, fh, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            var back = new System.Windows.Media.DrawingVisual();
            using (var dc = back.RenderOpen())
                dc.DrawRectangle((System.Windows.Media.Brush)Resources["MicaSolid"], null, new Rect(0, 0, fw, fh));
            bmp.Render(back);
            bmp.Render(radar);
            frames.Add(bmp);
        }
        w.Close();
        // Side by side, with each frame's time on top.
        double fwd = frames[0].Width, fht = frames[0].Height;
        var sheet = new System.Windows.Media.DrawingVisual();
        using (var dc = sheet.RenderOpen())
        {
            dc.DrawRectangle((System.Windows.Media.Brush)Resources["MicaSolid"], null, new Rect(0, 0, fwd * frames.Count, fht + 22));
            for (var i = 0; i < frames.Count; i++)
            {
                dc.DrawImage(frames[i], new Rect(i * fwd, 22, fwd, fht));
                var label = new System.Windows.Media.FormattedText($"{times[i]} ms", System.Globalization.CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, new System.Windows.Media.Typeface("Segoe UI"), 13, (System.Windows.Media.Brush)Resources["Text2"], 1);
                dc.DrawText(label, new Point(i * fwd + 8, 3));
            }
        }
        var out_ = new System.Windows.Media.Imaging.RenderTargetBitmap((int)(fwd * frames.Count), (int)(fht + 22), 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        out_.Render(sheet);
        var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
        png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(out_));
        using var fs = File.Create(Path.Combine(dir, name + ".png"));
        png.Save(fs);
    }

    static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (c is T t) return t;
            if (FindChild<T>(c) is { } found) return found;
        }
        return null;
    }

    /// <summary>Runs the dispatcher (animations, layout) for a while, for --snapshot.</summary>
    void Pump(TimeSpan time)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = time };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    SendWindow? _send;
    DateTime _lastSend = DateTime.MinValue;
    System.Windows.Threading.DispatcherTimer? _sendArgsAutoTimer;

    void ScheduleSendWindowDefaultAutoSend()
    {
        if (_defaultTargets.Count == 0 || Model.Files.Count == 0) return;
        _sendArgsAutoTimer ??= CreateSendArgsAutoTimer();
        _sendArgsAutoTimer.Stop();
        _sendArgsAutoTimer.Start();
    }

    System.Windows.Threading.DispatcherTimer CreateSendArgsAutoTimer()
    {
        // Classic Explorer multi-select verbs launch one process per file within ~50-150ms;
        // debounce briefly so all selected files merge into one batch before auto-sending.
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (_defaultTargets.Count > 0 && Model.Files.Count > 0 && _send is { IsVisible: true })
                _send.BeginDefaultAutoSend();
        };
        return t;
    }

    /// <summary>The share sheet: what is being sent, and who to send it to.</summary>
    public void ShowSendWindow()
    {
        Service.Wake();
        if (_send is null)
        {
            var w = new SendWindow();
            w.Closed += (_, _) => { if (_send == w) _send = null; if (!HasLookingPanel) StopLookingLater(); };
            _send = w;
            TrackPanelVisibility(w);
        }
        _send.Refresh();
        _send.Show();
        if (_send.WindowState == WindowState.Minimized) _send.WindowState = WindowState.Normal;
        _send.Activate();
        LookForAirDrop(true);
        Mta.Look(true);
        LocalSend.Look(true);
        QuickShare.Look(true);
        Huawei.Look(true);
    }

    ResourceDictionary? _styles;
    ResourceDictionary? _skin;
    ResourceDictionary? _styleOverlay;

    /// <summary>The design's control styles (Styles.xaml), followed by optional framed skin and sandboxed theme styles.xaml.</summary>
    void EnsureStyles()
    {
        if (_styles is null)
        {
            _styles = new ResourceDictionary { Source = new Uri("/nekodrop;component/Styles.xaml", UriKind.Relative) };
            Resources.MergedDictionaries.Add(_styles);
        }
        // Always detach previous theme's custom styles.xaml before updating base skin so layer order stays deterministic.
        if (_styleOverlay is not null)
        {
            Resources.MergedDictionaries.Remove(_styleOverlay);
            _styleOverlay = null;
        }
        // Framed themes (ink, comic, and custom base:"framed" packs) load SkinManga.xaml after Styles.xaml so they win.
        if (Theme.Current.UseFramedSkin && _skin is null)
        {
            _skin = new ResourceDictionary { Source = new Uri("/nekodrop;component/SkinManga.xaml", UriKind.Relative) };
            Resources.MergedDictionaries.Add(_skin);
        }
        else if (!Theme.Current.UseFramedSkin && _skin is not null)
        {
            Resources.MergedDictionaries.Remove(_skin);
            _skin = null;
        }
        // Sandboxed per-theme styles.xaml always goes last so custom control/menu templates win over built-in skins.
        if (Theme.CurrentStyleOverlay is { } overlay)
        {
            _styleOverlay = overlay;
            Resources.MergedDictionaries.Add(_styleOverlay);
        }
    }

    SettingsWindow? _settings;

    /// <summary>The settings, at a tab: general, network, hardware or updates.</summary>
    public void ShowSettings(string tab)
    {
        _settings?.Close();
        _settings = new SettingsWindow(tab);
        _settings.Closed += (s, _) => { if (_settings == s) _settings = null; };
        _settings.Show();
        _settings.Activate();
    }

    public void ShowHistory()
    {
        if (_history is null)
        {
            var w = new HistoryWindow();
            w.Closed += (s, _) => { if (_history == s) _history = null; };
            _history = w;
        }
        _history.Show();
        if (_history.WindowState == WindowState.Minimized) _history.WindowState = WindowState.Normal;
        _history.Activate();
    }

    public void AddHistory(TransferRecord record)
    {
        Model.History.Insert(0, record);
        while (Model.History.Count > TransferHistory.MaxEntries)
            Model.History.RemoveAt(Model.History.Count - 1);
        TransferHistory.Save(Model.History);
    }

    public void RemoveHistory(TransferRecord record)
    {
        if (Model.History.Remove(record))
            TransferHistory.Save(Model.History);
    }

    public void ClearHistory()
    {
        Model.History.Clear();
        TransferHistory.Save(Model.History);
    }

    /// <summary>Starts NekoDropService (Windows asks for administrator rights).</summary>
    public static void StartService()
    {
        try
        {
            Process.Start(new ProcessStartInfo("sc.exe", "start NekoDropService")
                { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
        }
        catch (Exception) { /* the user said no */ }
    }

    Hotkey? _hotkey;
    DragWatcher? _dragWatcher;
    DragFloatWindow? _dragFloat;

    bool HasLookingPanel => _send is not null || _window is { IsVisible: true } || _finderWindow is { IsVisible: true } ||
                            _dragFloat is { IsLooking: true };

    /// <summary>Starts or stops global file-drag watching according to Settings.DragFloatWindow.</summary>
    public void ApplyDragFloat()
    {
        _dragWatcher?.Dispose();
        _dragWatcher = null;
        if (!Settings.DragFloatWindow || Settings.FinderLook)
        {
            _dragFloat?.ShutImmediate();
            return;
        }
        _dragWatcher = new DragWatcher(
            shouldSuppress: () => _quitting
                || _window is { IsVisible: true }
                || _send is { IsVisible: true }
                || _dragFloat is { IsStagedVisible: true },
            log: EngineLog);
        _dragWatcher.DragStarted += () => EnsureDragFloat().ShowPeek();
        _dragWatcher.DragEnded += () => _dragFloat?.OnGlobalDragEnded();
    }

    /// <summary>Switches between the panel and the Finder-style window (Settings.FinderLook).</summary>
    public void ApplyFinderLook()
    {
        ApplyDragFloat();
        if (!Settings.FinderLook)
        {
            if (_finderWindow is { IsVisible: true })
            {
                var closing = _finderWindow;
                _finderWindow = null;
                closing.Close();
            }
            return;
        }
        if (_window is { IsVisible: true }) DropPanel();
        ShowFinder();
    }
    /// <summary>Re-docks an open drag float window after changing its dock edge in Settings.</summary>
    public void RepositionDragFloat() => _dragFloat?.ApplyDockFromSettings();

    DragFloatWindow EnsureDragFloat()
    {
        if (_dragFloat is null)
        {
            var w = new DragFloatWindow();
            w.Closed += (_, _) => { if (_dragFloat == w) _dragFloat = null; ReportPanelVisibility(); };
            _dragFloat = w;
        }
        return _dragFloat;
    }

    /// <summary>Wakes the radio and starts multi-protocol discovery when the drag float expands or stages files.</summary>
    public void StartLookingForFloat()
    {
        Service.Wake();
        _lookTimer?.Stop();
        LookForAirDrop(true);
        Mta.Look(true);
        LocalSend.Look(true);
        QuickShare.Look(true);
        Huawei.Look(true);
        ReportPanelVisibility();
    }

    /// <summary>Called when the drag float collapses back to hidden/pill so discovery can wind down if idle.</summary>
    public void NotifyFloatClosed()
    {
        ReportPanelVisibility();
        if (!HasLookingPanel) StopLookingLater();
    }

    /// <summary>The global shortcut on or off, with its keys, after the settings. False when Windows would not register it (taken).</summary>
    public bool ApplyHotkey()
    {
        _hotkey?.Dispose();
        _hotkey = null;
        if (!Settings.Hotkey) return true;
        _hotkey = Hotkey.Register(Settings.HotkeyKeys, () =>
        {
            var selected = Shell.ExplorerSelection();
            if (selected.Length == 0) { ShowWindow(); return; }
            Model.Files.Clear();
            foreach (var f in selected) Model.Files.Add(f);
            ShowSendWindow();
            if (_defaultTargets.Count > 0) _send?.BeginDefaultAutoSend();
        });
        return _hotkey is not null;
    }

    ResourceDictionary? _theme;

    /// <summary>The colours, again after the accent/theme setting changes: every window follows (DynamicResource).</summary>
    public void ApplyTheme()
    {
        Theme.ReloadCustomThemes();
        var fresh = Theme.Build(Settings.Accent);
        if (_theme is not null) Resources.MergedDictionaries.Remove(_theme);
        Resources.MergedDictionaries.Insert(0, fresh);
        _theme = fresh;
        EnsureStyles();
        foreach (var d in Model.Devices) d.RefreshThemeArt();
        _dragFloat?.RefreshThemeVisuals();
        foreach (Window w in Current.Windows)
        {
            Native.SyncBackdrop(w);
            switch (w)
            {
                case MainWindow mw: mw.RefreshThemeVisuals(); break;
                case SendWindow sw: sw.RefreshThemeVisuals(); break;
                case SettingsWindow set: set.RefreshThemeVisuals(); break;
                case WifiWindow wifi: wifi.RefreshThemeVisuals(); break;
                case TrayMenu tm: tm.RefreshThemeVisuals(); break;
                case WarningWindow ww: ww.RefreshThemeVisuals(); break;
                case ConfirmWindow cw: cw.RefreshThemeVisuals(); break;
            }
        }
    }

    /// <summary>
    /// Installs a dropped or selected <c>.nekotheme</c> file, applies it immediately, and
    /// persists it in settings. Optionally confirms first (for drops on Main/Finder windows).
    /// </summary>
    public (bool Installed, string Message) TryInstallThemeFile(Window? owner, string path, bool confirm)
    {
        if (!Theme.TryPreviewFile(path, out var preview, out var previewErr) || preview is null)
        {
            var errMsg = L.F("set.themeInstallFailed", previewErr);
            if (confirm) WarningWindow.Show(owner, L.T("set.themeInstallTitle"), errMsg, Path.GetFileName(path));
            return (false, errMsg);
        }
        var displayName = preview.DisplayName();
        if (confirm)
        {
            if (!ConfirmWindow.Show(owner, L.T("set.themeInstallTitle"), L.F("set.themeInstallAsk", displayName), L.T("set.themeInstallAction")))
                return (false, "");
        }
        if (!Theme.TryInstallFile(path, out var installed, out var installErr) || installed is null)
        {
            var errMsg = L.F("set.themeInstallFailed", installErr);
            if (confirm) WarningWindow.Show(owner, L.T("set.themeInstallTitle"), errMsg, Path.GetFileName(path));
            return (false, errMsg);
        }
        Settings.Accent = installed.Id;
        Settings.Save();
        ApplyTheme();
        return (true, L.F("set.themeInstalled", installed.DisplayName()));
    }

    /// <summary>After the language setting changes: menus, Explorer verb and open windows follow.</summary>
    public void ApplyLanguage()
    {
        L.Use(Settings.Language);
        ApplyTheme();
        RefreshTrayStatus();

        try { Shell.Register(Settings.StartWithWindows); } catch (Exception) { }
        if (_dragFloat is not null) { var df = _dragFloat; _dragFloat = null; df.Close(); }
        if (_window is not null) { var w = _window; var shown = w.IsVisible; _window = null; w.Close(); if (shown) ShowWindow(); }
    }

    /// <summary>The engine again (a new identity, or Contacts Only switched): it reads both when it starts.</summary>
    public void RestartEngine()
    {
        _airDropActive.Clear();
        SyncMtaRadioYield();
        _ = UpdateEngine(restart: true);
    }

    System.Windows.Threading.DispatcherTimer? _appleIdTimer;

    /// <summary>
    /// Keeps a signed-in Apple ID's certificate and record fresh (appleid.exe
    /// renews them ahead of expiry, and re-reads the iCloud contacts): soon
    /// after start, then every 12 hours. A new certificate restarts the engine.
    /// </summary>
    void KeepAppleIdFresh()
    {
        _appleIdTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(2) };
        _appleIdTimer.Tick += async (_, _) =>
        {
            _appleIdTimer.Interval = TimeSpan.FromHours(12);
            if (!Settings.AppleIdOn || AppleId.Source != "appleid") return;
            var before = AppleId.CertificateUntil;
            var result = await AppleId.Refresh();
            if (result == 0 && AppleId.CertificateUntil != before) RestartEngine();
        };
        _appleIdTimer.Start();
    }

    /// <summary>Who can send to this PC, from the AirDrop mark: "off", "contacts" or "everyone".</summary>
    public void SetReceive(string mode)
    {
        if (mode == "off") { SetDiscoverable(false); return; }
        var changed = Settings.Receive != mode;
        Settings.Receive = mode;
        Settings.Save();
        if (!Model.Allow) SetDiscoverable(true); // starts the engine, which reads the mode
        else if (changed) RestartEngine();
        _window?.ShowMark();
        _settings?.ShowReceive();
    }

    public void SetDiscoverable(bool on)
    {
        Model.Allow = on;
        Settings.Discoverable = on;
        Settings.Save();
        Mta.Apply(Settings);
        LocalSend.Apply(Settings);
        QuickShare.Apply(Settings);
        if (on) { StartEngine(); Service.Wake(); }
        else { _airDropActive.Clear(); SyncMtaRadioYield(); _ = UpdateEngine(); }
    }

    public void ApplyMta()
    {
        Model.MtaOn = Settings.MtaOn;
        Model.RelayOn = Settings.RelayOn;
        Mta.Apply(Settings);
        if (Settings.MtaOn && HasLookingPanel) Mta.Look(true);
        Model.LocalSendOn = Settings.LocalSendOn;
        LocalSend.Apply(Settings);
        if (Settings.LocalSendOn && HasLookingPanel) LocalSend.Look(true);
        QuickShare.Apply(Settings);
        if (Settings.QuickShareOn && HasLookingPanel) QuickShare.Look(true);
        Huawei.Apply(Settings);
        if (Settings.HuaweiShareOn && HasLookingPanel) Huawei.Look(true);
    }

    void OnQuickShareNetworkChanged(object? sender, EventArgs e)
    {
        QuickShare.RefreshNetwork();
        Dispatcher.BeginInvoke(() => Huawei.Apply(Settings));
    }

    public void SetRelay(bool on)
    {
        Settings.RelayOn = on;
        Settings.Save();
        Model.RelayOn = Settings.RelayOn;
        if (on && WorkingRelayRules.Count == 0) EngineLog("relay: on, but no rule can work yet");
    }

    public void SetAutoAccept(string mode)
    {
        Settings.AutoAcceptMode = mode is "everyone" or "contacts" ? mode : "off";
        Settings.Ask = Settings.AutoAcceptMode != "everyone";
        Settings.Save();
        Engine.Apply(Settings);
    }

    /// <summary>
    /// The "completely like Finder" window (Settings.FinderLook): it takes the panel's
    /// place, so every way of opening nekodrop ends up in this one window.
    /// </summary>
    public void ShowFinder()
    {
        if (_finderWindow is not { IsLoaded: true })
        {
            _finderWindow = new FinderWindow();
            _finderWindow.Closed += (_, _) => { _finderWindow = null; if (!HasLookingPanel) StopLookingLater(); };
        }
        var w = _finderWindow;
        w.Show();
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Activate();
        _lookTimer?.Stop();
        LookForAirDrop(true);
        Mta.Look(true);
        LocalSend.Look(true);
        QuickShare.Look(true);
        Huawei.Look(true);
    }

    FinderWindow? _finderWindow;
    public void ShowWindow()
    {
        if (Settings.FinderLook) { ShowFinder(); return; }
        if (_openingPanel) return; // a second click that lands inside the first one
        _openingPanel = true;
        try
        {
            if (!OpenPanel()) return;
            _lookTimer?.Stop();
            LookForAirDrop(true);
            Mta.Look(true);
            LocalSend.Look(true);
            QuickShare.Look(true);
            Huawei.Look(true);
        }
        finally { _openingPanel = false; }
    }

    bool _openingPanel;

    /// <summary>
    /// Shows the panel, rebuilding the window when the cached one is unusable.
    /// Returns false when the click only closed the panel.
    /// </summary>
    bool OpenPanel()
    {
        Service.Wake();
        for (var attempt = 0; ; attempt++)
        {
            // The panel keeps its window between clicks. WPF can lose that window's
            // HwndSource under it - the shell destroys the HWND, the target disconnects,
            // or the source was disposed - and a window without a source can never be
            // shown again: Window.Show() throws "the root Visual cannot have a parent"
            // (#272). A cached window in that state is dropped, not reused.
            var w = _window;
            if (w is null || w.HasShown && PresentationSource.FromVisual(w) is null)
            {
                if (w is not null) EngineLog("ui: the panel lost its window; rebuilding it");
                DropPanel();
                BuildPanel();
                w = _window!;
            }
            // A click on the tray icon while the panel is open first takes the
            // focus from it (it goes away); that click means "close", not "open again".
            else if (!w.IsVisible && (DateTime.UtcNow - w.ShutAt).TotalMilliseconds < 400) return false;
            try
            {
                var opening = !w.IsVisible;
                w.DockRight();
                w.Show();
                w.HasShown = true;
                if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
                w.Activate();
                if (opening) w.Reveal();
                return true;
            }
            catch (Exception e) when (attempt == 0)
            {
                // Whatever the state of the window, a panel is more useful than a
                // crash: drop it and open a new one from Model and Settings.
                EngineLog($"ui: the panel did not open ({e.GetType().Name}: {e.Message}); rebuilding it");
                DropPanel();
            }
        }
    }

    void BuildPanel()
    {
        var w = new MainWindow();
        w.Closed += (_, _) => { if (_window == w) _window = null; };
        _window = w;
        TrackPanelVisibility(w);
    }

    /// <summary>Forgets the panel window and closes it, whatever state it is in.</summary>
    void DropPanel()
    {
        var w = _window;
        _window = null;
        if (w is null) return;
        w.Releasing = true;
        try { w.Close(); }
        catch (Exception e) { EngineLog($"ui: the old panel would not close ({e.GetType().Name}: {e.Message})"); }
    }

    void TrackPanelVisibility(Window panel)
    {
        panel.IsVisibleChanged += (_, _) => ReportPanelVisibility();
        panel.StateChanged += (_, _) => ReportPanelVisibility();
        panel.Closed += (_, _) => ReportPanelVisibility();
    }

    void ReportPanelVisibility()
    {
        static bool Shown(Window? panel) => panel is { IsVisible: true, WindowState: not WindowState.Minimized };
        Service.SetPanelVisible(Shown(_window) || Shown(_send) || _dragFloat is { IsLooking: true });
    }

    public void WindowClosed() { if (!HasLookingPanel) StopLookingLater(); }

    System.Windows.Threading.DispatcherTimer? _lookTimer;

    internal bool HasActiveTransfer() =>
        Model.Devices.Any(d => d.Busy) || Model.Requests.Count > 0 || _airDropActive.Count > 0 || _sendInfo.Count > 0;

    /// <summary>
    /// Releases the hidden main window once idle so WPF frees its visual tree and
    /// D3D render surfaces; reopening rebuilds it from Model and Settings.
    /// </summary>
    void ReleaseHiddenWindow()
    {
        if (_window is not { IsVisible: false } w) return;
        if (w.HasActiveDialog || w.OwnedWindows.Count > 0 || HasActiveTransfer()) return;
        DropPanel();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
    }

    /// <summary>
    /// The panel or the send window went away: keep looking a while (90 s), and
    /// for as long as a send or a request is under way, so devices, a send's
    /// progress and its outcome are all still there when the panel opens again.
    /// Looking wakes every Apple device nearby, so it does stop in the end.
    /// </summary>
    public void StopLookingLater()
    {
        _lookTimer?.Stop();
        _lookTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(90) };
        _lookTimer.Tick += (_, _) =>
        {
            if (HasLookingPanel) { _lookTimer.Stop(); return; }
            if (HasActiveTransfer()) return; // check again in 90 s
            _lookTimer.Stop();
            LookForAirDrop(false);
            Mta.Look(false);
            LocalSend.Look(false);
            QuickShare.Look(false);
            Huawei.Look(false);
            ReleaseHiddenWindow();
        };
        _lookTimer.Start();
    }

    async void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        // Keep the user's discoverable/mode preference. The service's pause is
        // persisted until the next ordinary client connection sends client-open.
        var handback = Service.QuitAsync();
        try
        {
            _hotkey?.Dispose();
            _dragWatcher?.Dispose();
            _dragFloat?.Close();
            _wake.Dispose();
            Mta.Dispose();
            LocalSend.Dispose();
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnQuickShareNetworkChanged;
            QuickShare.Dispose();
            Huawei.Dispose();
            await UpdateEngine();
        }
        finally
        {
            if (!await handback) EngineLog("ui: the service did not acknowledge the Quit hand-back request");
            Service.Dispose();
            if (_tray is not null) _tray.Visible = false;
            Shutdown();
        }
    }

    async Task ListenForArgs()
    {
        while (true)
        {
            try
            {
                // Only this user, by the user's SID: CurrentUserOnly grants the token's
                // owner, which is the Administrators group when this copy runs elevated,
                // and then Explorer's right-click and the notification buttons (run
                // unelevated) could not reach it (#45).
                var security = new PipeSecurity();
                security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!,
                                                          PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
                                                          System.Security.AccessControl.AccessControlType.Allow));
                using var server = NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                                                                   PipeOptions.Asynchronous, 0, 0, security);
                await server.WaitForConnectionAsync();
                using var r = new StreamReader(server, Encoding.UTF8);
                var line = await r.ReadLineAsync() ?? "";
                var args = line.Length == 0 ? [] : line.Split('\u001f');
                EngineLog("ui: got " + DescribeArgs(args));
                await Dispatcher.BeginInvoke(() => HandleArgs(args, fromStart: false));
            }
            catch (Exception e) { EngineLog($"ui: argument pipe: {e.GetType().Name}: {e.Message}"); await Task.Delay(500); }
        }
    }

    /// <summary>--send FILE…, --background, or a nekodrop: URI from a notification.</summary>
    void HandleArgs(string[] args, bool fromStart)
    {
        if (args.Length > 0 && args[0].StartsWith("nekodrop:", StringComparison.OrdinalIgnoreCase))
        {
            HandleUri(new Uri(args[0]));
            return;
        }
        var files = args.SkipWhile(a => a != "--send").Skip(1)
            .Select(a => a.Trim())
            .Where(a => File.Exists(a) || Directory.Exists(a) || SendRules.IsSendableUrl(a))
            .ToList();
        if (files.Count > 0)
        {
            // A new right-click send replaces what was queued, except that Explorer
            // starts one process per selected item for classic verbs: those arrive
            // within moments of each other and add up.
            if (DateTime.UtcNow - _lastSend > TimeSpan.FromSeconds(2)) Model.Files.Clear();
            _lastSend = DateTime.UtcNow;
            foreach (var f in files) if (!Model.Files.Contains(f)) Model.Files.Add(f);
            if (Settings.FinderLook) ShowFinder(); else ShowSendWindow();
            ScheduleSendWindowDefaultAutoSend();
        }
        else if (args.Contains("--send")) { if (Settings.FinderLook) ShowFinder(); else ShowSendWindow(); }
        else if (!(fromStart && args.Contains("--background"))) ShowWindow();
    }

    void HandleUri(Uri uri)
    {
        var q = System.Web.HttpUtility.ParseQueryString(uri.Query);
        switch (uri.AbsolutePath.ToLowerInvariant())
        {
            case "answer":
                var id = q["id"] ?? "";
                var accept = q["accept"] == "1";
                if (accept && q["always"] == "1" && BridgeForRequest(id) is null && _requests.TryGetValue(id, out var req))
                {
                    var key = $"{req.Sender}|{req.Model}";
                    if (!Settings.AlwaysAccept.Contains(key))
                    {
                        Settings.AlwaysAccept.Add(key);
                        Settings.Save();
                    }
                }
                Answer(id, accept);
                break;
            case "update":
                _ = InstallUpdate();
                break;
            case "folder":
                var path = q["path"];
                if (path is not null && Directory.Exists(path)) Process.Start("explorer.exe", $"\"{path}\"");
                break;
            case "copy":
            {
                var recId = q["id"];
                var batchId = q["batch"];
                var filePath = q["path"];
                bool ok;
                string label, error;
                if (!string.IsNullOrEmpty(batchId) && _recentBatches.TryGetValue(batchId, out var batchPaths))
                {
                    ok = MediaHelper.CopyToClipboard(batchPaths, null, out label, out error, preferText: true);
                }
                else if (!string.IsNullOrEmpty(recId) && Model.History.FirstOrDefault(r => r.Id == recId) is { } rec)
                {
                    ok = MediaHelper.CopyToClipboard(rec.Paths, rec.Url, out label, out error, preferText: rec.IsReceived);
                }
                else if (!string.IsNullOrEmpty(filePath) && MediaHelper.IsInsideFolder(filePath, Settings.SaveFolder))
                {
                    ok = MediaHelper.CopyToClipboard([filePath], null, out label, out error);
                }
                else
                {
                    EngineLog("ui: refused copy activation outside history/save folder");
                    break;
                }
                if (ok) Shell.CopiedToast(L.T("clip.copiedTitle"), L.F("clip.copied", label));
                else Shell.CopiedToast(L.T("clip.failedTitle"), error);
                break;
            }
            case "openurl":
            {
                var recId = q["id"];
                if (!string.IsNullOrEmpty(recId) && Model.History.FirstOrDefault(r => r.Id == recId) is { IsLink: true } rec)
                    MediaHelper.OpenUrl(rec.Url);
                break;
            }
            case "history":
                ShowHistory();
                break;
            default:
                ShowWindow();
                break;
        }
    }

    Updater.Release? _update;

    /// <summary>Looks for a newer release; tells the user once per version. Returns the detailed result.</summary>
    public async Task<Updater.CheckResult> CheckForUpdateDetailed(bool asked)
    {
        if (!asked && !Settings.CheckUpdates) return new Updater.CheckResult(Updater.CheckStatus.UpToDate);
        var res = await Updater.Check(Settings.PreviewUpdates);
        if (res.Status == Updater.CheckStatus.Available && res.Release is { } found)
        {
            if (Settings.SkipVersion != found.Version.ToString())
            {
                Model.Update = found.Version.ToString();
                Model.UpdatePreview = found.Preview;
            }
            var announce = !asked && (_update is null || _update.Version != found.Version) &&
                           Settings.SkipVersion != found.Version.ToString();
            _update = found;
            if (announce) Shell.UpdateToast(found.Version.ToString(), found.Preview);
        }
        return res;
    }

    /// <summary>Looks for a newer release; tells the user once per version. Returns what it found.</summary>
    public async Task<Updater.Release?> CheckForUpdate(bool asked) => (await CheckForUpdateDetailed(asked)).Release;

    /// <summary>Downloads, verifies and runs the installer of the release found. Returns "" or why not.</summary>
    public async Task<string> InstallUpdate(IProgress<Updater.DownloadProgress>? progress = null)
    {
        var r = _update ?? await CheckForUpdate(true);
        if (r is null) return L.T("update.none");
        try
        {
            var why = await Updater.Install(r, progress, Settings.DeleteInstallerAfterInstall, Settings.UpdateLaunch == "window",
                Settings.UpdateSource);
            if (why != "") Shell.DoneToast("update", L.T("update.failed"), why, null);
            return why;
        }
        catch (Exception e)
        {
            Shell.DoneToast("update", L.T("update.failed"), e.Message, null);
            return e.Message;
        }
    }

    public void Answer(string id, bool accept)
    {
        if (MtaEngine.IsMtaRequest(id)) Mta.Answer(id, accept);
        else if (LocalSendEngine.IsRequest(id)) LocalSend.Answer(id, accept);
        else if (BridgeForRequest(id) is { } bridge) bridge.Answer(id, accept);
        else
        {
            if (!Engine.Answer(id, accept))
            {
                OnEngine(new() { ["event"] = "lost", ["id"] = id, ["reason"] = "cancelled" });
                return;
            }
            if (accept) _airDropActive.Add(id);
            else _airDropActive.Remove(id);
            SyncMtaRadioYield();
        }
        if (_requests.TryGetValue(id, out var r))
        {
            r.Status = accept ? L.T("req.receiving") : L.T("req.declined");
            r.Receiving = accept;
        }
        if (!accept && _requests.Remove(id, out var gone)) { Model.Requests.Remove(gone); DetachAsk(gone); }
        RefreshTrayStatus();
    }

    /// <summary>
    /// A request goes under its sender's icon on the radar: the peer its address
    /// or engine id names, or one put there for it (the sender was not among the
    /// devices found). The name is display only, never an identity.
    /// </summary>
    void AttachAsk(Request r) => DeviceRoster.Attach(Model.Devices, r);

    void DetachAsk(Request r)
    {
        var d = Model.Devices.FirstOrDefault(x => x.Ask == r);
        if (d is null) return;
        d.ConfirmCancel = false;
        d.Ask = null;
        if (d.ForAsk) Model.Devices.Remove(d);
    }

    /// <summary>Cancels the active send or receive on a device across AirDrop, MTA, and LocalSend.</summary>
    public void CancelTransfer(Device d)
    {
        d.ConfirmCancel = false;
        if (d.Ask is { Receiving: true } rx)
        {
            if (MtaEngine.IsMtaRequest(rx.Id)) Mta.Cancel(rx.Id);
            else if (LocalSendEngine.IsRequest(rx.Id)) LocalSend.Cancel(rx.Id);
            else if (BridgeForRequest(rx.Id) is { } bridge) bridge.Cancel(rx.Id);
            else Engine.Cancel(rx.Id);
            return;
        }
        foreach (var (sendId, info) in _sendInfo)
        {
            if (info.DeviceId != d.Id) continue;
            if (MtaEngine.IsMtaPeer(d.Id)) Mta.Cancel(sendId);
            else if (LocalSendEngine.IsPeer(d.Id)) LocalSend.Cancel(sendId);
            else if (BridgeForPeer(d.Id) is { } bridge) bridge.Cancel(sendId);
            else Engine.Cancel(sendId);
            break;
        }
    }

    /// <summary>
    /// A file dropped straight on a device: send it without putting it in the file
    /// list first (the Finder window has no list; the drop is the whole intent).
    /// </summary>
    public bool SendDropped(Device d, IReadOnlyList<string> files)
    {
        if (files.Count == 0 || d.Busy) return false;
        var list = files.ToList();
        if (SendRules.Check(list) is { } problem) { ShowSendError(problem); return false; }
        SendFilesToDevice(d, list);
        return true;
    }
    public void SendTo(Device d)
    {
        if (Model.Files.Count == 0) return;
        SendFilesTo([d], Model.Files.ToList());
    }

    /// <summary>Validates <paramref name="files"/> once and dispatches concurrent transfers to all idle <paramref name="targets"/>.</summary>
    public bool SendFilesTo(IReadOnlyList<Device> targets, IReadOnlyList<string> files)
    {
        if (targets.Count == 0 || files.Count == 0) return false;
        var list = files.ToList();
        if (SendRules.Check(list) is { } problem)
        {
            ShowSendError(problem);
            return false;
        }
        var sent = false;
        foreach (var d in targets)
        {
            // A peer kept from an earlier browse is not here any more: sending to it
            // would only time out, so the greyed entry stays inert until a browse
            // lists it again (RadarView disables its button for the same reason).
            if (d.Busy || d.Stale) continue;
            SendFilesToDevice(d, list);
            sent = true;
        }
        return sent;
    }

    void SendFilesToDevice(Device d, List<string> files, (string FromName, List<string> TempPaths)? relayMeta = null)
    {
        var allUrls = files.Count > 0 && files.All(SendRules.IsSendableUrl);
        var sendNativeUrls = allUrls && (IsAirDropPeer(d.Id) || LocalSendEngine.IsPeer(d.Id) || QuickShareEngine.IsPeer(d.Id));
        List<string> payload = files;
        if (!sendNativeUrls && files.Any(SendRules.IsSendableUrl))
        {
            // Protocols without native URL support (or mixed file+URL batches) transfer regular files:
            // materialize web URL(s) to UTF-8 .txt on demand.
            var regular = files.Where(f => !SendRules.IsSendableUrl(f)).ToList();
            var urls = files.Where(SendRules.IsSendableUrl).ToList();
            regular.Add(Shell.WriteSharedUrls(urls));
            payload = regular;
        }
        var id = Guid.NewGuid().ToString("N")[..12];
        _sendInfo[id] = (d.Id, d.Name, payload);
        if (relayMeta is { } meta) _relayOrigin[id] = meta;
        d.Busy = true;
        d.State = "asking";
        d.Status = L.T("send.asking");
        d.Progress = 0;
        Service.Touch();
        if (MtaEngine.IsMtaPeer(d.Id)) Mta.SendFiles(id, d.Id, payload);
        else if (LocalSendEngine.IsPeer(d.Id))
        {
            if (sendNativeUrls) LocalSend.SendUrls(id, d.Id, payload);
            else LocalSend.SendFiles(id, d.Id, payload);
        }
        else if (QuickShareEngine.IsPeer(d.Id))
        {
            if (sendNativeUrls) QuickShare.SendUrls(id, d.Id, payload);
            else QuickShare.SendFiles(id, d.Id, payload);
        }
        else if (BridgeForPeer(d.Id) is { } bridge) bridge.SendFiles(id, d.Id, payload);
        else if (sendNativeUrls)
        {
            if (!Engine.SendUrls(id, d.Id, payload))
                OnEngine(new() { ["event"] = "send", ["id"] = id, ["state"] = "failed", ["reason"] = "AirDrop engine unavailable" });
        }
        else if (!Engine.SendFiles(id, d.Id, payload))
            OnEngine(new() { ["event"] = "send", ["id"] = id, ["state"] = "failed", ["reason"] = "AirDrop engine unavailable" });
    }

    /// <summary>
    /// A file that cannot be sent gets the app's own warning card, with the
    /// reason and the accepted object type, instead of a Win32 message box or
    /// a bare "发送失败 · not_a_file" status.
    /// </summary>
    internal static void ShowSendError(SendProblem problem)
    {
        var owner = Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
                 ?? Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsVisible);
        WarningWindow.Show(owner, problem);
    }

    string _lastRadio = "";
    WifiWindow? _wifiWindow;

    public void ShowWifi()
    {
        if (_wifiWindow is null)
        {
            _wifiWindow = new WifiWindow();
            _wifiWindow.Closed += (_, _) => _wifiWindow = null;
        }
        _wifiWindow.Show();
        _wifiWindow.Activate();
    }

    /* How long a peer that is no longer being seen stays on the list, greyed out:
     * - the panel is closed: the hold, so reopening it shows the last list;
     * - a browse just restarted: the grace, because a peek sends one "peer_gone" per
     *   device before the browse has listed anything again;
     * - a browse is running: the confirmation window, enough for a driver hop to
     *   swallow a frame or two but not to leave a departed phone on the radar. */
    static readonly TimeSpan StaleHold = TimeSpan.FromMinutes(10);
    static readonly TimeSpan StaleGrace = TimeSpan.FromSeconds(20);
    static readonly TimeSpan StaleConfirm = TimeSpan.FromSeconds(5);
    DateTime _staleGraceUntil;

    void SweepStale()
    {
        var now = DateTime.UtcNow;
        var grace = !Model.Looking ? StaleHold : now < _staleGraceUntil ? StaleGrace : StaleConfirm;
        var cutoff = now - grace;
        foreach (var d in Model.Devices.Where(x => x.Stale && x.StaleSince < cutoff).ToArray())
            Model.Devices.Remove(d);
    }

    void OnServiceState(JsonObject o)
    {
        bool standaloneWifi = RtlWifi.OwnsStation(o);
        var radio = standaloneWifi ? "off" : (string?)o["radio"];
        // A radio (re)start recreates awdl0: the engine's sockets belong to the old
        // interface, so it starts over on the new one.
        // Not when the engine has no awdl0 yet (it binds to the new one by itself):
        // on a wake it was started a moment earlier, and a second start only sent a
        // goodbye to the iPhone (#32, #35).
        if (radio == "on" && _lastRadio != "on" && _lastRadio != "" && Settings.Discoverable &&
            !(Engine.Running && _engineIf < 0))
        {
            _airDropActive.Clear();
            SyncMtaRadioYield();
            _ = UpdateEngine(restart: true);
        }
        _lastRadio = radio ?? "";
        Model.RadioOn = radio == "on";
        var stateMode = (string?)o["effectiveMode"] ?? (string?)o["mode"] ?? "";
        var card = (string?)o["card"] ?? "";
        Model.Mode = (string?)o["mode"] ?? "";
        Model.ModeChanging = (bool?)o["modeChanging"] ?? false;
        Model.Channel = (int?)o["channel"] ?? 0;
        Model.Ssid = WifiPortal.ConnectedSsid(o);
        Model.Air = standaloneWifi ? "off" : card == "" && stateMode != "off" ? "no_adapter" : radio switch
        {
            "on" => "ready",
            "starting" => "starting",
            "error" => "error",
            _ => stateMode == "off" ? "off" : "standby",
        };
        var channel = (int?)o["channel"] ?? 0;
        var wifi = (string?)o["wifi"] ?? "";
        var mode = (string?)o["mode"];
        Model.Status = standaloneWifi ? L.T("wifi.rtl.paused") : radio switch
        {
            "on" => L.F("status.on", channel),
            "starting" => L.T("status.starting"),
            "error" => L.T("status.error"),
            _ => mode == "off" ? L.T("status.off") : L.T("status.standby"),
        };
        var fallback = (string?)o["concurrentFallback"] ?? "";
        Model.Detail = radio == "error" ? (string?)o["detail"] ?? "" :
            fallback != "" ? L.F("wifi.fallback", UnsupportedNetworkText(fallback)) :
            wifi == "" ? "" : wifi.StartsWith("unsupported") ? "Wi-Fi：" + wifi[13..] : "Wi-Fi：" + WifiText(wifi);
        Model.ModeNotice = standaloneWifi ? L.T("wifi.rtl.paused") : radio == "error" || fallback != "" || wifi.StartsWith("unsupported") || wifi == "failed"
            ? Model.Detail : mode == "concurrent" && stateMode == "ondemand" ? L.T("mode.effectiveOnDemand") : "";
        _quickModes?.Observe(Model.Mode);
        RefreshTrayStatus();
    }

    /// <summary>Why nekodrop's station cannot join a network (#97), from the radio's reason code.</summary>
    public static string UnsupportedNetworkText(string code) => code switch
    {
        "tkip-group" => L.T("wifi.unsupported.tkipGroup"),
        "24ghz-only" => L.T("wifi.unsupported.24ghzOnly"),
        "no-ccmp" => L.T("wifi.unsupported.tkip"),
        "wep-or-wpa" => L.T("wifi.unsupported.wep"),
        _ => code,
    };

    static string WifiText(string s) => s switch
    {
        "connected" => L.T("wifi.connected"),
        "failed" => L.T("wifi.failed"),
        "waiting for a beacon" or "authenticating" or "associating" or "4-way handshake" => L.T("wifi.connecting"),
        _ => s,
    };

    void OnEngine(JsonObject o)
    {
        var ev = (string?)o["event"];
        var id = (string?)o["id"] ?? "";
        switch (ev)
        {
            case "qs-stopped":
            case "hw-stopped":
            case "airdrop-stopped":
            {
                (Func<string, bool> Request, Func<string, bool> Peer, string Protocol) stopped = ev switch
                {
                    "hw-stopped" => (HuaweiShareEngine.IsRequest, HuaweiShareEngine.IsPeer, HuaweiShareEngine.Protocol),
                    "qs-stopped" => (QuickShareEngine.IsRequest, QuickShareEngine.IsPeer, QuickShareEngine.Protocol),
                    _ => (IsAirDropRequestId, IsAirDropPeer, "airdrop"),
                };
                foreach (var req in _requests.Keys.Where(stopped.Request).ToArray())
                    OnEngine(new() { ["event"] = "lost", ["id"] = req, ["reason"] = "cancelled" });
                foreach (var tx in _sendInfo.Where(pair => stopped.Peer(pair.Value.DeviceId)).Select(pair => pair.Key).ToArray())
                    OnEngine(new() { ["event"] = "send", ["id"] = tx, ["state"] = "cancelled" });
                foreach (var stale in Model.Devices.Where(d => d.Protocol == stopped.Protocol).ToList())
                    Model.Devices.Remove(stale);
                break;
            }
            case "pin":
                if (_sendInfo.TryGetValue(id, out var pending) && QuickShareEngine.IsPeer(pending.DeviceId) &&
                    (string?)o["pin"] is { Length: 4 } code && code.All(char.IsAsciiDigit) &&
                    Model.Devices.FirstOrDefault(d => d.Id == pending.DeviceId) is { } waiting)
                    waiting.Status = L.F("qs.pin", code);
                break;
            case "ready":
                /* A new engine (the watchdog starts one over when the radio
                 * moves channel and re-creates awdl0) knows no peers and is not
                 * looking: the old one's devices go, and an open window looks
                 * again (#9: the send window stayed empty after a move to 149). */
                foreach (var stale in Model.Devices.Where(x => !x.Busy && x.Protocol == "airdrop").ToList()) Model.Devices.Remove(stale);
                Model.DiscoveryBeaconUnavailable = false;
                Model.ContactsOnly = 0;
                if (HasLookingPanel) Engine.Look(true);
                break;
            case "unwilling":
                // Found, but it keeps its name to itself or refuses this PC's
                // certificate: Contacts Only. The engine never lists it (#205).
                Model.ContactsOnly = Math.Max(0, (int?)o["count"] ?? 0);
                break;
            case "receiving":
                /* Not receiving (ports or mDNS held, a socket error): the watchdog starts over after a while. */
                _notReceivingSince = (bool?)o["on"] == true ? null : _notReceivingSince ?? DateTime.UtcNow;
                break;
            case "peer":
            {
                var d = Model.Devices.FirstOrDefault(x => !x.ForAsk && DeviceRoster.SamePeer(x, id));
                var protocol = (string?)o["protocol"] ?? (MtaEngine.IsMtaPeer(id) ? "mta2" : LocalSendEngine.IsPeer(id) ? LocalSendEngine.ProtocolName :
                               QuickShareEngine.IsPeer(id) ? QuickShareEngine.Protocol : HuaweiShareEngine.IsPeer(id) ? HuaweiShareEngine.Protocol : "airdrop");
                var address = (string?)o["address"] ?? (protocol == "airdrop" ? id : "");
                if (d is null) Model.Devices.Add(d = new Device { Id = id });
                if (!string.IsNullOrEmpty(address)) d.Address = address;
                d.Name = (string?)o["name"] ?? L.T("dev.apple");
                d.Model = (string?)o["model"] ?? "";
                if (d.Stale)
                {
                    d.ClearStale();
                    if (d.Status == L.T("dev.staleWaiting")) d.Status = L.T("dev.ready");
                }
                d.Protocol = protocol;
                // An ask may have arrived while this peer was not on the radar:
                // move that placeholder's request here instead of showing it twice.
                DeviceRoster.Adopt(Model.Devices, d);
                break;
            }
            case "peer_gone":
                var gone = Model.Devices.FirstOrDefault(x => x.Id == id);
                if (gone is null || gone.Busy || gone.Ask is not null) break;
                /* Not removed here: the engine sends one "peer_gone" per device right before
                 * "looking: off", so this cannot tell "the phone left" from "the browse
                 * stopped" (the order is peer_gone first, so Model.Looking still says true).
                 * Mark it stale and let SweepStale decide: a browse that is running drops it
                 * after a few seconds unless a "peer" event brought it back, and a browse
                 * that stopped keeps the entry for the next time the panel opens. */
                gone.MarkStale();
                gone.Status = L.T("dev.staleWaiting");
                break;
            case "asked":
            {
                Service.Touch();
                var isQuickShare = QuickShareEngine.IsRequest(id);
                /* LAN bridges (Quick Share, Huawei Share): names are self-asserted,
                   so never auto-accepted, remembered or relayed by name. */
                var isBridge = BridgeForRequest(id) is not null;
                var sender = (string?)o["sender"] ?? L.T("dev.someone");
                var model = (string?)o["model"] ?? "";
                var files = o["files"] as JsonArray;
                var linkCount = (int?)o["links"] ?? 0;
                var urls = o["urls"] as JsonArray;
                var waits = (bool?)o["waits"] ?? true;
                var isContact = (bool?)o["contact"] == true;
                var preview = MediaHelper.PrepareToastPreview((string?)o["icon"]);
                var what = Describe(files, linkCount, urls);
                if (isQuickShare)
                {
                    if ((string?)o["pin"] is not { Length: 4 } pin || !pin.All(char.IsAsciiDigit))
                    { QuickShare.Answer(id, false); break; }
                    what += " · " + L.F("qs.pin", pin);
                }
                _askSender[id] = sender;
                if (!string.IsNullOrEmpty(preview)) _askIcon[id] = preview;
                var key = $"{sender}|{model}";
                // Remembered for Settings > Always accept from > Add (#45).
                if (!isBridge && Settings.RecentSenders.FirstOrDefault() != key)
                {
                    Settings.RecentSenders.Remove(key);
                    Settings.RecentSenders.Insert(0, key);
                    if (Settings.RecentSenders.Count > 8) Settings.RecentSenders.RemoveRange(8, Settings.RecentSenders.Count - 8);
                    Settings.Save();
                }
                /* Relay: only the two chosen devices; anyone else is a normal receive. */
                var relayTo = isBridge ? null : Relay.TargetFor(WorkingRelayRules, Relay.ProtocolOf(id), (string?)o["peer"], sender);
                if (relayTo is not null)
                {
                    _relayTo[id] = relayTo;
                    EngineLog($"relay: a rule sends {sender}'s files on to {relayTo.Label}");
                }
                var autoAccept = !isBridge && (!waits ||
                                 relayTo is not null ||
                                 Settings.AutoAcceptMode == "everyone" ||
                                 (Settings.AutoAcceptMode == "contacts" && isContact) ||
                                 Settings.AlwaysAccept.Contains(key));
                var peerId = (string?)o["peer"];
                var r = new Request
                {
                    Id = id,
                    Sender = sender,
                    Model = model,
                    What = what,
                    PeerId = peerId,
                    PeerAddress = (string?)o["address"] ?? (IsAirDropRequestId(id) ? peerId : null),
                    Receiving = autoAccept,
                    Status = autoAccept ? L.T("req.receiving") : L.T("req.waiting"),
                };
                _requests[id] = r;
                Model.Requests.Insert(0, r);
                AttachAsk(r);
                if (autoAccept)
                {
                    // Relay: find the other end while the sender is still uploading.
                    if (relayTo is not null) LookOn(relayTo.Protocol);
                    if (IsAirDropRequestId(id)) { _airDropActive.Add(id); SyncMtaRadioYield(); }
                    if (waits)
                    {
                        if (MtaEngine.IsMtaRequest(id)) Mta.Answer(id, true);
                        else if (LocalSendEngine.IsRequest(id)) LocalSend.Answer(id, true);
                        else Engine.Answer(id, true);
                    }
                }
                else
                {
                    if (Settings.FinderLook) ShowFinder();
                    Shell.AskToast(id, sender, what, preview, allowAlways: !isBridge);
                }
                break;
            }
            case "incoming":
                if (!_requests.TryGetValue(id, out var inc))
                {
                    inc = new Request
                    {
                        Id = id,
                        Sender = _askSender.GetValueOrDefault(id, L.T("dev.someone")),
                        Model = "",
                        What = L.T("what.some"),
                        PeerId = (string?)o["peer"],
                        PeerAddress = (string?)o["address"] ?? (IsAirDropRequestId(id) ? (string?)o["peer"] : null),
                        Receiving = true,
                        Status = L.T("req.receiving"),
                    };
                    _requests[id] = inc;
                    Model.Requests.Insert(0, inc);
                    AttachAsk(inc);
                }
                else
                {
                    // An engine that only learns the sender's address when the
                    // upload starts can move the request off its placeholder now.
                    var learned = false;
                    if (inc.PeerId is null && (string?)o["peer"] is { Length: > 0 } learnedPeer)
                    { inc.PeerId = learnedPeer; learned = true; }
                    if (inc.PeerAddress is null &&
                        ((string?)o["address"] ?? (IsAirDropRequestId(id) ? (string?)o["peer"] : null)) is { Length: > 0 } learnedAddress)
                    { inc.PeerAddress = learnedAddress; learned = true; }
                    if (learned) AttachAsk(inc);
                }
                var incDone = Num(o["done"]);
                var incTotal = Num(o["total"]);
                inc.ReceiveProgressKnown = incTotal > 0;
                inc.Progress = incTotal > 0 ? Math.Clamp(incDone / incTotal, 0, 1) : 0;
                var rxBase = incTotal > 0 ? L.F("req.receivingPct", inc.Progress) : L.T("req.receiving");
                var rxRate = Settings.ShowTransferSpeed ? UpdateSpeed(_rxSpeed, id, incDone) : null;
                inc.Status = rxRate is not null ? $"{rxBase} · {rxRate}" : rxBase;
                inc.Receiving = true;
                if (IsAirDropRequestId(id) && _airDropActive.Add(id)) SyncMtaRadioYield();
                Service.Touch();
                break;
            case "stored":
            {
                _rxSpeed.Remove(id);
                var hadRelay = _relayTo.Remove(id, out var relayEnd);
                _airDropActive.Remove(id);
                SyncMtaRadioYield();
                var folder = (string?)o["folder"] ?? Settings.SaveFolder;
                var from = _requests.TryGetValue(id, out var st) ? st.Sender : _askSender.GetValueOrDefault(id, "AirDrop");
                var askIcon = _askIcon.GetValueOrDefault(id);
                _askSender.Remove(id);
                _askIcon.Remove(id);
                if (st is not null) { _requests.Remove(id); Model.Requests.Remove(st); DetachAsk(st); }
                var names = new List<string>();
                if ((o["names"] as JsonArray ?? o["files"] as JsonArray) is { } stored)
                    foreach (var f in stored)
                    {
                        var name = f is JsonObject fo ? (string?)fo["name"] ?? "" : (string?)f ?? "";
                        if (!string.IsNullOrEmpty(name)) names.Add(name);
                    }
                var livePairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var pairedMovies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (o["live"] is JsonArray liveArr)
                    foreach (var entry in liveArr)
                        if (entry is JsonArray pair && pair.Count >= 2 &&
                            (string?)pair[0] is { Length: > 0 } still && (string?)pair[1] is { Length: > 0 } mov)
                        {
                            livePairs[still] = mov;
                            pairedMovies.Add(mov);
                        }
                // Also pair same-stem still + .mov/.mp4 within the same transfer if engine didn't tag .pvt.
                foreach (var n in names)
                {
                    if (!MediaHelper.IsImage(n) || livePairs.ContainsKey(n)) continue;
                    var stem = Path.GetFileNameWithoutExtension(n);
                    var mov = names.FirstOrDefault(m => MediaHelper.IsMotion(m) &&
                                                        string.Equals(Path.GetFileNameWithoutExtension(m), stem, StringComparison.OrdinalIgnoreCase));
                    if (mov is not null && pairedMovies.Add(mov)) livePairs[n] = mov;
                }
                _ = HandleStoredAsync(id, from, folder, names, livePairs, pairedMovies, askIcon, hadRelay ? relayEnd : null);
                break;
            }
            case "lost":
                _relayTo.Remove(id);
                _airDropActive.Remove(id);
                SyncMtaRadioYield();
                _rxSpeed.Remove(id);
                _askSender.Remove(id);
                _askIcon.Remove(id);
                if (_requests.Remove(id, out var lost))
                {
                    Model.Requests.Remove(lost);
                    DetachAsk(lost);
                    var reason = (string?)o["reason"] ?? "";
                    var cancelled = string.Equals(reason, "cancelled", StringComparison.OrdinalIgnoreCase);
                    AddHistory(new TransferRecord
                    {
                        Direction = "received",
                        Peer = lost.Sender,
                        Name = lost.What,
                        Status = cancelled ? "cancelled" : "failed",
                        Error = cancelled ? "" : reason,
                    });
                    if (!cancelled) Shell.DoneToast(id, L.F("done.lost", lost.Sender), reason, null);
                    if (_sendInfo.Count == 0 && _requests.Count == 0) Service.TransferDone();
                }
                break;
            case "send":
            {
                if (!_sendInfo.TryGetValue(id, out var info)) break;
                var d = Model.Devices.FirstOrDefault(x => x.Id == info.DeviceId);
                var state = (string?)o["state"];
                var reason = (string?)o["reason"] ?? "";
                if (state == "failed" && string.Equals(reason, "cancelled", StringComparison.OrdinalIgnoreCase))
                    state = "cancelled";
                var isAirDropSend = IsAirDropPeer(info.DeviceId);
                if (isAirDropSend && state is "sending" or "finishing" && _airDropActive.Add(id))
                    SyncMtaRadioYield();
                var stage = (string?)o["stage"];
                var failure = state == "failed" ? SendRules.FailureStatus(reason, stage) : "";
                if (d is not null)
                {
                    d.State = state is "done" ? "sent" : state ?? "";
                    var total = Num(o["total"]);
                    var done = o["done"] is not null ? Num(o["done"]) : Num(o["sent"]);
                    d.Progress = total > 0 ? done / total : d.Progress;
                    var txRate = state == "sending" && Settings.ShowTransferSpeed ? UpdateSpeed(_txSpeed, id, done) : null;
                    d.Status = state switch
                    {
                        "asking" => L.T("send.asking"),
                        "sending" => txRate is not null ? $"{L.F("send.sending", d.Progress)} · {txRate}" : L.F("send.sending", d.Progress),
                        "sent" or "done" => L.T("send.sent"),
                        "declined" => L.T("send.declined"),
                        "cancelled" => L.T("send.cancelled"),
                        "failed" => L.T("send.failed") + failure,
                        _ => state ?? "",
                    };
                }
                if (state is "sent" or "done" or "declined" or "failed" or "cancelled")
                {
                    _txSpeed.Remove(id);
                    _sendInfo.Remove(id);
                    if (_airDropActive.Remove(id)) SyncMtaRadioYield();
                    if (d is not null)
                    {
                        d.ConfirmCancel = false;
                        d.Busy = false;
                        // A device that took the files (or was cancelled) is ready for more a moment later.
                        if (state is "sent" or "done" or "cancelled")
                        {
                            var expectedState = state is "done" ? "sent" : state;
                            var resetDelay = state == "cancelled" ? TimeSpan.FromSeconds(2.2) : TimeSpan.FromSeconds(3.5);
                            _ = Task.Delay(resetDelay).ContinueWith(_ => Dispatcher.BeginInvoke(() =>
                            {
                                if (d.State != expectedState) return;
                                d.State = "";
                                d.Progress = 0;
                                d.Status = L.T("dev.ready");
                            }));
                        }
                    }
                    if (state is "sent" or "done" or "cancelled" && _sendInfo.Count == 0 && _requests.Count == 0) Service.TransferDone();
                    var sentUrls = info.Files.Count > 0 && info.Files.All(SendRules.IsSendableUrl);
                    var firstName = info.Files.Count > 0 ? SendRules.Name(info.Files[0]) : L.T("what.some");
                    var summary = info.Files.Count <= 1 ? firstName : L.F("send.summary", firstName, info.Files.Count, info.Files.Count - 1);
                    var failureDetail = state == "failed" ? SendRules.FailureDetail(reason, stage, info.Files) : "";
                    var targetName = d?.Name ?? info.DeviceName;
                    AddHistory(new TransferRecord
                    {
                        Direction = "sent",
                        Peer = targetName,
                        Name = summary,
                        Paths = sentUrls ? [] : [.. info.Files],
                        Url = sentUrls ? info.Files[0] : "",
                        Bytes = sentUrls ? 0 : MediaHelper.SumBytes(info.Files),
                        Status = state is "sent" or "done" ? "done" : state,
                        Error = failureDetail,
                    });
                    if (_relayOrigin.Remove(id, out var relay))
                    {
                        if (state is "sent" or "done")
                        {
                            if (!Settings.MtaRelayKeepLocal)
                            {
                                foreach (var p in relay.TempPaths)
                                {
                                    try
                                    {
                                        if (MediaHelper.IsInsideFolder(p, Settings.SaveFolder) && File.Exists(p))
                                            File.Delete(p);
                                    }
                                    catch (Exception) { }
                                }
                            }
                            Shell.DoneToast(
                                id,
                                L.F("mta.relay.doneTitle", relay.FromName, targetName),
                                Settings.MtaRelayKeepLocal ? L.F("mta.relay.doneKept", summary) : L.F("mta.relay.doneClean", summary),
                                Settings.MtaRelayKeepLocal ? Settings.SaveFolder : null);
                        }
                        else
                        {
                            var why = failureDetail.Length > 0 ? failureDetail : L.T(state == "declined" ? "send.declined" : "send.failed");
                            Shell.DoneToast(
                                id,
                                L.F("mta.relay.failedTitle", relay.FromName),
                                L.F("mta.relay.keptLocal", why),
                                Settings.SaveFolder);
                        }
                    }
                    else if (state is "sent" or "done") Shell.DoneToast(id, L.F("done.sent", targetName), summary, null);
                    else if (state == "failed")
                    {
                        // A path can become a folder, or vanish, after the
                        // preflight check (another drop, Explorer rename, a
                        // package being opened): explain it the same way.
                        if (SendRules.FromEngine(reason, info.Files) is { } problem)
                            ShowSendError(problem);
                        else
                            Shell.DoneToast(id, L.T("send.failedTitle"), failureDetail, null);
                    }
                }
                Service.Touch();
                break;
            }
            case "looking":
                Model.Looking = (bool?)o["on"] ?? false;
                Model.DiscoveryBeaconUnavailable = Model.Looking && (bool?)o["beacon"] == false;
                if (!Model.Looking) Model.ContactsOnly = 0;
                /* A browse that restarts lists its peers within a second or two; hold the
                 * greyed entries for the grace period so reopening the panel does not flash
                 * empty, and let the sweep drop whatever never came back. */
                if (Model.Looking)
                {
                    _staleGraceUntil = DateTime.UtcNow + StaleGrace;
                    foreach (var held in Model.Devices.Where(x => x.Stale).ToArray()) held.MarkStale();
                }
                else SweepStale();
                break;
            case "link":
                if ((bool?)o["up"] == true) Model.Detail = Model.Detail.Replace(L.T("err.engine"), "");
                break;
            case "fatal":
                Model.Detail = L.T("err.engineStopped") + ((string?)o["detail"] ?? (string?)o["reason"] ?? "");
                break;
        }
        if (ev is "asked" or "incoming" or "stored" or "lost") RefreshTrayStatus();
    }

    async Task HandleStoredAsync(string id, string from, string folder, List<string> names,
                                 Dictionary<string, string> livePairs, HashSet<string> pairedMovies, string? askIcon, RelayEnd? relayTo)
    {
        var convertHeic = Settings.AutoConvertHeic;
        var autoCopyText = Settings.AutoCopyReceivedText;
        var built = await Task.Run(() =>
        {
            var records = new List<TransferRecord>();
            string? hero = null;
            foreach (var name in names)
            {
                var rawPath = Path.Combine(folder, name);
                DownloadMarker.MarkPath(rawPath, folder);
            }
            foreach (var name in names)
            {
                if (pairedMovies.Contains(name)) continue;
                var full = Path.Combine(folder, name);
                var url = TransferHistory.TryReadUrlFile(full);
                var paths = new List<string>();
                var displayName = name;
                var isLive = livePairs.TryGetValue(name, out var movName);

                if (string.IsNullOrEmpty(url) && convertHeic && MediaHelper.IsHeic(full))
                {
                    if (MediaHelper.TryConvertHeicToJpg(full, out var jpgPath, out var convErr))
                    {
                        EngineLog($"heic: converted {name} -> {Path.GetFileName(jpgPath)}");
                        paths.Add(jpgPath);
                        displayName = Path.GetFileName(jpgPath);
                        hero ??= jpgPath;
                    }
                    else if (!string.IsNullOrEmpty(convErr))
                    {
                        EngineLog($"heic: skipped {name}: {convErr}");
                    }
                }

                paths.Add(full);
                if (isLive && movName is not null) paths.Add(Path.Combine(folder, movName));
                if (hero is null && string.IsNullOrEmpty(url) && MediaHelper.IsToastPreviewable(full)) hero = full;

                records.Add(new TransferRecord
                {
                    Direction = "received",
                    Peer = from,
                    Name = string.IsNullOrEmpty(url) ? displayName : TransferHistory.ShortUrlLabel(url),
                    Paths = paths,
                    Url = url,
                    Bytes = string.IsNullOrEmpty(url) ? MediaHelper.SumBytes(paths) : 0,
                    LivePhoto = isLive,
                });
            }
            string? clipboardText = null;
            if (autoCopyText && relayTo is null && IsAirDropRequestId(id) && records.All(r => !r.IsLink))
            {
                var receivedPaths = records.SelectMany(r => r.Paths).ToList();
                if (receivedPaths.All(path => MediaHelper.IsInsideFolder(path, folder)))
                    clipboardText = ReceivedText.TryReadBatch(receivedPaths);
            }
            return (records, hero, clipboardText);
        });

        var hero = built.hero ?? askIcon;
        string? linkTitle = null;
        if (built.records.FirstOrDefault(r => r.IsLink) is { } linkRec)
        {
            var (fetchedTitle, fetchedThumb) = await MediaHelper.TryFetchLinkPreviewAsync(linkRec.Url, hero);
            if (!string.IsNullOrEmpty(fetchedTitle))
            {
                linkTitle = fetchedTitle;
                linkRec.Name = fetchedTitle;
            }
            if (!string.IsNullOrEmpty(fetchedThumb)) hero = fetchedThumb;
        }

        var relayFiles = new List<string>();
        var allTempPaths = new List<string>();
        foreach (var rec in built.records)
        {
            if (rec.IsLink || rec.Paths.Count == 0) continue;
            if (File.Exists(rec.Paths[0])) relayFiles.Add(rec.Paths[0]);
            foreach (var p in rec.Paths)
                if (!allTempPaths.Contains(p, StringComparer.OrdinalIgnoreCase))
                    allTempPaths.Add(p);
        }
        var shouldRelay = relayTo is not null && relayFiles.Count > 0;

        await Dispatcher.InvokeAsync(() =>
        {
            foreach (var rec in built.records) AddHistory(rec);
            if (built.clipboardText is { } text)
            {
                try { Clipboard.SetText(text); }
                catch (ExternalException e) { EngineLog($"clipboard: could not copy received text (0x{e.HResult:X8})"); }
            }
            Model.RaiseStored();
            if (shouldRelay)
            {
                _ = TryRelayAsync(id, from, relayTo!, folder, relayFiles, allTempPaths);
                return;
            }
            if (_sendInfo.Count == 0 && _requests.Count == 0) Service.TransferDone();
            if (built.records.Count == 0)
            {
                Shell.DoneToast(id, L.F("done.received", from), L.F("done.savedTo", folder), folder);
                return;
            }
            var first = built.records[0];
            if (built.records.Count == 1 && first.IsLink)
            {
                var linkBody = linkTitle ?? first.Url;
                var sub = linkTitle is not null ? TransferHistory.ShortUrlLabel(first.Url) : null;
                Shell.ReceivedToast(id, L.F("done.receivedLink", from), linkBody, folder, first.Id, hero, isLink: true, subtitle: sub);
                return;
            }
            var body = built.records.Count == 1
                ? (first.SizeText.Length > 0 ? $"{first.Name} · {first.SizeText}" : first.Name)
                : L.F("send.summary", first.Name, built.records.Count, built.records.Count - 1);
            if (built.records.Count > 1)
            {
                _recentBatches[id] = built.records.SelectMany(r => r.Paths).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (_recentBatches.Count > 24) _recentBatches.Remove(_recentBatches.Keys.First());
                Shell.ReceivedToast(id, L.F("done.received", from), body, folder, first.Id, hero, batchId: id);
            }
            else
            {
                Shell.ReceivedToast(id, L.F("done.received", from), body, folder, first.Id, hero);
            }
        });
    }

    async Task TryRelayAsync(string id, string from, RelayEnd to, string folder, List<string> relayFiles, List<string> tempPaths)
    {
        /* Only the chosen other end: never another device that happens to be near. */
        Device? FindTarget() => Model.Devices.FirstOrDefault(d => to.Is(d) && !d.Busy);

        var target = FindTarget();
        if (target is null)
        {
            LookOn(to.Protocol);
            var deadline = DateTime.UtcNow.AddSeconds(to.Protocol == RelayEnd.AirDrop ? 6.5 : 5.0);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(250);
                target = await Dispatcher.InvokeAsync(FindTarget);
                if (target is not null) break;
            }
            if (!HasLookingPanel)
                await Dispatcher.InvokeAsync(StopLookingLater);
        }

        await Dispatcher.InvokeAsync(() =>
        {
            target ??= FindTarget();
            if (target is null)
            {
                EngineLog($"relay: {to.Label} not found for {from}; kept files in {folder}");
                Shell.DoneToast(id, L.F("relay.noTargetTitle", to.Name), L.F("mta.relay.noTargetBody", from), folder);
                return;
            }
            EngineLog($"relay: forwarding {relayFiles.Count} file(s) from {from} -> {target.Name} ({target.Protocol})");
            SendFilesToDevice(target, relayFiles, (from, tempPaths));
        });
    }

    static double Num(JsonNode? n)
    {
        if (n is not JsonValue v) return 0;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<decimal>(out var m)) return (double)m;
        return 0;
    }

    static string Describe(JsonArray? files, int linkCount = 0, JsonArray? urls = null)
    {
        int photos = 0, videos = 0, other = 0;
        if (files is not null)
        {
            foreach (var f in files)
            {
                var type = (f as JsonObject)?["type"]?.ToString() ?? "";
                if (type.Contains("image") || type.Contains("jpeg") || type.Contains("png") || type.Contains("heic")) photos++;
                else if (type.Contains("movie") || type.Contains("video") || type.Contains("mpeg")) videos++;
                else other++;
            }
        }
        var parts = new List<string>();
        if (photos > 0) parts.Add(L.F("what.photos", photos));
        if (videos > 0) parts.Add(L.F("what.videos", videos));
        if (linkCount > 0)
        {
            var host = urls is { Count: 1 } && (string?)urls[0] is { } u && Uri.TryCreate(u, UriKind.Absolute, out var uri)
                ? $" ({uri.Host})" : "";
            parts.Add(L.F("what.links", linkCount) + host);
        }
        if (other > 0) parts.Add(L.F("what.files", other));
        return parts.Count == 0 ? L.T("what.some") : string.Join(L.T("what.join"), parts);
    }
}
