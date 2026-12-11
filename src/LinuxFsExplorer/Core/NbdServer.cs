using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace LinuxFsExplorer.Core;

/// <summary>
/// Minimal NBD server (transmission phase only, "simple replies") that serves an
/// <see cref="IBlockDevice"/> to the Linux kernel. The handshake is not needed because the
/// WSL-side bridge configures size and flags on /dev/nbdX directly with ioctls.
/// See https://github.com/NetworkBlockDevice/nbd/blob/master/doc/proto.md
/// </summary>
public sealed unsafe class NbdServer
{
    private const uint RequestMagic = 0x25609513;
    private const uint ReplyMagic = 0x67446698;
    private const ushort CmdRead = 0, CmdWrite = 1, CmdDisc = 2, CmdFlush = 3, CmdTrim = 4;
    private const ushort FlagFua = 1;
    private const uint EPERM = 1, EIO = 5, EINVAL = 22, ENOSPC = 28;
    private const int MaxRequest = 64 << 20;

    private readonly IBlockDevice _dev;
    private readonly Stream _fromKernel;
    private readonly Stream _toKernel;
    private byte* _buf;
    private int _bufSize;

    public long BytesRead;
    public long BytesWritten;

    public NbdServer(IBlockDevice dev, Stream fromKernel, Stream toKernel)
    {
        _dev = dev;
        _fromKernel = fromKernel;
        _toKernel = toKernel;
    }

    /// <summary>Starts serving on a dedicated thread. <paramref name="onStopped"/> gets null on clean disconnect.</summary>
    public Thread Start(Action<Exception?> onStopped)
    {
        var t = new Thread(() =>
        {
            Exception? error = null;
            try { Serve(); }
            catch (Exception ex) { error = ex; }
            finally
            {
                try { _dev.Flush(); } catch { }
                if (_buf != null) NativeMemory.AlignedFree(_buf);
                _buf = null;
            }
            onStopped(error);
        })
        { IsBackground = true, Name = "NBD server: " + _dev.Description };
        t.Start();
        return t;
    }

    private Span<byte> Buffer(int size)
    {
        if (size > _bufSize)
        {
            if (_buf != null) NativeMemory.AlignedFree(_buf);
            var newSize = Math.Max(size, 1 << 20);
            newSize = (newSize + 4095) & ~4095;
            _buf = (byte*)NativeMemory.AlignedAlloc((nuint)newSize, 4096);
            _bufSize = newSize;
        }
        return new Span<byte>(_buf, size);
    }

    private void Serve()
    {
        Span<byte> hdr = stackalloc byte[28];
        Span<byte> reply = stackalloc byte[16];
        while (true)
        {
            if (!ReadExact(hdr)) return; // pipe closed
            var magic = BinaryPrimitives.ReadUInt32BigEndian(hdr);
            if (magic != RequestMagic) throw new InvalidDataException($"Bad NBD request magic 0x{magic:x8}");
            var flags = BinaryPrimitives.ReadUInt16BigEndian(hdr[4..]);
            var type = BinaryPrimitives.ReadUInt16BigEndian(hdr[6..]);
            var handle = hdr.Slice(8, 8);
            var offset = (long)BinaryPrimitives.ReadUInt64BigEndian(hdr[16..]);
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(hdr[24..]);

            BinaryPrimitives.WriteUInt32BigEndian(reply, ReplyMagic);
            handle.CopyTo(reply[8..]);

            switch (type)
            {
                case CmdRead:
                {
                    if (length < 0 || length > MaxRequest) throw new InvalidDataException("NBD read too large");
                    var data = Buffer(length);
                    uint err = 0;
                    if (offset < 0 || offset + length > _dev.Length) err = EINVAL;
                    else
                    {
                        try { _dev.Read(offset, data); }
                        catch (Exception) { err = EIO; }
                    }
                    BinaryPrimitives.WriteUInt32BigEndian(reply[4..], err);
                    _toKernel.Write(reply);
                    if (err == 0)
                    {
                        _toKernel.Write(data);
                        Interlocked.Add(ref BytesRead, length);
                    }
                    _toKernel.Flush();
                    break;
                }
                case CmdWrite:
                {
                    if (length < 0 || length > MaxRequest) throw new InvalidDataException("NBD write too large");
                    var data = Buffer(length);
                    if (!ReadExact(data)) return;
                    uint err = 0;
                    if (_dev.ReadOnly) err = EPERM;
                    else if (offset < 0 || offset + length > _dev.Length) err = ENOSPC;
                    else
                    {
                        try
                        {
                            _dev.Write(offset, data);
                            if ((flags & FlagFua) != 0) _dev.Flush();
                            Interlocked.Add(ref BytesWritten, length);
                        }
                        catch (UnauthorizedAccessException) { err = EPERM; }
                        catch (Exception) { err = EIO; }
                    }
                    BinaryPrimitives.WriteUInt32BigEndian(reply[4..], err);
                    _toKernel.Write(reply);
                    _toKernel.Flush();
                    break;
                }
                case CmdFlush:
                {
                    uint err = 0;
                    try { _dev.Flush(); } catch { err = EIO; }
                    BinaryPrimitives.WriteUInt32BigEndian(reply[4..], err);
                    _toKernel.Write(reply);
                    _toKernel.Flush();
                    break;
                }
                case CmdDisc:
                    try { _dev.Flush(); } catch { }
                    try { _toKernel.Close(); } catch { }
                    return;
                case CmdTrim:
                default:
                    BinaryPrimitives.WriteUInt32BigEndian(reply[4..], EINVAL);
                    _toKernel.Write(reply);
                    _toKernel.Flush();
                    break;
            }
        }
    }

    private bool ReadExact(Span<byte> dst)
    {
        int got = 0;
        while (got < dst.Length)
        {
            var n = _fromKernel.Read(dst[got..]);
            if (n <= 0)
            {
                if (got == 0) return false;
                throw new EndOfStreamException("NBD stream closed mid-request");
            }
            got += n;
        }
        return true;
    }
}
