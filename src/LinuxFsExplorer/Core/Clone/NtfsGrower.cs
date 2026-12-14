using System;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace LinuxFsExplorer.Core.Clone;

/// <summary>
/// Lets Windows extend an NTFS filesystem on the target disk. For that the volume has to be visible to
/// Windows, so it gets a temporary partition table with nothing but this volume in it and with a new ID:
/// with the final table, Windows would keep the disk offline because it has the same ID as the source.
/// </summary>
internal static unsafe class NtfsGrower
{
    /// <summary>The volume must already have its full size reserved on the disk. Leaves the disk without a table.</summary>
    /// <param name="head">How many bytes at the start may be overwritten.</param>
    public static void Extend(int disk, CloneSource source, CloneVolume v, int head, CancellationToken ct)
    {
        int ss = source.SectorSize;
        using var target = HandleBlockDevice.OpenPhysicalDisk(disk, readOnly: false);
        var gpt = source.Kind == TableKind.Gpt;
        try
        {
            if (gpt) WriteGpt(target, ss, source.GptEntries.Length / 128, v);
            else WriteMbr(target, ss, v);
            target.Flush();
            target.RescanPartitions();
            target.BringOnline(); // only now: its ID is no longer that of another disk

            using var volume = Open(disk, v, ct);
            var sectors = v.NewLength / ss;
            if (!Native.DeviceIoControl(volume, Native.FSCTL_EXTEND_VOLUME, &sectors, 8, null, 0, out _, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            Native.FlushFileBuffers(volume);
            var info = stackalloc byte[128];
            if (!Native.DeviceIoControl(volume, Native.FSCTL_GET_NTFS_VOLUME_DATA, null, 0, info, 128, out _, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            long clusters = *(long*)(info + 16), size = *(uint*)(info + 44);
            // The last cluster may be lost to the spare boot sector, and another one to rounding.
            if (clusters * size < v.NewLength - 2 * size) throw new IOException($"{clusters * size} < {v.NewLength}");

            // A Windows that was shut down with "fast startup" would resume with its memory of the smaller filesystem.
            var hibernation = NtfsMap.Runs(PathOf(disk) + @"\hiberfil.sys", size);

            // Nothing may still be in memory when the volume disappears.
            var clock = Stopwatch.StartNew();
            while (!Native.DeviceIoControl(volume, Native.FSCTL_LOCK_VOLUME, null, 0, null, 0, out _, IntPtr.Zero)
                   && clock.Elapsed.TotalSeconds < 10)
                Thread.Sleep(200);
            if (!Native.DeviceIoControl(volume, Native.FSCTL_DISMOUNT_VOLUME, null, 0, null, 0, out _, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (hibernation.Count > 0) RandomAccess.Write(volume, new byte[4096], hibernation[0].Start);
            Native.FlushFileBuffers(volume);
        }
        finally
        {
            target.Write(0, new byte[head]);
            if (gpt) target.Write(target.Length / ss * ss - source.TailReserve, new byte[source.TailReserve]);
            target.Flush();
            target.RescanPartitions();
        }
    }

    // By its place on the disk: this works before (and without) Windows giving it a name or letter.
    private static string PathOf(int disk) => $@"\\?\GLOBALROOT\Device\Harddisk{disk}\Partition1";

    /// <summary>The only partition of the disk, checked to be the expected one.</summary>
    private static SafeFileHandle Open(int disk, CloneVolume v, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var h = Native.CreateFile(PathOf(disk), Native.GENERIC_READ | Native.GENERIC_WRITE, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE,
                IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
            var error = Marshal.GetLastWin32Error();
            if (!h.IsInvalid)
            {
                if (VolumeLock.Extents(h) is [var (d, start, length)] && d == disk && start == v.NewOffset && length == v.NewLength) return h;
                error = 2;
            }
            h.Dispose();
            if (clock.Elapsed.TotalSeconds > 30) throw new Win32Exception(error);
            Thread.Sleep(300);
        }
    }

    private static void WriteMbr(HandleBlockDevice target, int ss, CloneVolume v)
    {
        var mbr = new byte[ss];
        Random.Shared.NextBytes(mbr.AsSpan(440, 4));
        var e = mbr.AsSpan(0x1BE, 16);
        ReadOnlySpan<byte> useLba = stackalloc byte[] { 0xFE, 0xFF, 0xFF };
        useLba.CopyTo(e[1..]);
        e[4] = 0x07;
        useLba.CopyTo(e[5..]);
        BinaryPrimitives.WriteUInt32LittleEndian(e[8..], checked((uint)(v.NewOffset / ss)));
        BinaryPrimitives.WriteUInt32LittleEndian(e[12..], checked((uint)(v.NewLength / ss)));
        mbr[510] = 0x55;
        mbr[511] = 0xAA;
        target.Write(0, mbr);
    }

    private static void WriteGpt(HandleBlockDevice target, int ss, int count, CloneVolume v)
    {
        var total = target.Length / ss;
        var entries = new byte[CloneSource.RoundUp(count * 128, ss)];
        new Guid("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7").TryWriteBytes(entries);
        Guid.NewGuid().TryWriteBytes(entries.AsSpan(16));
        BinaryPrimitives.WriteInt64LittleEndian(entries.AsSpan(32), v.NewOffset / ss);
        BinaryPrimitives.WriteInt64LittleEndian(entries.AsSpan(40), (v.NewOffset + v.NewLength) / ss - 1);
        BinaryPrimitives.WriteUInt64LittleEndian(entries.AsSpan(48), 3UL << 62); // hidden, no drive letter
        var entrySectors = entries.Length / ss;
        var id = Guid.NewGuid();

        byte[] Header(long self, long other, long entriesAt)
        {
            var h = new byte[ss];
            "EFI PART"u8.CopyTo(h);
            BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(8), 0x00010000);
            BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(12), 92);
            BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(24), self);
            BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(32), other);
            BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(40), 2 + entrySectors);
            BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(48), total - 2 - entrySectors);
            id.TryWriteBytes(h.AsSpan(56));
            BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(72), entriesAt);
            BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(80), count);
            BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(84), 128);
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(88), Crc32.Compute(entries.AsSpan(0, count * 128)));
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(16), Crc32.Compute(h.AsSpan(0, 92)));
            return h;
        }

        var mbr = new byte[ss];
        mbr[0x1BE + 2] = 2;
        mbr[0x1BE + 4] = 0xEE;
        mbr.AsSpan(0x1BE + 5, 3).Fill(0xFF);
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(0x1BE + 8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(0x1BE + 12), (uint)Math.Min(total - 1, uint.MaxValue));
        mbr[510] = 0x55;
        mbr[511] = 0xAA;
        target.Write((total - 1 - entrySectors) * ss, entries);
        target.Write((total - 1) * ss, Header(total - 1, 1, total - 1 - entrySectors));
        target.Write(2 * ss, entries);
        target.Write(ss, Header(1, total - 1, 2));
        target.Write(0, mbr);
    }
}
