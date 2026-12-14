using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace LinuxFsExplorer.Core.Clone;

public enum TableKind
{
    /// <summary>Layout we do not understand (or an ISO): copied byte for byte, nothing can change size.</summary>
    Raw,
    /// <summary>One filesystem directly on the device, no partition table.</summary>
    None,
    Mbr,
    Gpt,
}

/// <summary>A partition of the clone source and where it goes on the target.</summary>
public sealed class CloneVolume : Observable
{
    public int Number { get; init; }
    public string TypeName { get; init; } = "";
    public long SourceOffset { get; init; }
    public long Length { get; init; }
    public string? Fs { get; set; }
    public string? Label { get; set; }
    /// <summary>English reason (a <see cref="Loc"/> key) why the size cannot change; null when it can.</summary>
    public string? FixedReason { get; set; }
    /// <summary>Largest partition size the filesystem itself supports.</summary>
    public long FsLimit { get; set; } = long.MaxValue;
    internal Fat32Info? Fat32 { get; set; }
    /// <summary>Can only be enlarged on a disk, not in an image: Windows does it.</summary>
    public bool NeedsDisk => Fs == "ntfs" && CanGrow;

    public bool CanGrow => FixedReason == null;
    public long SourceEnd => SourceOffset + Length;

    // Set by ClonePlan.
    public long NewOffset { get; internal set; }
    public long NewLength { get; internal set; }
    public bool IsGrown => NewLength > Length;
    public long Shift => NewOffset - SourceOffset;
}

/// <summary>Which filesystems the WSL distro has tools (and kernel support) to enlarge.</summary>
public sealed record GrowTools(bool Ext, bool Btrfs, bool Xfs, bool F2fs)
{
    /// <summary>Not for growing: whether images can be compressed with xz.</summary>
    public bool Xz { get; init; }
    public static readonly GrowTools All = new(true, true, true, true);
    public static readonly GrowTools Nothing = new(false, false, false, false);
}

/// <summary>Reads the partition layout of a disk or image for cloning. Never writes.</summary>
public sealed class CloneSource
{
    internal const string DynamicDisk = "This is a dynamic disk or part of a Windows software RAID. Such a disk cannot be copied while Windows is running from it.";

    internal sealed record Ebr(long Offset, byte[] Data, CloneVolume? Volume);

    public TableKind Kind { get; private set; }
    /// <summary>The unit of the addresses in the partition table.</summary>
    public int SectorSize { get; private set; } = 512;
    public long Length { get; private set; }
    /// <summary>Volumes that BitLocker protects on the source, but whose copy will not be encrypted ("C:").</summary>
    public IReadOnlyList<string> Decrypted { get; private set; } = Array.Empty<string>();
    /// <summary>In the order they lie on the disk.</summary>
    public List<CloneVolume> Volumes { get; } = new();

    // MBR
    internal byte[] Sector0 = Array.Empty<byte>();
    internal CloneVolume?[] PrimarySlots = new CloneVolume?[4];
    internal int ExtendedSlot = -1;
    internal long ExtendedOffset, ExtendedLength;
    internal List<Ebr> Ebrs { get; } = new();

    // GPT
    internal byte[] GptHeader = Array.Empty<byte>();
    internal byte[] GptEntries = Array.Empty<byte>();
    internal int GptEntrySize;
    internal Dictionary<int, CloneVolume> GptSlots { get; } = new();

    internal long FirstOffset => Volumes.Count > 0 ? Volumes[0].SourceOffset : 0;
    /// <summary>Space needed after the last partition (the backup GPT).</summary>
    internal long TailReserve => Kind == TableKind.Gpt ? RoundUp(GptEntries.Length, SectorSize) + SectorSize : 0;

    internal static long RoundUp(long v, long unit) => (v + unit - 1) / unit * unit;

    public static CloneSource Read(IBlockDevice dev, GrowTools tools)
    {
        var src = new CloneSource { Length = RoundUp(dev.Length, 512) };
        if (src.Length < 4096) throw new InvalidDataException(Loc.T("The source is empty or too small."));
        var head = ReadAt(dev, 0, 0x11000);

        var iso = head.AsSpan(0x8001, 5).SequenceEqual("CD001"u8);
        if (iso) src.SetRaw("iso9660", "ISO images are copied exactly");
        else if (!src.TryGpt(dev) && !src.TryMbr(dev, head, requireSignature: true)
                 && !src.TryWholeDevice(dev, head) && !src.TryMbr(dev, head, requireSignature: false))
            src.SetRaw(null, "Unknown layout: copied exactly");

        if (src.Kind is TableKind.Mbr or TableKind.Gpt)
            foreach (var v in src.Volumes)
                Inspect(dev, v, ReadAt(dev, v.SourceOffset, (int)Math.Min(0x11000, v.Length)), src.SectorSize);
        if (dev is LiveDisk live) src.Decrypted = live.Decrypted;
        if (dev is LiveDisk && src.IsDynamic()) throw new NotSupportedException(Loc.T(DynamicDisk));
        if (src.Kind != TableKind.Raw)
            foreach (var v in src.Volumes)
                v.FixedReason = GrowthObstacle(v, tools) ?? src.PlaceObstacle(v);
        foreach (var v in src.Volumes)
        {
            v.NewOffset = v.SourceOffset;
            v.NewLength = v.Length;
        }
        return src;
    }

