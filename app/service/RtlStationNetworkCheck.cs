// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace NekoDrop.Service;

// Only invoked by the opt-in station test, after the WPA handshake completes.
internal static class RtlStationNetworkCheck
{
    const string Host = "www.microsoft.com";

    internal sealed record Sample(int Index, string Media, string Dhcp, string Gateway,
                                  string Dns, string Https, int Bytes, bool BodyComplete)
    {
        internal (IPAddress Source, IPAddress Router)? GatewayRoute { get; init; }
        public bool Downloaded => Index > 0 && Media == "up" && Dhcp == "lease" &&
            Dns == "ok" && int.TryParse(Https, out int status) && status is >= 200 and < 300 &&
            BodyComplete && Bytes > 0;

        public override string ToString() =>
            $"ifindex={Index} media={Media} dhcp={Dhcp} gateway={Gateway} dns={Dns} https={Https}" +
            (Bytes >= 0 ? $" bytes={Bytes} body={(BodyComplete ? "ok" : "incomplete")}" : "");
    }

    internal static async Task<string> RunAsync(Guid tapId, CancellationToken token, bool downloadSample = false) =>
        (await MeasureAsync(tapId, token, downloadSample)).ToString();

    internal static async Task<Sample> MeasureAsync(Guid tapId, CancellationToken token, bool downloadSample)
    {
        var wait = Stopwatch.StartNew();
        string media = "missing", dhcp = "unknown", gateway = "not-run", dns = "not-run", https = "not-run";
        int index = 0, bytes = downloadSample ? 0 : -1;
        bool complete = false;
        (IPAddress Source, IPAddress Router)? route = null;
        try
        {
            while (wait.Elapsed < TimeSpan.FromSeconds(20))
            {
                token.ThrowIfCancellationRequested();
                var adapter = StationTap.Find(tapId);
                media = adapter is null ? "missing" : adapter.OperationalStatus == OperationalStatus.Up ? "up" : "down";
                if (media == "up" && adapter is not null)
                {
                    var props = adapter.GetIPProperties();
                    var source = props.UnicastAddresses.FirstOrDefault(u =>
                        u.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred &&
                        StationTap.RoutableIpv4(u.Address));
                    var router = props.GatewayAddresses.FirstOrDefault(g => StationTap.RoutableIpv4(g.Address));
                    index = props.GetIPv4Properties()?.Index ?? 0;
                    dhcp = source is null ? "no-address" : source.PrefixOrigin == PrefixOrigin.Dhcp ? "lease" : "non-dhcp";
                    gateway = router is null ? "missing" : "configured";
                    if (index > 0 && source is not null && router is not null)
                    {
                        gateway = Icmp.Ping(source.Address, router.Address, 900) ? "reply" : "no-reply";
                        if (gateway == "reply") route = (source.Address, router.Address);
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                        deadline.CancelAfter(TimeSpan.FromSeconds(9));
                        dns = "lookup-failed";
                        var addresses = await Task.Run(() => Lookup(index), deadline.Token).WaitAsync(deadline.Token);
                        if (addresses.Length == 0) break;
                        dns = "ok";
                        https = "failed";
                        using var handler = new SocketsHttpHandler
                        {
                            UseProxy = false, AllowAutoRedirect = false, UseCookies = false, MaxResponseDrainSize = 0,
                            ConnectCallback = (_, ct) => Connect(index, source.Address, addresses, ct)
                        };
                        using var client = new HttpClient(handler);
                        using var request = new HttpRequestMessage(downloadSample ? HttpMethod.Get : HttpMethod.Head, $"https://{Host}/");
                        using var reply = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                        https = ((int)reply.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture);
                        if (downloadSample && reply.IsSuccessStatusCode)
                        {
                            const int limit = 64 * 1024;
                            using var body = await reply.Content.ReadAsStreamAsync(deadline.Token);
                            var buffer = new byte[8192];
                            while (bytes < limit)
                            {
                                int read = await body.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, limit - bytes)), deadline.Token);
                                if (read == 0) break;
                                bytes += read;
                            }
                            complete = bytes > 0;
                        }
                        break;
                    }
                }
                await Task.Delay(400, token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        catch (Exception e) when (e is NetworkInformationException or SocketException or HttpRequestException or IOException)
        {
            // Report the last completed stage. IPs and resolver error strings stay local.
        }
        return new(index, media, dhcp, gateway, dns, https, bytes, complete) { GatewayRoute = route };
    }

