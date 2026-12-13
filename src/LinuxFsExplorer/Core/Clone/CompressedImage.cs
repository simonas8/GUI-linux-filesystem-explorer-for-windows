using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace LinuxFsExplorer.Core.Clone;

/// <summary>
/// A compressed image as a read-only device. Only works for files made of independent pieces with an index:
/// those written by <see cref="CompressedImageWriter"/>, and similar ones (zstd's seekable format, xz with blocks).
/// </summary>
internal sealed class CompressedImage : IBlockDevice
{
    private const int MaxPiece = 64 << 20;
    private const int FileBlock = 4096;
    private const FileOptions NoBuffering = (FileOptions)0x20000000;
    private static readonly byte[] XzMagic = { 0xFD, 0x37, 0x7A, 0x58, 0x5A, 0 };

    private readonly SafeFileHandle _file;
    private readonly ImageCompression _kind;
    private readonly string? _distro;
    // Piece i holds the image from _raw[i] to _raw[i + 1], and lies in the file from _at[i] to _at[i + 1].
    private long[] _raw = { 0 }, _at = { 0 };
    private byte[] _xzHeader = Array.Empty<byte>();
    private long[] _xzUnpadded = Array.Empty<long>();

    private readonly object _lock = new();
    private readonly Dictionary<int, Task<byte[]>> _cache = new();
    private readonly List<int> _recent = new(); // the keys of _cache, least recently used first
    private readonly int _ahead, _batch, _fileBuffer;
    private int _last = -2;
    // Reused, because the garbage collector is slow to return large blocks.
    private readonly ConcurrentBag<byte[]> _freePieces = new();
    private readonly ConcurrentBag<Memory<byte>> _freeBuffers = new();
    private readonly ConcurrentBag<ZstdSharp.Decompressor> _zstd = new();

    public long Length => _raw[^1];
    public int SectorSize => 512;
    public bool ReadOnly => true;
    public string Description { get; }
    private int Count => _raw.Length - 1;

    /// <summary>
    /// Opens a raw or compressed image for reading. A compressed image is recognised by its name or, when
    /// it was renamed, by its contents, so that it is never mistaken for raw sectors.
    /// </summary>
    public static IBlockDevice OpenAny(string path, string? distro)
    {
        var kind = ImageCompressionInfo.FromName(path);
        if (kind != ImageCompression.None) return new CompressedImage(path, kind, distro);
        kind = Sniff(path);
        if (kind != ImageCompression.None)
            try { return new CompressedImage(path, kind, distro); }
            catch (NotSupportedException) { /* raw sectors that happen to start like this */ }
        return HandleBlockDevice.OpenImage(path, readOnly: true);
    }

    private static ImageCompression Sniff(string path)
    {
        using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Span<byte> b = stackalloc byte[6];
        if (RandomAccess.Read(h, b, 0) < b.Length) return ImageCompression.None;
        return b.StartsWith(new byte[] { 0x28, 0xB5, 0x2F, 0xFD }) ? ImageCompression.Zstd
            : b.StartsWith(new byte[] { 0x1F, 0x8B, 8 }) ? ImageCompression.Gzip
            : b.SequenceEqual(XzMagic) ? ImageCompression.Xz : ImageCompression.None;
    }