    private bool IsDynamic() => Kind switch
    {
        TableKind.Mbr => Enumerable.Range(0, 4).Any(i => Entry(Sector0, i).type == 0x42),
        TableKind.Gpt => GptSlots.Keys.Any(i => new Guid(GptEntries.AsSpan(i * GptEntrySize, 16)).ToString()
            is "5808c8aa-7e8f-42e0-85d2-e1e90434cfb3" or "af9b60a0-1431-4f62-bc68-3311714a69ad"),
        _ => false,
    };

    private string? PlaceObstacle(CloneVolume v)
    {
        if (v.Fs != "ntfs") return null;
        if (Kind == TableKind.None) return "NTFS without a partition table keeps its size";
        // On MBR disks the small boot partition finds Windows by its position, which must not change.
        var active = Kind == TableKind.Mbr ? Array.FindIndex(PrimarySlots, p => p == v) : -1;
        return active >= 0 && Entry(Sector0, active).flag == 0x80 && v.Length < 4L << 30
               && Volumes.Exists(x => x.Fs == "ntfs" && x.SourceOffset > v.SourceOffset)
            ? "Windows finds itself by its position behind this volume" : null;
    }

    private void SetRaw(string? fs, string reason)
    {
        Kind = TableKind.Raw;
        SectorSize = 512;
        Volumes.Clear();
        Volumes.Add(new CloneVolume { Number = 0, TypeName = "Whole disk", SourceOffset = 0, Length = Length, Fs = fs, FixedReason = reason });
    }

    // ---- whole-device filesystem -----------------------------------------------------------

    private bool TryWholeDevice(IBlockDevice dev, byte[] head)
    {
        var (fs, label) = FsProbe.Detect(head);
        if (fs == null) return false;
        Kind = TableKind.None;
        SectorSize = dev.SectorSize == 4096 ? 4096 : 512;
        var v = new CloneVolume { Number = 0, TypeName = "Whole disk", SourceOffset = 0, Length = Length, Fs = fs, Label = label };
        Volumes.Add(v);
        Inspect(dev, v, head, SectorSize);
        return true;
    }

    // ---- MBR -------------------------------------------------------------------------------

    private static bool IsExtended(int t) => t is 0x05 or 0x0F or 0x85;

    private bool TryMbr(IBlockDevice dev, byte[] head, bool requireSignature)
    {
        if (requireSignature && (head[510] != 0x55 || head[511] != 0xAA)) return false;
        // A FAT/NTFS/exFAT boot sector also ends in 55AA; it is a filesystem, not a table.
        if (FsProbe.Detect(head).fs is "vfat" or "ntfs" or "exfat") return false;

        var ss = dev.SectorSize == 4096 ? 4096 : 512;
        var entries = new (int flag, int type, long start, long count)[4];
        var any = false;
        for (int i = 0; i < 4; i++)
        {
            var e = entries[i] = Entry(head, i);
            if (e.flag is not (0 or 0x80)) return false;
            if (e.type != 0 && e.count != 0) any = true;
        }
        if (!any) return false;

        Kind = TableKind.Mbr;
        SectorSize = ss;
        Sector0 = head[..ss];
        var regular = true;
        for (int i = 0; i < 4; i++)
        {
            var (_, type, start, count) = entries[i];
            if (type == 0 || count == 0) continue;
            // A protective 0xEE entry here means the GPT was unreadable.
            if (start == 0 || type == 0xEE || (start + count) * ss > Length) { regular = false; continue; }
            if (IsExtended(type))
            {
                if (ExtendedSlot >= 0) { regular = false; continue; }
                ExtendedSlot = i;
                ExtendedOffset = start * ss;
                ExtendedLength = count * ss;
                continue;
            }
            var v = new CloneVolume { Number = i + 1, TypeName = DiskEnumerator.MbrType(type), SourceOffset = start * ss, Length = count * ss };
            PrimarySlots[i] = v;
            Volumes.Add(v);
        }

        if (regular && ExtendedSlot >= 0) regular = ReadLogical(dev, ss);
        if (regular) regular = SortAndCheck();
        // Every logical-partition record must lie outside the partitions, so it can move with the one after it.
        if (regular) regular = Ebrs.All(e => Volumes.All(v => e.Offset + ss <= v.SourceOffset || e.Offset >= v.SourceEnd)
                                             && Volumes.Find(v => v.SourceOffset > e.Offset) is { } next
                                             && (e.Offset < FirstOffset || next.SourceOffset - e.Offset <= ClonePlan.KeptGap));
        if (!regular)
        {
            PrimarySlots = new CloneVolume?[4];
            ExtendedSlot = -1;
            Ebrs.Clear();
            SetRaw(null, "Irregular partition table: copied exactly");
        }
        return true;
    }

