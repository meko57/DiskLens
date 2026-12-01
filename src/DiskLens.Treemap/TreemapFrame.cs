using System.Runtime.InteropServices;

namespace DiskLens.Treemap;

/// <summary>One native allocation holding the pixel rows followed by the ID rows (64-byte aligned).</summary>
internal sealed unsafe class FrameBuffer
{
    private void* _base;

    public FrameBuffer(nuint bytes)
    {
        Bytes = Math.Max(bytes, 64);
        _base = NativeMemory.AlignedAlloc(Bytes, 64);
        GC.AddMemoryPressure((long)Bytes);
    }

    ~FrameBuffer() => Free();

    public nuint Bytes { get; }
    public void* Base => _base;
    public bool IsFreed => _base == null;

    public void Free()
    {
        void* p = _base;
        if (p == null) return;
        _base = null;
        NativeMemory.AlignedFree(p);
        GC.RemoveMemoryPressure((long)Bytes);
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// A rendered treemap: native BGRA32 pixels, the rect-index buffer and the layout it was rendered
/// from. Rows are top-down with <see cref="Stride"/> elements (Width rounded up to 8); blit only the
/// first <see cref="Width"/> columns. Owned by exactly one holder; <see cref="Dispose"/> returns the
/// memory to its pool and releases the layout reference.
/// </summary>
public sealed unsafe class TreemapFrame : IDisposable
{
    private readonly TreemapFramePool? _pool;
    private FrameBuffer? _buffer;
    private TreemapLayout? _layout;

    internal TreemapFrame(FrameBuffer buffer, TreemapFramePool? pool, int width, int height, int stride)
    {
        _buffer = buffer;
        _pool = pool;
        Width = width;
        Height = height;
        Stride = stride;
        Pixels = (uint*)buffer.Base;
        Ids = (uint*)((byte*)buffer.Base + IdOffset(stride, height));
    }

    public int Width { get; }
    public int Height { get; }

    /// <summary>Row pitch in elements (pixels) for both buffers. Bytes per row = Stride * 4.</summary>
    public int Stride { get; }

    public uint* Pixels { get; private set; }
    public uint* Ids { get; private set; }

    public bool IsDisposed => _buffer == null;

    /// <summary>The layout this frame shows (the frame owns one reference).</summary>
    public TreemapLayout? Layout => _layout;

    /// <summary>Options and colors used for the raster (set by <see cref="RenderJobRunner"/>).</summary>
    public TreemapOptions? Options { get; set; }

    public ColorMap? Colors { get; set; }

    /// <summary>Submission sequence number (monotonic per runner).</summary>
    public long Sequence { get; set; }

    /// <summary>The <see cref="RenderRequest.Tag"/> of the request that produced the frame.</summary>
    public object? Tag { get; set; }

    public TimeSpan LayoutTime { get; set; }
    public TimeSpan RasterTime { get; set; }

    public PixelTarget Target
    {
        get
        {
            ObjectDisposedException.ThrowIf(_buffer == null, this);
            return new PixelTarget(Pixels, Stride, Ids, Stride, Width, Height);
        }
    }

    /// <summary>Takes ownership of one reference of <paramref name="layout"/> (releases the previous one).</summary>
    public void SetLayout(TreemapLayout? layout)
    {
        var old = _layout;
        _layout = layout;
        old?.Release();
    }

    public Span<uint> GetPixelRow(int y)
    {
        ObjectDisposedException.ThrowIf(_buffer == null, this);
        if ((uint)y >= (uint)Height) throw new ArgumentOutOfRangeException(nameof(y));
        return new Span<uint>(Pixels + (nint)y * Stride, Width);
    }

    public ReadOnlySpan<uint> GetIdRow(int y)
    {
        ObjectDisposedException.ThrowIf(_buffer == null, this);
        if ((uint)y >= (uint)Height) throw new ArgumentOutOfRangeException(nameof(y));
        return new ReadOnlySpan<uint>(Ids + (nint)y * Stride, Width);
    }

    /// <summary>Rect index under pixel (x, y), or -1.</summary>
    public int HitTest(int x, int y) => HitTester.HitTest(this, x, y);

    public void Dispose()
    {
        var b = _buffer;
        if (b == null) return;
        _buffer = null;
        Pixels = null;
        Ids = null;
        SetLayout(null);
        if (_pool != null) _pool.Return(b);
        else b.Free();
    }

    internal static nuint IdOffset(int stride, int height) => ((nuint)stride * (nuint)height * 4 + 63) & ~(nuint)63;

    internal static nuint RequiredBytes(int stride, int height) => IdOffset(stride, height) * 2;

    internal static int StrideFor(int width) => Math.Max(8, (width + 7) & ~7);
}

/// <summary>
/// Pool of native frame buffers with a small number of free slots (default 2: the frame on screen and
/// the one being rendered). Buffers are reused for any size they can hold; new ones get 12.5 % headroom
/// so a window resize does not reallocate on every step. Thread-safe.
/// </summary>
public sealed class TreemapFramePool : IDisposable
{
    private readonly Lock _lock = new();
    private readonly FrameBuffer?[] _free;
    private bool _disposed;

    public TreemapFramePool(int slots = 2)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(slots, 1);
        _free = new FrameBuffer?[slots];
    }

    /// <summary>Native bytes currently parked in free slots.</summary>
    public long FreeBytes
    {
        get
        {
            lock (_lock)
            {
                long s = 0;
                foreach (var b in _free) s += b == null ? 0 : (long)b.Bytes;
                return s;
            }
        }
    }

    /// <summary>Rents a frame of at least <paramref name="width"/> x <paramref name="height"/> (contents undefined).</summary>
    public TreemapFrame Rent(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        int stride = TreemapFrame.StrideFor(width);
        nuint need = TreemapFrame.RequiredBytes(stride, height);
        FrameBuffer? pick = null;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int best = -1;
            for (int i = 0; i < _free.Length; i++)
            {
                var b = _free[i];
                if (b == null || b.Bytes < need) continue;
                if (best < 0 || b.Bytes < _free[best]!.Bytes) best = i;
            }
            if (best >= 0)
            {
                pick = _free[best];
                _free[best] = null;
            }
        }
        pick ??= new FrameBuffer(need + need / 8);
        return new TreemapFrame(pick, this, width, height, stride);
    }

    internal void Return(FrameBuffer buffer)
    {
        FrameBuffer? drop = buffer;
        lock (_lock)
        {
            if (!_disposed)
            {
                int empty = Array.IndexOf(_free, null);
                if (empty >= 0)
                {
                    _free[empty] = buffer;
                    drop = null;
                }
                else
                {
                    // Keep the larger buffers: they can serve any smaller request.
                    int smallest = 0;
                    for (int i = 1; i < _free.Length; i++)
                        if (_free[i]!.Bytes < _free[smallest]!.Bytes) smallest = i;
                    if (_free[smallest]!.Bytes < buffer.Bytes)
                    {
                        drop = _free[smallest];
                        _free[smallest] = buffer;
                    }
                }
            }
        }
        drop?.Free();
    }

    /// <summary>Frees every parked buffer.</summary>
    public void Trim()
    {
        FrameBuffer?[] drop;
        lock (_lock)
        {
            drop = (FrameBuffer?[])_free.Clone();
            Array.Clear(_free);
        }
        foreach (var b in drop) b?.Free();
    }

    public void Dispose()
    {
        lock (_lock) _disposed = true;
        Trim();
    }
}
