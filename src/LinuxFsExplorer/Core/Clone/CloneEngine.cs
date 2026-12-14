using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace LinuxFsExplorer.Core.Clone;

/// <summary>Exactly one of disk/image is set on each side. The plan holds the chosen sizes.</summary>
public sealed record CloneRequest(WinDisk? SourceDisk, string? SourceImage, WinDisk? TargetDisk, string? TargetImage, ClonePlan Plan)
{
    /// <summary>Take the drives from programs that have them open. Set after <see cref="VolumeBusyException"/>, when the user agrees.</summary>
    public bool Force { get; init; }

    /// <summary>For a target image only. Its volumes must keep their places: see <see cref="ClonePlan.KeepLayout"/>.</summary>
    public ImageCompression Compression { get; init; }
}

/// <param name="Fraction">0..1, or null while the duration is unknown.</param>
public sealed record CloneProgress(string Text, double? Fraction);

/// <param name="Warnings">The copy itself is complete and verified; these need the user's attention.</param>
/// <param name="CompressedSize">Size of the image file, when it is compressed.</param>
public sealed record CloneResult(IReadOnlyList<string> Warnings, long? CompressedSize = null);

/// <summary>
/// Copies a source to a target in one pass, each volume straight to its final position:
/// lock → clear the target's table → copy → read back and compare → expand → write the table.
/// The source is only ever opened read-only, and the target has no valid table until the end.
/// A compressed image is written from start to end instead, so nothing can be expanded in it.
/// </summary>
public sealed class CloneEngine
{
    private const int Chunk = 4 << 20;
    private const int HeadLength = 1 << 20;

    private delegate void Reader(long offset, Span<byte> dst);
    private sealed record Segment(Reader Read, long Target, long Length);

    private readonly CloneRequest _req;
    private readonly ClonePlan _plan;
    private readonly DeviceManager? _dm;
    private readonly IProgress<CloneProgress> _progress;
    private readonly CancellationToken _ct;
    private readonly List<string> _warnings = new();

    private CloneEngine(CloneRequest req, DeviceManager? dm, IProgress<CloneProgress> progress, CancellationToken ct)
        => (_req, _plan, _dm, _progress, _ct) = (req, req.Plan, dm, progress, ct);

    public static async Task<CloneResult> RunAsync(CloneRequest request, DeviceManager? dm, IProgress<CloneProgress> progress, CancellationToken ct)
    {
        try { return await Task.Run(() => new CloneEngine(request, dm, progress, ct).RunAsync(), ct); }
        finally { await Task.Run(ReturnMemory); }
    }

    /// <summary>
    /// Compressed images take hundreds of MB of buffers. Afterwards the app is idle, so without this the
    /// garbage collector would not run and the app would keep that memory until it is closed.
    /// </summary>
    internal static void ReturnMemory() => GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

    /// <summary>What was read how, for the self-test's log.</summary>
    internal static string? LiveDetails { get; private set; }

    /// <summary>For showing the layout only.</summary>
    internal static IBlockDevice OpenForLayout(WinDisk? disk, string? image, string? distro) =>
        disk is { IsProtected: true } ? LiveDisk.OpenForLayout(disk.Number)
        : disk != null ? HandleBlockDevice.OpenPhysicalDisk(disk.Number, true)
        : CompressedImage.OpenAny(image!, distro);

    private string PartFile => _req.TargetImage + ".part";

