using System.Buffers;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiskLens.Engines.Mft;

/// <summary>
/// Seam between the MFT pipeline and the storage it reads: the real volume (overlapped, unbuffered handle) or an
/// in-memory / file-backed image in tests. Offsets are volume byte offsets.
/// </summary>
internal interface IMftByteSource
{
    ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct);
}

/// <summary>Reads through <see cref="RandomAccess"/> (overlapped I/O when the handle was opened with FILE_FLAG_OVERLAPPED).</summary>
internal sealed class HandleByteSource : IMftByteSource
{
    private readonly SafeFileHandle _handle;

    public HandleByteSource(SafeFileHandle handle) => _handle = handle;

    public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct) =>
        RandomAccess.ReadAsync(_handle, buffer, offset, ct);
}

/// <summary>In-memory volume image (tests).</summary>
internal sealed class MemoryByteSource : IMftByteSource
{
    private readonly byte[] _image;

    public MemoryByteSource(byte[] image) => _image = image;

    public int ReadCount;

    public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Interlocked.Increment(ref ReadCount);
        if (offset < 0 || offset >= _image.Length) return new ValueTask<int>(0);
        int n = (int)Math.Min(buffer.Length, _image.Length - offset);
        _image.AsSpan((int)offset, n).CopyTo(buffer.Span);
        return new ValueTask<int>(n);
    }
}

/// <summary>Native, 4096-aligned buffer exposed as <see cref="Memory{T}"/> for unbuffered overlapped reads.</summary>
internal sealed unsafe class NativeBuffer : MemoryManager<byte>
{
    private byte* _ptr;
    private readonly int _length;

    public NativeBuffer(int length, int alignment = 4096)
    {
        _length = length;
        _ptr = (byte*)NativeMemory.AlignedAlloc((nuint)length, (nuint)alignment);
        if (_ptr == null) throw new InsufficientMemoryException();
    }

    public int Length => _length;
    public byte* Pointer => _ptr;

    public override Span<byte> GetSpan() => new(_ptr, _length);

    public override MemoryHandle Pin(int elementIndex = 0) => new(_ptr + elementIndex);

    public override void Unpin() { }

    protected override void Dispose(bool disposing)
    {
        byte* p = _ptr;
        if (p != null)
        {
            _ptr = null;
            NativeMemory.AlignedFree(p);
        }
    }
}
