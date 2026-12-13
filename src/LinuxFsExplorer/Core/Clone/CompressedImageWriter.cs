using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using ZstdSharp.Unsafe;

namespace LinuxFsExplorer.Core.Clone;

/// <summary>
/// Compresses an image while it is being read. The result is an ordinary .zst, .gz or .xz file made of
/// independent pieces with an index, so <see cref="CompressedImage"/> can read from any position.
/// </summary>
internal static class CompressedImageWriter
{
    /// <summary>What is hashed at a time, and for zstd and gzip also the size of the independent pieces.</summary>
    public const int Piece = 4 << 20;
    public const int XzBlock = 16 << 20;

    // zstd's seekable format
    public const uint SkippableMagic = 0x184D2A5E, SeekableMagic = 0x8F92EAB1;
    // gzip: an "extra" field holds the index, in empty members after the data, where other tools skip it
    public static ReadOnlySpan<byte> GzipMagic => "LFXINDEX"u8;
    public const int GzipLocator = 8 + 8 + 8 + 4 + 4 + 4;
    public const int GzipOverhead = 10 + 2 + 4 + 2 + 8; // of an empty member with one extra subfield
    private const int GzipEntriesPerMember = 16000;

    public delegate void PieceReader(long offset, Span<byte> destination);

    /// <param name="read">Fills a piece of the image. Called in order, never concurrently, and never after this method returns.</param>
    /// <param name="progress">Bytes just read, compressed bytes written so far.</param>
    /// <returns>The SHA-256 of every <see cref="Piece"/> bytes of the image.</returns>
    public static async Task<List<byte[]>> WriteAsync(ImageCompression kind, string path, long length, PieceReader read,
        string? distro, Action<int, long> progress, CancellationToken ct)
    {
        using var file = new OutputFile(path);
        var hashes = kind == ImageCompression.Xz
            ? await WriteXzAsync(file, length, read, distro ?? throw new InvalidOperationException(Loc.T("xz needs WSL.")), progress, ct)
            : await WritePiecesAsync(kind, file, length, read, progress, ct);
        file.Flush();
        return hashes;
    }

    /// <summary>The file being written, always at its end. Turns "disk full" into something a user can act on.</summary>
    private sealed class OutputFile(string path) : IDisposable
    {
        private readonly SafeFileHandle _handle = File.OpenHandle(path, FileMode.Create, FileAccess.Write, FileShare.None);
        private long _length;
        public long Length => Interlocked.Read(ref _length);

        public void Append(ReadOnlySpan<byte> data)
        {
            try { RandomAccess.Write(_handle, data, _length); }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 112 or 39 or 223) // disk full, handle disk full, file too large
            {
                throw new IOException(Loc.F("There is no room for the rest of the image: it stopped at {0}. Choose a drive with more free space. FAT32 drives also cannot hold files over 4 GB.", Format.Size(_length)), ex);
            }
            Interlocked.Add(ref _length, data.Length);
        }

