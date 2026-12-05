// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace NekoDrop.Service;

public sealed partial class Supervisor
{
    bool _rtlWifiAvailable, _rtlWifiRestored;
    string _rtlWifiState = "idle", _rtlWifiError = "", _rtlWifiSsid = "";
    string? _rtlScanCardId;
    Guid? _rtlWifiTapId;
    List<WifiSelection.AccessPoint> _rtlNetworks = [];
    Wlan.Network? _rtlScanCurrent; // Always read without the key.
    CancellationTokenSource? _rtlWifiCancel;
    TaskCompletionSource? _rtlWifiDone;
    (Card.Info Card, string? PriorSsid)? _rtlPendingReturn;

    static bool IsActualC852(Card.Info? card) => card != null &&
        card.InstanceId.StartsWith(C852Id + "&", StringComparison.OrdinalIgnoreCase) &&
        card.HardwareId.Equals(C852Id, StringComparison.OrdinalIgnoreCase) &&
        card.Profile.Backend == RadioBackendKind.Devourer;

    static Card.Info? WindowsC852()
    {
        var card = Card.Find();
        return card is { Started: true, NetworkInterfaceId: not null } && IsActualC852(card) &&
            !Card.BoundToProxy(card) && Card.PendingBind(card.HardwareId) == null && File.Exists(card.InfPath) &&
            Card.Candidates().Count(c => c.HardwareId.Equals(C852Id, StringComparison.OrdinalIgnoreCase)) == 1 ? card : null;
    }

    internal static bool SameWpa2Connection(Wlan.Network? current, string why, WifiSelection.AccessPoint ap) =>
        why == "" && current is { Security: "WPA2-Personal", Open: false } && current.Ssid == ap.Ssid &&
        current.Bssid.Equals(ap.Bssid, StringComparison.OrdinalIgnoreCase) && current.Channel == ap.Channel;

    JsonArray RtlNetworksJson() => new(_rtlNetworks.Select(ap => (JsonNode)new JsonObject
    {
        ["ssid"] = ap.Ssid, ["bssid"] = ap.Bssid, ["channel"] = ap.Channel, ["dbm"] = ap.Dbm,
        ["current"] = SameWpa2Connection(_rtlScanCurrent, "", ap)
    }).ToArray());

