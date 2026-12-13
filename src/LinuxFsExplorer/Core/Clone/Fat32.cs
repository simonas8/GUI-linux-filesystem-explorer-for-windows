using System;
using System.Buffers.Binary;
using System.Linq;
using System.Text;

namespace LinuxFsExplorer.Core.Clone;

/// <summary>Geometry of a FAT32 filesystem, in sectors of <see cref="SectorSize"/>.</summary>
internal sealed record Fat32Info(int SectorSize, int SectorsPerCluster, int Reserved, int Fats, long FatSectors,
    long TotalSectors, int InfoSector, int BackupBoot)
{
    // Cluster numbers 0x0FFFFFF7 and up are reserved, and numbering starts at 2.
    private const long MaxClusters = 0x0FFFFFF4;

    public long DataStart => Reserved + Fats * FatSectors;
    public long Clusters => (TotalSectors - DataStart) / SectorsPerCluster;
    public long ClusterBytes => (long)SectorsPerCluster * SectorSize;
    public long MaxPartitionBytes => Math.Min(uint.MaxValue * (long)SectorSize, MaxClusters * ClusterBytes);

    /// <summary>Returns null unless the boot sector is a consistent FAT32 one that fits the partition.</summary>
    public static Fat32Info? Parse(ReadOnlySpan<byte> boot, int tableSectorSize, long partitionLength)
    {
        int U16(ReadOnlySpan<byte> b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b[o..]);
        long U32(ReadOnlySpan<byte> b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b[o..]);
        var bytes = U16(boot, 11);
        int spc = boot[13], fats = boot[16];
        if (bytes != tableSectorSize || spc == 0 || (spc & (spc - 1)) != 0 || fats is not (1 or 2)) return null;
        if (U16(boot, 17) != 0 || U16(boot, 19) != 0 || U16(boot, 22) != 0) return null; // FAT12/16
        var info = new Fat32Info(bytes, spc, U16(boot, 14), fats, U32(boot, 36), U32(boot, 32), U16(boot, 48), U16(boot, 50));
        if (info.Reserved < 2 || info.FatSectors == 0 || info.TotalSectors * bytes > partitionLength || info.Clusters < 1) return null;
        if ((info.Clusters + 2) * 4 > info.FatSectors * bytes) return null;
        return info;
    }

    /// <param name="at">71 on FAT32, 43 on FAT12/16.</param>
    public static string? Label(ReadOnlySpan<byte> boot, int at)
    {
        var s = Encoding.ASCII.GetString(boot.Slice(at, 11)).Trim('\0', ' ');
        return s.Length == 0 || s == "NO NAME" || s.Any(c => c is < ' ' or '?') ? null : s;
    }

    /// <summary>
    /// The same filesystem in a larger partition: the FATs get longer and the data area moves back by
    /// whole MiB (so clusters stay aligned to the flash), but every cluster keeps its number.
    /// </summary>
    public Fat32Info Grow(long partitionLength)
    {
        var total = Math.Min(partitionLength / SectorSize, uint.MaxValue);
        var mib = (1 << 20) / SectorSize;
        var fat = FatSectors;
        var reserved = Reserved;
        while (true)
        {
            var dataStart = reserved + Fats * fat;
            var clusters = (total - dataStart) / SectorsPerCluster;
            var needed = ((clusters + 2) * 4 + SectorSize - 1) / SectorSize;
            if (needed <= fat) break;
            fat = needed;
            var pad = (int)((mib - (Reserved + Fats * fat - DataStart) % mib) % mib);
            reserved = Reserved + pad <= ushort.MaxValue ? Reserved + pad : Reserved;
        }
        return this with { TotalSectors = total, FatSectors = fat, Reserved = reserved };
    }
}

/// <summary>
/// Presents a FAT32 partition of the source as it must look inside its enlarged partition on the target.
/// Covers the boot area, both FATs and every existing cluster; the new clusters need no content.
/// </summary>
internal sealed class Fat32GrowView
{
    private readonly IBlockDevice _src;
    private readonly long _srcOffset;
    private readonly Fat32Info _old, _new;
    private readonly uint _hiddenSectors;
    private readonly long _partitionStartOld;
    private readonly byte[] _boot;