    private async Task<CloneResult> RunAsync()
    {
        _progress.Report(new CloneProgress(Loc.T("Preparing…"), null));
        CheckRequest();

        if (_req.Force) await ReleaseFromWslAsync();
        var live = _req.SourceDisk is { IsProtected: true };
        if (live) _progress.Report(new CloneProgress(Loc.T("Making a shadow copy of the Windows disk…"), null));
        using var sourceLock = _req.SourceDisk is { } sd && !live ? VolumeLock.Acquire(sd.Number, dismount: false, _req.Force, _ct) : null;
        using IBlockDevice source = live ? LiveDisk.OpenFrozen(_req.SourceDisk!.Number, _req.Force, _ct)
            : _req.SourceDisk != null ? HandleBlockDevice.OpenPhysicalDisk(_req.SourceDisk.Number, readOnly: true)
            : CompressedImage.OpenAny(_req.SourceImage!, _dm?.Distro);
        LiveDetails = (source as LiveDisk)?.Details;
        CheckSourceUnchanged(source);
        if (_req.Compression != ImageCompression.None) return await CompressAsync(source);

        using var targetLock = _req.TargetDisk is { } td ? VolumeLock.Acquire(td.Number, dismount: true, _req.Force, _ct) : null;
        var touched = _req.TargetImage != null; // whatever happens, do not leave a partial file behind
        try
        {
            byte[] head;
            using (var target = OpenNewTarget())
            {
                CheckTarget(target);
                touched = true;
                ClearTable(target);
                head = await CopyAndVerifyAsync(source, target);
                UpdateBootSectors(target);
                target.Flush();
            }
            ExtendNtfs();
            await ExpandAsync();
            _ct.ThrowIfCancellationRequested();
            _progress.Report(new CloneProgress(Loc.T("Writing the partition table…"), null));
            using (var target = ReopenTarget())
            {
                WriteTable(target, head);
                target.Flush();
                CheckResult(target);
            }
            if (_req.TargetImage != null) File.Move(PartFile, _req.TargetImage, overwrite: true);
        }
        catch when (touched)
        {
            Invalidate();
            throw;
        }
        targetLock?.Dispose();
        if (_req.TargetDisk != null)
        {
            // Let Windows see the new partitions.
            using var t = HandleBlockDevice.OpenPhysicalDisk(_req.TargetDisk.Number, readOnly: true);
            t.RescanPartitions();
        }
        return new CloneResult(_warnings);
    }

    /// <summary>
    /// WSL would otherwise keep showing the old contents under /mnt. Only with the user's consent:
    /// programs in WSL may be using the drive.
    /// </summary>
    private async Task ReleaseFromWslAsync()
    {
        foreach (var d in new[] { _req.SourceDisk, _req.TargetDisk })
            if (d is { IsProtected: false } && _dm != null)
                foreach (var letter in VolumeLock.DriveLetters(d.Number)) await _dm.ReleaseWindowsDriveAsync(letter);
    }

    // ---- checks ----------------------------------------------------------------------------

    private void CheckRequest()
    {
        if (!_plan.Fits) throw new InvalidOperationException(TooSmall());
        if (_req.Compression != ImageCompression.None
            && (_req.TargetImage == null || _plan.Volumes.Any(v => v.IsGrown || v.Shift != 0)))
            throw new InvalidOperationException("Only an image with unchanged volumes can be compressed");
        foreach (var d in new[] { _req.SourceDisk, _req.TargetDisk })
        {
            if (d == null) continue;
            // Disk numbers are reused when drives are unplugged: make sure this is still the one that was chosen.
            var now = DiskEnumerator.GetDisks().FirstOrDefault(x => x.Number == d.Number);
            if (now == null || now.Size != d.Size || now.FriendlyName != d.FriendlyName)
                throw new InvalidOperationException(Loc.F("Disk {0} is no longer the drive you selected. Nothing was written. Choose the drives again.", d.Number));
            if (now.IsProtected && d == _req.TargetDisk)
                throw new InvalidOperationException(Loc.T("This is the disk Windows is running from. It can be copied, but never overwritten."));
            if (now.IsProtected != d.IsProtected)
                throw new InvalidOperationException(Loc.F("Disk {0} is no longer the drive you selected. Nothing was written. Choose the drives again.", d.Number));
        }
        if (_req.SourceDisk != null && _req.SourceDisk.Number == _req.TargetDisk?.Number
            || _req.SourceImage != null && _req.TargetImage != null
            && string.Equals(Path.GetFullPath(_req.SourceImage), Path.GetFullPath(_req.TargetImage), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(Loc.T("The source and the target are the same."));
        if (_req.TargetDisk != null && _req.SourceImage != null && VolumeLock.DisksOfPath(_req.SourceImage).Contains(_req.TargetDisk.Number))
            throw new InvalidOperationException(Loc.T("The image is stored on the target disk, which would be erased."));
        if (_req.SourceDisk != null && _req.TargetImage != null && VolumeLock.DisksOfPath(_req.TargetImage).Contains(_req.SourceDisk.Number))
            throw new InvalidOperationException(Loc.T("The image cannot be saved on the disk that is being copied."));
    }

    private string TooSmall() => Loc.F("The target is too small: {0} needed, {1} available.",
        Format.Size(_plan.RequiredLength), Format.Size(_plan.TargetLength));

    private void CheckSourceUnchanged(IBlockDevice source)
    {
        var now = CloneSource.Read(source, GrowTools.Nothing);
        if (now.Kind != _plan.Source.Kind || now.Length != _plan.Source.Length
            || !now.Volumes.Select(v => (v.SourceOffset, v.Length)).SequenceEqual(_plan.Volumes.Select(v => (v.SourceOffset, v.Length))))
            throw new InvalidOperationException(Loc.T("The source has changed since it was selected. Nothing was written. Choose it again."));
    }

    private HandleBlockDevice OpenNewTarget()
    {
        if (_req.TargetDisk != null) return HandleBlockDevice.OpenPhysicalDisk(_req.TargetDisk.Number, readOnly: false);
        var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(PartFile))!).AvailableFreeSpace;
        if (free < _plan.TargetLength)
            throw new IOException(Loc.F("Not enough free space: {0} needed, {1} free.", Format.Size(_plan.TargetLength), Format.Size(free)));
        return HandleBlockDevice.CreateImage(PartFile, _plan.TargetLength);
    }

