// SPDX-License-Identifier: GPL-2.0-only
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace NekoDrop;

public partial class WifiWindow
{
    bool _rtlOpen, _rtlEditable, _rtlSearched, _rtlUpdating;
    JsonObject? _rtlState;
    string _rtlMessage = "";
    List<RtlNetwork> _rtlRows = [];
    int _pauseRequest;

    static Visibility Shown(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    void OpenRtl(JsonObject state)
    {
        if (!RtlWifi.Available(state)) return;
        _rtlOpen = true;
        Render(state);
    }

    void RtlOpen_Click(object sender, RoutedEventArgs e)
    {
        if (_rtlState is { } state) OpenRtl(state);
    }

    bool RenderRtl(JsonObject state)
    {
        bool available = RtlWifi.Available(state);
        string phase = RtlWifi.State(state);
        // A missed completion broadcast must not leave the panel waiting.
        // Poll the service only during hand-back, without inferring ownership from IP.
        _returnCheck.IsEnabled = phase == "restoring";
        RtlEntry.Visibility = Shown(available);
        LegacySwitchMode.Visibility = Shown(!available);
        WindowsStatus.Text = L.T(available && RtlWifi.NeedsPause(state) ? "wifi.rtl.title" : "wifi.notConcurrent");
        WindowsHint.Text = L.T(available ? "wifi.rtl.hint" : "wifi.notConcurrentHint");
        if (!available)
        {
            _rtlOpen = _rtlEditable = _rtlSearched = false;
            _rtlState = null;
            _rtlMessage = "";
            _pauseRequest = 0;
            RtlPassword.Clear();
        }
        _rtlState = available ? state : null;
        bool show = RtlWifi.ShowPanel(state, _rtlOpen);
        RtlPanel.Visibility = Shown(show);
        if (!show) return false;

        _rtlOpen = true; // Keep the panel visible across restore -> idle.
        Concurrent.Visibility = NotConcurrent.Visibility = Visibility.Collapsed;
        string ssid = (string?)state["rtlWifiSsid"] ?? "";
        string error = (string?)state["rtlWifiError"] ?? "";
        bool restored = (bool?)state["rtlWifiRestored"] == true;
        bool restoreFailed = RtlWifi.RestoreFailed(state);
        bool needsPause = RtlWifi.NeedsPause(state);
        _rtlEditable = (phase is "idle" or "error") && !restoreFailed && _pauseRequest == 0 &&
            (bool?)state["modeChanging"] != true;

        RtlStateLabel.Text = phase switch
        {
            "connected" => L.F("wifi.connectedTo", ssid) + " · " + L.T("wifi.rtl.paused"),
            "starting" => L.F("wifi.connectingTo", ssid),
            "restoring" => L.T("wifi.rtl.restoring"),
            "scanning" => L.T("wifi.scanning"),
            _ when restored => L.T("wifi.rtl.restored"),
            _ when restoreFailed => L.T("wifi.rtl.restoreError"),
            _ when needsPause || _pauseRequest != 0 => L.T("wifi.rtl.pauseHint"),
            _ => L.T("wifi.notConcurrent"),
        };
        RtlAddress.Visibility = Shown(phase == "connected");
        // An absent TAP GUID in a new-service snapshot must never fall back to
        // the pre-GUID adapter-name heuristic used for older services.
        SetConnectedSsid(phase == "connected" ? ssid : "", (string?)state["rtlWifiTapId"] ?? "");
        RtlRelease.Visibility = Shown(phase is "connected" or "starting" || restoreFailed);
        RtlRelease.Content = L.T(restoreFailed ? "wifi.rtl.retryRestore" : "wifi.rtl.release");
        RtlRelease.IsEnabled = true;
        RtlPicker.Visibility = Shown((phase is "idle" or "error" or "scanning") && !restoreFailed);
        RtlScan.Content = L.T(needsPause ? "wifi.rtl.pauseScan" : "wifi.refresh");
        RtlScan.IsEnabled = _rtlEditable;
        RtlNetworks.IsEnabled = _rtlEditable && !needsPause;
        var rows = RtlWifi.Networks(state);
        if (!_rtlRows.SequenceEqual(rows))
        {
            var previous = RtlNetworks.SelectedItem as RtlNetwork;
            _rtlUpdating = true;
            _rtlRows = rows;
            RtlNetworks.ItemsSource = rows;
            var selected = rows.FirstOrDefault(n => previous != null && n.Ssid == previous.Ssid && n.Bssid == previous.Bssid)
                ?? rows.FirstOrDefault(n => n.Current) ?? rows.FirstOrDefault();
            RtlNetworks.SelectedItem = selected;
            if (previous?.Ssid != selected?.Ssid || previous?.Bssid != selected?.Bssid) RtlPassword.Clear();
            _rtlUpdating = false;
        }
        if (phase == "scanning") _rtlSearched = true;
        RtlNetworks.Visibility = Shown(rows.Count != 0);
        RtlEmpty.Visibility = Shown(rows.Count == 0);
        RtlEmpty.Text = L.T(phase == "scanning" ? "wifi.scanning" : _rtlSearched ? "wifi.rtl.empty" : "wifi.rtl.searchHint");
        UpdateRtlSelection();
        RtlShowMessage(error.Length == 0 ? _rtlMessage : RtlWifi.Explain(error));
        if (_pauseRequest != 0 && (string?)state["mode"] == "off" && !needsPause && (bool?)state["modeChanging"] != true)
        {
            _pauseRequest = 0;
            StartRtlScan();
        }
        return true;
    }

    void RtlServiceLost()
    {
        _returnCheck.Stop();
        _pauseRequest = 0;
        _rtlState = null;
        _rtlEditable = false;
        RtlPassword.Clear();
        RtlEntry.IsEnabled = RtlRelease.IsEnabled = RtlScan.IsEnabled = RtlJoin.IsEnabled = false;
        if (!_rtlOpen) return;
        RtlStateLabel.Text = L.T("status.connecting");
        RtlAddress.Visibility = RtlPicker.Visibility = RtlRelease.Visibility = Visibility.Collapsed;
        RtlShowMessage("");
    }

    async void RtlScan_Click(object sender, RoutedEventArgs e)
    {
        if (!_rtlEditable || A.Service.CurrentState is not { } state || !RtlWifi.Available(state)) return;
        if (!RtlWifi.NeedsPause(state)) { StartRtlScan(); return; }
        if (A.HasActiveTransfer())
        {
            SetRtlMessage(RtlWifi.Explain("busy"));
            return;
        }
        if (!A.Service.TrySend(new JsonObject { ["do"] = "mode", ["mode"] = "off" }))
        {
            SetRtlMessage(L.T("mode.notSent"));
            return;
        }
        int request = ++_pauseSequence;
        _pauseRequest = request;
        Render(state);
        A.Service.RequestStatus();
        await Task.Delay(TimeSpan.FromSeconds(20));
        if (_closed || _pauseRequest != request) return;
        _pauseRequest = 0;
        SetRtlMessage(L.T("mode.notConfirmed"));
        if (A.Service.CurrentState is { } latest) Render(latest);
    }
    int _pauseSequence;

    void StartRtlScan()
    {
        SetRtlMessage("");
        _rtlSearched = true;
        bool queued = A.Service.TrySend(new JsonObject { ["do"] = "rtl-wifi-scan" });
        if (queued) RtlScan.IsEnabled = false;
        else SetRtlMessage(L.T("mode.notSent"));
    }

    void RtlSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rtlUpdating || RtlPassword is null) return;
        RtlPassword.Clear();
        UpdateRtlSelection();
    }

    void RtlPasswordChanged(object sender, RoutedEventArgs e) => UpdateRtlSelection();

    void UpdateRtlSelection()
    {
        if (_rtlUpdating || RtlJoin is null) return;
        var selected = RtlNetworks.SelectedItem as RtlNetwork;
        RtlCredentials.Visibility = Shown(selected != null);
        RtlCredentials.IsEnabled = _rtlEditable && _rtlState is { } state && !RtlWifi.NeedsPause(state);
        RtlCurrentHint.Visibility = Shown(selected?.Current == true);
        using var password = RtlPassword.SecurePassword;
        RtlJoin.IsEnabled = selected != null && (selected.Current || password.Length != 0);
    }

    void RtlJoin_Click(object sender, RoutedEventArgs e)
    {
        if (!_rtlEditable || A.Service.CurrentState is not { } state || !RtlWifi.Available(state) ||
            RtlWifi.NeedsPause(state)) return;
        var command = RtlWifi.Join(RtlNetworks.SelectedItem as RtlNetwork, RtlPassword.Password);
        if (command is null) { SetRtlMessage(RtlWifi.Explain("invalid_password")); return; }
        if (!A.Service.TrySend(command)) { SetRtlMessage(L.T("mode.notSent")); return; }
        RtlPassword.Clear();
        SetRtlMessage("");
        RtlJoin.IsEnabled = false;
    }

    void RtlRelease_Click(object sender, RoutedEventArgs e)
    {
        if (A.Service.TrySend(new JsonObject { ["do"] = "rtl-wifi-disconnect" }))
        {
            RtlRelease.IsEnabled = false;
            A.Service.RequestStatus();
        }
        else SetRtlMessage(L.T("mode.notSent"));
    }

    void SetRtlMessage(string message) { _rtlMessage = message; RtlShowMessage(message); }

    void RtlShowMessage(string message)
    {
        RtlError.Text = message;
        RtlError.Visibility = Shown(message.Length > 0);
    }
}