    public long Length { get; }

    public Fat32GrowView(IBlockDevice src, CloneVolume v)
    {
        _src = src;
        _srcOffset = v.SourceOffset;
        _old = v.Fat32!;
        _new = _old.Grow(v.NewLength);
        _partitionStartOld = v.SourceOffset / _old.SectorSize;
        _hiddenSectors = (uint)(v.NewOffset / _old.SectorSize);
        Length = (_new.DataStart + _old.Clusters * _old.SectorsPerCluster) * _old.SectorSize;
        _boot = BuildBootArea();
    }

    private byte[] BuildBootArea()
    {
        var ss = _old.SectorSize;
        var area = new byte[_new.Reserved * ss];
        CloneSource.ReadAt(_src, _srcOffset, _old.Reserved * ss).CopyTo(area, 0);
        PatchBoot(area.AsSpan(0, ss));
        PatchInfo(area, _old.InfoSector);
        // The backup copy only exists when the field points at one.
        if (_old.BackupBoot > 0 && _old.BackupBoot < _old.Reserved && area[_old.BackupBoot * ss + 510] == 0x55)
        {
            PatchBoot(area.AsSpan(_old.BackupBoot * ss, ss));
            PatchInfo(area, _old.BackupBoot + _old.InfoSector);
        }
        return area;
    }

    private void PatchBoot(Span<byte> b)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(b[14..], (ushort)_new.Reserved);
        BinaryPrimitives.WriteUInt32LittleEndian(b[32..], (uint)_new.TotalSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(b[36..], (uint)_new.FatSectors);
        if (BinaryPrimitives.ReadUInt32LittleEndian(b[28..]) == _partitionStartOld)
            BinaryPrimitives.WriteUInt32LittleEndian(b[28..], _hiddenSectors);
    }

    private void PatchInfo(byte[] area, int sector)
    {
        if (sector <= 0 || sector >= _old.Reserved) return;
        var s = area.AsSpan(sector * _old.SectorSize, _old.SectorSize);
        if (BinaryPrimitives.ReadUInt32LittleEndian(s) != 0x41615252 || BinaryPrimitives.ReadUInt32LittleEndian(s[484..]) != 0x61417272) return;
        var free = BinaryPrimitives.ReadUInt32LittleEndian(s[488..]);
        if (free <= _old.Clusters)
            BinaryPrimitives.WriteUInt32LittleEndian(s[488..], (uint)(free + _new.Clusters - _old.Clusters));
    }

    /// <summary>Fills <paramref name="dst"/>; offset and length are whole sectors.</summary>
    public void Read(long offset, Span<byte> dst)
    {
        long ss = _old.SectorSize;
        long fatBytes = _new.FatSectors * ss, usedFat = (_old.Clusters + 2) * 4;
        while (dst.Length > 0)
        {
            int n;
            if (offset < _boot.Length)
            {
                n = (int)Math.Min(dst.Length, _boot.Length - offset);
                _boot.AsSpan((int)offset, n).CopyTo(dst);
            }
            else if (offset < _new.DataStart * ss)
            {
                var inFats = offset - _boot.Length;
                var fat = inFats / fatBytes;
                var pos = inFats % fatBytes;
                n = (int)Math.Min(dst.Length, fatBytes - pos);
                var d = dst[..n];
                // Entries past the last old cluster are the new, free clusters.
                var copy = (int)Math.Clamp(CloneSource.RoundUp(usedFat, ss) - pos, 0, n);
                if (copy > 0) _src.Read(_srcOffset + (_old.Reserved + fat * _old.FatSectors) * ss + pos, d[..copy]);
                var keep = (int)Math.Clamp(usedFat - pos, 0, n);
                d[keep..].Clear();
            }
            else
            {
                n = dst.Length;
                _src.Read(_srcOffset + _old.DataStart * ss + (offset - _new.DataStart * ss), dst);
            }
            dst = dst[n..];
            offset += n;
        }
    }
}
