// SPDX-License-Identifier: GPL-2.0-only
/*
 * nekodrop's Wi-Fi settings, for while nekodrop owns the card and Windows'
 * own Wi-Fi list is gone: nearby networks (the radio's firmware scan, via the
 * service), connect with a saved or new password, hidden networks, the saved
 * networks with forget and auto-connect, and the current connection.
 */
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Connectivity = Windows.Networking.Connectivity.NetworkInformation;

namespace NekoDrop;

public partial class WifiWindow : Window
{
    static App A => App.Instance;
    const string PortalUrl = "http://www.msftconnecttest.com/redirect";
    string? _expanded; /* the network whose password box is open */

    (string Ip, string Gateway, bool Limited) _address = ("", "", false);
    string _connectedSsid = "";
    string? _stationTapId;
    int _addressVersion;
    bool _readingAddress, _closed;
    readonly bool _watchConnectivity;

    bool _initialScan;
    readonly DispatcherTimer _returnCheck = new() { Interval = TimeSpan.FromSeconds(2) };

    public WifiWindow() : this(A.Service.RequestStatus) { }

    internal WifiWindow(Action requestStatus)
    {
        InitializeComponent();
        Native.Chrome(this);
        _returnCheck.Tick += (_, _) => requestStatus();
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        try
        {
            Connectivity.NetworkStatusChanged += OnNetworkStatusChanged;
            _watchConnectivity = true;
        }
        catch (Exception) { /* IP changes still refresh the connection when WinRT is unavailable. */ }
        A.Service.Connected += OnServiceConnection;
        A.Service.State += OnState;
        A.Service.Reply += OnReply;
        Closed += (_, _) =>
        {
            _closed = true;
            _returnCheck.Stop();
            RtlPassword.Clear();
            A.Service.Connected -= OnServiceConnection;
            NetworkChange.NetworkAddressChanged -= OnAddressChanged;
            if (_watchConnectivity) Connectivity.NetworkStatusChanged -= OnNetworkStatusChanged;
            A.Service.State -= OnState;
            A.Service.Reply -= OnReply;
        };
        if (A.Service.CurrentState is { } state) Render(state);
    }

    void OnState(JsonObject _) => Dispatcher.BeginInvoke(() =>
    {
        if (A.Service.CurrentState is { } latest) Render(latest);
    });

    internal void OnServiceConnection(bool up)
    {
        if (!up) Dispatcher.BeginInvoke(() =>
        {
            if (_closed || A.Service.CurrentState != null) return;
            SetConnectedSsid("");
            RtlServiceLost();
        });
    }

    void OnAddressChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(RefreshAddress);
    void OnNetworkStatusChanged(object sender) => Dispatcher.BeginInvoke(RefreshAddress);

    async void RefreshAddress()
    {
        ++_addressVersion;
        if (_closed || _readingAddress || _connectedSsid.Length == 0) return;
        _readingAddress = true;
        try
        {
            while (!_closed && _connectedSsid.Length != 0)
            {
                var version = _addressVersion;
                (string Ip, string Gateway, bool Limited) result = ("", "", false);
                var tapId = _stationTapId;
                try { result = await Task.Run(() => Address(tapId)); }
                catch (NetworkInformationException) { }
                if (_closed || version != _addressVersion) continue;
                _address = result;
                RefreshAddressText();
                break;
            }
        }
        finally { _readingAddress = false; }
    }

    void SetConnectedSsid(string ssid, string? tapId = null)
    {
        if (_closed) return;
        if (_connectedSsid != ssid || _stationTapId != tapId)
        {
            _connectedSsid = ssid;
            _stationTapId = tapId;
            _address = ("", "", false);
            PortalFallback.Visibility = Visibility.Collapsed;
            RefreshAddress();
        }
        PortalRow.Visibility = ssid.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RefreshAddressText();
    }