    private bool ReadLogical(IBlockDevice dev, int ss)
    {
        var number = 4;
        var pos = ExtendedOffset;
        var seen = new HashSet<long>();
        while (true)
        {
            if (pos <= 0 || pos + ss > Length || !seen.Add(pos) || seen.Count > 128) return false;
            var data = ReadAt(dev, pos, ss);
            var (_, t0, s0, c0) = Entry(data, 0);
            var (_, t1, s1, c1) = Entry(data, 1);
            for (int i = 2; i < 4; i++)
                if (Entry(data, i) is { type: not 0, count: not 0 }) return false;

            CloneVolume? v = null;
            if (t0 != 0 && c0 != 0)
            {
                if (IsExtended(t0) || s0 == 0 || pos + (s0 + c0) * ss > Length) return false;
                v = new CloneVolume { Number = ++number, TypeName = DiskEnumerator.MbrType(t0), SourceOffset = pos + s0 * ss, Length = c0 * ss };
                Volumes.Add(v);
            }
            Ebrs.Add(new Ebr(pos, data, v));
            if (t1 == 0 || c1 == 0) return true;
            if (!IsExtended(t1) || s1 == 0) return false;
            pos = ExtendedOffset + s1 * ss;
        }
    }

    internal static (int flag, int type, long start, long count) Entry(ReadOnlySpan<byte> sector, int i)
    {
        var e = sector.Slice(0x1BE + 16 * i, 16);
        return (e[0], e[4], BinaryPrimitives.ReadUInt32LittleEndian(e[8..]), BinaryPrimitives.ReadUInt32LittleEndian(e[12..]));
    }

    private bool SortAndCheck()
    {
        Volumes.Sort((a, b) => a.SourceOffset.CompareTo(b.SourceOffset));
        for (int i = 1; i < Volumes.Count; i++)
            if (Volumes[i].SourceOffset < Volumes[i - 1].SourceEnd) return false;
        return Volumes.Count > 0;
    }

    // ---- GPT -------------------------------------------------------------------------------

    private bool TryGpt(IBlockDevice dev)
    {
        foreach (var ss in dev.SectorSize == 4096 ? new[] { 4096, 512 } : new[] { 512, 4096 })
        {
            if (!TryGptHeader(dev, ss, ss) && !TryGptHeader(dev, ss, dev.Length / ss * ss - ss)) continue;

            Kind = TableKind.Gpt;
            SectorSize = ss;
            Sector0 = ReadAt(dev, 0, ss);
            var regular = true;
            for (int i = 0; i < GptEntries.Length / GptEntrySize; i++)
            {
                var e = GptEntries.AsSpan(i * GptEntrySize, GptEntrySize);
                if (e[..16].IndexOfAnyExcept((byte)0) < 0) continue;
                var first = BinaryPrimitives.ReadInt64LittleEndian(e[32..]);
                var last = BinaryPrimitives.ReadInt64LittleEndian(e[40..]);
                if (first < 2 || last < first || last >= Length / ss) { regular = false; break; }
                var type = new Guid(e[..16]).ToString("B");
                var name = Encoding.Unicode.GetString(e.Slice(56, 72)).TrimEnd('\0').Trim();
                var v = new CloneVolume
                {
                    Number = i + 1,
                    TypeName = DiskEnumerator.GptTypes.GetValueOrDefault(type, "GPT " + type),
                    SourceOffset = first * ss,
                    Length = (last - first + 1) * ss,
                    Label = name.Length > 0 && name != "Basic data partition" ? name : null, // Windows gives every partition that name
                };
                GptSlots[i] = v;
                Volumes.Add(v);
            }
            // The table itself must fit in front of the first partition.
            regular = regular && SortAndCheck() && FirstOffset >= 2L * ss + RoundUp(GptEntries.Length, ss);
            if (!regular) SetRaw(null, "Irregular partition table: copied exactly");
            return true;
        }
        return false;
    }

