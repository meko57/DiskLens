using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace DiskLens.Setup.Core.Payload;

/// <summary>Read-only window [start, start+length) of a file handle (positional reads, no shared file pointer).</summary>
internal sealed class RegionStream : Stream
{
    private readonly SafeFileHandle _handle;
    private readonly long _start;
    private readonly long _length;
    private long _pos;

    public RegionStream(SafeFileHandle handle, long start, long length)
    {
        _handle = handle;
        _start = start;
        _length = length;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _pos;
        set => _pos = Math.Clamp(value, 0, _length);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        long left = _length - _pos;
        if (left <= 0 || buffer.IsEmpty) return 0;
        if (buffer.Length > left) buffer = buffer[..(int)left];
        int n = RandomAccess.Read(_handle, buffer, _start + _pos);
        _pos += n;
        return n;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _pos + offset,
            _ => _length + offset,
        };
        return _pos;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>Write-only stream that forwards to another stream while hashing (SHA-256) and counting.</summary>
internal sealed class HashingWriteStream : Stream
{
    private readonly Stream _inner;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public HashingWriteStream(Stream inner) => _inner = inner;

    public long BytesWritten { get; private set; }

    public byte[] GetHash() => _hash.GetHashAndReset();

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => BytesWritten; set => throw new NotSupportedException(); }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        _hash.AppendData(buffer);
        _inner.Write(buffer);
        BytesWritten += buffer.Length;
    }

    public override void Flush() => _inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _hash.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>
/// Write-only Brotli compressor with an explicit quality (0-11) and window (10-24 bits); <see cref="BrotliStream"/>
/// only exposes CompressionLevel. Disposing finishes the stream (the inner stream stays open).
/// </summary>
internal sealed class BrotliEncoderStream : Stream
{
    private readonly Stream _inner;
    private BrotliEncoder _encoder;
    private readonly byte[] _out = ArrayPool<byte>.Shared.Rent(1 << 17);
    private bool _finished;

    public BrotliEncoderStream(Stream inner, int quality, int window)
    {
        _inner = inner;
        _encoder = new BrotliEncoder(quality, window);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => !_finished;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        while (!buffer.IsEmpty)
        {
            var status = _encoder.Compress(buffer, _out, out int consumed, out int written, isFinalBlock: false);
            if (status == System.Buffers.OperationStatus.InvalidData) throw new InvalidOperationException("Brotli encoder failed.");
            if (written > 0) _inner.Write(_out, 0, written);
            buffer = buffer[consumed..];
        }
    }

    public void Finish()
    {
        if (_finished) return;
        while (true)
        {
            var status = _encoder.Compress(ReadOnlySpan<byte>.Empty, _out, out _, out int written, isFinalBlock: true);
            if (written > 0) _inner.Write(_out, 0, written);
            if (status == System.Buffers.OperationStatus.Done) break;
            if (status == System.Buffers.OperationStatus.InvalidData) throw new InvalidOperationException("Brotli encoder failed.");
        }
        _finished = true;
        _inner.Flush();
    }

    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            try { Finish(); }
            finally
            {
                _encoder.Dispose();
                ArrayPool<byte>.Shared.Return(_out);
            }
        }
        base.Dispose(disposing);
    }

    private bool _disposed;
}