        public void Flush() => RandomAccess.FlushToDisk(_handle);
        public void Dispose() => _handle.Dispose();
    }

    // ---- zstd and gzip: pieces compressed in parallel ----------------------------------------

    private sealed record Compressed(byte[] Data, int Length, byte[] Hash, Memory<byte> Raw, int RawLength);

    private static async Task<List<byte[]>> WritePiecesAsync(ImageCompression kind, OutputFile file, long length, PieceReader read,
        Action<int, long> progress, CancellationToken ct)
    {
        var workers = Math.Clamp(Environment.ProcessorCount, 2, 16);
        var sizes = new List<int>();
        var hashes = new List<byte[]>();
        var buffers = new ConcurrentBag<Memory<byte>>();
        var outputs = new ConcurrentBag<byte[]>();
        var zstd = new ConcurrentBag<ZstdSharp.Compressor>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var jobs = Channel.CreateBounded<Task<Compressed>>(workers);
        Task newest = Task.CompletedTask; // not in the channel when stopped while waiting for room

        Compressed Compress(Memory<byte> raw, int count)
        {
            var span = raw.Span[..count];
            var hash = SHA256.HashData(span);
            if (!outputs.TryTake(out var data)) data = new byte[ZstdSharp.Compressor.GetCompressBound(Piece) + 4096];
            int size;
            if (kind == ImageCompression.Zstd)
            {
                if (!zstd.TryTake(out var z))
                {
                    z = new ZstdSharp.Compressor(3);
                    z.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
                }
                size = z.Wrap(span, data);
                zstd.Add(z);
            }
            else
            {
                using var ms = new MemoryStream(data);
                using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true)) gz.Write(span);
                size = (int)ms.Position;
            }
            return new Compressed(data, size, hash, raw, count);
        }

        async Task WriteAllAsync()
        {
            await foreach (var job in jobs.Reader.ReadAllAsync(stop.Token))
            {
                var c = await job;
                file.Append(c.Data.AsSpan(0, c.Length));
                sizes.Add(c.Length);
                hashes.Add(c.Hash);
                buffers.Add(c.Raw);
                outputs.Add(c.Data);
                progress(c.RawLength, file.Length);
            }
        }

        async Task ReadAllAsync()
        {
            for (long pos = 0; pos < length; pos += Piece)
            {
                stop.Token.ThrowIfCancellationRequested();
                var count = (int)Math.Min(Piece, length - pos);
                if (!buffers.TryTake(out var raw)) raw = CloneEngine.AlignedBuffer(Piece);
                read(pos, raw.Span[..count]);
                var job = Task.Run(() => Compress(raw, count));
                newest = job;
                await jobs.Writer.WriteAsync(job, stop.Token);
            }
            jobs.Writer.Complete();
        }

        try { await BothAsync(Task.Run(ReadAllAsync), Task.Run(WriteAllAsync), stop, ct); }
        finally
        {
            // After a failure, let the compressors that are still at work finish: they use the buffers too.
            while (jobs.Reader.TryRead(out var job)) await job.ContinueWith(_ => { }, TaskScheduler.Default);
            await newest.ContinueWith(_ => { }, TaskScheduler.Default);
            while (zstd.TryTake(out var z)) z.Dispose();
            // Not left to whoever still refers to this method: the buffers are large.
            buffers.Clear();
            outputs.Clear();
        }
        foreach (var block in kind == ImageCompression.Zstd ? ZstdIndex(sizes, length) : GzipIndex(sizes, length, file.Length)) file.Append(block);
        return hashes;
    }

    /// <summary>Waits until both have stopped. When one fails the other is stopped, and the failure (not the stopping) is reported.</summary>
    private static async Task BothAsync(Task reading, Task writing, CancellationTokenSource stop, CancellationToken ct)
    {
        if (!(await Task.WhenAny(reading, writing)).IsCompletedSuccessfully) stop.Cancel();
        foreach (var t in new[] { reading, writing })
            try { await t; }
            catch { stop.Cancel(); }
        ct.ThrowIfCancellationRequested();
        foreach (var t in new[] { writing, reading })
            if (t.Exception?.InnerException is { } error) ExceptionDispatchInfo.Throw(error);
        if (reading.IsCanceled || writing.IsCanceled) throw new OperationCanceledException();
    }

    private static int RawSize(int index, long length) => (int)Math.Min(Piece, length - (long)index * Piece);

    /// <summary>The seek table of zstd's "seekable format".</summary>
    private static List<byte[]> ZstdIndex(List<int> sizes, long length)
    {
        var b = new byte[8 + sizes.Count * 8 + 9];
        BinaryPrimitives.WriteUInt32LittleEndian(b, SkippableMagic);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), b.Length - 8);
        for (int i = 0; i < sizes.Count; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8 + i * 8), sizes[i]);
            BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(12 + i * 8), RawSize(i, length));
        }
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(b.Length - 9), sizes.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(b.Length - 4), SeekableMagic);
        return new List<byte[]> { b };
    }

    private static List<byte[]> GzipIndex(List<int> sizes, long length, long indexOffset)
    {
        var entries = new byte[sizes.Count * 4];
        for (int i = 0; i < sizes.Count; i++) BinaryPrimitives.WriteInt32LittleEndian(entries.AsSpan(i * 4), sizes[i]);
        var members = new List<byte[]>();
        for (int at = 0; at < entries.Length; at += GzipEntriesPerMember * 4)
            members.Add(EmptyMember(entries.AsSpan(at, Math.Min(GzipEntriesPerMember * 4, entries.Length - at))));

        var locator = new byte[GzipLocator];
        GzipMagic.CopyTo(locator);
        BinaryPrimitives.WriteInt64LittleEndian(locator.AsSpan(8), indexOffset);
        BinaryPrimitives.WriteInt64LittleEndian(locator.AsSpan(16), length);
        BinaryPrimitives.WriteInt32LittleEndian(locator.AsSpan(24), Piece);
        BinaryPrimitives.WriteInt32LittleEndian(locator.AsSpan(28), sizes.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(locator.AsSpan(32), Crc32.Compute(entries));
        members.Add(EmptyMember(locator));
        return members;
    }

    private static byte[] EmptyMember(ReadOnlySpan<byte> extra)
    {
        var b = new byte[GzipOverhead + extra.Length];
        new byte[] { 0x1F, 0x8B, 8, 4, 0, 0, 0, 0, 0, 0xFF }.CopyTo(b, 0); // flag 4: extra field
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(10), (ushort)(extra.Length + 4));
        b[12] = (byte)'L';
        b[13] = (byte)'X';
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(14), (ushort)extra.Length);
        extra.CopyTo(b.AsSpan(16));
        b[16 + extra.Length] = 3; // an empty deflate stream; its CRC and size stay 0
        return b;
    }

    // ---- xz: one process in WSL does it all, and writes its own index -------------------------

    private static async Task<List<byte[]>> WriteXzAsync(OutputFile file, long length, PieceReader read, string distro,
        Action<int, long> progress, CancellationToken ct)
    {
        using var p = new Process { StartInfo = Wsl.StartInfo(distro, "xz", "-6", "-T0", $"--block-size={XzBlock}", "--memlimit-compress=40%", "-c") };
        p.Start();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var kill = stop.Token.Register(() => { try { p.Kill(); } catch { } });
        var stderr = p.StandardError.ReadToEndAsync();
        var hashes = new List<byte[]>();

        async Task ReadAllAsync()
        {
            var buffer = CloneEngine.AlignedBuffer(Piece);
            var complete = false;
            try
            {
                for (long pos = 0; pos < length; pos += Piece)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    var data = buffer[..(int)Math.Min(Piece, length - pos)];
                    read(pos, data.Span);
                    hashes.Add(SHA256.HashData(data.Span));
                    try { await p.StandardInput.BaseStream.WriteAsync(data, stop.Token); }
                    catch (IOException) { return; } // xz ended early: its exit code says why
                    progress(data.Length, file.Length);
                }
                complete = true;
            }
            finally
            {
                // Closing the pipe tells xz that the image is complete.
                if (!complete) try { p.Kill(); } catch { }
                try { p.StandardInput.Close(); } catch (IOException) { }
            }
        }

        async Task WriteAllAsync()
        {
            var buffer = new byte[1 << 20];
            int n;
            while ((n = await p.StandardOutput.BaseStream.ReadAsync(buffer, stop.Token)) > 0) file.Append(buffer.AsSpan(0, n));
        }

        await BothAsync(Task.Run(ReadAllAsync), Task.Run(WriteAllAsync), stop, ct);
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0) throw new IOException(Loc.T("xz could not compress the image:") + " " + (await stderr).Trim());
        return hashes;
    }
}
