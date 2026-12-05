// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace NekoDrop.Service;

public sealed partial class Supervisor
{
    const string C852Id = @"PCI\VEN_10EC&DEV_C852";
    bool _stationTest;
    RtlCoexSession? _coexTest;

    internal enum RtlTrial { Station, SameChannel, Excursion, Unsupported }
    internal static RtlTrial RtlTestPlan(bool coex, int apChannel) =>
        !coex ? RtlTrial.Station : apChannel switch
        {
            6 or 44 or 149 => RtlTrial.SameChannel,
            36 => RtlTrial.Excursion,
            _ => RtlTrial.Unsupported,
        };

    internal static bool RtlTestChannel(int ch) =>
        ch is >= 1 and <= 13 or 36 or 40 or 44 or 48 or 149 or 153 or 157 or 161 or 165;

    internal static bool RtlTestError(string line) => line is
        "rtl-sta: error=profile" or "rtl-sta: error=proxy-open" or "rtl-sta: error=wrong-card" or
        "rtl-sta: error=radio-create" or "rtl-sta: error=radio-exception" or "rtl-sta: error=clear-identity" or
        "rtl-sta: error=station-identity" or "rtl-sta: error=tap-start" or "rtl-sta: error=radio-rx-stopped" or
        "rtl-sta: error=session-timeout" or "rtl-sta: error=tap-read" or "rtl-sta: error=ap-channel-change" or
        "rtl-sta: error=ap-not-heard" or "rtl-sta: error=ap-security" or "rtl-sta: error=authentication-timeout" or
        "rtl-sta: error=authentication-refused" or "rtl-sta: error=association-timeout" or
        "rtl-sta: error=association-refused" or "rtl-sta: error=handshake-timeout" or "rtl-sta: error=ap-disconnected" or
        "rtl-sta: error=coex-channel" or "rtl-sta: error=coex-pipe" or "rtl-sta: error=coex-identity" or
        "rtl-sta: error=coex-protocol" or "rtl-sta: error=coex-link-lost" or
        "rtl-sta: error=excursion-failed" or "rtl-sta: error=excursion-return" or "rtl-sta: error=probe-command";

    // Construct only the exact configuration of the active Windows connection.
    // The PMK is equivalent to a password; the caller writes it only to child stdin.
    internal static string? RtlTestConfig(Wlan.Network n, string radioTapId, string? mac)
    {
        if (n.Security != "WPA2-Personal" || n.Open || !RtlTestChannel(n.Channel) ||
            n.Ssid.Length == 0 || Encoding.UTF8.GetByteCount(n.Ssid) > 32 || n.Ssid.Contains('\uFFFD') ||
            Wlan.HasLineBreakOrNull(n.Ssid) || Wlan.HasLineBreakOrNull(radioTapId) ||
            !Guid.TryParseExact(radioTapId, "B", out _) ||
            TapMac.FormatColon(n.Bssid) is not string bssid || TapMac.FormatColon(mac) is not string own)
            return null;
        string key;
        if (n.PskHex is { Length: 64 } hex && hex.All(Uri.IsHexDigit)) key = hex;
        else if (n.Passphrase is { } pass && Encoding.UTF8.GetByteCount(pass) is >= 8 and <= 63 &&
                 !Wlan.HasLineBreakOrNull(pass))
        {
            byte[] pmk = Rfc2898DeriveBytes.Pbkdf2(pass, Encoding.UTF8.GetBytes(n.Ssid), 4096, HashAlgorithmName.SHA1, 32);
            try { key = Convert.ToHexString(pmk); }
            finally { CryptographicOperations.ZeroMemory(pmk); }
        }
        else return null;
        return $"ssid={n.Ssid}\nbssid={bssid}\nchannel={n.Channel}\npsk={key}\ntap={radioTapId}\nmac={own}\n\n";
    }

