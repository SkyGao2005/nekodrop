// SPDX-License-Identifier: GPL-2.0-only
namespace NekoDrop.Service;

internal static class RtlManagedWifiSelfTest
{
    internal static async Task<List<string>> Run()
    {
        var failures = new List<string>();
        void Check(bool passed, string label) { if (!passed) failures.Add("managed C852 Wi-Fi: " + label); }

        var ap = new WifiSelection.AccessPoint(" home=家 ", "02:11:22:33:44:55", 36, -56, "wpa2-psk");
        var original = new Wlan.Network(ap.Ssid, ap.Bssid, ap.Channel, "WPA2-Personal", null, null, false);
        Check(Supervisor.SameWpa2Connection(original, "", ap) &&
              !Supervisor.SameWpa2Connection(original with { Bssid = "02:11:22:33:44:66" }, "", ap) &&
              !Supervisor.SameWpa2Connection(original with { Channel = 149 }, "", ap) &&
              !Supervisor.SameWpa2Connection(original with { Ssid = ap.Ssid.Trim() }, "", ap) &&
              !Supervisor.SameWpa2Connection(original with { Security = "WPA3" }, "", ap) &&
              !Supervisor.SameWpa2Connection(original, "incompatible cipher", ap),
              "a saved key is eligible only for the same active WPA2/AES association");
        Check(Supervisor.RtlKeyValid(new string('A', 64)) && Supervisor.RtlKeyValid(new string('家', 21)) &&
              !Supervisor.RtlKeyValid(new string('家', 22)) && !Supervisor.RtlKeyValid(new string('z', 64)) &&
              !Supervisor.RtlKeyValid("1234567") && !Supervisor.RtlKeyValid("12345678\nmac=x"),
              "manual WPA2 passphrase or PMK input is bounded before any hardware work");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var associated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signals = new RtlManagedSignals();
        var session = signals.WaitAsync(exited.Task, () => associated.TrySetResult(), deadline.Token);
        signals.Observe("rtl-sta: state=handshake");
        signals.Observe("rtl-sta: state=connected trailing=private");
        Check(!associated.Task.IsCompleted && !session.IsCompleted, "starting the radio does not mark it connected");
        signals.Observe("rtl-sta: state=connected");
        await associated.Task.WaitAsync(deadline.Token);
        signals.Observe("rtl-sta: data tx=5 rx=9");
        signals.Observe("rtl-sta: data tx=10 rx=11 private");
        Check(!session.IsCompleted && signals.Counters == "data tx=5 rx=9",
              "a connected station stays alive and reports only the known numeric counters");
        signals.Observe("rtl-sta: error=ap-channel-change");
        Check(await session.WaitAsync(deadline.Token) == "ap-channel-change", "native channel changes reach the hand-back path");

        signals = new();
        signals.Observe("rtl-sta: error=radio-exception password=private");
        signals.Observe("rtl-sta: state=failed");
        Check(await signals.WaitAsync(exited.Task, () => Check(false, "failed join called connected"), deadline.Token) == "join_failed"
              && signals.Error == null, "native output containing unrecognized text stays private");

        using var manual = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        signals = new();
        signals.Observe("rtl-sta: state=connected");
        session = signals.WaitAsync(exited.Task, manual.Cancel, manual.Token);
        try { await session; Check(false, "manual disconnect did not end the session"); }
        catch (OperationCanceledException) when (manual.IsCancellationRequested) { }

        signals = new();
        exited.TrySetResult();
        Check(await signals.WaitAsync(exited.Task, () => Check(false, "exited radio called connected"), deadline.Token) == "radio_exited",
              "unexpected child exit releases the hardware even with no final status line");
        return failures;
    }
}