    void RefreshAddressText()
    {
        var (ip, gateway, limited) = _address;
        IpText.Text = ip == "" ? L.T("wifi.gettingAddress") : "IP: " + ip;
        GatewayText.Text = gateway == "" ? "" : L.T("wifi.gateway") + ": " + gateway;
        RtlAddress.Text = IpText.Text + (GatewayText.Text == "" ? "" : " · " + GatewayText.Text);
        PortalHint.Visibility = limited ? Visibility.Visible : Visibility.Collapsed;
    }

    void OnReply(JsonObject o) => Dispatcher.BeginInvoke(() =>
    {
        if (_closed) return;
        if ((string?)o["event"] is "rtl-wifi-connect" or "rtl-wifi-scan" or "rtl-wifi-disconnect")
        {
            if ((string?)o["error"] is { Length: > 0 } code)
            {
                if (A.Service.CurrentState is { } state) Render(state);
                SetRtlMessage(RtlWifi.Explain(code));
            }
            return;
        }
        if ((string?)o["event"] != "wifi-connect") return;
        var error = (string?)o["error"] ?? "";
        if (error == "password needed")
        {
            _expanded = (string?)o["ssid"];
            if (A.Service.CurrentState is { } state) Render(state);
            return;
        }
        ShowError(error == "needs concurrent mode" ? L.T("wifi.needConcurrent") : error);
    });

    void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    void Scan() => A.Service.Send(new JsonObject { ["do"] = "wifi-scan" });

    void Connect(string ssid, string? password, bool? auto, bool hidden = false)
    {
        ShowError("");
        var cmd = new JsonObject { ["do"] = "wifi-connect", ["ssid"] = ssid, ["hidden"] = hidden };
        if (!string.IsNullOrEmpty(password)) cmd["password"] = password;
        if (auto is bool a) cmd["auto"] = a;
        A.Service.Send(cmd);
    }

    static string Bars(int dbm) => dbm >= -55 ? "\uE701" : dbm >= -67 ? "\uE874" : dbm >= -78 ? "\uE873" : "\uE872";

    static string SecurityText(string s) => s switch
    {
        "open" => L.T("wifi.sec.open"),
        "wpa2-psk" => "WPA2",
        "wpa2/3-psk" => "WPA2/WPA3",
        "wpa3-sae" => "WPA3",
        "owe" => L.T("wifi.sec.owe"),
        "802.1x" => L.T("wifi.sec.enterprise"),
        "wep" => "WEP",
        _ => s,
    };

