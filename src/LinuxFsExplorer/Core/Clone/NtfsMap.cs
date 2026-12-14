using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LinuxFsExplorer.Core.Clone;

/// <summary>A range of bytes.</summary>
internal readonly record struct Range64(long Start, long End)
{
    public long Length => End - Start;
}

/// <summary>Which parts of an NTFS volume hold data. Everything else need not be copied.</summary>
internal sealed class NtfsMap
{
    /// <summary>Contents that Windows makes anew on every start, and that a shadow copy does not preserve anyway.</summary>
    private static readonly string[] Scratch = { "pagefile.sys", "swapfile.sys", "hiberfil.sys" };
    /// <summary>The start of those files is zeroed: an old hibernation header must not be mistaken for a valid one.</summary>
    private const long ScratchHead = 1 << 20;
    private const long Grain = 64 << 10;
    /// <summary>Smaller gaps are copied along: skipping them would cost more than reading them.</summary>
    private const long SmallestGap = 1 << 20;

    /// <summary>Sorted, not touching each other, offsets within the volume.</summary>
    public List<Range64> Data { get; }
    /// <summary>To be written as zeros, whatever the volume says.</summary>
    public List<Range64> Zeros { get; }

    private NtfsMap(List<Range64> data, List<Range64> zeros) => (Data, Zeros) = (data, zeros);