    private HandleBlockDevice ReopenTarget() => _req.TargetDisk != null
        ? HandleBlockDevice.OpenPhysicalDisk(_req.TargetDisk.Number, readOnly: false)
        : HandleBlockDevice.OpenImage(PartFile, readOnly: false);

    /// <summary>The limits once more, now against the opened device.</summary>
    private void CheckTarget(IBlockDevice target)
    {
        var wanted = _plan.Volumes.Select(v => v.NewLength).ToList();
        _plan.ToDisk = _req.TargetDisk != null;
        _plan.SetTarget(target.Length);
        if (!_plan.Fits || !wanted.SequenceEqual(_plan.Volumes.Select(v => v.NewLength)))
            throw new InvalidOperationException(TooSmall());
        if (_req.TargetDisk != null && _plan.Source.Kind != TableKind.Raw && target.SectorSize != _plan.Source.SectorSize)
            throw new NotSupportedException(Loc.F("The target uses {0}-byte sectors and the source {1}-byte sectors; a copy would not be readable.",
                target.SectorSize, _plan.Source.SectorSize));
    }

    private void CheckResult(IBlockDevice target)
    {
        var copy = CloneSource.Read(target, GrowTools.Nothing);
        if (copy.Kind != _plan.Source.Kind
            || HasTable
            && !copy.Volumes.Select(v => (v.Number, v.SourceOffset, v.Length)).SequenceEqual(_plan.Volumes.Select(v => (v.Number, v.NewOffset, v.NewLength))))
            throw new IOException(Loc.T("The partition table on the target does not read back correctly."));
    }

    // ---- compressed image ------------------------------------------------------------------

