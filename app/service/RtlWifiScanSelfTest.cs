// SPDX-License-Identifier: GPL-2.0-only
using System.Buffers.Binary;
using System.Text;

namespace NekoDrop.Service;

static class RtlWifiScanSelfTest
{
    sealed record Bss(string Ssid, byte LastMac, int Khz, int Dbm, byte[] Ies, ushort Caps = 0x10);

    // The SDK stores the fixed entries together. Each entry's IE offset is relative
    // to that entry, including when its payload follows several other entries.
    static byte[] BssList(params Bss[] rows)
    {
        int next = 8 + 360 * rows.Length;
        byte[] bytes = new byte[next + rows.Sum(row => row.Ies.Length)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, bytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), rows.Length);
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            int pos = 8 + 360 * i;
            var entry = bytes.AsSpan(pos, 360);
            int ssidLength = Encoding.UTF8.GetBytes(row.Ssid, entry.Slice(4, 32));
            BinaryPrimitives.WriteInt32LittleEndian(entry, ssidLength);
            entry[40] = 2;
            entry[45] = row.LastMac;
            entry[48] = 1; // infrastructure
            BinaryPrimitives.WriteInt32LittleEndian(entry[56..], row.Dbm);
            entry[64] = 1; // in regulatory domain
            BinaryPrimitives.WriteUInt16LittleEndian(entry[88..], row.Caps);
            BinaryPrimitives.WriteInt32LittleEndian(entry[92..], row.Khz);
            BinaryPrimitives.WriteInt32LittleEndian(entry[352..], next - pos);
            BinaryPrimitives.WriteInt32LittleEndian(entry[356..], row.Ies.Length);
            row.Ies.CopyTo(bytes, next);
            next += row.Ies.Length;
        }
        return bytes;
    }

    internal static List<string> Run()
    {
        var errors = new List<string>();
        void Check(bool ok, string what) { if (!ok) errors.Add("C852 WLAN scan: " + what); }
        byte[] rsn = [48, 20, 1, 0, 0, 15, 172, 4, 1, 0, 0, 15, 172, 4, 1, 0, 0, 15, 172, 2, 0, 0];
        var home = new Bss("家用 Wi-Fi", 10, 5180000, -62, rsn);
        var second = home with { LastMac = 11, Khz = 2437000, Dbm = -50 };
        var found = Wlan.ReadRtlBss(BssList(home, second, home with { Dbm = -41 }));
        Check(found.Count == 2 && found[0] is { Ssid: "家用 Wi-Fi", Bssid: "02:00:00:00:00:0A", Channel: 36, Dbm: -41 } &&
              found[1].Channel == 6, "multiple entries, per-entry IE offsets and signal ordering");
        foreach (var row in new[] { home with { Khz = 5260000 }, home with { Khz = 5955000 },
                 home with { Khz = 5180500 }, home with { Caps = 0 }, home with { Ies = [] },
                 home with { Ies = rsn[..^1] }, home with { Ies = [..rsn, 42] },
                 home with { Ies = [..rsn, ..rsn] }, home with { Ssid = "" } })
            Check(Wlan.ReadRtlBss(BssList(row)).Count == 0, "unsupported or malformed access point");
        foreach (var (offset, value) in new (int, byte)[] { (7, 2), (13, 2), (19, 1), (19, 8), (20, 64) })
        {
            byte[] unsupported = (byte[])rsn.Clone();
            unsupported[offset] = value;
            Check(Wlan.ReadRtlBss(BssList(home with { Ies = unsupported })).Count == 0, "unsupported RSN suite or PMF");
        }
        foreach (var (offset, value) in new[] { (0, 4), (4, int.MaxValue), (8, 33), (8 + 352, 4), (8 + 356, -1) })
        {
            var malformed = BssList(home);
            BinaryPrimitives.WriteInt32LittleEndian(malformed.AsSpan(offset), value);
            Check(Wlan.ReadRtlBss(malformed).Count == 0, "invalid native buffer dimensions");
        }
        return errors;
    }
}
