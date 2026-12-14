using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LinuxFsExplorer.Core;

/// <summary>A Windows-side source of raw sectors that is served to WSL over NBD.</summary>
public interface IBlockDevice : IDisposable
{
    long Length { get; }
    int SectorSize { get; }
    bool ReadOnly { get; }
    string Description { get; }
    void Read(long offset, Span<byte> buffer);
    void Write(long offset, ReadOnlySpan<byte> data);
    void Flush();
}

/// <summary>A physical disk (\\.\PhysicalDriveN) or an image file, accessed through a Win32 handle.</summary>
public sealed class HandleBlockDevice : IBlockDevice
{
    private readonly SafeFileHandle _handle;
    private readonly bool _isFile;

    public long Length { get; }
    public int SectorSize { get; }
    public bool ReadOnly { get; }
    public string Description { get; }

    private HandleBlockDevice(SafeFileHandle h, long length, int sectorSize, bool ro, bool isFile, string description)
    {
        _handle = h;
        Length = length;
        SectorSize = sectorSize;
        ReadOnly = ro;
        _isFile = isFile;
        Description = description;
    }

    /// <summary>Opens \\.\PhysicalDriveN. Requires administrator rights.</summary>
    public static HandleBlockDevice OpenPhysicalDisk(int number, bool readOnly) =>
        OpenDevice($@"\\.\PhysicalDrive{number}", $"Disk {number}", readOnly);

    /// <summary>Opens a volume or a shadow copy of one, read-only. The path must not end in a backslash.</summary>
    public static unsafe HandleBlockDevice OpenVolume(string path, string description)
    {
        var volume = OpenDevice(path, description, readOnly: true);
        // Otherwise reading stops at the end of the filesystem, in front of the spare boot sector of NTFS.
        Native.DeviceIoControl(volume._handle, Native.FSCTL_ALLOW_EXTENDED_DASD_IO, null, 0, null, 0, out _, IntPtr.Zero);
        return volume;
    }

    private static unsafe HandleBlockDevice OpenDevice(string path, string description, bool readOnly)
    {
        var access = Native.GENERIC_READ | (readOnly ? 0 : Native.GENERIC_WRITE);
        var h = Native.CreateFile(path, access, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, IntPtr.Zero,
            Native.OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            h.Dispose();
            if (err == 5) throw new UnauthorizedAccessException(Loc.F("Access to {0} was denied. Run GUI Linux Filesystem Explorer for Windows as administrator.", path));
            throw new Win32Exception(err, Loc.F("Cannot open {0}", path));
        }

        long length;
        if (!Native.DeviceIoControl(h, Native.IOCTL_DISK_GET_LENGTH_INFO, null, 0, &length, sizeof(long), out _, IntPtr.Zero))
        {
            var err = Marshal.GetLastWin32Error();
            h.Dispose();
            throw new Win32Exception(err, Loc.F("Cannot query size of {0}", path));
        }

        int sector = 512;
        var geo = stackalloc byte[256];
        if (Native.DeviceIoControl(h, Native.IOCTL_DISK_GET_DRIVE_GEOMETRY_EX, null, 0, geo, 256, out _, IntPtr.Zero))
        {
            // DISK_GEOMETRY_EX: DISK_GEOMETRY { LARGE_INTEGER Cylinders; MEDIA_TYPE; DWORD TracksPerCylinder; DWORD SectorsPerTrack; DWORD BytesPerSector }
            var bps = *(uint*)(geo + 20);
            if (bps is 512 or 1024 or 2048 or 4096) sector = (int)bps;
        }

        return new HandleBlockDevice(h, length, sector, readOnly, false, description);
    }

    public static HandleBlockDevice OpenImage(string path, bool readOnly)
    {
        if (!readOnly && (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
            throw new IOException($"The image file is marked read-only:\n{path}\nMount it read-only, or clear the read-only attribute.");
        var h = File.OpenHandle(path, FileMode.Open, readOnly ? FileAccess.Read : FileAccess.ReadWrite,
            readOnly ? FileShare.ReadWrite : FileShare.Read);
        var len = RandomAccess.GetLength(h);
        var sector = path.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) ? 2048 : 512;
        if (len % sector != 0) sector = 512;
        return new HandleBlockDevice(h, len, sector, readOnly, true, Path.GetFileName(path));
    }

    /// <summary>Creates a new, zero-filled raw image (sparse where the drive supports it).</summary>
    public static unsafe HandleBlockDevice CreateImage(string path, long length)
    {
        var h = File.OpenHandle(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            Native.DeviceIoControl(h, Native.FSCTL_SET_SPARSE, null, 0, null, 0, out _, IntPtr.Zero); // not on FAT/exFAT
            RandomAccess.SetLength(h, length);
        }
        catch
        {
            h.Dispose();
            throw;
        }
        return new HandleBlockDevice(h, length, 512, false, true, Path.GetFileName(path));
    }

    /// <summary>Makes Windows re-read the partition table of a physical disk.</summary>
    public unsafe void RescanPartitions()
    {
        if (!_isFile) Native.DeviceIoControl(_handle, Native.IOCTL_DISK_UPDATE_PROPERTIES, null, 0, null, 0, out _, IntPtr.Zero);
    }

    /// <summary>
    /// Windows takes a disk offline when it has the same ID as another one, such as an earlier copy of the same source.
    /// Then no volume on it appears.
    /// </summary>
    public unsafe void BringOnline()
    {
        // SET_DISK_ATTRIBUTES { DWORD Version; BOOLEAN Persist (+ 3 reserved); DWORDLONG Attributes, AttributesMask; DWORD Reserved[4] }
        var set = stackalloc byte[40];
        new Span<byte>(set, 40).Clear();
        *(int*)set = 40;
        *(long*)(set + 16) = 1; // DISK_ATTRIBUTE_OFFLINE
        if (!_isFile) Native.DeviceIoControl(_handle, Native.IOCTL_DISK_SET_DISK_ATTRIBUTES, set, 40, null, 0, out _, IntPtr.Zero);
    }

    public void Read(long offset, Span<byte> buffer)
    {
        int done = 0;
        while (done < buffer.Length)
        {
            var n = RandomAccess.Read(_handle, buffer[done..], offset + done);
            if (n <= 0)
            {
                if (_isFile)
                {
                    buffer[done..].Clear(); // tail of an image that is not a whole number of sectors
                    return;
                }
                throw new IOException($"Short read at offset {offset + done}");
            }
            done += n;
        }
    }

    public void Write(long offset, ReadOnlySpan<byte> data)
    {
        if (ReadOnly) throw new UnauthorizedAccessException("Device is read-only");
        RandomAccess.Write(_handle, data, offset);
    }

    public void Flush()
    {
        if (!ReadOnly) Native.FlushFileBuffers(_handle);
    }

    public void Dispose() => _handle.Dispose();
}