    private async Task<CloneResult> CompressAsync(IBlockDevice source)
    {
        var total = _plan.TargetLength;
        try
        {
            var meter = new Meter(_progress, "Copying and compressing: {0} of {1} · {2}/s · {3} written", total);
            var hashes = await CompressedImageWriter.WriteAsync(_req.Compression, PartFile, total, FinishedImage(source),
                _dm?.Distro, meter.Add, _ct);

            _progress.Report(new CloneProgress(Loc.T("Finishing writes…"), null));
            meter = new Meter(_progress, "Checking the copy: {0} of {1} · {2}/s", total);
            long at = 0;
            try
            {
                using var copy = new CompressedImage(PartFile, _req.Compression, _dm?.Distro);
                if (copy.Length != total) throw new InvalidDataException();
                var buffer = new byte[CompressedImageWriter.Piece];
                foreach (var hash in hashes)
                {
                    _ct.ThrowIfCancellationRequested();
                    var span = buffer.AsSpan(0, (int)Math.Min(buffer.Length, total - at));
                    copy.Read(at, span);
                    if (!SHA256.HashData(span).AsSpan().SequenceEqual(hash)) throw new InvalidDataException();
                    at += span.Length;
                    meter.Add(span.Length);
                }
                CheckResult(copy);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
            {
                throw new IOException(ImageDiffers(at), ex);
            }
            var size = new FileInfo(PartFile).Length;
            File.Move(PartFile, _req.TargetImage!, overwrite: true);
            return new CloneResult(_warnings, size);
        }
        catch
        {
            Invalidate();
            throw;
        }
    }

    /// <summary>The target as it has to look in the end, table included, readable piece by piece.</summary>
    private CompressedImageWriter.PieceReader FinishedImage(IBlockDevice source)
    {
        var head = CloneSource.ReadAt(source, 0, HeldBack);
        var segments = BuildSegments(source, skipEmpty: false);
        var records = new List<CloneTable.Patch>();
        if (HasTable)
            foreach (var p in CloneTable.Build(_plan))
            {
                if (p.Offset + p.Data.Length <= head.Length) p.Data.CopyTo(head, p.Offset);
                else records.Add(p);
            }
        records.Add(new CloneTable.Patch(0, head));

        return (offset, piece) =>
        {
            piece.Clear();
            foreach (var s in segments)
            {
                var (from, to) = (Math.Max(offset, s.Target), Math.Min(offset + piece.Length, s.Target + s.Length));
                if (from < to) s.Read(from - s.Target, piece[(int)(from - offset)..(int)(to - offset)]);
            }
            foreach (var r in records)
            {
                var (from, to) = (Math.Max(offset, r.Offset), Math.Min(offset + piece.Length, r.Offset + r.Data.Length));
                if (from < to) r.Data.AsSpan((int)(from - r.Offset), (int)(to - from)).CopyTo(piece[(int)(from - offset)..]);
            }
        };
    }

    private static string ImageDiffers(long at) =>
        Loc.F("The image does not read back as it was written (at {0}). The source was read without errors. The drive the image is on, its cable or this PC's memory may be faulty.", Format.Size(at));

    // ---- copy ------------------------------------------------------------------------------

    private bool HasTable => _plan.Source.Kind is TableKind.Mbr or TableKind.Gpt;
    /// <summary>The first sectors are kept in memory and written last (only when there is a table).</summary>
    private int HeldBack => HasTable ? (int)Math.Min(HeadLength, _plan.Source.FirstOffset) : 0;

    /// <summary>Removes the old table at the start and its backup at the end.</summary>
    private static void ClearTable(IBlockDevice target)
    {
        var zeros = new byte[Math.Min(HeadLength, target.Length / target.SectorSize * target.SectorSize)];
        target.Write(target.Length / target.SectorSize * target.SectorSize - zeros.Length, zeros);
        target.Write(0, zeros);
    }

    /// <param name="skipEmpty">Leave out what is known to hold no data, which can make very many segments.</param>
    private List<Segment> BuildSegments(IBlockDevice source, bool skipEmpty)
    {
        var list = new List<Segment>();
        void Copy(long from, long to, long length)
        {
            if (skipEmpty && source is LiveDisk live)
            {
                foreach (var r in live.ToCopy(from, from + length))
                    list.Add(new Segment((o, dst) => source.Read(r.Start + o, dst), to + r.Start - from, r.Length));
                return;
            }
            if (length > 0) list.Add(new Segment((o, dst) => source.Read(from + o, dst), to, length));
        }

        // Boot loaders often sit in front of the first partition.
        Copy(HeldBack, HeldBack, _plan.Source.FirstOffset - HeldBack);
        CloneVolume? prev = null;
        foreach (var v in _plan.Volumes)
        {
            if (prev != null)
            {
                var gap = Math.Min(v.NewOffset - prev.NewOffset - prev.NewLength, ClonePlan.KeptGap + ClonePlan.MiB);
                Copy(v.SourceOffset - gap, v.NewOffset - gap, gap);
            }
            if (v.IsGrown && v.Fat32 != null)
            {
                var view = new Fat32GrowView(source, v);
                list.Add(new Segment(view.Read, v.NewOffset, view.Length));
            }
            else Copy(v.SourceOffset, v.NewOffset, v.Length);
            prev = v;
        }
        return list;
    }

    private static IEnumerable<(Segment Seg, long Pos, int Count)> Chunks(List<Segment> segments)
    {
        foreach (var s in segments)
            for (long pos = 0; pos < s.Length; pos += Chunk)
                yield return (s, pos, (int)Math.Min(Chunk, s.Length - pos));
    }

    internal static Memory<byte> AlignedBuffer(int size = Chunk)
    {
        var a = GC.AllocateUninitializedArray<byte>(size + 4096, pinned: true);
        var address = System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(a, 0);
        return a.AsMemory((int)((4096 - address % 4096) % 4096), size);
    }

    /// <summary>Returns the held-back first sectors of the source.</summary>
    private async Task<byte[]> CopyAndVerifyAsync(IBlockDevice source, HandleBlockDevice target)
    {
        var head = CloneSource.ReadAt(source, 0, HeldBack);
        var segments = BuildSegments(source, skipEmpty: true);
        var total = segments.Sum(s => s.Length);
        var hashes = new List<byte[]>();
        var skipZeros = _req.TargetImage != null; // a new image already reads as zeros

        // One chunk is read and hashed while the previous one is written.
        var buffers = new[] { AlignedBuffer(), AlignedBuffer() };
        Task<byte[]> ReadChunk((Segment Seg, long Pos, int Count) c, Memory<byte> buf) => Task.Run(() =>
        {
            var span = buf.Span[..c.Count];
            c.Seg.Read(c.Pos, span);
            return SHA256.HashData(span);
        });

        var meter = new Meter(_progress, "Copying: {0} of {1} · {2}/s", total);
        using (var chunks = Chunks(segments).GetEnumerator())
        {
            var more = chunks.MoveNext();
            var current = chunks.Current;
            var reading = more ? ReadChunk(current, buffers[0]) : null;
            for (int b = 0; reading != null; b ^= 1)
            {
                var writing = current;
                hashes.Add(await reading);
                reading = null;
                if (chunks.MoveNext())
                {
                    current = chunks.Current;
                    reading = ReadChunk(current, buffers[b ^ 1]);
                }
                try
                {
                    _ct.ThrowIfCancellationRequested();
                    WriteChunk(target, writing.Seg.Target + writing.Pos, buffers[b].Span[..writing.Count], skipZeros);
                }
                catch
                {
                    // The source must not be closed under the read that is still running.
                    if (reading != null) try { await reading; } catch { }
                    throw;
                }
                meter.Add(writing.Count);
            }
        }
        _progress.Report(new CloneProgress(Loc.T("Finishing writes…"), null));
        target.Flush();

        meter = new Meter(_progress, "Checking the copy: {0} of {1} · {2}/s", total);
        var index = 0;
        foreach (var (seg, pos, count) in Chunks(segments))
        {
            _ct.ThrowIfCancellationRequested();
            var span = buffers[0].Span[..count];
            target.Read(seg.Target + pos, span);
            if (!SHA256.HashData(span).AsSpan().SequenceEqual(hashes[index++]))
            {
                throw new IOException(_req.TargetImage != null
                    ? ImageDiffers(seg.Target + pos)
                    : Loc.F("The copy differs from the source at {0}. The target drive may be faulty, or smaller than it claims.", Format.Size(seg.Target + pos)));
            }
            meter.Add(count);
        }
        return head;
    }

    private static void WriteChunk(IBlockDevice target, long offset, ReadOnlySpan<byte> data, bool skipZeros)
    {
        if (!skipZeros)
        {
            target.Write(offset, data);
            return;
        }
        const int block = 64 << 10;
        for (int i = 0; i < data.Length;)
        {
            bool IsZero(ReadOnlySpan<byte> d, int at) => d.Slice(at, Math.Min(block, d.Length - at)).IndexOfAnyExcept((byte)0) < 0;
            var start = i;
            var zero = IsZero(data, i);
            do i += block; while (i < data.Length && IsZero(data, i) == zero);
            i = Math.Min(i, data.Length);
            if (!zero) target.Write(offset + start, data[start..i]);
        }
    }

    /// <summary>FAT and NTFS boot sectors record where their partition starts; correct that for moved ones.</summary>
    private void UpdateBootSectors(IBlockDevice target)
    {
        var ss = _plan.Source.SectorSize;
        foreach (var v in _plan.Volumes)
        {
            if (v.Shift == 0 || v.Fs is not ("vfat" or "ntfs") || v.IsGrown && v.Fs != "ntfs") continue;
            var copies = new List<long> { 0 };
            if (v.Fat32 is { BackupBoot: > 0 } f && f.BackupBoot < f.Reserved) copies.Add(f.BackupBoot * (long)ss);
            if (v.Fs == "ntfs") copies.Add(v.Length - ss);
            foreach (var at in copies)
            {
                var sector = CloneSource.ReadAt(target, v.NewOffset + at, ss);
                var field = sector.AsSpan(28, 4);
                if (sector[510] != 0x55 || sector[511] != 0xAA || BinaryPrimitives.ReadUInt32LittleEndian(field) != v.SourceOffset / ss
                    || v.NewOffset / ss > uint.MaxValue) continue;
                BinaryPrimitives.WriteUInt32LittleEndian(field, (uint)(v.NewOffset / ss));
                target.Write(v.NewOffset + at, sector);
            }
        }
    }

    private void WriteTable(IBlockDevice target, byte[] head)
    {
        if (!HasTable) return;
        foreach (var p in CloneTable.Build(_plan))
        {
            if (p.Offset + p.Data.Length <= head.Length) p.Data.CopyTo(head, p.Offset);
            else target.Write(p.Offset, p.Data);
        }
        target.Flush();
        target.Write(0, head);
    }

    /// <summary>After a failure or cancel: make sure the half-finished copy cannot be mistaken for a good one.</summary>
    private void Invalidate()
    {
        try
        {
            if (_req.TargetImage != null) File.Delete(PartFile);
            else
            {
                using var t = ReopenTarget();
                ClearTable(t);
                t.Flush();
            }
        }
        catch { /* the drive may be gone */ }
    }

    // ---- expand ----------------------------------------------------------------------------

    /// <summary>Windows does this itself. One volume at a time, while the target has no table of its own yet.</summary>
    private void ExtendNtfs()
    {
        foreach (var v in _plan.Volumes.Where(v => v.IsGrown && v.Fs == "ntfs"))
        {
            _progress.Report(new CloneProgress(Loc.F("Expanding volume {0} ({1}) to {2}…", v.Number, v.Fs!, Format.Size(v.NewLength)), null));
            try { NtfsGrower.Extend(_req.TargetDisk!.Number, _plan.Source, v, HeldBack, _ct); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
            {
                _warnings.Add(Loc.F("Volume {0} was copied, but expanding its filesystem failed. The volume works and has its old size; Windows can extend it later in Disk Management.", v.Number) + "\n" + ex.Message);
            }
        }
    }

    private async Task ExpandAsync()
    {
        var grown = _plan.Volumes.Where(v => v.IsGrown && v.Fs != "ntfs").ToList();
        if (grown.Count == 0 || _dm == null) return;
        await _dm.WithRawDeviceAsync(ReopenTarget(), async nbd =>
        {
            try
            {
                foreach (var v in grown)
                {
                    _progress.Report(new CloneProgress(v.Fat32 != null
                        ? Loc.F("Checking volume {0} ({1})…", v.Number, v.Fs)
                        : Loc.F("Expanding volume {0} ({1}) to {2}…", v.Number, v.Fs, Format.Size(v.NewLength)), null));
                    var r = await Wsl.RunJobAsync(_dm.Distro, ExpandScript(v, nbd), _ct,
                        sid => _dm.Shell.RunAsync($"pkill -TERM -s {sid}; sleep 0.2; pkill -KILL -s {sid}; true"));
                    if (r.Ok) continue;
                    var detail = string.Join("\n", (r.Text + "\n" + r.Stderr).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).TakeLast(6));
                    _warnings.Add((v.Fat32 != null
                        ? Loc.F("Volume {0} was copied and expanded, but the filesystem check reported:", v.Number)
                        : Loc.F("Volume {0} was copied, but expanding its filesystem failed. Check it before using it:", v.Number)) + "\n" + detail);
                }
            }
            finally
            {
                // Nothing is left unless a script was cancelled half-way.
                await _dm.Shell.RunAsync($"""
                    for l in $(losetup -n -O NAME -j {nbd} 2>/dev/null); do
                      umount "$l" 2>/dev/null
                      losetup -d "$l"
                    done
                    sync
                    """);
            }
        });
    }

    /// <summary>
    /// Works on a loop device that covers exactly this partition, so the tools cannot reach anything
    /// else on the disk, and no partition table is needed yet.
    /// </summary>
    private static string ExpandScript(CloneVolume v, string nbd)
    {
        var work = v.Fs switch
        {
            "ext2" or "ext3" or "ext4" => """
                e2fsck -fy "$L"; [ $? -lt 4 ] || exit 1
                resize2fs "$L" || exit 1
                e2fsck -fn "$L"
                """,
            // A filesystem with the same ID may be mounted from elsewhere: btrfs would confuse the two.
            "btrfs" => """
                U=$(blkid -p -o value -s UUID "$L")
                [ -d "/sys/fs/btrfs/$U" ] && { echo "A btrfs volume with the same ID is mounted in WSL" >&2; exit 1; }
                btrfs device scan --forget 2>/dev/null
                mount -t btrfs -o noatime "$L" "$M" || exit 1
                btrfs filesystem resize max "$M"; rc=$?
                umount "$M" || exit 1
                btrfs device scan --forget "$L" 2>/dev/null
                [ $rc = 0 ] || exit 1
                btrfs check --readonly "$L"
                """,
            "xfs" => """
                mount -t xfs -o nouuid,noatime "$L" "$M" || exit 1
                xfs_growfs -d "$M"; rc=$?
                umount "$M" || exit 1
                [ $rc = 0 ] || exit 1
                xfs_repair -n "$L"
                """,
            "f2fs" => """
                fsck.f2fs -f "$L" || exit 1
                resize.f2fs "$L" || exit 1
                fsck.f2fs --dry-run "$L"
                """,
            "vfat" => """
                command -v fsck.vfat >/dev/null || exit 0
                out=$(fsck.vfat -n "$L" 2>&1); rc=$?
                echo "$out"
                [ $rc = 1 ] || exit $rc
                # A volume label missing from the boot sector is common on cards from handhelds, and harmless.
                ! echo "$out" | grep -vE '^fsck\.fat |^(Volume l|L)abel .* stored in (boot sector|root directory)|^ *Auto-(removing|copying) (volume )?label|^ *$|^Leaving filesystem unchanged|files, .* clusters$' | grep -q .
                """,
            _ => throw new InvalidOperationException("No way to expand " + v.Fs),
        };
        return $"""
            L=$(losetup -f --show -o {v.NewOffset} --sizelimit {v.NewLength} {nbd}) || exit 1
            M=$(mktemp -d /tmp/lfx/grow.XXXXXX)
            trap 'umount "$M" 2>/dev/null; losetup -d "$L"; rmdir "$M"' EXIT
            {work}
            """;
    }

    /// <summary>Turns byte counts into progress reports, a few per second.</summary>
    private sealed class Meter(IProgress<CloneProgress> progress, string format, long total)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private long _done;
        private TimeSpan _next;

        /// <param name="written">Fills {3} in the text, if it has one.</param>
        public void Add(int bytes, long written = 0)
        {
            _done += bytes;
            if (_clock.Elapsed < _next && _done < total) return;
            _next = _clock.Elapsed + TimeSpan.FromMilliseconds(250);
            var speed = (long)(_done / Math.Max(0.001, _clock.Elapsed.TotalSeconds));
            progress.Report(new CloneProgress(Loc.F(format, Format.Size(_done), Format.Size(total), Format.Size(speed), Format.Size(written)), (double)_done / total));
        }
    }
}
