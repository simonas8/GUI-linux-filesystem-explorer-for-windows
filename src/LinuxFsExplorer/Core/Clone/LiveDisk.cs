using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;

namespace LinuxFsExplorer.Core.Clone;

/// <summary>
/// The disk Windows is running from, read-only and frozen at one moment: volumes in use are read from their
/// shadow copies and the rest from the disk itself. Space without data reads as zeros.
/// BitLocker volumes that are unlocked read decrypted, because shadow copies lie above the encryption.
/// </summary>
internal sealed class LiveDisk : IBlockDevice
{
    private sealed record Part(long Start, long End, HandleBlockDevice Device, NtfsMap? Map);

    private readonly HandleBlockDevice _disk;
    private readonly List<Part> _parts = new();
    private readonly List<string> _decrypted = new();
    private ShadowCopy? _shadows;
    private VolumeLock? _locks;

    public long Length => _disk.Length;
    public int SectorSize => _disk.SectorSize;
    public bool ReadOnly => true;
    public string Description => _disk.Description;
    /// <summary>Volumes that are encrypted on the disk, but not in what is read here ("C:").</summary>
    public IReadOnlyList<string> Decrypted => _decrypted;
    /// <summary>For the log.</summary>
    public string Details { get; private set; } = "";

    private LiveDisk(int disk) => _disk = HandleBlockDevice.OpenPhysicalDisk(disk, readOnly: true);

