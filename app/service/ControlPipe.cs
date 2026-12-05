// SPDX-License-Identifier: GPL-2.0-only
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;

namespace NekoDrop.Service;

/// <summary>
/// \\.\pipe\nekodrop: one JSON object a line in each direction. Commands:
/// {"do":"status"}, {"do":"mode","mode":"concurrent|ondemand|off"},
/// {"do":"wake"}, {"do":"touch"}, {"do":"stop"}. Events: "state", "log".
/// The desktop app sends "client-open" on connect and "client-quit" on explicit Quit.
/// Interactive users and SYSTEM may connect; nothing from the network can.
/// </summary>
public sealed class ControlPipe(Supervisor sup)
{
    const string Name = "nekodrop";
    readonly List<StreamWriter> _clients = [];

    public async Task Run(CancellationToken ct)
    {
        sup.Changed += Broadcast;
        sup.Log += line => Broadcast(new JsonObject { ["event"] = "log", ["line"] = line });
        while (!ct.IsCancellationRequested)
        {
            var server = Create();
            try { await server.WaitForConnectionAsync(ct); }
            catch (OperationCanceledException) { server.Dispose(); break; }
            _ = Task.Run(() => ServeAndRelease(server, ct), ct);
        }
    }

    async Task ServeAndRelease(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try { await Serve(pipe, ct); }
        finally { sup.SetPanelVisible(pipe, false); }
    }

