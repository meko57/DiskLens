using System.Runtime.InteropServices;

namespace DiskLens.Core.Memory;

/// <summary>Native, aligned, non-GC buffer (e.g. per-thread 64 KB directory-query buffers, MFT read chunks).</summary>
public sealed unsafe class AlignedBuffer : IDisposable
{
    public byte* Pointer { get; private set; }
    public int Length { get; }

    public AlignedBuffer(int length, int alignment = 4096)
    {
        Length = length;
        Pointer = (byte*)NativeMemory.AlignedAlloc((nuint)length, (nuint)alignment);
        if (Pointer == null) throw new InsufficientMemoryException();
    }

    ~AlignedBuffer() => Free();

    public Span<byte> Span => new(Pointer, Length);

    public void Dispose()
    {
        Free();
        GC.SuppressFinalize(this);
    }

    private void Free()
    {
        byte* p = Pointer;
        if (p != null)
        {
            Pointer = null;
            NativeMemory.AlignedFree(p);
        }
    }
}
