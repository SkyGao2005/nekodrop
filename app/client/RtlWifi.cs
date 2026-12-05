// SPDX-License-Identifier: GPL-2.0-only
using System.Text;
using System.Text.Json.Nodes;

namespace NekoDrop;

internal sealed record RtlNetwork(string Ssid, string Bssid, int Channel, int Dbm, bool Current)
{
    public string Label => Ssid;
    public string Detail => L.F("wifi.rtl.signal", Channel, Dbm) +
        (Current ? " · " + L.T("wifi.rtl.current") : "");
}

internal static class RtlWifi
{
    // The service checks the PCI hardware ID. A marketing name or a saved mode
    // can describe another adapter while the C852 is absent.
    internal static bool Available(JsonObject state) => (bool?)state["rtlWifiAvailable"] == true;
    internal static string State(JsonObject state) => Available(state) ? (string?)state["rtlWifiState"] ?? "idle" : "";
    internal static bool OwnsStation(JsonObject state) => State(state) is "starting" or "connected" or "restoring";
    internal static bool RestoreFailed(JsonObject state) => (string?)state["rtlWifiError"] == "restore_failed";
    internal static bool NeedsPause(JsonObject state) => (string?)state["radio"] is "on" or "starting" or "error" ||
        (bool?)state["stationRetained"] == true;
    internal static bool ShowPanel(JsonObject state, bool opened) =>
        Available(state) && (opened || State(state) is "starting" or "connected" or "restoring" or "scanning" or "error");

    internal static List<RtlNetwork> Networks(JsonObject state) =>
        (state["rtlWifiNetworks"] as JsonArray)?.OfType<JsonObject>()
            .Where(n => !string.IsNullOrEmpty((string?)n["ssid"]) && !string.IsNullOrEmpty((string?)n["bssid"]))
            .Select(n => new RtlNetwork((string?)n["ssid"] ?? "", (string?)n["bssid"] ?? "", (int?)n["channel"] ?? 0,
                                         (int?)n["dbm"] ?? 0, (bool?)n["current"] == true)).ToList() ?? [];

    internal static JsonObject? Join(RtlNetwork? network, string password)
    {
        if (network is null || (!network.Current && password.Length == 0)) return null;
        if (password.Length != 0 && (password.IndexOfAny(['\r', '\n', '\0']) >= 0 ||
            !(Encoding.UTF8.GetByteCount(password) is >= 8 and <= 63 || password.Length == 64 && password.All(Uri.IsHexDigit))))
            return null;
        var cmd = new JsonObject { ["do"] = "rtl-wifi-connect", ["ssid"] = network.Ssid, ["bssid"] = network.Bssid };
        if (password.Length != 0) cmd["password"] = password;
        return cmd;
    }

    internal static string Explain(string code) => code switch
    {
        "" => "",
        "busy" => L.T("wifi.rtl.busy"),
        "password_needed" or "invalid_password" => L.T("wifi.rtl.passwordError"),
        "network_changed" or "ap-channel-change" => L.T("wifi.rtl.changed"),
        "scan_denied" => L.T("wifi.rtl.scanDenied"),
        "unusable_profile" or "handshake-timeout" or "join_failed" or "join_timeout"
            => L.F("wifi.rtl.joinError", code),
        "restore_failed" => L.T("wifi.rtl.restoreError"),
        _ => L.F("wifi.rtl.error", code),
    };
}
