// SPDX-License-Identifier: GPL-2.0-only
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace NekoDrop.Service;

public static partial class Wlan
{
    [DllImport("wlanapi.dll")] static extern uint WlanScan(IntPtr handle, ref Guid iface, IntPtr ssid, IntPtr ie, IntPtr reserved);
    [DllImport("wlanapi.dll")] static extern uint WlanGetNetworkBssList(IntPtr handle, ref Guid iface, IntPtr ssid, int bssType,
        [MarshalAs(UnmanagedType.Bool)] bool security, IntPtr reserved, out IntPtr list);
    static readonly UTF8Encoding StrictWifiUtf8 = new(false, true);

    internal static async Task<(List<WifiSelection.AccessPoint> Aps, string Error)> RtlAccessPoints(Guid iface, bool refresh, CancellationToken ct)
    {
        if (!Open(out var h)) return ([], "scan_failed");
        try
        {
            if (refresh)
            {
                var err = WlanScan(h, ref iface, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (err != 0) return ([], err == 5 ? "scan_denied" : "scan_failed");
                // Windows documents a four-second scan window. Read its current cache on
                // this same adapter immediately before taking the card as well.
                await Task.Delay(TimeSpan.FromSeconds(4), ct);
            }
            ct.ThrowIfCancellationRequested();
            var code = WlanGetNetworkBssList(h, ref iface, IntPtr.Zero, 3, false, IntPtr.Zero, out var list);
            if (code != 0) return ([], code == 5 ? "scan_denied" : "scan_failed");
            try
            {
                int size = Marshal.ReadInt32(list);
                if (size is < 8 or > 16 * 1024 * 1024) return ([], "scan_failed");
                var blob = new byte[size];
                Marshal.Copy(list, blob, 0, size);
                return (ReadRtlBss(blob), "");
            }
            finally { WlanFreeMemory(list); }
        }
        finally { WlanCloseHandle(h, IntPtr.Zero); }
    }

    // WLAN_BSS_LIST / WLAN_BSS_ENTRY from the Windows x64 SDK. IE offsets are
    // relative to each individual entry; all lengths are checked against the list.
    internal static List<WifiSelection.AccessPoint> ReadRtlBss(ReadOnlySpan<byte> blob)
    {
        const int header = 8, entrySize = 360;
        var aps = new List<WifiSelection.AccessPoint>();
        if (blob.Length < header || BinaryPrimitives.ReadUInt32LittleEndian(blob) != blob.Length) return aps;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(blob[4..]);
        if (count > (blob.Length - header) / entrySize) return aps;
        int entriesEnd = header + (int)count * entrySize;
        for (int i = 0; i < count; i++)
        {
            int start = header + i * entrySize;
            var entry = blob.Slice(start, entrySize);
            uint n = BinaryPrimitives.ReadUInt32LittleEndian(entry);
            if (n is < 1 or > 32 || BinaryPrimitives.ReadUInt32LittleEndian(entry[48..]) != 1 || entry[64] == 0 ||
                (BinaryPrimitives.ReadUInt16LittleEndian(entry[88..]) & 0x10) == 0) continue;
            uint khz = BinaryPrimitives.ReadUInt32LittleEndian(entry[92..]);
            int channel = ChannelFromKhz(khz);
            if (!Supervisor.RtlTestChannel(channel)) continue;
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(entry[352..]), size = BinaryPrimitives.ReadUInt32LittleEndian(entry[356..]);
            if (offset < entriesEnd - start || offset > blob.Length - start || size > blob.Length - start - offset ||
                !OffersPskCcmp(blob.Slice(start + (int)offset, (int)size))) continue;
            string ssid;
            try { ssid = StrictWifiUtf8.GetString(entry.Slice(4, (int)n)); }
            catch (DecoderFallbackException) { continue; }
            var mac = TapMac.FormatColon(Convert.ToHexString(entry.Slice(40, 6)));
            if (mac == null || HasLineBreakOrNull(ssid) || ssid.Contains('\uFFFD')) continue;
            aps.Add(new(ssid, mac, channel, BinaryPrimitives.ReadInt32LittleEndian(entry[56..]), "wpa2-psk"));
        }
        return aps.OrderByDescending(ap => ap.Dbm).DistinctBy(ap => ap.Key).ToList();
    }

    static int ChannelFromKhz(uint khz)
    {
        int origin = khz switch { >= 2412000 and <= 2472000 => 2407000, >= 5180000 and <= 5825000 => 5000000, _ => 0 };
        return origin == 0 || (khz - origin) % 5000 != 0 ? 0 : ((int)khz - origin) / 5000;
    }

    static bool OffersPskCcmp(ReadOnlySpan<byte> ies)
    {
        bool found = false;
        while (!ies.IsEmpty)
        {
            if (ies.Length < 2) return false;
            int length = ies[1];
            if (length > ies.Length - 2) return false;
            if (ies[0] == 48)
            {
                if (found || !PermittedRsn(ies.Slice(2, length))) return false;
                found = true;
            }
            ies = ies[(2 + length)..];
        }
        return found;
    }

    static bool PermittedRsn(ReadOnlySpan<byte> rsn)
    {
        if (rsn.Length < 8 || BinaryPrimitives.ReadUInt16LittleEndian(rsn) != 1 ||
            BinaryPrimitives.ReadUInt32BigEndian(rsn[2..]) != 0x000FAC04) return false;
        rsn = rsn[6..];
        return ConsumeSuites(ref rsn, 0x000FAC04) && ConsumeSuites(ref rsn, 0x000FAC02) &&
            (rsn.IsEmpty || (rsn.Length >= 2 && (BinaryPrimitives.ReadUInt16LittleEndian(rsn) & 0x40) == 0));
    }

    static bool ConsumeSuites(ref ReadOnlySpan<byte> data, uint wanted)
    {
        if (data.Length < 2) return false;
        int n = BinaryPrimitives.ReadUInt16LittleEndian(data);
        data = data[2..];
        if (n > data.Length / 4) return false;
        bool found = false;
        for (int i = 0; i < n; i++, data = data[4..])
            found |= BinaryPrimitives.ReadUInt32BigEndian(data) == wanted;
        return found;
    }
}
