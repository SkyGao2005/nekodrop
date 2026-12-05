// SPDX-License-Identifier: GPL-2.0-only
using System.Text;
using System.Text.Json.Nodes;

namespace NekoDrop.Service;

static class ControlPipeStateSelfTest
{
    sealed class PausedStream : MemoryStream
    {
        public readonly TaskCompletionSource Writing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            Writing.TrySetResult();
            await Resume.Task.WaitAsync(token);
            await base.WriteAsync(buffer, token);
        }
    }

    internal static async Task<bool> Run()
    {
        using var pipe = new PausedStream();
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        string phase = "restoring";
        var output = new ControlPipe.ClientOutput(writer, () => new JsonObject
        {
            ["event"] = "state", ["rtlWifiState"] = phase
        });
        // The first frame is already being written when an old notification
        // and a status request arrive. The final transition happens on a quiet
        // connection; no later publish should be needed to correct the client.
        var initial = output.Send(coalesceState: true);
        await pipe.Writing.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var notification = output.Send(coalesceState: true);
        var status = output.Send();
        var reply = output.Send(new JsonObject { ["event"] = "rtl-wifi-disconnect" });
        phase = "idle";
        var latest = output.Send(coalesceState: true);
        pipe.Resume.SetResult();
        await Task.WhenAll(initial, notification, status, reply, latest).WaitAsync(TimeSpan.FromSeconds(3));
        var messages = Encoding.UTF8.GetString(pipe.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        return messages.Count(o => (string?)o["event"] == "rtl-wifi-disconnect") == 1 &&
            messages.Where(o => (string?)o["event"] == "state").Select(o => (string?)o["rtlWifiState"])
                    .SequenceEqual(["restoring", "idle", "idle"]);
    }
}
