using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace LinuxFsExplorer.Core;

/// <summary>
/// Reads MBR partition entries (and the extended/logical chain) without requiring the 0x55AA
/// signature, so filesystems on sticks with a damaged or deliberately altered boot sector can
/// still be reached. Only entries that fit on the device are returned.
/// </summary>
public static class LooseMbr
{
    public sealed record Part(int Index, int Type, long Offset, long Length);

    private static bool IsExtended(int t) => t is 0x05 or 0x0F or 0x85;

    public static List<Part> Parse(IBlockDevice dev)
    {
        const int sector = 512; // MBR addresses are in 512-byte units on 512e/USB media
        var result = new List<Part>();
        var totalSectors = dev.Length / sector;
        var buf = new byte[sector];
        dev.Read(0, buf);

        int index = 0;
        long extBase = -1;
        for (int i = 0; i < 4; i++)
        {
            var (type, start, count) = Entry(buf, i);
            if (type == 0 || count == 0 || start == 0 || start + count > totalSectors) continue;
            if (IsExtended(type)) { if (extBase < 0) extBase = start; continue; }
            result.Add(new Part(++index, type, start * sector, count * sector));
        }

        // Follow the EBR chain (logical partitions numbered from 5, like Linux).
        index = 4;
        var ebr = extBase;
        var seen = new HashSet<long>();
        while (ebr > 0 && ebr < totalSectors && seen.Add(ebr) && seen.Count < 128)
        {
            dev.Read(ebr * sector, buf);
            var (t0, s0, c0) = Entry(buf, 0);
            if (t0 != 0 && c0 > 0 && !IsExtended(t0) && ebr + s0 + c0 <= totalSectors)
                result.Add(new Part(++index, t0, (ebr + s0) * sector, c0 * sector));
            var (t1, s1, _) = Entry(buf, 1);
            ebr = IsExtended(t1) && s1 > 0 ? extBase + s1 : -1;
        }

        // Discard overlapping duplicates (keep the first).
        result.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        var clean = new List<Part>();
        foreach (var p in result)
            if (clean.Count == 0 || p.Offset >= clean[^1].Offset + clean[^1].Length || p.Offset != clean[^1].Offset)
                clean.Add(p);
        return clean;
    }

    private static (int type, long start, long count) Entry(byte[] sectorData, int i)
    {
        var e = sectorData.AsSpan(0x1BE + 16 * i, 16);
        return (e[4], BinaryPrimitives.ReadUInt32LittleEndian(e[8..]), BinaryPrimitives.ReadUInt32LittleEndian(e[12..]));
    }
}