    /// <param name="device">A volume or its shadow copy, without a backslash at the end.</param>
    public static unsafe NtfsMap Read(string device, long volumeLength)
    {
        using var volume = Native.CreateFile(device, Native.GENERIC_READ, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, IntPtr.Zero,
            Native.OPEN_EXISTING, 0, IntPtr.Zero);
        if (volume.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        // NTFS_VOLUME_DATA_BUFFER: serial, sectors, clusters, free, reserved (8 bytes each), bytes per sector, bytes per cluster
        var info = stackalloc byte[128];
        if (!Native.DeviceIoControl(volume, Native.FSCTL_GET_NTFS_VOLUME_DATA, null, 0, info, 128, out _, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        long clusters = *(long*)(info + 16), size = *(uint*)(info + 44);
        if (size < 512 || clusters <= 0 || clusters * size > volumeLength) throw new InvalidDataException("NTFS volume data");

        var scratch = new List<Range64>();
        var zeros = new List<Range64>();
        foreach (var name in Scratch)
        {
            long position = 0;
            foreach (var run in Runs(device + "\\" + name, size))
            {
                scratch.Add(run);
                if (position < ScratchHead) zeros.Add(run with { End = Math.Min(run.End, run.Start + ScratchHead - position) });
                position += run.Length;
            }
        }
        scratch.Sort((a, b) => a.Start.CompareTo(b.Start));
        zeros.Sort((a, b) => a.Start.CompareTo(b.Start));

        var data = new List<Range64>();
        void Add(long start, long end)
        {
            start = start / Grain * Grain;
            end = Math.Min(CloneSource.RoundUp(end, Grain), volumeLength);
            if (data.Count > 0 && start - data[^1].End < SmallestGap) data[^1] = data[^1] with { End = Math.Max(end, data[^1].End) };
            else data.Add(new Range64(start, end));
        }
        var next = 0; // the first scratch range that does not lie wholly before the current position
        void AddWithoutScratch(long start, long end)
        {
            while (next < scratch.Count && scratch[next].End <= start) next++;
            for (var i = next; i < scratch.Count && scratch[i].Start < end; i++)
            {
                if (scratch[i].Start > start) Add(start, scratch[i].Start);
                start = Math.Max(start, scratch[i].End);
            }
            if (start < end) Add(start, end);
        }

        // VOLUME_BITMAP_BUFFER: first cluster, clusters from there to the end, one bit per cluster
        var buffer = new byte[16 + (1 << 20)];
        long at = 0, runStart = -1;
        while (at < clusters)
        {
            fixed (byte* b = buffer)
            {
                var from = at;
                if (!Native.DeviceIoControl(volume, Native.FSCTL_GET_VOLUME_BITMAP, &from, 8, b, (uint)buffer.Length, out _, IntPtr.Zero)
                    && Marshal.GetLastWin32Error() is not Native.ERROR_MORE_DATA and var error)
                    throw new Win32Exception(error);
                if (*(long*)b != at) throw new InvalidDataException("NTFS bitmap");
                var count = Math.Min(Math.Min(*(long*)(b + 8), clusters - at), (buffer.Length - 16) * 8L);
                if (count <= 0) throw new InvalidDataException("NTFS bitmap");
                for (long i = 0; i < count;)
                {
                    var bits = b[16 + i / 8];
                    var used = (bits >> (int)(i % 8) & 1) != 0;
                    if (used != runStart >= 0)
                    {
                        if (used) runStart = at + i;
                        else
                        {
                            AddWithoutScratch(runStart * size, (at + i) * size);
                            runStart = -1;
                        }
                    }
                    // Whole bytes without a change are skipped at once.
                    i += i % 8 == 0 && bits == (runStart >= 0 ? 0xFF : 0) ? 8 : 1;
                }
                at += count;
            }
        }
        if (runStart >= 0) AddWithoutScratch(runStart * size, clusters * size);
        if (clusters * size < volumeLength) Add(clusters * size, volumeLength); // the spare boot sector lies behind the clusters
        return new NtfsMap(data, zeros);
    }

    /// <summary>Where a file lies on the volume, in the order of its contents. Empty when it does not exist.</summary>
    internal static unsafe List<Range64> Runs(string path, long cluster)
    {
        var runs = new List<Range64>();
        using var file = Native.CreateFile(path, Native.FILE_READ_ATTRIBUTES, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE | Native.FILE_SHARE_DELETE,
            IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
        if (file.IsInvalid) return runs;
        // RETRIEVAL_POINTERS_BUFFER: DWORD count, (padding), first VCN, { next VCN, LCN }[]
        var buffer = new long[8192];
        long vcn = 0;
        fixed (long* b = buffer)
            while (true)
            {
                var done = Native.DeviceIoControl(file, Native.FSCTL_GET_RETRIEVAL_POINTERS, &vcn, 8, b, (uint)(buffer.Length * 8), out _, IntPtr.Zero);
                // The end of the file, or a tiny file stored in the directory itself
                if (!done && Marshal.GetLastWin32Error() != Native.ERROR_MORE_DATA) return runs;
                var count = *(int*)b;
                for (int i = 0; i < count; i++)
                {
                    long to = b[2 + 2 * i], lcn = b[3 + 2 * i];
                    if (lcn >= 0) runs.Add(new Range64(lcn * cluster, (lcn + to - vcn) * cluster));
                    vcn = to;
                }
                if (done || count == 0) return runs;
            }
    }

    /// <summary>The parts of a sorted list that lie within a range. Starts with a binary search: there can be millions.</summary>
    public static IEnumerable<Range64> Within(List<Range64> ranges, long start, long end)
    {
        int low = 0, high = ranges.Count;
        while (low < high)
        {
            var mid = (low + high) / 2;
            if (ranges[mid].End <= start) low = mid + 1;
            else high = mid;
        }
        for (; low < ranges.Count && ranges[low].Start < end; low++)
            yield return new Range64(Math.Max(start, ranges[low].Start), Math.Min(end, ranges[low].End));
    }

    /// <summary>Everything that has to be written: data and zeros, without overlaps.</summary>
    public IEnumerable<Range64> ToCopy(long start, long end)
    {
        Range64? open = null;
        foreach (var r in Within(Data, start, end).Concat(Within(Zeros, start, end)).OrderBy(r => r.Start))
        {
            if (open is { } o && r.Start <= o.End) open = o with { End = Math.Max(o.End, r.End) };
            else
            {
                if (open != null) yield return open.Value;
                open = r;
            }
        }
        if (open != null) yield return open.Value;
    }
}