    public CompressedImage(string path, ImageCompression kind, string? distro)
    {
        (_kind, _distro, Description) = (kind, distro, Path.GetFileName(path));
        // Every xz call starts a process in WSL, so it gets several pieces at a time.
        (_ahead, _batch) = kind == ImageCompression.Xz ? (12, 6) : (Math.Clamp(Environment.ProcessorCount, 2, 12), 1);
        _file = Open(path);
        try
        {
            var size = RandomAccess.GetLength(_file);
            var ok = kind switch
            {
                ImageCompression.Zstd => ReadZstdIndex(size),
                ImageCompression.Gzip => ReadGzipIndex(size),
                _ => ReadXzIndex(size),
            };
            long most = 0;
            for (int i = 0; ok && i < Count; i++)
            {
                ok = _raw[i + 1] - _raw[i] is > 0 and <= MaxPiece && _at[i + 1] - _at[i] is > 0 and <= 2 * MaxPiece;
                most = Math.Max(most, _at[Math.Min(i + _batch, Count)] - _at[i]);
            }
            if (!ok || Count == 0)
                throw new NotSupportedException(Loc.T("This compressed image is incomplete or was not made by this app. Decompress it first, for example with 7-Zip."));
            if (kind == ImageCompression.Xz && distro == null) throw new InvalidOperationException(Loc.T("xz needs WSL."));
            _fileBuffer = (int)CloneSource.RoundUp(most + FileBlock, FileBlock);
        }
        catch
        {
            _file.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Reads from the drive itself, not from Windows' copy in memory: checking a new image that way would prove
    /// little, and a memory error in that copy would make a good image look damaged.
    /// </summary>
    private static SafeFileHandle Open(string path)
    {
        try { return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, NoBuffering); }
        catch (IOException) { /* some network drives cannot do this; a file in use fails again below */ }
        return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private ReadOnlyMemory<byte> ReadFile(long offset, long count) =>
        ReadFile(offset, count, CloneEngine.AlignedBuffer((int)CloneSource.RoundUp(count + FileBlock, FileBlock)));

    /// <summary>Reads whole 4 KB blocks into aligned memory, as uncached access demands.</summary>
    private ReadOnlyMemory<byte> ReadFile(long offset, long count, Memory<byte> buffer)
    {
        var start = offset / FileBlock * FileBlock;
        var wanted = (int)(offset - start + count);
        buffer = buffer[..(int)CloneSource.RoundUp(wanted, FileBlock)];
        for (int done = 0; done < wanted;)
        {
            var n = RandomAccess.Read(_file, buffer.Span[done..], start + done);
            if (n <= 0) throw new EndOfStreamException();
            done += n;
        }
        return buffer[(int)(offset - start)..wanted];
    }

    // ---- indexes: these return false when there is none ---------------------------------------

    private void SetPieces(int count, Func<int, (long Compressed, long Raw)> sizes, long start)
    {
        (_raw, _at) = (new long[count + 1], new long[count + 1]);
        _at[0] = start;
        for (int i = 0; i < count; i++)
        {
            var (c, r) = sizes(i);
            (_at[i + 1], _raw[i + 1]) = (_at[i] + c, _raw[i] + r);
        }
    }

    private bool ReadZstdIndex(long size)
    {
        if (size < 17) return false;
        var foot = ReadFile(size - 9, 9).Span;
        if (BinaryPrimitives.ReadUInt32LittleEndian(foot[5..]) != CompressedImageWriter.SeekableMagic) return false;
        var count = BinaryPrimitives.ReadUInt32LittleEndian(foot);
        var entry = (foot[4] & 0x80) != 0 ? 12 : 8; // with or without checksums
        var table = 8 + count * (long)entry + 9;
        if (count > 1 << 27 || table > size || table > 1 << 30) return false;
        var b = ReadFile(size - table, table);
        if (BinaryPrimitives.ReadUInt32LittleEndian(b.Span) != CompressedImageWriter.SkippableMagic
            || BinaryPrimitives.ReadUInt32LittleEndian(b.Span[4..]) != table - 8) return false;
        SetPieces((int)count, i => (BinaryPrimitives.ReadUInt32LittleEndian(b.Span[(8 + i * entry)..]),
            BinaryPrimitives.ReadUInt32LittleEndian(b.Span[(12 + i * entry)..])), 0);
        return _at[^1] == size - table;
    }

    private bool ReadGzipIndex(long size)
    {
        const int overhead = CompressedImageWriter.GzipOverhead, foot = overhead + CompressedImageWriter.GzipLocator;
        if (size < foot) return false;
        var loc = ReadFile(size - foot, foot).Span.Slice(16, CompressedImageWriter.GzipLocator);
        if (!loc.StartsWith(CompressedImageWriter.GzipMagic)) return false;
        var index = BinaryPrimitives.ReadInt64LittleEndian(loc[8..]);
        var length = BinaryPrimitives.ReadInt64LittleEndian(loc[16..]);
        var piece = BinaryPrimitives.ReadInt32LittleEndian(loc[24..]);
        var count = BinaryPrimitives.ReadInt32LittleEndian(loc[28..]);
        var crc = BinaryPrimitives.ReadUInt32LittleEndian(loc[32..]);
        if (index <= 0 || index >= size - foot || size - foot - index > 1 << 30 || piece <= 0 || count <= 0
            || length <= (count - 1L) * piece || length > (long)count * piece) return false;
        var entries = new List<byte>();
        var b = ReadFile(index, size - foot - index).Span;
        while (b.Length >= overhead)
        {
            var n = BinaryPrimitives.ReadUInt16LittleEndian(b[14..]);
            if (b[0] != 0x1F || b[1] != 0x8B || b[3] != 4 || b.Length < overhead + n) return false;
            entries.AddRange(b.Slice(16, n));
            b = b[(overhead + n)..];
        }
        var e = entries.ToArray();
        if (b.Length != 0 || e.Length != count * 4L || Crc32.Compute(e) != crc) return false;
        SetPieces(count, i => (BinaryPrimitives.ReadUInt32LittleEndian(e.AsSpan(i * 4)), Math.Min(piece, length - (long)i * piece)), 0);
        return _at[^1] == index;
    }

    /// <summary>xz keeps an index of its blocks at the end of the file.</summary>
    private bool ReadXzIndex(long size)
    {
        if (size < 32 || size % 4 != 0) return false;
        _xzHeader = ReadFile(0, 12).ToArray();
        var foot = ReadFile(size - 12, 12).Span;
        if (!_xzHeader.AsSpan(0, 6).SequenceEqual(XzMagic) || foot[10] != 'Y' || foot[11] != 'Z' || !foot.Slice(8, 2).SequenceEqual(_xzHeader.AsSpan(6, 2))
            || Crc32.Compute(foot.Slice(4, 6)) != BinaryPrimitives.ReadUInt32LittleEndian(foot)) return false;
        var indexSize = (BinaryPrimitives.ReadUInt32LittleEndian(foot[4..]) + 1L) * 4;
        if (indexSize < 8 || indexSize > size - 24 || indexSize > 1 << 30) return false;
        var b = ReadFile(size - 12 - indexSize, indexSize).ToArray();
        if (b[0] != 0 || Crc32.Compute(b.AsSpan(0, b.Length - 4)) != BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(b.Length - 4))) return false;
        var at = 1;
        long Number()
        {
            long v = 0;
            for (int shift = 0; shift < 63 && at < b.Length; shift += 7)
            {
                var x = b[at++];
                v |= (long)(x & 0x7F) << shift;
                if (x < 0x80) return v;
            }
            return 0; // not a valid number; a size of 0 is refused
        }
        var count = Number();
        if (count <= 0 || count * 2 > b.Length) return false;
        _xzUnpadded = new long[count];
        var raw = new long[count];
        for (int i = 0; i < count; i++) (_xzUnpadded[i], raw[i]) = (Number(), Number());
        SetPieces((int)count, i => (CloneSource.RoundUp(_xzUnpadded[i], 4), raw[i]), 12);
        return _at[^1] == size - 12 - indexSize; // not so when several xz files were joined
    }

    // ---- reading ------------------------------------------------------------------------------

    public void Read(long offset, Span<byte> buffer)
    {
        lock (_lock)
        {
            while (buffer.Length > 0)
            {
                if (offset >= Length)
                {
                    buffer.Clear(); // like the tail of a raw image that is not a whole number of sectors
                    return;
                }
                var i = Array.BinarySearch(_raw, offset);
                if (i < 0) i = ~i - 1;
                var n = (int)Math.Min(buffer.Length, _raw[i + 1] - offset);
                GetPiece(i).AsSpan((int)(offset - _raw[i]), n).CopyTo(buffer);
                buffer = buffer[n..];
                offset += n;
            }
        }
    }

    private byte[] GetPiece(int i)
    {
        var sequential = i == _last + 1;
        if (!_cache.ContainsKey(i)) Start(i, sequential ? _batch : 1);
        if (sequential)
        {
            // Keep the next pieces coming, a whole batch at a time.
            var next = i + 1;
            while (next < Count && next <= i + _ahead && _cache.ContainsKey(next)) next++;
            for (; next < Count && next + _batch - 1 <= i + _ahead; next += _batch) Start(next, _batch);
        }
        _last = i;
        Touch(i);
        while (_recent.Count > _ahead + _batch + 2)
        {
            if (_cache.Remove(_recent[0], out var old) && old.IsCompletedSuccessfully) _freePieces.Add(old.Result);
            _recent.RemoveAt(0);
        }
        try { return _cache[i].GetAwaiter().GetResult(); }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or ZstdSharp.ZstdException)
        {
            throw new InvalidDataException(Loc.F("The compressed image is damaged at {0}, or this PC's memory is faulty. Try again before giving up on the image.", Format.Size(_raw[i])), ex);
        }
    }

