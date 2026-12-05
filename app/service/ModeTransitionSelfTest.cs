// SPDX-License-Identifier: GPL-2.0-only
namespace NekoDrop.Service;

static class ModeTransitionSelfTest
{
    public static List<string> Run()
    {
        var failures = new List<string>();
        void Check(bool ok, string why) { if (!ok) failures.Add("mode transition: " + why); }

        Check(RtlStationNetworkCheck.SelfTest(), "RTL station scoped DNS reads only IPv4 answers");
        Check(ControlPipeStateSelfTest.Run().GetAwaiter().GetResult(), "queued status and change notifications send current state");
        failures.AddRange(RtlManagedWifiSelfTest.Run().GetAwaiter().GetResult());
        failures.AddRange(RtlWifiScanSelfTest.Run());
        Check(RtlGatewayTiming.ReplyGaps([12, 45, 72, 184, 218], 80, 160) == (33L, 112L) &&
              RtlGatewayTiming.ReplyGaps([12, 45, 72], 80, 160).Across is null &&
              RtlGatewayTiming.ReplyGaps([112, 184, 218], 80, 160).Across is null,
              "gateway reply gaps require echoes on both sides of the radio trip");
        const string physical = "rtl-sta: probe-rf phase=home a=ok b=parked da=ok db=ok lock=ok";
        Check(Supervisor.RtlProbeReadback(physical) && Supervisor.RtlProbeReadback("rtl-sta: probe-context=dbcc") &&
              !Supervisor.RtlProbeReadback(physical + " unknown=1"), "only bounded radio readback statuses are reported");
        const string ddv = "rtl-sta: probe-ddv phase=visit stage=pre-lck a=149 b=36";
        Check(Supervisor.RtlProbeReadback(ddv) && Supervisor.RtlProbeReadback("rtl-sta: probe-ddv phase=return stage=final a=io b=0") &&
              Supervisor.RtlProbeReadback("rtl-sta: probe-ddv phase=home stage=final a=255 b=36") &&
              !Supervisor.RtlProbeReadback(ddv.Replace("149", "256")) && !Supervisor.RtlProbeReadback(ddv.Replace("visit", "home")) &&
              !Supervisor.RtlProbeReadback(ddv + " extra=unknown"), "DDV measurements contain only phase, stage and two channel fields");
        const string ddvWrite = "rtl-sta: probe-ddv-write phase=visit a=old b=ok upper_a=set upper_b=zero";
        Check(Supervisor.RtlProbeReadback(ddvWrite) && !Supervisor.RtlProbeReadback(ddvWrite.Replace("upper_a=set", "upper_a=16")) &&
              !Supervisor.RtlProbeReadback(ddvWrite.Replace("visit", "home")), "DDV write reports contain only bounded status values");
        Check(new[] { 6, 44, 149 }.All(ch => Supervisor.RtlTestPlan(true, ch) == Supervisor.RtlTrial.SameChannel) &&
              Supervisor.RtlTestPlan(true, 36) == Supervisor.RtlTrial.Excursion &&
              new[] { 1, 40, 48, 100, 153, 165 }.All(ch => Supervisor.RtlTestPlan(true, ch) == Supervisor.RtlTrial.Unsupported) &&
              Supervisor.RtlTestPlan(false, 36) == Supervisor.RtlTrial.Station, "C852 trial follows the currently associated AP");
        var coex = new Supervisor.RtlCoexSession(149);
        var ready = coex.Ready;
        Check(!coex.ObserveRadio("rtl-coex: awdl-active unexpected") &&
              !coex.ObserveAwdld("21:26:13 INFO : host interface awdl0, index 0") &&
              !coex.ObserveAwdld("21:26:13 INFO : host interface vpn0, index 5"), "coex ignores unverified endpoints");
        coex.ObserveRadio("rtl-coex: pipe-ready");
        Check(coex.ObserveAwdld("21:26:13 INFO : host interface awdl0, index 3"), "the daemon reports a valid AWDL host interface");
        Check(!ready.IsCompleted, "Wintun appearing alone does not mark AirDrop ready");
        coex.ObserveRadio("rtl-coex: awdl-active");
        Check(ready.Wait(TimeSpan.FromSeconds(5)) && !coex.Ended.Task.IsCompleted, "the active AWDL identity and its host interface are both required");
        Check(coex.ObserveRadio("rtl-coex: frames action_tx=27 action_rx=9 data_tx=5 data_rx=2") &&
              !coex.ObserveRadio("rtl-coex: frames action_tx=4 action_rx=1 data_tx=1 data_rx=0 SSID=private"),
              "coex records only numeric AWDL counters");
        coex.ObserveRadio("rtl-coex: awdl-ended");
        Check(coex.Ended.Task.IsCompletedSuccessfully && coex.Ended.Task.Result == "awdl_ended", "a dropped AWDL client ends the trial");
        const string tap = "{12345678-1234-1234-1234-123456789abc}", airMac = "02:11:22:33:44:55";
        var station = new Wlan.Network("IEEE", "02:01:02:03:04:05", 149, "WPA2-Personal", "password", null, false);
        const string expectedPmk = "F42C6FC52DF0EBEF9EBB4B90B38A5F902E83FE1B135A70E23AED762E9710A12E";
        string? Sta(Wlan.Network n) => Supervisor.RtlTestConfig(n, tap, airMac);
        Check(Sta(station) == $"ssid=IEEE\nbssid=02:01:02:03:04:05\nchannel=149\npsk={expectedPmk}\ntap={tap}\nmac={airMac}\n\n",
              "station bench sends the WPA2 test-vector PMK and exact six fields on stdin");
        Check(Sta(station with { Ssid = " 家用=测试 ", PskHex = expectedPmk, Passphrase = null })?.StartsWith("ssid= 家用=测试 \n") == true,
              "station bench keeps non-ASCII SSIDs, equals and significant whitespace");
        foreach (var invalid in new[] { station with { Security = "WPA3" }, station with { Open = true },
                     station with { Ssid = "x\npsk=bad" }, station with { Ssid = new string('家', 11) },
                     station with { Channel = 100 }, station with { Bssid = "FF:FF:FF:FF:FF:FF" },
                     station with { Passphrase = null, PskHex = new string('z', 64) } })
            Check(Sta(invalid) is null, "station bench accepted an unsupported or malformed connection");
        Check(Supervisor.RtlTestConfig(station, tap + "\n", airMac) is null &&
              Supervisor.RtlTestConfig(station, tap, "00:00:00:00:00:00") is null, "station bench validates both interfaces");
        Check(Supervisor.RtlTestError("rtl-sta: error=tap-start") &&
              !Supervisor.RtlTestError("rtl-sta: error=tap-start SSID=private") &&
              !Supervisor.RtlTestError("rtl-sta: error=unsupported-value"), "station bench reports only fixed error codes");

        var profile = CardCatalog.MatchActive(@"PCI\VEN_14C3&DEV_7925")!;
        var native = new Card.Info(@"PCI\MT7925\A", profile.HardwareId, "mtkwl6ex", @"C:\Windows\INF\oem42.inf",
                                   profile, "OEM", Started: true);
        bool Returned(Card.Info? observed) => Card.VendorDriverStarted(observed, native.InstanceId, "oem42.inf");
        Check(Returned(native), "the original OEM driver started on the selected PCI instance");
        Check(!Returned(native with { InstanceId = @"PCI\MT7925\B" }), "a different card is not proof of hand-back");
        Check(!Returned(native with { InfPath = "oem99.inf" }), "the requested INF has to be active");
        Check(!Returned(native with { Started = false }) && !Returned(native with { Problem = 10 }),
              "a successful SetupAPI return alone does not establish a started device");
        Check(!Returned(null) && !Returned(native with { Service = profile.ProxyService }),
              "a missing card or the proxy must keep hand-back pending");

        TimeSpan S(int s) => TimeSpan.FromSeconds(s);
        Check(Supervisor.ChannelMoveReady(false, S(11), S(0), S(0), S(0)), "a move from channel 6 only waits for idle data");
        Check(!Supervisor.ChannelMoveReady(false, S(5), S(60), S(60), S(60)), "a move waits while data flows");
        Check(!Supervisor.ChannelMoveReady(true, S(11), S(20), S(60), S(1)),
              "#122: no 44/149 hop while the peer is still heard on our channel");
        Check(Supervisor.ChannelMoveReady(true, S(11), S(20), S(60), S(11)), "a hop once our channel went quiet");
        Check(Supervisor.ChannelMoveReady(true, S(11), S(120), S(150), S(1)), "a hop after the peer stayed 120 s elsewhere");
        Check(!Supervisor.ChannelMoveReady(true, S(11), S(20), S(30), S(60)), "no hop right after the radio started");
        Check(Supervisor.QuietChannelFallback(44, true, S(301), S(400), S(120)), "#186: five quiet minutes on 44 go back to 149");
        Check(!Supervisor.QuietChannelFallback(44, true, S(120), S(400), S(120)), "44 stays while AWDL frames were heard recently");
        Check(Supervisor.QuietChannelFallback(44, true, S(91), S(91), S(91), heardSinceStart: false),
              "#186: a start on 44 that heard nothing goes back to 149 after 90 s");
        Check(!Supervisor.QuietChannelFallback(44, true, S(60), S(60), S(60), heardSinceStart: false),
              "a start on 44 gets 90 s before going back");
        Check(!Supervisor.QuietChannelFallback(44, true, S(120), S(400), S(120), heardSinceStart: true),
              "a start that heard a peer on 44 keeps the five minutes");
        Check(!Supervisor.QuietChannelFallback(44, false, S(400), S(400), S(400), heardSinceStart: false),
              "no early fallback where no peer ever visited 149");
        Check(!Supervisor.QuietChannelFallback(44, false, S(400), S(400), S(120)), "no fallback where no peer ever visited 149");
        Check(!Supervisor.QuietChannelFallback(44, true, S(400), S(400), S(30)), "no fallback while data flows");
        Check(!Supervisor.QuietChannelFallback(149, true, S(400), S(400), S(400)) &&
              !Supervisor.QuietChannelFallback(6, true, S(400), S(400), S(400)), "149 and 6 never fall back");
        Check(!Supervisor.QuietChannelFallback(44, true, S(91), S(91), S(91), heardSinceStart: false, pinChannel: 44),
              "fixed 44 stays after 90 s without hearing AWDL");
        Check(!Supervisor.QuietChannelFallback(44, true, S(301), S(400), S(120), pinChannel: 44),
              "fixed 44 stays after five quiet minutes following an AWDL frame");

        var channelConfig = new ServiceConfig { PeerChannel = 44 };
        int moveGeneration = 1;
        int queuedGeneration = moveGeneration;
        int radioGeneration = 3;
        var automaticMoveLogs = 0;
        Action? StageQuietMove(int generation, int radio) => Supervisor.StageAutomaticChannelLearning(channelConfig, 149,
            (generation, radio), (moveGeneration, radioGeneration), () => automaticMoveLogs++);
        using var launchGate = new SemaphoreSlim(0, 1);
        async Task<Action?> RunQueuedMove()
        {
            await launchGate.WaitAsync();
            return StageQuietMove(queuedGeneration, radioGeneration);
        }
        var queuedMove = RunQueuedMove();
        channelConfig.PinChannel = 44;
        channelConfig.PeerChannel = 0;
        moveGeneration++;
        launchGate.Release();
        Check(queuedMove.GetAwaiter().GetResult() is null && channelConfig.PeerChannel == 0,
              "an automatic move queued before fixing 44 neither restarts the radio nor learns 149");
        channelConfig.PinChannel = 0;
        Check(StageQuietMove(queuedGeneration, radioGeneration) is null &&
              channelConfig.PeerChannel == 0, "canceling a pin does not revive an older automatic move");

        channelConfig.PeerChannel = 44;
        var previousRadio = radioGeneration++;
        Check(StageQuietMove(moveGeneration, previousRadio) is null && channelConfig.PeerChannel == 44,
              "a peer request from the previous radio cannot move or teach a replacement radio");
        var abandonedMove = StageQuietMove(moveGeneration, radioGeneration);
        Check(abandonedMove is not null && channelConfig.PeerChannel == 44 && automaticMoveLogs == 0,
              "an accepted automatic move interrupted before the radio starts leaves learning and logs untouched");
        var launchedMove = StageQuietMove(moveGeneration, radioGeneration);
        launchedMove?.Invoke();
        Check(launchedMove is not null && channelConfig.PeerChannel == 149 && automaticMoveLogs == 1,
              "a launched automatic move learns its channel and logs it once");

        // #227: clicking the mode that is already running must not stop the radio, but
        // everything that is not "the radio works in that mode" still has to run: the
        // way back after "the radio keeps failing", a pending fallback, a held retry.
        bool Noop(NetMode requested, NetMode configured = NetMode.Concurrent, NetMode effective = NetMode.Concurrent,
                  Supervisor.RadioState state = Supervisor.RadioState.On, bool wanted = true, bool userOff = false,
                  string fallback = "", bool hold = false, int unsupported = 0) =>
            Supervisor.ModeSelectionNoop(requested, configured, effective, state, wanted, userOff, fallback, hold, unsupported);
        Check(Noop(NetMode.Concurrent), "re-selecting the running mode leaves the radio alone");
        Check(!Noop(NetMode.Off) && !Noop(NetMode.OnDemand), "choosing another mode always runs the transition");
        Check(!Noop(NetMode.Concurrent, state: Supervisor.RadioState.Error),
              "#153: a radio that gave the card back after repeated failures retries when its mode is chosen again");
        Check(!Noop(NetMode.Concurrent, state: Supervisor.RadioState.Off),
              "an On-Demand radio that handed the card back is started again");
        Check(!Noop(NetMode.Concurrent, state: Supervisor.RadioState.Starting),
              "a radio that is still coming up goes through the start path, which skips it there");
        Check(!Noop(NetMode.Concurrent, wanted: false) && !Noop(NetMode.Concurrent, userOff: true),
              "a radio nobody wants, or that the user turned off, still needs the call");
        Check(!Noop(NetMode.Concurrent, fallback: "24ghz-only") && !Noop(NetMode.Concurrent, hold: true) &&
              !Noop(NetMode.Concurrent, unsupported: 2),
              "a pending fallback, a held firmware retry or unsupported networks are retried");
        Check(!Noop(NetMode.Concurrent, configured: NetMode.OnDemand) &&
              !Noop(NetMode.Concurrent, effective: NetMode.OnDemand),
              "a stored mode or an effective fallback that differs from the request is not a no-op");

        var off = Supervisor.RadioState.Off;
        Check(Supervisor.CanSkipModeStop(false, false, true, off, true), "idle native Off/OnDemand is immediate");
        Check(!Supervisor.CanSkipModeStop(false, false, false, off, true), "unknown custody must retry");
        Check(!Supervisor.CanSkipModeStop(false, false, true, off, false), "a remaining radio must be stopped");
        Check(!Supervisor.CanSkipModeStop(true, true, true, off, true), "a new start supersedes an earlier stop");
        Check(Supervisor.CanSkipModeStop(false, true, false, Supervisor.RadioState.On, false),
              "another request for the same in-progress hand-back is coalesced");
        Check(Supervisor.ShouldResumeAfterQuit(NetMode.Concurrent, wake: false) &&
              !Supervisor.ShouldResumeAfterQuit(NetMode.OnDemand, wake: false) &&
              Supervisor.ShouldResumeAfterQuit(NetMode.OnDemand, wake: true) &&
              !Supervisor.ShouldResumeAfterQuit(NetMode.Off, wake: true),
              "reopening resumes Concurrent automatically, On Demand on a wake, and leaves Off alone");

        bool Hot(NetMode previous, NetMode next, bool retained = false, bool active = true,
                 bool live = true, bool mt = true) =>
            Supervisor.CanSwitchAwdl(previous, next, mt, live, retained, active);
        Check(Hot(NetMode.Concurrent, NetMode.Off), "live MT7925 station can pause AWDL");
        Check(Hot(NetMode.Off, NetMode.Concurrent, retained: true, active: false), "resume the same station");
        Check(Hot(NetMode.Off, NetMode.Off, retained: true, active: false), "repeat Off keeps the station");
        Check(!Hot(NetMode.Off, NetMode.Concurrent, active: false), "native Off needs a full launch");
        Check(!Hot(NetMode.Concurrent, NetMode.Off, active: false) &&
              !Hot(NetMode.Concurrent, NetMode.Off, live: false) &&
              !Hot(NetMode.Concurrent, NetMode.Off, mt: false), "a failed endpoint, absent station or other card uses hand-back");
        Check(!Hot(NetMode.Off, NetMode.OnDemand, retained: true) &&
              !Hot(NetMode.OnDemand, NetMode.Off), "on-demand transitions still return the card");

        Check(!Supervisor.AwdlPipeConfirmed(false, true, true, 3, 3) &&
              Supervisor.AwdlPipeConfirmed(false, false, true, 3, 4), "wait for the current daemon disconnect");
        Check(!Supervisor.AwdlPipeConfirmed(true, true, true, 4, 4) &&
              !Supervisor.AwdlPipeConfirmed(true, false, true, 4, 5) &&
              Supervisor.AwdlPipeConfirmed(true, true, true, 4, 6), "buffered pipe state cannot confirm a new daemon");
        Check(Supervisor.AwdlPipeConfirmed(true, true, false, 6, 6), "superseding Off before any kill is a no-op");
        Check(Supervisor.CanSkipStart(false, true, false, true, off),
              "a wake while the resumed daemon has not attached must keep the station radio generation");
        Check(!Supervisor.CanSkipStart(true, true, false, true, off) &&
              !Supervisor.CanSkipStart(false, false, false, false, off),
              "an explicit fallback restart and a wake from native idle still start the radio");
        long At(int seconds) => seconds * System.Diagnostics.Stopwatch.Frequency;
        var passive = new PassiveWakeGate();
        Check(passive.Observe(At(0), false) && passive.Observe(At(85), false), "first BLE discovery can wake the radio");
        passive.BeginHandBack(At(90), quick: false);
        Check(Enumerable.Range(0, 8).All(i => !passive.Observe(At(95 + i * 15), false)),
              "a continuous BLE burst cannot immediately retake a returned card");
        Check(!passive.Observe(At(209), false) && passive.Observe(At(210), false),
              "continuous BLE can wake the radio once the two-minute hand-back limit is reached");
        passive.BeginHandBack(At(230), quick: false);
        Check(!passive.Observe(At(235), false) && passive.Observe(At(265), false),
              "a later hand-back starts a new window and can still end early after silence");

        var duringRecovery = new PassiveWakeGate();
        duringRecovery.BeginHandBack(At(90), quick: false);
        Check(!duringRecovery.Observe(At(95), true) && !duringRecovery.Observe(At(110), false) &&
              duringRecovery.Observe(At(140), false),
              "a burst that starts during recovery must go quiet before retaking the card");

        var lateWlan = new PassiveWakeGate();
        lateWlan.BeginHandBack(At(90), quick: true);
        Check(!lateWlan.Observe(At(210), true) && !lateWlan.Observe(At(225), true) && lateWlan.Observe(At(240), false),
              "even after the quiet cap, BLE must wait for Windows WLAN recovery");

        var quick = new PassiveWakeGate();
        quick.BeginHandBack(At(50), quick: true);
        Check(!quick.Observe(At(60), false) && quick.Observe(At(65), false),
              "quick release preserves its short cooldown when there was no prior burst");

        var on = new Wlan.PhyRadioState { Software = Wlan.Dot11RadioState.On, Hardware = Wlan.Dot11RadioState.Off };
        var radioOff = new Wlan.PhyRadioState { Software = Wlan.Dot11RadioState.Off, Hardware = Wlan.Dot11RadioState.On };
        Check(Wlan.SoftwareRadioEnabled([on]) == true && Wlan.SoftwareRadioEnabled([radioOff, radioOff]) == false,
              "the Windows Wi-Fi toggle is the software state even if the hardware state differs");
        Check(Wlan.SoftwareRadioEnabled([on, radioOff]) is null &&
              Wlan.SoftwareRadioEnabled([radioOff, default]) is null &&
              Wlan.SoftwareRadioEnabled(ReadOnlySpan<Wlan.PhyRadioState>.Empty) is null,
              "mixed, unknown, or missing PHY states do not imply a Windows Wi-Fi toggle value");

        var saveErrors = new List<string>();
        Supervisor.SaveLearnedRadioSettings("peer-channel", () => throw new UnauthorizedAccessException("access denied"), saveErrors.Add);
        Supervisor.SaveLearnedRadioSettings("peer-country", () => throw new IOException("file busy"), saveErrors.Add);
        Check(saveErrors.Count == 2 && saveErrors[0].Contains("peer-channel, 0x80070005") &&
              saveErrors[0].Contains("access denied") && saveErrors[1].Contains("peer-country") && saveErrors[1].Contains("file busy"),
              "recoverable config errors identify their source without escaping the radio output handler");
        bool savedRadioSettings = false;
        Supervisor.SaveLearnedRadioSettings("peer-channel", () => savedRadioSettings = true, saveErrors.Add);
        Check(savedRadioSettings && saveErrors.Count == 2, "a later radio event can save after a write error");
        Check(Supervisor.NormalizeRadioLine("[+031.062s] radio: client gone") == "client gone" &&
              Supervisor.NormalizeRadioLine("[+031.077s] radio: client connected (shm=0)") == "client connected (shm=0)",
              "the existing MT7925 radio pipe messages work without a new executable");
        Check(StationTap.RoutableIpv4(System.Net.IPAddress.Parse("192.168.10.5")) &&
              !new[] { "169.254.1.9", "0.0.0.0", "127.0.0.1", "fe80::8" }
                  .Select(System.Net.IPAddress.Parse).Any(StationTap.RoutableIpv4),
              "retaining a station requires a usable IPv4 lease");

        // Simulate a PnP call that outlives its caller's timeout. Never touch a real device.
        var binds = new CardBindings();
        using var finish = new ManualResetEventSlim();
        int calls = 0;
        binds.Run("pci", "proxy.inf", TimeSpan.Zero, () => { Interlocked.Increment(ref calls); finish.Wait(); });
        var pending = binds.Pending("PCI");
        try
        {
            binds.Run("PCI", "PROXY.INF", TimeSpan.Zero, () => Interlocked.Increment(ref calls));
            try
            {
                binds.Run("PCI", "native.inf", TimeSpan.Zero, () => Interlocked.Increment(ref calls));
                Check(false, "opposite bind should wait for the OS operation");
            }
            catch (CardBindException) { }
            Check(pending is not null && ReferenceEquals(pending, binds.Pending("pci")), "one outstanding physical bind");
        }
        finally { finish.Set(); pending?.GetAwaiter().GetResult(); }
        binds.Run("pci", "native.inf", TimeSpan.FromSeconds(3), () => Interlocked.Increment(ref calls));
        Check(calls == 2 && binds.Pending("pci") is null, "native bind can run after the previous operation ends");
        return failures;
    }
}
