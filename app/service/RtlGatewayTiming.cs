// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;

namespace NekoDrop.Service;

internal static class RtlGatewayTiming
{
    // One source-bound echo at a time. Compare spacing of replies while the radio
    // stays home with spacing across the commanded trip. Missing replies at either
    // edge mean the interruption has no measurable upper bound in this sample.
    internal static (long? Baseline, long? Across) ReplyGaps(List<long> replies, long begin, long end)
    {
        long? baseline = null, across = null;
        for (int i = 1; i < replies.Count; ++i)
        {
            long left = replies[i - 1], right = replies[i], gap = right - left;
            if (right <= begin) baseline = Math.Max(baseline ?? 0, gap);
            if (left < end && right > begin) across = Math.Max(across ?? 0, gap);
        }
        if (replies.Count < 2 || replies[0] > begin || replies[^1] < end) across = null;
        return (baseline, across);
    }

    internal static async Task<bool> AroundAsync(RtlStationNetworkCheck.Sample baseline, Func<Task<bool>> trip,
                                                  Action<string> report, CancellationToken token)
    {
        if (baseline.GatewayRoute is not { } route)
        {
            report("status=gateway-did-not-reply");
            return await trip();
        }
        var clock = Stopwatch.StartNew();
        var replies = new List<long>();
        int attempts = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var sampling = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                ++attempts;
                if (Icmp.Ping(route.Source, route.Router, 200)) replies.Add(clock.ElapsedMilliseconds);
                await Task.Delay(25, stop.Token);
            }
        });
        bool confirmed;
        long begin, end;
        try
        {
            await Task.Delay(450, token);
            begin = clock.ElapsedMilliseconds;
            confirmed = await trip();
            end = clock.ElapsedMilliseconds;
            if (confirmed) await Task.Delay(500, token);
        }
        finally
        {
            stop.Cancel();
            try { await sampling; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        if (!confirmed) report("status=trip-unconfirmed");
        else
        {
            var (home, across) = ReplyGaps(replies, begin, end);
            report($"status=sampled attempts={attempts} replies={replies.Count} " +
                   $"baseline_max_gap_ms={home?.ToString() ?? "unknown"} trip_max_gap_ms={across?.ToString() ?? "unknown"}");
        }
        return confirmed;
    }
}