    private void Touch(int i)
    {
        _recent.Remove(i);
        _recent.Add(i);
    }

    /// <summary>Starts unpacking pieces in the background, except those already there.</summary>
    private void Start(int first, int count)
    {
        count = Math.Min(count, Count - first);
        var batch = _kind == ImageCompression.Xz ? Task.Run(() => DecodeXzAsync(first, count)) : null;
        for (int k = 0; k < count; k++)
        {
            var n = k;
            if (_cache.ContainsKey(first + n)) continue;
            _cache[first + n] = batch != null ? Task.Run(async () => (await batch)[n]) : Task.Run(() => Decode(first + n));
            Touch(first + n);
        }
    }

    private byte[] NewPiece(int i)
    {
        var size = (int)(_raw[i + 1] - _raw[i]);
        return _freePieces.TryTake(out var b) && b.Length == size ? b : GC.AllocateUninitializedArray<byte>(size);
    }

    private byte[] Decode(int i)
    {
        if (!_freeBuffers.TryTake(out var buffer)) buffer = CloneEngine.AlignedBuffer(_fileBuffer);
        var data = ReadFile(_at[i], _at[i + 1] - _at[i], buffer);
        var raw = NewPiece(i);
        if (_kind == ImageCompression.Zstd)
        {
            if (!_zstd.TryTake(out var z)) z = new ZstdSharp.Decompressor();
            if (z.Unwrap(data.Span, raw) != raw.Length) throw new InvalidDataException();
            _zstd.Add(z);
        }
        else
        {
            MemoryMarshal.TryGetArray(data, out var a);
            using var gz = new GZipStream(new MemoryStream(a.Array!, a.Offset, a.Count), CompressionMode.Decompress);
            gz.ReadExactly(raw);
            if (gz.ReadByte() >= 0) throw new InvalidDataException(); // reading to the end also checks the checksum
        }
        _freeBuffers.Add(buffer);
        return raw;
    }