    static NamedPipeServerStream Create()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(Name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, security);
    }

    async Task Serve(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using var _ = pipe;
        var reader = new StreamReader(pipe, Encoding.UTF8);
        var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
        lock (_clients) _clients.Add(writer);
        try
        {
            await Send(writer, sup.Snapshot());
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null) break;
                JsonObject? cmd;
                try { cmd = JsonNode.Parse(line) as JsonObject; }
                catch (System.Text.Json.JsonException) { continue; }
                switch ((string?)cmd?["do"])
                {
                    case "status": await Send(writer, sup.Snapshot()); break;
                    case "rtl-station-test":
                    case "rtl-coex-test":
                    {
                        bool coex = (string?)cmd?["do"] == "rtl-coex-test";
                        bool elevated = false;
                        try
                        {
                            pipe.RunAsClient(() =>
                            {
                                using var identity = WindowsIdentity.GetCurrent(ifImpersonating: true);
                                elevated = identity != null && new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
                            });
                        }
                        catch (UnauthorizedAccessException) { }
                        var result = "administrator_required";
                        if (elevated)
                        {
                            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            var test = Task.Run(() => sup.TestRtlStation(stop.Token, coex));
                            // This one-shot command owns its connection; EOF (or a cancel line)
                            // interrupts the test and the supervisor hands Windows the card back.
                            Task closed = reader.ReadLineAsync(stop.Token).AsTask();
                            await Task.WhenAny(test, closed);
                            stop.Cancel();
                            result = await test;
                        }
                        await Send(writer, new JsonObject { ["event"] = coex ? "rtl-coex-result" : "rtl-station-result", ["result"] = result });
                        return;
                    }
                    case "client-open": sup.ClientOpened(); break;
                    case "client-quit":
                        sup.ClientQuit();
                        await Send(writer, new JsonObject { ["event"] = "client-quit" });
                        break;
                    case "wake": sup.Wake(retry: (bool?)cmd?["retry"] == true, fromBle: (bool?)cmd?["fromBle"] == true); break;
                    case "panel-visible": sup.SetPanelVisible(pipe, (bool?)cmd?["on"] == true); break;
                    case "touch": sup.Touch(); break;
                    case "transfer-done": sup.TransferDone(); break;
                    case "stop": sup.Stop("asked by the client", giveBack: true); break;
                    case "mode":
                        if (Enum.TryParse<NetMode>((string?)cmd?["mode"], true, out var m)) sup.SetMode(m);
                        break;
                    case "fast-unlock": sup.SetFastUnlock((bool?)cmd?["on"] ?? false); break;
                    case "coex-plan": sup.SetCoexPlan((bool?)cmd?["on"] ?? false); break;
                    case "pin-channel": sup.SetPinChannel((int?)cmd?["channel"] ?? 0); break;
                    case "high-throughput": sup.SetHighThroughput((bool?)cmd?["on"] ?? false); break;
                    case "data-plane-accel": sup.SetDataPlaneAccel((bool?)cmd?["on"] ?? false); break;
                    case "station-wifi6": sup.SetStationWifi6((bool?)cmd?["on"] ?? false); break;
                    case "keep-windows-mac": sup.SetKeepWindowsMac((bool?)cmd?["on"] ?? true); break;
                    case "quick-release-ondemand": sup.SetQuickReleaseOnDemand((bool?)cmd?["on"] ?? false); break;
                    case "idle-seconds":
                        if ((int?)cmd?["seconds"] is { } secs) sup.SetIdleSeconds(secs);
                        break;
                    case "cards":
                    {
                        // For the manual choice: the PCI network controllers and the models a card can be run as.
                        var candidates = new JsonArray();
                        foreach (var c in Card.Candidates())
                            candidates.Add(new JsonObject { ["hw"] = c.HardwareId, ["name"] = c.Name, ["recognized"] = c.Recognized });
                        var models = new JsonArray();
                        foreach (var model in CardCatalog.ManualModels)
                            models.Add(new JsonObject { ["key"] = model.Key, ["name"] = model.Name, ["vendor"] = model.VendorId });
                        await Send(writer, new JsonObject { ["event"] = "cards", ["candidates"] = candidates, ["models"] = models });
                        break;
                    }
                    case "card-manual":
                    {
                        var why = sup.SetManualCard((string?)cmd?["hw"] ?? "", (string?)cmd?["model"] ?? "");
                        await Send(writer, new JsonObject { ["event"] = "card-manual", ["error"] = why });
                        break;
                    }
                    case "wifi-scan": sup.WifiScan((string?)cmd?["ssid"]); break;
                    case "rtl-wifi-scan":
                        await Send(writer, new JsonObject { ["event"] = "rtl-wifi-scan", ["error"] = sup.RtlWifiScan() });
                        break;
                    case "rtl-wifi-connect":
                        await Send(writer, new JsonObject { ["event"] = "rtl-wifi-connect",
                            ["error"] = sup.RtlWifiConnect((string?)cmd?["ssid"], (string?)cmd?["bssid"], (string?)cmd?["password"]) });
                        break;
                    case "rtl-wifi-disconnect":
                        await Send(writer, new JsonObject { ["event"] = "rtl-wifi-disconnect", ["error"] = sup.RtlWifiDisconnect() });
                        break;
                    case "wifi-connect":
                    {
                        var why = sup.WifiConnect((string?)cmd?["ssid"] ?? "", (string?)cmd?["password"],
                                                  (bool?)cmd?["auto"], (bool?)cmd?["hidden"] ?? false);
                        await Send(writer, new JsonObject { ["event"] = "wifi-connect", ["ssid"] = (string?)cmd?["ssid"], ["error"] = why });
                        break;
                    }
                    case "wifi-disconnect": sup.WifiDisconnect(); break;
                    case "wifi-forget": sup.WifiForget((string?)cmd?["ssid"] ?? ""); break;
                    case "wifi-auto": sup.WifiAuto((string?)cmd?["ssid"] ?? "", (bool?)cmd?["on"] ?? true); break;
                }
            }
        }
        catch (IOException) { }
        catch (OperationCanceledException) { }
        finally { lock (_clients) _clients.Remove(writer); }
    }

    /// <summary>One write at a time per client: a broadcast and a reply used to
    /// overlap on the same StreamWriter, which throws (Codex review #34).</summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<StreamWriter, SemaphoreSlim> WriteLocks = new();

    static async Task Send(StreamWriter w, JsonObject o)
    {
        var gate = WriteLocks.GetValue(w, _ => new SemaphoreSlim(1, 1));
        // A client that stops reading is not waited for forever.
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(5))) return;
        // The deadline covers the write too (round 2 #16): a client that stops
        // reading has its pipe closed instead of holding the lock.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await w.WriteLineAsync(o.ToJsonString().AsMemory(), cts.Token); }
        catch (OperationCanceledException) { try { w.BaseStream.Dispose(); } catch (Exception) { } }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
        finally { gate.Release(); }
    }

    void Broadcast(JsonObject o)
    {
        StreamWriter[] all;
        lock (_clients) all = [.. _clients];
        foreach (var w in all) _ = Send(w, (JsonObject)o.DeepClone());
    }
}