    static (string Ip, string Gateway, bool Limited) Address(string? tapId)
    {
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != OperationalStatus.Up) continue;
            // Older services did not advertise the station interface.
            if (tapId is null ? n.Name != "nekodrop" :
                !Guid.TryParse(tapId, out var target) || !Guid.TryParse(n.Id, out var id) || id != target) continue;
            var p = n.GetIPProperties();
            var ip = p.UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString() ?? "";
            var gw = p.GatewayAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString() ?? "";
            return (ip, gw, WifiPortal.HasLimitedAccess(n.Id));
        }
        return ("", "", false);
    }

    internal void RefreshThemeVisuals()
    {
        if (A.Service.CurrentState is { } state) Render(state);
    }

    internal void Render(JsonObject o)
    {
        if (_closed) return;
        RtlEntry.IsEnabled = true;
        if (!_initialScan)
        {
            _initialScan = true;
            if (!RtlWifi.Available(o) && (bool?)o["stationRetained"] != true) Scan();
        }
        if (RenderRtl(o)) return;
        var wifi = (string?)o["wifi"] ?? "";
        var ssid = (string?)o["ssid"] ?? "";
        var radio = (string?)o["radio"] ?? "";
        var mode = (string?)o["mode"] ?? "";
        var scanning = (bool?)o["scanning"] ?? false;
        var connected = wifi == "connected";

        bool retained = (bool?)o["stationRetained"] == true;
        bool showStation = !RtlWifi.Available(o) && (mode == "concurrent" || retained);
        NotConcurrent.Visibility = showStation ? Visibility.Collapsed : Visibility.Visible;
        Concurrent.Visibility = showStation ? Visibility.Visible : Visibility.Collapsed;
        ResumeButton.Visibility = retained ? Visibility.Visible : Visibility.Collapsed;
        NetworkSettings.Visibility = retained ? Visibility.Collapsed : Visibility.Visible;

        SetConnectedSsid(WifiPortal.ConnectedSsid(o), (string?)o["stationTapId"]);

        // The current connection: the design's card with an accent stripe when connected.
        var stateBrush = "Text2";
        if (connected)
        {
            var sec = SecurityText((string?)(o["networks"] as JsonArray)?.OfType<JsonObject>()
                .FirstOrDefault(n => (string?)n["ssid"] == ssid)?["security"] ?? "");
            StateTitle.Text = ssid;
            StateDetail.Text = L.T("wifi.connected") + (sec == "" ? "" : " · " + sec);
            stateBrush = "Success";
        }
        else if (ssid != "" && wifi != "")
        {
            StateTitle.Text = L.F("wifi.connectingTo", ssid);
            StateDetail.Text = wifi;
        }
        else
        {
            StateTitle.Text = L.T("wifi.notConnected");
            StateDetail.Text = radio == "on" ? L.T("wifi.pick") : L.T("wifi.radioOff");
        }
        StateDetail.SetResourceReference(TextBlock.ForegroundProperty, stateBrush);
        StateGlyph.SetResourceReference(TextBlock.ForegroundProperty, connected ? "Accent" : "Text3");
        // Connected: the whole card is highlighted (accent tint; framed skins keep crisp Frame outline).
        CurrentCard.SetResourceReference(Border.BackgroundProperty, connected ? "AccentSubtle" : "Card");
        CurrentCard.SetResourceReference(Border.BorderBrushProperty, Theme.Current.FramedCards ? "Frame" : (connected ? "Accent" : "Border"));
        AddressRow.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        DisconnectButton.Visibility = !retained && ssid != "" ? Visibility.Visible : Visibility.Collapsed;
        RefreshButton.IsEnabled = radio == "on" && !scanning;
        ScanText.Text = scanning ? L.T("wifi.scanning") : "";
        var serviceError = (string?)o["wifiError"] ?? "";
        const string unsupported = "unsupported-network:";
        if (serviceError.StartsWith(unsupported, StringComparison.Ordinal))
            serviceError = App.UnsupportedNetworkText(serviceError[unsupported.Length..]) + L.T("wifi.unsupported.fix");
        if (serviceError != "") ShowError(serviceError);

        NetworkList.Children.Clear();
        var networks = (o["networks"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        EmptyCard.Visibility = networks.Count == 0 && !scanning ? Visibility.Visible : Visibility.Collapsed;
        NetworkCard.Visibility = networks.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        for (var i = 0; i < networks.Count; i++) NetworkList.Children.Add(Row(networks[i], i == 0, i == networks.Count - 1));

        SavedList.Children.Clear();
        var known = (o["known"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        SavedTitle.Text = L.F("wifi.savedCount", known.Count);
        for (var i = 0; i < known.Count; i++)
        {
            var k = known[i];
            var kSsid = (string?)k["ssid"] ?? "";
            SavedList.Children.Add(SavedRow(kSsid, (bool?)k["auto"] ?? true, (bool?)k["hidden"] ?? false,
                                            kSsid == ssid && connected, i == 0, i == known.Count - 1));
        }
    }

    /// <summary>A row inside a rounded card list: ruled after the first, rounded at outer card corners.</summary>
    Border RowBox(bool isFirst, bool isLast, Thickness padding)
    {
        var r = Theme.Current.ListRowCornerRadius;
        return new()
        {
            BorderThickness = new Thickness(0, isFirst ? 0 : 1, 0, 0),
            BorderBrush = (Brush)FindResource("Border"),
            CornerRadius = new CornerRadius(isFirst ? r : 0, isFirst ? r : 0, isLast ? r : 0, isLast ? r : 0),
            Padding = padding,
        };
    }

    UIElement Row(JsonObject n, bool isFirst, bool isLast)
    {
        var ssid = (string?)n["ssid"] ?? "";
        var dbm = (int?)n["dbm"] ?? -90;
        var sec = (string?)n["security"] ?? "";
        var saved = (bool?)n["saved"] ?? false;
        var isConnected = (bool?)n["connected"] ?? false;
        var open = sec is "open" or "owe";
        var box = RowBox(isFirst, isLast, new Thickness(12));
        // The network in use: the row highlighted, "connected" in the accent instead of a button.
        if (isConnected) box.SetResourceReference(Border.BackgroundProperty, "AccentSubtle");
        var stack = new StackPanel();
        var line = new DockPanel();
        var action = new Button
        {
            Content = L.T("wifi.connect"),
            Style = (Style)FindResource("WinButton"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        FrameworkElement right = action;
        if (isConnected)
        {
            var done = new TextBlock { Text = L.T("wifi.connected"), FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            done.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            right = done;
        }
        DockPanel.SetDock(right, Dock.Right);
        line.Children.Add(right);
        var glyph = new TextBlock { Style = (Style)FindResource("Icon"), Text = Bars(dbm), FontSize = 15, Margin = new Thickness(0, 0, 10, 0) };
        glyph.SetResourceReference(TextBlock.ForegroundProperty, "Text2");
        DockPanel.SetDock(glyph, Dock.Left);
        line.Children.Add(glyph);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var title = new StackPanel { Orientation = Orientation.Horizontal };
        title.Children.Add(new TextBlock { Text = ssid, FontSize = 13, FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 190 });
        if (!open)
        {
            var lockGlyph = new TextBlock { Style = (Style)FindResource("Icon"), Text = "\uE72E", FontSize = 10, Margin = new Thickness(6, 1, 0, 0), ToolTip = SecurityText(sec) };
            lockGlyph.SetResourceReference(TextBlock.ForegroundProperty, "Text3");
            title.Children.Add(lockGlyph);
        }
        if (saved)
        {
            var tag = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(6, 0, 6, 1), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            tag.SetResourceReference(Border.BackgroundProperty, isConnected ? "DialogSurface" : "AccentSubtle");
            tag.SetResourceReference(Border.BorderBrushProperty, "Frame");
            tag.SetResourceReference(Border.BorderThicknessProperty, "SkinOutline");
            var tagText = new TextBlock { Text = L.T("wifi.savedTag"), FontSize = 10 };
            tagText.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            tag.Child = tagText;
            title.Children.Add(tag);
        }
        text.Children.Add(title);
        var sub = new TextBlock { Text = SecurityText(sec) + $" · {dbm} dBm", FontSize = 11 };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "Text3");
        text.Children.Add(sub);
        line.Children.Add(text);
        stack.Children.Add(line);

        if (_expanded == ssid && !isConnected)
        {
            var pass = new PasswordBox { Style = (Style)FindResource("WinPasswordBox"), ToolTip = L.T("wifi.password") };
            var auto = new CheckBox { Style = (Style)FindResource("WinToggle"), IsChecked = true, Margin = new Thickness(0, 0, 6, 0) };
            var go = new Button { Content = L.T("wifi.connect"), Style = (Style)FindResource("WinPrimary"), Margin = new Thickness(8, 0, 0, 0) };
            go.Click += (_, _) => { _expanded = null; Connect(ssid, pass.Password, auto.IsChecked == true); };
            pass.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { _expanded = null; Connect(ssid, pass.Password, auto.IsChecked == true); } };
            var entry = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            DockPanel.SetDock(go, Dock.Right);
            entry.Children.Add(go);
            entry.Children.Add(pass);
            stack.Children.Add(entry);
            var autoRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            autoRow.Children.Add(auto);
            var autoText = new TextBlock { Text = L.T("wifi.autoConnect"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            autoText.SetResourceReference(TextBlock.ForegroundProperty, "Text2");
            autoRow.Children.Add(autoText);
            stack.Children.Add(autoRow);
            Dispatcher.BeginInvoke(() => pass.Focus());
        }
        action.Click += (_, _) =>
        {
            if (saved || open) Connect(ssid, null, null);
            else
            {
                _expanded = _expanded == ssid ? null : ssid;
                if (A.Service.CurrentState is { } state) Render(state);
            }
        };
        box.Child = stack;
        return box;
    }

    UIElement SavedRow(string ssid, bool auto, bool hidden, bool isConnected, bool isFirst, bool isLast)
    {
        var box = RowBox(isFirst, isLast, new Thickness(12, 10, 12, 10));
        if (isConnected) box.SetResourceReference(Border.BackgroundProperty, "AccentSubtle");
        var row = new DockPanel();
        var forget = new Button { Content = L.T("wifi.forget"), Style = (Style)FindResource("LinkButton"), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        forget.SetResourceReference(ForegroundProperty, "Error");
        forget.Click += (_, _) => A.Service.Send(new JsonObject { ["do"] = "wifi-forget", ["ssid"] = ssid });
        DockPanel.SetDock(forget, Dock.Right);
        row.Children.Add(forget);

        FrameworkElement connectSlot;
        if (isConnected)
        {
            var done = new TextBlock { Text = L.T("wifi.connected"), FontSize = 11, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
            done.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            connectSlot = done;
        }
        else
        {
            var connect = new Button { Content = L.T("wifi.connect"), Style = (Style)FindResource("Small"), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            connect.Click += (_, _) => Connect(ssid, null, null, hidden: true);
            connectSlot = connect;
        }
        DockPanel.SetDock(connectSlot, Dock.Right);
        row.Children.Add(connectSlot);

        var check = new CheckBox { Style = (Style)FindResource("WinToggle"), IsChecked = auto, ToolTip = L.T("wifi.autoConnect") };
        check.Click += (_, _) => A.Service.Send(new JsonObject { ["do"] = "wifi-auto", ["ssid"] = ssid, ["on"] = check.IsChecked == true });
        DockPanel.SetDock(check, Dock.Right);
        row.Children.Add(check);
        var autoText = new TextBlock { Text = L.T("wifi.auto"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), ToolTip = L.T("wifi.autoConnect") };
        autoText.SetResourceReference(TextBlock.ForegroundProperty, "Text2");
        DockPanel.SetDock(autoText, Dock.Right);
        row.Children.Add(autoText);
        var label = new TextBlock { Text = ssid, FontSize = 12, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        if (hidden) label.ToolTip = L.T("wifi.hiddenShort");
        row.Children.Add(label);
        box.Child = row;
        return box;
    }

    void Refresh_Click(object sender, RoutedEventArgs e) => Scan();

    void Disconnect_Click(object sender, RoutedEventArgs e) => A.Service.Send(new JsonObject { ["do"] = "wifi-disconnect" });

    void ShowHidden_Click(object sender, RoutedEventArgs e) =>
        HiddenForm.Visibility = HiddenForm.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    void Hidden_Click(object sender, RoutedEventArgs e)
    {
        var ssid = HiddenSsid.Text.Trim();
        if (ssid.Length is 0 or > 32) return;
        Connect(ssid, HiddenPassword.Password, true, hidden: true);
        HiddenForm.Visibility = Visibility.Collapsed;
    }

    void SwitchMode_Click(object sender, RoutedEventArgs e) => A.QuickModes.Select("concurrent");

    void Portal_Click(object sender, RoutedEventArgs e)
    {
        if (_connectedSsid.Length == 0 || A.Service.CurrentState is not { } state || WifiPortal.ConnectedSsid(state) != _connectedSsid) return;
        try
        {
            using var browser = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(PortalUrl) { UseShellExecute = true });
            PortalFallback.Visibility = Visibility.Collapsed;
        }
        catch (Exception)
        {
            PortalUrlText.Text = PortalUrl;
            PortalFallback.Visibility = Visibility.Visible;
            PortalUrlText.Focus();
            PortalUrlText.SelectAll();
        }
    }

    void Close_Click(object sender, RoutedEventArgs e) => Close();
}
