// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace NekoDrop.Service;

public sealed partial class Supervisor
{
    // Only the diagnostic process can supply these markers. Channel hints from
    // nearby devices must never relaunch this fixed-channel radio.
    internal sealed class RtlCoexSession(int channel)
    {
        public int Channel { get; } = channel;
        public RadioState DisplayState { get; set; } = RadioState.Starting;
        public readonly TaskCompletionSource PipeReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _active = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _host = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<string> Ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Ready => Task.WhenAll(PipeReady.Task, _active.Task, _host.Task);

        static readonly Regex Frames = new(@"^rtl-coex: frames action_tx=[0-9]{1,20} action_rx=[0-9]{1,20} data_tx=[0-9]{1,20} data_rx=[0-9]{1,20}$");
        static readonly Regex HostInterface = new(@"^(?:[0-9]{2}:[0-9]{2}:[0-9]{2} INFO\s*:\s*)?host interface awdl0, index [1-9][0-9]*$");

        public bool ObserveRadio(string line)
        {
            switch (line)
            {
                case "rtl-coex: pipe-ready": PipeReady.TrySetResult(); break;
                case "rtl-coex: awdl-active": _active.TrySetResult(); break;
                case "rtl-coex: awdl-ended": Ended.TrySetResult("awdl_ended"); break;
                default: return line.Length <= 160 && Frames.IsMatch(line);
            }
            return true;
        }

        public bool ObserveAwdld(string line) =>
            line.Length <= 120 && HostInterface.IsMatch(line) && _host.TrySetResult();
    }

    async Task<string> RunConcurrentWindow(RtlCoexSession session, Process radio, Guid tapId, CancellationToken token)
    {
        var radioExit = radio.WaitForExitAsync(token);
        var pipe = session.PipeReady.Task;
        if (await Task.WhenAny(pipe, session.Ended.Task, radioExit).WaitAsync(TimeSpan.FromSeconds(15), token) != pipe)
            return "coex_pipe_unavailable";
        // Use the installed daemon's normal awdl0/Wintun path and its usual stable address.
        // The radio, TAP and daemon all remain on the AP's primary channel at 20 MHz.
        using var awdld = SpawnAwdld(session.Channel, highThroughput: false, line =>
        {
            if (session.ObserveAwdld(line)) Say("rtl-coex: host-interface-ready");
            OnAwdldLine(line);
        });
        try
        {
            var daemonExit = awdld.WaitForExitAsync(token);
            var ready = session.Ready;
            var startup = await Task.WhenAny(ready, session.Ended.Task, radioExit, daemonExit)
                .WaitAsync(TimeSpan.FromSeconds(25), token);
            token.ThrowIfCancellationRequested();
            if (session.Ended.Task.IsCompleted) return await session.Ended.Task;
            if (startup != ready || radio.HasExited || awdld.HasExited) return "coex_startup_failed";
            lock (_lock) session.DisplayState = RadioState.On;
            Publish();
            Say($"rtl-coex: ready channel={session.Channel}");

            using var sampling = CancellationTokenSource.CreateLinkedTokenSource(token);
            var probes = SampleCoexNetwork(tapId, sampling.Token);
            try
            {
                var window = Task.Delay(TimeSpan.FromMinutes(3), sampling.Token);
                var end = await Task.WhenAny(session.Ended.Task, radioExit, daemonExit, window, probes);
                if (token.IsCancellationRequested) return "coex_stopped";
                if (end == session.Ended.Task) return await session.Ended.Task;
                if (end == radioExit) return "coex_radio_exited";
                if (end == daemonExit) return "coex_awdld_exited";
                return end == window ? "coex_window_complete" : "coex_probe_stopped";
            }
            finally
            {
                sampling.Cancel();
                try { await probes; }
                catch (OperationCanceledException) when (sampling.IsCancellationRequested) { }
            }
        }
        catch (TimeoutException) { return "coex_host_start_timeout"; }
        finally
        {
            lock (_lock) session.DisplayState = RadioState.Off;
            Publish();
            if (!awdld.HasExited)
            {
                try { awdld.Kill(); }
                catch (InvalidOperationException) when (awdld.HasExited) { }
            }
            awdld.WaitForExit(); // Closing the pipe releases AWDL before the station radio exits.
        }
    }

    async Task SampleCoexNetwork(Guid tapId, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var started = Stopwatch.GetTimestamp();
            string sample = await RtlStationNetworkCheck.RunAsync(tapId, token, downloadSample: true);
            Say("rtl-coex: network " + sample);
            var wait = TimeSpan.FromSeconds(5) - Stopwatch.GetElapsedTime(started);
            if (wait > TimeSpan.Zero) await Task.Delay(wait, token);
        }
    }
}