    /// <summary>Good enough to show the layout. Nothing is frozen yet.</summary>
    public static LiveDisk OpenForLayout(int disk)
    {
        var result = new LiveDisk(disk);
        try
        {
            foreach (var v in result.FindVolumes(disk).Where(v => v.Decrypted))
                result._parts.Add(new Part(v.Start, v.End, HandleBlockDevice.OpenVolume(v.Name.TrimEnd('\\'), v.Path), null));
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    /// <param name="force">Cut off programs from volumes that cannot have a shadow copy (FAT, exFAT).</param>
    public static LiveDisk OpenFrozen(int disk, bool force, CancellationToken ct)
    {
        var result = new LiveDisk(disk);
        try
        {
            result.Freeze(result.FindVolumes(disk), force, ct);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    /// <param name="Path">"C:\", or empty when it has no drive letter or folder.</param>
    /// <param name="Fs">As Windows reads it; empty when it cannot, for example while BitLocker has it locked.</param>
    private sealed record Volume(string Name, string Path, string Fs, long Start, long Length, bool Decrypted)
    {
        public long End => Start + Length;
        public bool CanShadow => Fs is "NTFS" or "ReFS";
    }

    private List<Volume> FindVolumes(int disk)
    {
        var list = new List<Volume>();
        foreach (var name in VolumeLock.Volumes())
        {
            var extents = VolumeLock.ExtentsOfVolume(name);
            if (extents.All(e => e.Disk != disk)) continue;
            if (extents.Count != 1) throw new NotSupportedException(Loc.T(CloneSource.DynamicDisk));
            var (_, start, length) = extents[0];
            var fs = VolumeLock.FileSystem(name);
            var encrypted = CloneSource.ReadAt(_disk, start, 512).AsSpan(3, 8).SequenceEqual("-FVE-FS-"u8);
            var v = new Volume(name, VolumeLock.MountPath(name), fs, start, length, encrypted && fs is "NTFS" or "ReFS");
            if (v.Decrypted) _decrypted.Add(v.Path.Length > 0 ? v.Path.TrimEnd('\\') : Loc.T("A volume on this disk"));
            list.Add(v);
        }
        return list.OrderBy(v => v.Start).ToList();
    }

    private void Freeze(List<Volume> volumes, bool force, CancellationToken ct)
    {
        _locks = new VolumeLock();
        var shadow = new List<Volume>();
        foreach (var v in volumes)
        {
            // Nobody misses a volume without a drive letter (recovery), so it can simply be locked. Those with one stay usable.
            // What is encrypted on the disk has to come from a shadow copy to be read decrypted.
            if (v.CanShadow && (v.Path.Length > 0 || v.Decrypted || !_locks.TryLock(v.Name))) shadow.Add(v);
            // FAT and exFAT have no shadow copies. The EFI partition is always in use, hardly ever changes, and has no letter.
            else if (!v.CanShadow && v.Path.Length > 0 && v.Fs.Length > 0) _locks.Lock(v.Name, force, ct);
        }
        if (shadow.Count == 0) return;

        _shadows = ShadowCopy.Create(shadow.Select(v => v.Name).ToList(), ct);
        Details = $"shadow copies of {string.Join(", ", shadow.Select(v => v.Path.Length > 0 ? v.Path : v.Name))}; programs asked: {_shadows.WithWriters}";
        foreach (var v in shadow)
        {
            ct.ThrowIfCancellationRequested();
            var path = _shadows.DeviceOf(v.Name);
            var device = HandleBlockDevice.OpenVolume(path, v.Path);
            NtfsMap? map = null;
            if (v.Fs == "NTFS")
                // Without it everything is copied, which is only slower.
                try { map = NtfsMap.Read(path, v.Length); }
                catch (Exception ex) when (ex is Win32Exception or InvalidDataException) { Details += $"; no map of {v.Path}: {ex.Message}"; }
            _parts.Add(new Part(v.Start, v.End, device, map));
            if (device.Length < v.Length) throw new NotSupportedException($"The shadow copy of {v.Path} is {v.Length - device.Length} bytes too short");
            if (map != null) Details += $"; {v.Path} {map.Data.Sum(r => r.Length) >> 20} of {v.Length >> 20} MB in {map.Data.Count} ranges";
        }
    }

    public void Read(long offset, Span<byte> buffer)
    {
        while (buffer.Length > 0)
        {
            var end = offset + buffer.Length;
            var part = _parts.Find(p => p.End > offset);
            int n;
            if (part == null || part.Start > offset)
            {
                n = (int)(Math.Min(end, part?.Start ?? end) - offset);
                _disk.Read(offset, buffer[..n]);
            }
            else
            {
                n = (int)(Math.Min(end, part.End) - offset);
                Read(part, offset - part.Start, buffer[..n]);
            }
            offset += n;
            buffer = buffer[n..];
        }
    }

    private static void Read(Part part, long offset, Span<byte> buffer)
    {
        try
        {
            if (part.Map == null)
            {
                part.Device.Read(offset, buffer);
                return;
            }
            buffer.Clear();
            foreach (var r in NtfsMap.Within(part.Map.Data, offset, offset + buffer.Length))
                part.Device.Read(r.Start, buffer[(int)(r.Start - offset)..(int)(r.End - offset)]);
            foreach (var r in NtfsMap.Within(part.Map.Zeros, offset, offset + buffer.Length))
                buffer[(int)(r.Start - offset)..(int)(r.End - offset)].Clear();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException(Loc.F("{0} could not be read from its shadow copy. Windows drops a shadow copy when the drive runs low on space or very much is written to it. Free some space, pause downloads and updates, and try again.",
                part.Device.Description) + " " + ex.Message, ex);
        }
    }

    /// <summary>The parts of a range that hold data.</summary>
    public IEnumerable<Range64> ToCopy(long start, long end)
    {
        foreach (var p in _parts.Where(p => p.End > start && p.Start < end))
        {
            if (p.Start > start) yield return new Range64(start, p.Start);
            var (from, to) = (Math.Max(start, p.Start), Math.Min(end, p.End));
            if (p.Map == null) yield return new Range64(from, to);
            else
                foreach (var r in p.Map.ToCopy(from - p.Start, to - p.Start))
                    yield return new Range64(r.Start + p.Start, r.End + p.Start);
            start = to;
        }
        if (start < end) yield return new Range64(start, end);
    }

    public void Write(long offset, ReadOnlySpan<byte> data) => throw new UnauthorizedAccessException("Device is read-only");
    public void Flush() { }

    public void Dispose()
    {
        foreach (var p in _parts) p.Device.Dispose();
        _parts.Clear();
        _shadows?.Dispose();
        _shadows = null;
        _locks?.Dispose();
        _disk.Dispose();
    }
}