    /// <summary>Wraps some blocks of the file as a complete small .xz file and has it unpacked in WSL.</summary>
    private async Task<byte[][]> DecodeXzAsync(int first, int count)
    {
        if (!_freeBuffers.TryTake(out var buffer)) buffer = CloneEngine.AlignedBuffer(_fileBuffer);
        var data = ReadFile(_at[first], _at[first + count] - _at[first], buffer);
        var tail = XzTail(first, count);

        using var p = new Process { StartInfo = Wsl.StartInfo(_distro!, "xz", "-dc", "-T0") };
        p.Start();
        var stderr = p.StandardError.ReadToEndAsync();
        var feed = Task.Run(async () =>
        {
            try
            {
                var s = p.StandardInput.BaseStream;
                await s.WriteAsync(_xzHeader);
                await s.WriteAsync(data);
                await s.WriteAsync(tail);
                p.StandardInput.Close();
            }
            catch (IOException) { /* xz gave up: its output is too short */ }
        });
        var result = new byte[count][];
        var complete = true;
        try
        {
            for (int k = 0; k < count; k++)
                await p.StandardOutput.BaseStream.ReadExactlyAsync(result[k] = NewPiece(first + k));
        }
        catch (EndOfStreamException) { complete = false; }
        await p.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        await feed;
        await p.WaitForExitAsync();
        _freeBuffers.Add(buffer);
        if (!complete || p.ExitCode != 0) throw new InvalidDataException("xz: " + (await stderr).Trim());
        return result;
    }

    /// <summary>The index and the footer that follow the blocks in an .xz file.</summary>
    private byte[] XzTail(int first, int count)
    {
        var index = new List<byte> { 0 };
        void Number(long v)
        {
            for (; v >= 0x80; v >>= 7) index.Add((byte)(v | 0x80));
            index.Add((byte)v);
        }
        Number(count);
        for (int i = first; i < first + count; i++)
        {
            Number(_xzUnpadded[i]);
            Number(_raw[i + 1] - _raw[i]);
        }
        while (index.Count % 4 != 0) index.Add(0);
        var tail = new byte[index.Count + 4 + 12];
        index.CopyTo(tail);
        BinaryPrimitives.WriteUInt32LittleEndian(tail.AsSpan(index.Count), Crc32.Compute(tail.AsSpan(0, index.Count)));
        var foot = tail.AsSpan(index.Count + 4);
        BinaryPrimitives.WriteInt32LittleEndian(foot[4..], (index.Count + 4) / 4 - 1);
        _xzHeader.AsSpan(6, 2).CopyTo(foot[8..]);
        "YZ"u8.CopyTo(foot[10..]);
        BinaryPrimitives.WriteUInt32LittleEndian(foot, Crc32.Compute(foot.Slice(4, 6)));
        return tail;
    }

    public void Write(long offset, ReadOnlySpan<byte> data) => throw new UnauthorizedAccessException("Device is read-only");
    public void Flush() { }

    public void Dispose()
    {
        lock (_lock)
        {
            // Read-ahead may still be using the file.
            try { Task.WaitAll(_cache.Values.ToArray<Task>()); } catch (AggregateException) { }
            _cache.Clear();
            while (_zstd.TryTake(out var z)) z.Dispose();
            _freePieces.Clear();
            _freeBuffers.Clear();
            _file.Dispose();
        }
    }
}