    static async ValueTask<Stream> Connect(int index, IPAddress source, IPAddress[] peers, CancellationToken token)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            // Winsock IP_UNICAST_IF is an interface index in network byte order.
            socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31, IPAddress.HostToNetworkOrder(index));
            socket.Bind(new IPEndPoint(source, 0));
            await socket.ConnectAsync(peers, 443, token);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    // DnsQueryEx with a nonzero interface index and DNS_QUERY_WIRE_ONLY avoids
    // success through a cached answer or the user's Ethernet/VPN resolver.
    static IPAddress[] Lookup(int index)
    {
        var query = new DnsRequest { Version = 1, Name = Host, Type = 1, Options = 0x100 | 0x800, InterfaceIndex = (uint)index };
        var result = new DnsResult { Version = 1 };
        try
        {
            if (DnsQueryEx(ref query, ref result, IntPtr.Zero) != 0 || result.Status != 0) return [];
            return AddressAnswers(result.Records);
        }
        finally { if (result.Records != IntPtr.Zero) DnsFree(result.Records, 1 /* DnsFreeRecordList */); }
    }

    static IPAddress[] AddressAnswers(IntPtr ptr)
    {
        var addresses = new List<IPAddress>();
        while (ptr != IntPtr.Zero)
        {
            var record = Marshal.PtrToStructure<DnsRecordHeader>(ptr);
            if (record.Type == 1 && record.Length == 4 && (record.Flags & 3) == 1)
            {
                int address = Marshal.ReadInt32(ptr, Marshal.SizeOf<DnsRecordHeader>());
                addresses.Add(new IPAddress(BitConverter.GetBytes(address)));
            }
            ptr = record.Next;
        }
        return addresses.ToArray();
    }

    internal static unsafe bool SelfTest()
    {
        var sample = new Sample(50, "up", "lease", "no-reply", "ok", "206", 16384, true);
        if (!sample.Downloaded || (sample with { Bytes = 0 }).Downloaded ||
            (sample with { Https = "302" }).Downloaded || (sample with { Index = 0 }).Downloaded ||
            (sample with { BodyComplete = false }).Downloaded ||
            !Supervisor.RtlExcursionTiming("rtl-sta: excursion-timing home=36 target=149 out_us=1300 dwell_us=20000 back_us=1400") ||
            Supervisor.RtlExcursionTiming("rtl-sta: excursion-timing home=36 target=149 out_us=1 dwell_us=20000 back_us=other")) return false;
        // DNS_RECORDW.Data starts at byte 32 in the Windows x64 SDK.
        if (sizeof(DnsRecordHeader) != 32) return false;
        byte* answer = stackalloc byte[36];
        *(DnsRecordHeader*)answer = new() { Type = 1, Length = 4, Flags = 1 };
        var expected = IPAddress.Parse("192.0.2.9");
        expected.GetAddressBytes().CopyTo(new Span<byte>(answer + 32, 4));
        var cname = new DnsRecordHeader { Type = 5, Flags = 1, Next = (IntPtr)answer };
        var additional = new DnsRecordHeader { Type = 1, Length = 4, Flags = 3, Next = (IntPtr)(&cname) };
        return AddressAnswers((IntPtr)(&additional)) is [var ip] && ip.Equals(expected);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DnsRequest
    {
        public uint Version;
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
        public ushort Type;
        public ulong Options;
        public IntPtr Servers;
        public uint InterfaceIndex;
        public IntPtr Callback, Context;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct DnsResult
    {
        public uint Version;
        public int Status;
        public ulong Options;
        public IntPtr Records, Reserved;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct DnsRecordHeader
    {
        public IntPtr Next, Name;
        public ushort Type, Length;
        public uint Flags, Ttl, Reserved;
    }
    [DllImport("dnsapi.dll", ExactSpelling = true)]
    static extern int DnsQueryEx(ref DnsRequest request, ref DnsResult result, IntPtr cancel);
    [DllImport("dnsapi.dll", ExactSpelling = true)]
    static extern void DnsFree(IntPtr ptr, int freeType);
}