    // The caller holds _lock. Keep the same physical ownership gate as the normal
    // AirDrop radio for the entire operation, including the driver hand-back.
    string ReserveRtlWifi(string state, string ssid)
    {
        if (!_rtlWifiAvailable) return "need_windows_c852";
        if (_cts.IsCancellationRequested || _rtlWifiCancel != null || _stationTest || _wanted ||
            (State != RadioState.Off && !(state == "restoring" && State == RadioState.Error)) || _radio != null || _awdld != null ||
            _queuedStart == _wifiEpoch || _stoppingEpoch == _wifiEpoch || _wifiReconnect?.Completion.IsCompleted == false ||
            !_launchGate.Wait(0)) return "busy";
        _rtlWifiCancel = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, _wifiCancel.Token);
        _rtlWifiDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _rtlWifiState = state;
        _rtlWifiSsid = ssid;
        _rtlWifiError = "";
        return "";
    }

    void FinishRtlWifi(string error)
    {
        lock (_lock)
        {
            _rtlWifiCancel?.Dispose();
            _rtlWifiCancel = null;
            _rtlWifiState = error == "" ? "idle" : "error";
            _rtlWifiError = error;
            _rtlWifiTapId = null;
            if (error == "") _rtlWifiSsid = "";
            _launchGate.Release();
            _rtlWifiDone!.TrySetResult();
            _rtlWifiDone = null;
        }
        Say(error == "" ? "rtl-wifi: state=idle" : $"rtl-wifi: error={error}");
        Publish();
    }

    internal string RtlWifiScan()
    {
        CancellationToken token;
        lock (_lock)
        {
            if (_rtlPendingReturn != null) return "restore_failed";
            var why = ReserveRtlWifi("scanning", "");
            if (why != "") return why;
            _rtlNetworks = [];
            _rtlScanCurrent = null;
            _rtlScanCardId = null;
            token = _rtlWifiCancel!.Token;
        }
        Publish();
        _ = Task.Run(async () =>
        {
            string error = "scan_failed";
            try
            {
                var card = WindowsC852();
                if (card is not { NetworkInterfaceId: Guid wifi }) error = "need_windows_c852";
                else if (Wlan.SoftwareRadioEnabled(wifi) == false) error = "wlan_off";
                else
                {
                    var (aps, reason) = await Wlan.RtlAccessPoints(wifi, refresh: true, token);
                    error = reason;
                    if (error == "")
                    {
                        var current = Wlan.Current(out var why, readKey: false, interfaceId: wifi);
                        lock (_lock)
                        {
                            token.ThrowIfCancellationRequested();
                            _rtlNetworks = aps;
                            _rtlScanCurrent = why == "" ? current : null;
                            _rtlScanCardId = card.InstanceId;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { error = ""; }
            catch (Exception e) { error = "scan_failed"; Say($"rtl-wifi: scan failed ({e.GetType().Name})"); }
            finally { FinishRtlWifi(error); }
        });
        return "";
    }

    internal static bool RtlKeyValid(string password) => !Wlan.HasLineBreakOrNull(password) &&
        (password.Length == 64 && password.All(Uri.IsHexDigit) || Encoding.UTF8.GetByteCount(password) is >= 8 and <= 63);

    internal string RtlWifiConnect(string? ssid, string? bssid, string? password)
    {
        WifiSelection.AccessPoint? ap;
        string cardId;
        CancellationToken token;
        lock (_lock)
        {
            if (_rtlPendingReturn != null) return "restore_failed";
            if (_rtlWifiCancel != null) return "busy";
            ap = _rtlNetworks.FirstOrDefault(row => row.Ssid == ssid && row.Bssid.Equals(bssid, StringComparison.OrdinalIgnoreCase));
            if (ap == null || _rtlScanCardId == null) return "network_changed";
            if (string.IsNullOrEmpty(password))
            {
                if (!SameWpa2Connection(_rtlScanCurrent, "", ap)) return "password_needed";
            }
            else if (!RtlKeyValid(password)) return "invalid_password";
            var why = ReserveRtlWifi("starting", ap.Ssid);
            if (why != "") return why;
            token = _rtlWifiCancel!.Token;
            cardId = _rtlScanCardId;
        }
        Publish();
        _ = Task.Run(() => RunManagedWifi(cardId, ap, password, token));
        return "";
    }

    internal string RtlWifiDisconnect()
    {
        lock (_lock)
        {
            if (_rtlWifiCancel != null)
            {
                _rtlWifiCancel.Cancel();
                if (_rtlWifiState != "scanning") _rtlWifiState = "restoring";
            }
            else if (_rtlPendingReturn is { } missing)
            {
                var why = ReserveRtlWifi("restoring", _rtlWifiSsid);
                if (why != "") return why;
                _ = Task.Run(() =>
                {
                    string error = "restore_failed";
                    try { if (RestoreManagedWifi(missing.Card, missing.PriorSsid)) error = ""; }
                    finally { FinishRtlWifi(error); }
                });
            }
            else return "";
        }
        Publish();
        return "";
    }

    // Never look up a caller-named saved profile. Only the adapter's live,
    // independently matched and authenticated connection may supply a saved key.
    static string PrepareManagedConfig(WifiSelection.AccessPoint ap, Guid wifi, string tap, string? password,
                                      out string? config, out string? priorSsid)
    {
        config = null;
        var current = Wlan.Current(out var why, readKey: false, interfaceId: wifi);
        priorSsid = current?.Ssid;
        Wlan.Network? network;
        if (string.IsNullOrEmpty(password))
        {
            if (!SameWpa2Connection(current, why, ap)) return "network_changed";
            network = Wlan.Current(out why, readKey: true, interfaceId: wifi);
            if (network == null || why != "") return "unusable_profile";
            if (!SameWpa2Connection(network, why, ap)) return "network_changed";
        }
        else
        {
            if (!RtlKeyValid(password)) return "invalid_password";
            bool raw = password.Length == 64 && password.All(Uri.IsHexDigit);
            network = new(ap.Ssid, ap.Bssid, ap.Channel, "WPA2-Personal", raw ? null : password, raw ? password : null, false);
        }
        config = RtlTestConfig(network, tap, TapMac.WindowsWifiMac(wifi));
        return config == null ? "unusable_profile" : "";
    }

    bool RestoreManagedWifi(Card.Info card, string? priorSsid)
    {
        bool restored = false;
        try
        {
            // A retry must never resolve an unplugged/changed selection to another PCI device.
            if (IsActualC852(Card.Find(card.InstanceId)) &&
                Card.Candidates().Count(c => c.HardwareId.Equals(C852Id, StringComparison.OrdinalIgnoreCase)) == 1)
            {
                _takenCard = card;
                restored = EnsureVendorDriver(reconnect: priorSsid != null, resetCard: false, epoch: _wifiEpoch,
                    preferredSsid: priorSsid) && Card.VendorDriverStarted(Card.Find(card.InstanceId), card.InstanceId, card.InfPath);
            }
        }
        catch (Exception e) { Say($"rtl-wifi: restore failed ({e.GetType().Name})"); }
        lock (_lock)
        {
            _rtlWifiRestored = restored;
            _rtlPendingReturn = restored ? null : (card, priorSsid);
            if (restored && _rtlWifiError == "restore_failed")
            {
                _rtlWifiState = "idle";
                _rtlWifiSsid = _rtlWifiError = "";
            }
            if (restored && !_wanted && State == RadioState.Error)
            {
                State = RadioState.Off;
                _detail = "";
            }
        }
        Say(restored ? "rtl-wifi: windows_driver_restored" : "rtl-wifi: windows_driver_unconfirmed");
        return restored;
    }

    async Task RunManagedWifi(string cardId, WifiSelection.AccessPoint ap, string? password, CancellationToken token)
    {
        string error = "join_failed";
        Card.Info? taken = null;
        string? priorSsid = null;
        Guid tapId = default;
        bool usedTap = false;
        try
        {
            var card = WindowsC852();
            if (card is not { NetworkInterfaceId: Guid wifi }) { error = "need_windows_c852"; return; }
            if (!card.InstanceId.Equals(cardId, StringComparison.OrdinalIgnoreCase)) { error = "network_changed"; return; }
            if (Wlan.SoftwareRadioEnabled(wifi) == false) { error = "wlan_off"; return; }
            var (aps, reason) = await Wlan.RtlAccessPoints(wifi, refresh: false, token);
            if (reason != "") { error = reason; return; }
            if (!aps.Any(row => row.Key == ap.Key && row.Channel == ap.Channel)) { error = "network_changed"; return; }
            var tap = StationTap.Find(out var radioId, _cfg.StationTapId);
            if (tap == null || !Guid.TryParse(tap.Id, out tapId)) { error = "need_tap"; return; }
            var exe = Path.Combine(_root, "radio", "nekodrop-radio-rtl.exe");
            if (!File.Exists(exe)) { error = "radio_missing"; return; }
            var configError = PrepareManagedConfig(ap, wifi, radioId, password, out var config, out priorSsid);
            password = null;
            if (configError != "" || config == null) { error = configError; return; }
            token.ThrowIfCancellationRequested();
            taken = card;
            lock (_lock) _rtlWifiRestored = false;
            Say($"rtl-wifi: starting channel={ap.Channel}");
            TakeCard(card, token);
            token.ThrowIfCancellationRequested();
            usedTap = true;
            var signals = new RtlManagedSignals();
            using var child = Spawn(exe, ["--sta-managed"], signals.Observe, new UTF8Encoding(false));
            try
            {
                await child.StandardInput.WriteAsync(config.AsMemory(), token);
                await child.StandardInput.FlushAsync(token);
                config = null;
                error = await signals.WaitAsync(child.WaitForExitAsync(), () =>
                {
                    lock (_lock)
                    {
                        token.ThrowIfCancellationRequested();
                        _rtlWifiState = "connected";
                        _rtlWifiTapId = tapId;
                    }
                    Say("rtl-wifi: authenticated");
                    Publish();
                }, token);
            }
            finally
            {
                try { child.StandardInput.Close(); } catch (IOException) { }
                if (!child.WaitForExit(8000)) child.Kill(entireProcessTree: true);
                child.WaitForExit(); // includes final, allowlisted native errors
                if (signals.Counters is { } counters) Say("rtl-wifi: " + counters);
            }
            if (signals.Error is { } native) error = native;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { error = ""; }
        catch (Exception e) { error = "join_failed"; Say($"rtl-wifi: station failed ({e.GetType().Name})"); }
        finally
        {
            if (taken != null)
            {
                lock (_lock)
                {
                    _rtlWifiState = "restoring";
                    _rtlWifiTapId = null;
                    _rtlNetworks = [];
                    _rtlScanCurrent = null;
                    _rtlScanCardId = null;
                }
                Publish();
                try { if (usedTap && TapNet.Release(tapId) != "") Say("rtl-wifi: tap_release_failed"); }
                catch (Exception e) { Say($"rtl-wifi: tap release failed ({e.GetType().Name})"); }
                if (!RestoreManagedWifi(taken, priorSsid)) error = "restore_failed";
            }
            FinishRtlWifi(error);
        }
    }
}

// Only a completed four-way handshake proves an association. A live process
// or an open TAP is insufficient; subsequent state transitions revoke it.
internal sealed class RtlManagedSignals
{
    readonly TaskCompletionSource<bool> _join = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    string? _error;
    string? _counters;
    internal string? Error => Volatile.Read(ref _error);
    internal string? Counters => Volatile.Read(ref _counters);
    internal void Observe(string line)
    {
        if (line.StartsWith("rtl-sta: data ", StringComparison.Ordinal))
        {
            if (line.Split(' ') is ["rtl-sta:", "data", var tx, var rx] &&
                tx.StartsWith("tx=", StringComparison.Ordinal) && rx.StartsWith("rx=", StringComparison.Ordinal) &&
                ulong.TryParse(tx.AsSpan(3), out var sent) && ulong.TryParse(rx.AsSpan(3), out var received))
                Volatile.Write(ref _counters, $"data tx={sent} rx={received}");
        }
        else if (Supervisor.RtlTestError(line))
        {
            Interlocked.CompareExchange(ref _error, line["rtl-sta: error=".Length..], null);
            _join.TrySetResult(false);
            _ended.TrySetResult();
        }
        else if (line == "rtl-sta: state=connected") _join.TrySetResult(true);
        else if (line is "rtl-sta: state=failed" or "rtl-sta: stopped")
        {
            _join.TrySetResult(false);
            _ended.TrySetResult();
        }
        else if (_join.Task.IsCompletedSuccessfully && _join.Task.Result &&
                 line is "rtl-sta: state=listening" or "rtl-sta: state=authenticating" or
                         "rtl-sta: state=associating" or "rtl-sta: state=handshake")
            _ended.TrySetResult();
    }

    internal async Task<string> WaitAsync(Task exited, Action connected, CancellationToken token)
    {
        try { await Task.WhenAny(_join.Task, exited).WaitAsync(TimeSpan.FromSeconds(55), token); }
        catch (TimeoutException) { return "join_timeout"; }
        token.ThrowIfCancellationRequested();
        if (exited.IsCompleted) return Error ?? "radio_exited";
        if (!await _join.Task || _ended.Task.IsCompleted) return Error ?? "join_failed";
        connected();
        await Task.WhenAny(_ended.Task, exited).WaitAsync(token);
        token.ThrowIfCancellationRequested();
        return Error ?? (exited.IsCompleted ? "radio_exited" : "link_lost");
    }
}
