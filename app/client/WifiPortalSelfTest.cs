// SPDX-License-Identifier: GPL-2.0-only
using System.Text.Json.Nodes;
using Windows.Networking.Connectivity;

namespace NekoDrop;

internal static class WifiPortalSelfTest
{
    internal static int Run()
    {
        var failures = new List<string>();
        void Check(bool ok, string name) { if (!ok) failures.Add(name); }

        var adapter = Guid.NewGuid();
        (Guid?, Func<NetworkConnectivityLevel>) Profile(NetworkConnectivityLevel level) => (adapter, () => level);
        var limited = Profile(NetworkConnectivityLevel.ConstrainedInternetAccess);
        var internet = Profile(NetworkConnectivityLevel.InternetAccess);
        bool otherRead = false;
        NetworkConnectivityLevel OtherLevel() { otherRead = true; return NetworkConnectivityLevel.InternetAccess; }
        Check(WifiPortal.HasLimitedAccess(adapter, [(Guid.Empty, OtherLevel), limited]) && !otherRead,
              "unrelated adapters must not participate in the portal check");
        Check(!WifiPortal.HasLimitedAccess(adapter, [limited, internet]), "internet after a constrained profile");
        Check(!WifiPortal.HasLimitedAccess(adapter, [internet, limited]), "internet before a constrained profile");
        Check(!WifiPortal.HasLimitedAccess(adapter, [Profile(NetworkConnectivityLevel.LocalAccess),
              Profile(NetworkConnectivityLevel.None)]), "local or offline access alone");
        Check(!WifiPortal.HasLimitedAccess(adapter, []), "no connection profiles");

        var state = new JsonObject { ["mode"] = "concurrent", ["radio"] = "on", ["wifi"] = "connected", ["ssid"] = "campus" };
        Check(WifiPortal.ConnectedSsid(state) == "campus", "legacy state without effectiveMode");
        foreach (var (field, value) in new[] { ("effectiveMode", "ondemand"), ("effectiveMode", "off"),
                 ("radio", "off"), ("wifi", "joining"), ("ssid", "") })
        {
            var changed = (JsonObject)state.DeepClone();
            changed[field] = value;
            Check(WifiPortal.ConnectedSsid(changed) == "", $"manual portal action with {field}={value}");
        }
        state["effectiveMode"] = "concurrent";
        Check(WifiPortal.ConnectedSsid(state) == "campus", "connected concurrent network");
        state["mode"] = "off";
        state["effectiveMode"] = "off";
        state["radio"] = "off";
        state["stationRetained"] = true;
        Check(WifiPortal.ConnectedSsid(state) == "campus", "paused AirDrop with retained station");
        state["wifi"] = "failed";
        Check(WifiPortal.ConnectedSsid(state) == "", "retained station without a connection");

        var rtl = new JsonObject { ["card"] = "RTL8852BE", ["mode"] = "ondemand", ["radio"] = "off", ["rtlWifiSsid"] = "home" };
        Check(!RtlWifi.Available(rtl) && !RtlWifi.ShowPanel(rtl, true), "old service and 8852BE cannot offer RTL Wi-Fi");
        rtl["rtlWifiAvailable"] = true;
        rtl["rtlWifiState"] = "idle";
        Check(!RtlWifi.ShowPanel(rtl, false) && RtlWifi.ShowPanel(rtl, true), "C852 entry is opt-in while idle");
        Check(!RtlWifi.NeedsPause(rtl), "idle on-demand radio permits an explicit scan");
        rtl["radio"] = "on";
        Check(RtlWifi.NeedsPause(rtl), "an active radio needs explicit pause before scanning");
        foreach (string phase in new[] { "scanning", "starting", "restoring", "error", "idle" })
        {
            rtl["rtlWifiState"] = phase;
            Check(WifiPortal.ConnectedSsid(rtl) == "", $"RTL {phase} cannot imply association");
        }
        rtl["rtlWifiState"] = "connected";
        Check(RtlWifi.OwnsStation(rtl) && RtlWifi.ShowPanel(rtl, false) && WifiPortal.ConnectedSsid(rtl) == "home",
              "reopening a confirmed standalone connection shows its SSID and pauses AirDrop");
        rtl["rtlWifiState"] = "error";
        rtl["rtlWifiRestored"] = false;
        rtl["rtlWifiError"] = "scan_denied";
        Check(!RtlWifi.RestoreFailed(rtl), "a denied OEM scan permits retry and needs no hand-back");
        rtl["rtlWifiError"] = "restore_failed";
        Check(RtlWifi.RestoreFailed(rtl), "explicit hand-back failure permits retrying restore");
        rtl["rtlWifiNetworks"] = new JsonArray(
            new JsonObject { ["ssid"] = "home", ["bssid"] = "02:00:00:00:00:01", ["current"] = true },
            new JsonObject { ["ssid"] = "home", ["bssid"] = "02:00:00:00:00:02" });
        var rows = RtlWifi.Networks(rtl);
        var reused = RtlWifi.Join(rows[0], "");
        var supplied = RtlWifi.Join(rows[1], "test-only-psk");
        Check(reused != null && !reused.ContainsKey("password") && (string?)reused["bssid"] == rows[0].Bssid, "reuse exact Windows BSS");
        Check(RtlWifi.Join(rows[1], "") == null && (string?)supplied?["bssid"] == rows[1].Bssid &&
              (string?)supplied?["password"] == "test-only-psk", "same-name BSS requires its own password");
        Check(RtlWifi.Join(rows[1], "seven77") == null && RtlWifi.Join(rows[1], new string('a', 64)) != null &&
              RtlWifi.Join(rows[1], new string('界', 22)) == null, "validate WPA key lengths in UTF-8 bytes");

        foreach (var failure in failures) Console.Error.WriteLine("FAIL " + failure);
        return failures.Count == 0 ? 0 : 1;
    }
}
