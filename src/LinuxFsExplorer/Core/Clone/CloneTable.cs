using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

namespace LinuxFsExplorer.Core.Clone;

/// <summary>Produces the partition table sectors for the target from those of the source.</summary>
internal static class CloneTable
{
    public sealed record Patch(long Offset, byte[] Data);

    /// <summary>
    /// Everything to write once the data is in place, in order. The sectors that make the table valid
    /// come last. Only positions and sizes change: boot code, IDs, flags and even an invalid MBR
    /// signature stay as they were.
    /// </summary>
    public static List<Patch> Build(ClonePlan plan)
    {
        var src = plan.Source;
        return src.Kind switch
        {
            TableKind.Mbr => BuildMbr(plan, src),
            TableKind.Gpt => BuildGpt(plan, src),
            _ => new List<Patch>(),
        };
    }

    // ---- MBR ---------------------------------------------------------------------------

    private static List<Patch> BuildMbr(ClonePlan plan, CloneSource src)
    {
        long ss = src.SectorSize;
        var patches = new List<Patch>();
        var mbr = (byte[])src.Sector0.Clone();
        for (int i = 0; i < 4; i++)
            if (src.PrimarySlots[i] is { } v)
                SetEntry(mbr, i, v.NewOffset / ss, v.NewLength / ss);

        if (src.ExtendedSlot >= 0)
        {
            var newBase = MapRecord(plan, src.ExtendedOffset);
            SetEntry(mbr, src.ExtendedSlot, newBase / ss, ExtendedLength(plan, src, newBase) / ss);

            for (int i = 0; i < src.Ebrs.Count; i++)
            {
                var ebr = src.Ebrs[i];
                var at = MapRecord(plan, ebr.Offset);
                var data = (byte[])ebr.Data.Clone();
                if (ebr.Volume is { } v) SetEntry(data, 0, (v.NewOffset - at) / ss, v.NewLength / ss);
                if (i + 1 < src.Ebrs.Count)
                {
                    var next = src.Ebrs[i + 1];
                    var nextAt = MapRecord(plan, next.Offset);
                    // Tools disagree on what the link's size covers, so adjust it by what changed instead of recomputing it.
                    var (_, _, _, oldCount) = CloneSource.Entry(ebr.Data, 1);
                    var change = next.Volume is { } n ? (n.NewOffset + n.NewLength - nextAt) - (n.SourceEnd - next.Offset) : 0;
                    SetEntry(data, 1, (nextAt - newBase) / ss, oldCount + change / ss);
                }
                patches.Add(new Patch(at, data));
            }
        }
        patches.Add(new Patch(0, mbr));
        return patches;
    }

    /// <summary>A logical-partition record moves with the partition behind it; in front of the first one nothing moves.</summary>
    private static long MapRecord(ClonePlan plan, long offset)
    {
        if (offset < plan.Source.FirstOffset) return offset;
        return offset + plan.Volumes.First(v => v.SourceOffset > offset).Shift;
    }

    private static long ExtendedLength(ClonePlan plan, CloneSource src, long newBase)
    {
        var last = src.Ebrs.Where(e => e.Volume != null).Select(e => e.Volume!).MaxBy(v => v.SourceOffset);
        if (last == null) return src.ExtendedLength;
        if (plan.Volumes.All(v => v.Shift == 0 && !v.IsGrown) && src.ExtendedOffset + src.ExtendedLength <= plan.TargetLength)
            return src.ExtendedLength;
        // The area may reach a little past its last partition; large unused room at its end is dropped.
        var slack = Math.Max(0, src.ExtendedOffset + src.ExtendedLength - last.SourceEnd);
        if (slack > ClonePlan.MiB) slack %= ClonePlan.MiB;
        return Math.Min(last.NewOffset + last.NewLength + slack, plan.TargetLength) - newBase;
    }

    private static void SetEntry(byte[] sector, int i, long start, long count)
    {
        var e = sector.AsSpan(0x1BE + 16 * i, 16);
        if (start is < 0 or > uint.MaxValue || count is < 0 or > uint.MaxValue)
            throw new InvalidOperationException("Partition does not fit an MBR table");
        var moved = BinaryPrimitives.ReadUInt32LittleEndian(e[8..]) != start;
        var resized = BinaryPrimitives.ReadUInt32LittleEndian(e[12..]) != count;
        BinaryPrimitives.WriteUInt32LittleEndian(e[8..], (uint)start);
        BinaryPrimitives.WriteUInt32LittleEndian(e[12..], (uint)count);
        // Old cylinder/head/sector addresses: "use the LBA fields instead".
        ReadOnlySpan<byte> useLba = stackalloc byte[] { 0xFE, 0xFF, 0xFF };
        if (moved) useLba.CopyTo(e[1..]);
        if (moved || resized) useLba.CopyTo(e[5..]);
    }

    // ---- GPT ---------------------------------------------------------------------------

    private static List<Patch> BuildGpt(ClonePlan plan, CloneSource src)
    {
        long ss = src.SectorSize;
        var total = plan.TargetLength / ss;
        var entries = new byte[CloneSource.RoundUp(src.GptEntries.Length, ss)];
        src.GptEntries.CopyTo(entries, 0);
        foreach (var (i, v) in src.GptSlots)
        {
            var e = entries.AsSpan(i * src.GptEntrySize, src.GptEntrySize);
            BinaryPrimitives.WriteInt64LittleEndian(e[32..], v.NewOffset / ss);
            BinaryPrimitives.WriteInt64LittleEndian(e[40..], (v.NewOffset + v.NewLength) / ss - 1);
        }
        var entriesCrc = Crc32.Compute(entries.AsSpan(0, src.GptEntries.Length));
        var entrySectors = entries.Length / ss;
        var backupEntries = total - 1 - entrySectors;
        var firstUsable = Math.Clamp(BinaryPrimitives.ReadInt64LittleEndian(src.GptHeader.AsSpan(40)), 2 + entrySectors, src.FirstOffset / ss);

        byte[] Header(long self, long other, long entriesAt)
        {
            var h = (byte[])src.GptHeader.Clone();
            BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(24), self);
            BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(32), other);
            BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(40), firstUsable);
            BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(48), backupEntries - 1);
            BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(72), entriesAt);
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(88), entriesCrc);
            h.AsSpan(16, 4).Clear();
            var size = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(12));
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(16), Crc32.Compute(h.AsSpan(0, size)));
            return h;
        }

        // The protective MBR covers the whole disk.
        var mbr = (byte[])src.Sector0.Clone();
        for (int i = 0; i < 4; i++)
        {
            var (_, type, start, _) = CloneSource.Entry(mbr, i);
            if (type == 0xEE && start == 1)
                BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(0x1BE + 16 * i + 12), (uint)Math.Min(total - 1, uint.MaxValue));
        }

        return new List<Patch>
        {
            new(backupEntries * ss, entries),
            new((total - 1) * ss, Header(total - 1, 1, backupEntries)),
            new(2 * ss, entries),
            new(ss, Header(1, total - 1, 2)),
            new(0, mbr),
        };
    }
}
