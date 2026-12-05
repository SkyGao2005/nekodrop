// SPDX-License-Identifier: GPL-2.0-only
using System.Text;
using System.Threading.Channels;

namespace NekoDrop.Service;

public sealed partial class Supervisor
{
    // This path has no AWDL transmitter. The radio holds one association on 36.
    // Probe once per fresh HTTPS connection so a single recovery cannot count three times.
    async Task<string> RunRtlExcursionChild(string exe, string config, Guid tapId, CancellationToken token)
    {
        var events = Channel.CreateUnbounded<string>();
        string? failure = null;
        string phase = "association";
        int connected = 0;

        void Observe(string line)
        {
            if (RtlTestError(line) || line is "rtl-sta: error=excursion-failed" or "rtl-sta: error=excursion-return")
            {
                Interlocked.CompareExchange(ref failure, line["rtl-sta: ".Length..], null);
            }
            else if (line is "rtl-sta: state=listening" or "rtl-sta: state=authenticating" or
                     "rtl-sta: state=associating" or "rtl-sta: state=handshake" or "rtl-sta: state=failed")
            {
                if (Volatile.Read(ref connected) != 0 || line.EndsWith("=failed", StringComparison.Ordinal))
                    Interlocked.CompareExchange(ref failure, "link_lost", null);
            }
            else if (line == "rtl-sta: state=connected") Interlocked.Exchange(ref connected, 1);
            else if (line != "rtl-sta: excursion=done" && line != "rtl-sta: stopped")
            {
                if (RtlExcursionTiming(line) || RtlProbeReadback(line) || line is "rtl-sta: probe-check=home-readback" or
                    "rtl-sta: probe-check=tx-gate" or "rtl-sta: probe-check=visit-readback" or
                    "rtl-sta: probe-check=return-readback" or "rtl-sta: probe-check=tx-restore") Say(line);
                return;
            }
            Say(line);
            events.Writer.TryWrite(line);
        }

        using var child = Spawn(exe, ["--sta-channel-probe", "149"], Observe, new UTF8Encoding(false));
        var exited = child.WaitForExitAsync();
        async Task<bool> Expect(string wanted)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                while (events.Reader.TryRead(out var line))
                {
                    if (Volatile.Read(ref failure) != null || line == "rtl-sta: stopped") return false;
                    if (line == wanted) return true;
                }
                if (exited.IsCompleted) return false;
                var pending = events.Reader.WaitToReadAsync(token).AsTask();
                await Task.WhenAny(pending, exited).WaitAsync(token);
            }
        }

        async Task<string> Measure()
        {
            await child.StandardInput.WriteAsync(config.AsMemory(), token);
            await child.StandardInput.FlushAsync(token);
            if (!await Expect("rtl-sta: state=connected")) return "probe_association_failed";
            phase = "baseline";
            var baseline = await RtlStationNetworkCheck.MeasureAsync(tapId, token, downloadSample: true);
            Say($"rtl-coex: network phase=baseline {baseline}");
            if (!baseline.Downloaded) return "probe_baseline_failed";
            for (int round = 1; round <= 3; round++)
            {
                if (Volatile.Read(ref failure) != null || child.HasExited) return $"probe_radio_failed round={round}";
                phase = $"excursion round={round}";
                Say($"rtl-coex: excursion round={round} home=36 visit=149");
                async Task<bool> Trip()
                {
                    await child.StandardInput.WriteLineAsync("probe".AsMemory(), token);
                    await child.StandardInput.FlushAsync(token);
                    return await Expect("rtl-sta: excursion=done");
                }
                bool returned = await RtlGatewayTiming.AroundAsync(baseline, Trip,
                    text => Say($"rtl-coex: gateway-timing round={round} {text}"), token);
                if (!returned) return $"probe_radio_failed round={round}";
                phase = $"returned round={round}";
                var after = await RtlStationNetworkCheck.MeasureAsync(tapId, token, downloadSample: true);
                Say($"rtl-coex: network phase=returned round={round} {after}");
                if (!after.Downloaded || after.Index != baseline.Index)
                    return $"probe_network_failed round={round}";
            }
            return child.HasExited || Volatile.Read(ref failure) != null ? "probe_radio_failed round=3" : "probe_passed rounds=3";
        }

        string result;
        try { result = await Measure(); }
        catch (IOException) { result = "probe_pipe_closed"; }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            result = $"probe_interrupted_or_timeout phase={phase}";
            Say("rtl-coex: " + result);
        }
        finally
        {
            try { child.StandardInput.Close(); } catch (IOException) { }
            if (!child.WaitForExit(8000))
            {
                child.Kill(entireProcessTree: true);
                Say("rtl-sta: radio_stop_forced");
            }
            child.WaitForExit();
        }
        if (Volatile.Read(ref failure) != null || child.ExitCode != 0)
            return $"probe_failed {Volatile.Read(ref failure) ?? "radio_exited"} last={result}";
        return result;
    }

    internal static bool RtlProbeReadback(string line) =>
        line.Length <= 140 && ProbeReadbackLog.IsMatch(line);

    // RF channel registers have an eight-bit channel field. "io" denotes
    // a failed read even though zero is a possible decoded field.
    const string DdvValue = @"(?:io|25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])";
    const string DdvWrite = @"(?:ok|missing|io|old|other)";
    static readonly System.Text.RegularExpressions.Regex ProbeReadbackLog = new(
        @"\Artl-sta: (?:probe-context=(?:device|awdl|channels|band|width|port|halrf|dbcc|baseband)|" +
        @"probe-ddv (?:phase=home stage=final|phase=(?:visit|return) stage=(?:pre-lck|final)) a=" + DdvValue + " b=" + DdvValue + "|" +
        @"probe-ddv-write phase=(?:visit|return) a=" + DdvWrite + " b=" + DdvWrite +
        @" upper_a=(?:set|zero|unknown) upper_b=(?:set|zero|unknown)|" +
        @"probe-rf phase=(?:home|visit|return) a=(?:ok|io|channel|band|width) b=(?:ok|parked|io|channel|band|width) " +
        @"da=(?:ok|io|channel|band|width) db=(?:ok|io|channel|band|width) lock=(?:ok|io|busy))\z");

    internal static bool RtlExcursionTiming(string line)
    {
        static bool Number(string field, string key) =>
            field.StartsWith(key, StringComparison.Ordinal) &&
            uint.TryParse(field.AsSpan(key.Length), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out _);
        return line.Split(' ') is ["rtl-sta:", "excursion-timing", "home=36", "target=149", var outbound, var dwell, var back] &&
            Number(outbound, "out_us=") && Number(dwell, "dwell_us=") && Number(back, "back_us=");
    }
}