    private bool TryGptHeader(IBlockDevice dev, int ss, long offset)
    {
        if (offset < ss || offset + ss > dev.Length) return false;
        var h = ReadAt(dev, offset, ss);
        if (!h.AsSpan(0, 8).SequenceEqual("EFI PART"u8)) return false;
        var size = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(12));
        if (size < 92 || size > ss) return false;
        var crc = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(16));
        var copy = h[..size];
        copy.AsSpan(16, 4).Clear();
        if (Crc32.Compute(copy) != crc) return false;

        var entriesLba = BinaryPrimitives.ReadInt64LittleEndian(h.AsSpan(72));
        var count = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(80));
        var entrySize = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(84));
        if (count is < 1 or > 1024 || entrySize is < 128 or > 1024 || entriesLba < 2 || entriesLba >= dev.Length / ss) return false;
        var bytes = count * entrySize;
        if (bytes > ClonePlan.MiB / 2 || entriesLba * ss + bytes > dev.Length) return false;
        var entries = ReadAt(dev, entriesLba * ss, bytes);
        if (Crc32.Compute(entries) != BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(88))) return false;
        GptHeader = h;
        GptEntries = entries;
        GptEntrySize = entrySize;
        return true;
    }

    // ---- filesystems -----------------------------------------------------------------------

    private static void Inspect(IBlockDevice dev, CloneVolume v, byte[] b, int ss)
    {
        if (b.Length < 0x2000) return;
        var full = b.Length >= 0x11000 ? b : b.Concat(new byte[0x11000 - b.Length]).ToArray();
        var (fs, label) = FsProbe.Detect(full);
        v.Fs = fs;
        if (label != null) v.Label = label;
        switch (fs)
        {
            case "ext2" or "ext3" or "ext4":
            {
                var blockSize = 1024L << Math.Min(6, BinaryPrimitives.ReadInt32LittleEndian(full.AsSpan(1024 + 24)));
                var is64 = (BinaryPrimitives.ReadUInt32LittleEndian(full.AsSpan(1024 + 96)) & 0x80) != 0;
                v.FsLimit = is64 ? long.MaxValue : blockSize * uint.MaxValue;
                break;
            }
            case "btrfs":
                if (BinaryPrimitives.ReadInt64LittleEndian(full.AsSpan(0x10000 + 0x88)) != 1)
                    v.FixedReason = "btrfs spread over several devices";
                break;
            case "vfat":
                v.Fat32 = Fat32Info.Parse(full, ss, v.Length);
                if (v.Fat32 != null)
                {
                    v.FsLimit = v.Fat32.MaxPartitionBytes;
                }
                v.Label = Fat32Info.Label(full, v.Fat32 != null ? 71 : 43) ?? v.Label;
                break;
            case "ntfs":
            {
                int bytes = BinaryPrimitives.ReadUInt16LittleEndian(full.AsSpan(11)), per = full[13];
                v.FsLimit = (long)bytes * (per > 128 ? 1 << Math.Min(256 - per, 12) : per) * uint.MaxValue;
                break;
            }
        }
    }

    private static string? GrowthObstacle(CloneVolume v, GrowTools tools) => v.Fs switch
    {
        "ext2" or "ext3" or "ext4" => tools.Ext ? null : "Needs e2fsprogs in WSL to expand",
        "btrfs" => v.FixedReason ?? (tools.Btrfs ? null : "Needs btrfs-progs in WSL to expand"),
        "xfs" => tools.Xfs ? null : "Needs xfsprogs in WSL to expand",
        "f2fs" => tools.F2fs ? null : "Needs f2fs-tools in WSL to expand",
        "vfat" => v.Fat32 != null ? null : "Only FAT32 can be expanded, not FAT12/FAT16",
        "ntfs" => null, // by Windows itself, see NtfsGrower
        "exfat" => "exFAT is copied at its current size",
        "swap" => "Swap is copied at its current size",
        "crypto_LUKS" => "Encrypted volumes keep their size",
        "LVM2_member" => "LVM volumes keep their size",
        _ => "No filesystem that can be expanded",
    };

    /// <summary>Reads any range, aligned as physical disks require.</summary>
    internal static byte[] ReadAt(IBlockDevice dev, long offset, int count)
    {
        var start = offset / 4096 * 4096;
        var end = Math.Min(RoundUp(offset + count, 4096), RoundUp(dev.Length, 512));
        var result = new byte[count];
        if (end <= offset) return result;
        var buf = new byte[end - start];
        dev.Read(start, buf);
        var have = (int)Math.Min(count, end - offset);
        buf.AsSpan((int)(offset - start), have).CopyTo(result);
        return result;
    }
}
