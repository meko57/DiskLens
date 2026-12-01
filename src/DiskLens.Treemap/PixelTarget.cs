namespace DiskLens.Treemap;

/// <summary>
/// A caller-owned BGRA32 pixel buffer (top-down rows) plus an optional parallel u32 ID buffer that
/// receives the rect index of every pixel (<see cref="HitTester"/>). Strides are in elements.
/// </summary>
/// <remarks>
/// Every row must be addressable up to its full stride: the vector rasterizer stores whole 8-pixel
/// vectors, so it may write up to 7 elements past a tile end (into a neighbour tile that is drawn
/// afterwards, or into the row padding), but never past <c>min(PixelStride, IdStride)</c> of the same
/// row. Pixels in <c>[Width, stride)</c> are scratch and may be overwritten.
/// </remarks>
public readonly unsafe struct PixelTarget
{
    public PixelTarget(uint* pixels, int pixelStride, uint* ids, int idStride, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        ArgumentOutOfRangeException.ThrowIfLessThan(pixelStride, width);
        if (ids != null) ArgumentOutOfRangeException.ThrowIfLessThan(idStride, width);
        Pixels = pixels;
        PixelStride = pixelStride;
        Ids = ids;
        IdStride = ids != null ? idStride : 0;
        Width = width;
        Height = height;
    }

    public uint* Pixels { get; }
    public int PixelStride { get; }

    /// <summary>Rect index per pixel, or null when hit testing is not needed.</summary>
    public uint* Ids { get; }

    public int IdStride { get; }
    public int Width { get; }
    public int Height { get; }

    public Span<uint> PixelRow(int y)
    {
        if ((uint)y >= (uint)Height) throw new ArgumentOutOfRangeException(nameof(y));
        return new Span<uint>(Pixels + (nint)y * PixelStride, Width);
    }

    public ReadOnlySpan<uint> IdRow(int y)
    {
        if ((uint)y >= (uint)Height) throw new ArgumentOutOfRangeException(nameof(y));
        return Ids == null ? default : new ReadOnlySpan<uint>(Ids + (nint)y * IdStride, Width);
    }
}