    internal async Task<string> TestRtlStation(CancellationToken disconnected, bool coex = false)
    {
        if (!await _launchGate.WaitAsync(0, disconnected)) return "busy";
        bool reserved = false, attempted = false, tapUsed = false;
        Guid tapId = default;
        string result = "preflight_failed";
        string? preferredSsid = null, instanceId = null;
        try
        {
            CancellationToken modeToken;
            lock (_lock)
            {
                if (_cts.IsCancellationRequested || _rtlPendingReturn != null || _wanted || State != RadioState.Off || _radio != null || _awdld != null ||
                    _queuedStart == _wifiEpoch || _stoppingEpoch == _wifiEpoch ||
                    _wifiReconnect?.Completion.IsCompleted == false) return "busy";
                _stationTest = reserved = true;
                modeToken = _wifiCancel.Token;
            }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(disconnected, _cts.Token, modeToken);
            var card = Card.Find();
            if (card is not { Started: true, NetworkInterfaceId: Guid wifi } ||
                !card.InstanceId.StartsWith(C852Id + "&", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(card.HardwareId, C852Id, StringComparison.OrdinalIgnoreCase) ||
                Card.Candidates().Count(c => c.HardwareId.Equals(C852Id, StringComparison.OrdinalIgnoreCase)) != 1 ||
                Card.BoundToProxy(card) || Card.PendingBind(card.HardwareId) != null ||
                !File.Exists(card.InfPath)) return "need_windows_c852";
            var tap = StationTap.Find(out var radioId, _cfg.StationTapId);
            if (tap == null || !Guid.TryParse(tap.Id, out tapId)) return "need_tap";
            var initial = Wlan.Current(out var why, readKey: false, interfaceId: wifi);
            if (initial == null || why != "" || initial.Security != "WPA2-Personal" || initial.Channel <= 0)
                return "need_wpa2_aes_channel";
            var trial = RtlTestPlan(coex, initial.Channel);
            if (trial == RtlTrial.Unsupported) return $"need_same_channel channel={initial.Channel}";
            if (!RtlTestChannel(initial.Channel)) return "need_wpa2_aes_channel";
            var exe = Path.Combine(_root, "radio", "nekodrop-radio-rtl.exe");
            if (!File.Exists(exe)) return "radio_missing";
            if (trial == RtlTrial.SameChannel && !File.Exists(Path.Combine(_root, "awdl", "awdld.exe"))) return "awdld_missing";
            var network = Wlan.Current(out why, interfaceId: wifi);
            if (network == null || why != "") return "unusable_profile";
            if (initial.Ssid != network.Ssid || initial.Bssid != network.Bssid ||
                initial.Channel != network.Channel) return "connection_changed";
            var config = RtlTestConfig(network, radioId, TapMac.WindowsWifiMac(wifi));
            if (config == null) return "unusable_profile";
            stop.Token.ThrowIfCancellationRequested();
            // TakeCard records the original INF and backs up this exact WLAN instance.
            preferredSsid = network.Ssid;
            instanceId = card.InstanceId;
            attempted = true;
            RtlCoexSession? simultaneous = null;
            if (trial == RtlTrial.SameChannel)
            {
                simultaneous = new RtlCoexSession(network.Channel);
                lock (_lock) _coexTest = simultaneous;
                Publish();
            }
            else if (trial == RtlTrial.Excursion) Say("rtl-coex: channel-probe home=36 visit=149");
            Say($"rtl-sta: starting channel={network.Channel}");
            TakeCard(card, stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            using var radioDeadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            radioDeadline.CancelAfter(TimeSpan.FromSeconds(trial switch
            {
                RtlTrial.SameChannel => 285, RtlTrial.Excursion => 120, _ => 90,
            }));
            tapUsed = true;
            result = trial == RtlTrial.Excursion
                ? await RunRtlExcursionChild(exe, config, tapId, radioDeadline.Token)
                : await RunStationChild(exe, config, tapId, radioDeadline.Token, simultaneous);
        }
        catch (OperationCanceledException) { result = "interrupted_or_timeout"; }
        catch (Exception e)
        {
            // Exceptions from WLAN/profile parsing may contain parts of a saved profile.
            Say($"rtl-sta: test error ({e.GetType().Name}, 0x{e.HResult:X8})");
            result = "test_error";
        }
        finally
        {
            try
            {
                if (attempted)
                {
                    lock (_lock) _coexTest = null;
                    if (coex) Publish();
                    try { if (tapUsed && TapNet.Release(tapId) != "") Say("rtl-sta: tap_release_failed"); }
                    finally
                    {
                        bool restored = EnsureVendorDriver(reconnect: true, resetCard: false, epoch: _wifiEpoch,
                                                          preferredSsid: preferredSsid);
                        Say(restored ? "rtl-sta: windows_driver_restored" : "rtl-sta: windows_driver_unconfirmed");
                        if (!restored) result += " windows_driver_unconfirmed";
                        else
                        {
                            // A PnP rebind can give the same physical card a new interface GUID.
                            bool joined = false;
                            var wait = Stopwatch.StartNew();
                            while (wait.Elapsed < TimeSpan.FromSeconds(30) && !_cts.IsCancellationRequested)
                            {
                                if (Card.NetworkInterfaceId(instanceId!) is Guid wifi &&
                                    Wlan.Current(out _, readKey: false, interfaceId: wifi)?.Ssid == preferredSsid &&
                                    Wlan.Ipv4Ready(wifi)) { joined = true; break; }
                                await Task.Delay(500);
                            }
                            result += joined ? " windows_wifi_restored" : " windows_wifi_pending";
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Say($"rtl-sta: handback error ({e.GetType().Name}, 0x{e.HResult:X8})");
                result += " windows_driver_unconfirmed";
            }
            finally
            {
                if (reserved) lock (_lock) _stationTest = false;
                _launchGate.Release();
            }
        }
        return result;
    }

    async Task<string> RunStationChild(string exe, string config, Guid tapId, CancellationToken token, RtlCoexSession? coex)
    {
        var association = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int connected = 0, lost = 0;
        string? radioError = null;
        // Only the fixed state vocabulary is forwarded. Vendor debug output may name the AP.
        void Observe(string line)
        {
            if (line is "rtl-sta: state=listening" or "rtl-sta: state=authenticating" or
                "rtl-sta: state=associating" or "rtl-sta: state=handshake" or
                "rtl-sta: state=connected" or "rtl-sta: state=failed" or "rtl-sta: stopped")
            {
                Say(line);
                if (line == "rtl-sta: state=connected")
                {
                    Interlocked.Exchange(ref connected, 1);
                    association.TrySetResult(true);
                }
                else if (Volatile.Read(ref connected) != 0)
                {
                    Interlocked.Exchange(ref lost, 1);
                    coex?.Ended.TrySetResult("station_link_lost");
                }
                if (line == "rtl-sta: state=failed") association.TrySetResult(false);
            }
            else if (RtlTestError(line))
            {
                Say(line);
                Volatile.Write(ref radioError, line["rtl-sta: ".Length..]);
            }
            else if (line.Split(' ') is ["rtl-sta:", "data", var tx, var rx] &&
                     tx.StartsWith("tx=", StringComparison.Ordinal) && rx.StartsWith("rx=", StringComparison.Ordinal) &&
                     ulong.TryParse(tx.AsSpan(3), out var sent) && ulong.TryParse(rx.AsSpan(3), out var received))
                Say($"rtl-sta: data tx={sent} rx={received}");
            else if (coex != null && coex.ObserveRadio(line)) Say(line);
        }
        using var child = Spawn(exe, coex == null ? ["--sta-only"] : ["--sta-awdl", coex.Channel.ToString()],
                                Observe, new UTF8Encoding(false));
        string result;
        try
        {
            await child.StandardInput.WriteAsync(config.AsMemory(), token);
            await child.StandardInput.FlushAsync(token);
            var exited = child.WaitForExitAsync(token);
            var associating = Task.WhenAny(association.Task, exited);
            var first = coex == null ? await associating.WaitAsync(token)
                                     : await associating.WaitAsync(TimeSpan.FromSeconds(45), token);
            if (first == exited) result = "radio_exited";
            else if (!await association.Task) result = "association_failed";
            else if (coex != null) result = await RunConcurrentWindow(coex, child, tapId, token);
            else
            {
                string report;
                try { report = await RtlStationNetworkCheck.RunAsync(tapId, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { report = "probe_interrupted_or_timeout"; }
                Say("rtl-sta: " + report);
                var state = child.HasExited ? "connected_then_radio_exited" :
                            Volatile.Read(ref lost) != 0 ? "connected_then_link_lost" : "connected";
                result = state + " " + report;
            }
        }
        catch (TimeoutException) when (coex != null) { result = "coex_bringup_timeout"; }
        finally
        {
            // EOF is the bench radio's documented stop command. The pipe also closes if
            // the service process ends. Never rebind the PCI device with a live test radio.
            try { child.StandardInput.Close(); } catch (IOException) { }
            if (!child.WaitForExit(8000))
            {
                child.Kill(entireProcessTree: true);
                Say("rtl-sta: radio_stop_forced");
            }
            child.WaitForExit(); // Also drains the redirected streams, including any final cleanup error.
        }
        return Volatile.Read(ref radioError) is string error ? result + " " + error : result;
    }
}
