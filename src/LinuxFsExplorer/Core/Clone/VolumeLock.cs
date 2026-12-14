using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace LinuxFsExplorer.Core.Clone;

/// <summary>
/// Holds exclusive locks on every Windows volume of a physical disk, so nothing changes while it is
/// copied, and Windows permits raw writes to it. Released on dispose.
/// </summary>
internal sealed class VolumeLock : IDisposable
{
    private readonly List<SafeFileHandle> _handles = new();

    /// <param name="disk">Physical disk number.</param>
    /// <param name="dismount">Also dismount the volumes, because their contents are about to be replaced.</param>
    /// <param name="force">Cut off whatever still has a volume open instead of failing with <see cref="VolumeBusyException"/>.</param>
    public static VolumeLock Acquire(int disk, bool dismount, bool force, CancellationToken ct)
    {
        var result = new VolumeLock();
        try
        {
            foreach (var volume in Volumes().Where(v => DisksOfVolume(v).Contains(disk)))
            {
                if (force) ForceDismount(volume);
                result.LockVolume(volume, dismount || force, ct);
            }
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    /// <summary>One more volume, only to keep it unchanged.</summary>
    public void Lock(string volume, bool force, CancellationToken ct)
    {
        if (force) ForceDismount(volume);
        LockVolume(volume, force, ct);
    }

    /// <summary>The same, if nothing is using it at this moment.</summary>
    public unsafe bool TryLock(string volume)
    {
        var h = Open(volume, Native.GENERIC_READ);
        if (!h.IsInvalid && Native.DeviceIoControl(h, Native.FSCTL_LOCK_VOLUME, null, 0, null, 0, out _, IntPtr.Zero))
        {
            _handles.Add(h);
            return true;
        }
        h.Dispose();
        return false;
    }

    /// <summary>
    /// Invalidates every open handle. The volume mounts afresh on the next access, so it has to be
    /// locked through a new handle.
    /// </summary>
    private static unsafe void ForceDismount(string volume)
    {
        using var h = Open(volume, Native.GENERIC_READ | Native.GENERIC_WRITE);
        if (h.IsInvalid || !Native.DeviceIoControl(h, Native.FSCTL_DISMOUNT_VOLUME, null, 0, null, 0, out _, IntPtr.Zero))
            throw InUse(volume);
    }

    private unsafe void LockVolume(string volume, bool dismount, CancellationToken ct)
    {
        var h = Open(volume, Native.GENERIC_READ | (dismount ? Native.GENERIC_WRITE : 0));
        if (h.IsInvalid)
        {
            var error = InUse(volume);
            h.Dispose();
            throw error;
        }
        _handles.Add(h);
        var clock = Stopwatch.StartNew();
        while (!Native.DeviceIoControl(h, Native.FSCTL_LOCK_VOLUME, null, 0, null, 0, out _, IntPtr.Zero))
        {
            if (clock.Elapsed.TotalSeconds > 4) throw InUse(volume);
            ct.ThrowIfCancellationRequested();
            Thread.Sleep(200);
        }
        if (dismount && !Native.DeviceIoControl(h, Native.FSCTL_DISMOUNT_VOLUME, null, 0, null, 0, out _, IntPtr.Zero))
            throw InUse(volume);
    }

    private static VolumeBusyException InUse(string volume)
    {
        var cause = new Win32Exception(Marshal.GetLastWin32Error());
        var path = MountPath(volume);
        return new VolumeBusyException(Loc.F("{0} is in use by Windows or another program.",
            path.Length > 0 ? path : Loc.T("A volume on this disk")), cause);
    }

    /// <summary>"C:\\", or empty without a drive letter or folder.</summary>
    internal static unsafe string MountPath(string volume)
    {
        var buf = stackalloc char[1024];
        return Native.GetVolumePathNamesForVolumeName(volume, buf, 1024, out _) ? new string(buf) : "";
    }

    /// <summary>"NTFS", "FAT32", ...; empty when Windows cannot read the volume.</summary>
    internal static unsafe string FileSystem(string volume)
    {
        var name = stackalloc char[64];
        return Native.GetVolumeInformation(volume, null, 0, null, null, null, name, 64) ? new string(name) : "";
    }

    /// <summary>Drive letters of the volumes on a physical disk.</summary>
    public static List<char> DriveLetters(int disk) =>
        Volumes().Where(v => DisksOfVolume(v).Contains(disk)).Select(MountPath)
            .Where(p => p.Length >= 2 && p[1] == ':').Select(p => char.ToUpperInvariant(p[0])).ToList();

    /// <summary>The physical disks that hold a file or folder; empty for network paths and the like.</summary>
    public static unsafe IReadOnlyList<int> DisksOfPath(string path)
    {
        const int size = 1024;
        var mount = stackalloc char[size];
        var volume = stackalloc char[size];
        if (!Native.GetVolumePathName(Path.GetFullPath(path), mount, size)) return Array.Empty<int>();
        if (!Native.GetVolumeNameForVolumeMountPoint(new string(mount), volume, size)) return Array.Empty<int>();
        return DisksOfVolume(new string(volume));
    }

    /// <summary>Names like \\?\Volume{...}\ of every volume in the PC.</summary>
    internal static unsafe List<string> Volumes()
    {
        var list = new List<string>();
        var buf = stackalloc char[260];
        var find = Native.FindFirstVolume(buf, 260);
        if (find == new IntPtr(-1)) return list;
        do list.Add(new string(buf));
        while (Native.FindNextVolume(find, buf, 260));
        Native.FindVolumeClose(find);
        return list;
    }

    private static SafeFileHandle Open(string volume, uint access) =>
        Native.CreateFile(volume.TrimEnd('\\'), access, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, IntPtr.Zero,
            Native.OPEN_EXISTING, 0, IntPtr.Zero);

    private static List<int> DisksOfVolume(string volume) => ExtentsOfVolume(volume).Select(e => e.Disk).ToList();

    /// <summary>Where a volume lies. More than one entry means it is put together from several places.</summary>
    internal static List<(int Disk, long Start, long Length)> ExtentsOfVolume(string volume)
    {
        using var h = Open(volume, 0);
        return h.IsInvalid ? new() : Extents(h);
    }

    internal static unsafe List<(int Disk, long Start, long Length)> Extents(SafeFileHandle h)
    {
        var extents = new List<(int, long, long)>();
        // VOLUME_DISK_EXTENTS { DWORD Count; (padding) DISK_EXTENT { DWORD Disk; (padding) LONGLONG Start, Length }[] }
        const int size = 8 + 24 * 64;
        var buf = stackalloc byte[size];
        if (!Native.DeviceIoControl(h, Native.IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, null, 0, buf, size, out _, IntPtr.Zero)) return extents;
        var count = Math.Min(*(int*)buf, 64);
        for (int i = 0; i < count; i++)
        {
            var e = buf + 8 + 24 * i;
            extents.Add((*(int*)e, *(long*)(e + 8), *(long*)(e + 16)));
        }
        return extents;
    }

    public void Dispose()
    {
        foreach (var h in _handles) h.Dispose(); // closing the handle releases the lock
        _handles.Clear();
    }
}
