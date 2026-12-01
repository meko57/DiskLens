using System.Runtime.CompilerServices;

namespace DiskLens.Treemap;

/// <summary>
/// Overlays composed from a rendered frame without relayout or re-raster: extension highlight
/// (dims non-matching tiles via the ID buffer), plain copies and outlines.
/// </summary>
/// <remarks>
/// Typical UI flow: keep the frame as the clean base image; when the highlight changes, compose
/// <c>Highlight(frame.Target, displayBuffer, mask)</c> into the DIB section that is blitted; when it is
/// cleared, <c>Copy(frame.Target, displayBuffer)</c>. Hover/selection outlines are cheapest drawn with
/// GDI on top of the blit (<see cref="TreemapRenderer.GetPixelBounds"/> gives the exact tile bounds);
/// <see cref="DrawOutline"/> is the software alternative.
/// </remarks>
public static unsafe class TreemapOverlay
{
    /// <summary>
    /// Builds a per-rect keep mask: 1 for leaves whose color key is in <paramref name="keys"/>, 0 for
    /// everything else (folders, frames, SmallItems, free space). Reuses <paramref name="reuse"/> when large enough.
    /// </summary>
    public static byte[] BuildKeyMask(TreemapLayout layout, ReadOnlySpan<ushort> keys, byte[]? reuse = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        bool[] set = System.Buffers.ArrayPool<bool>.Shared.Rent(65536);
        Array.Clear(set, 0, 65536);
        foreach (ushort k in keys) set[k] = true;
        int n = layout.Count;
        byte[] mask = reuse != null && reuse.Length >= n ? reuse : new byte[n];
        ReadOnlySpan<TmRect> rects = layout.Rects;
        for (int i = 0; i < n; i++)
        {
            ref readonly TmRect r = ref rects[i];
            mask[i] = (byte)(r.Kind == TmKind.Leaf && (r.Flags & TmRectFlags.CollapsedContainer) == 0 && set[r.ColorKey] ? 1 : 0);
        }
        System.Buffers.ArrayPool<bool>.Shared.Return(set);
        return mask;
    }

    /// <summary>
    /// Writes <paramref name="source"/> into <paramref name="destination"/>, blending every pixel whose rect
    /// has <c>keepMask[rect] == 0</c> toward <paramref name="dimColor"/> by <paramref name="dimAmount"/> (0..1).
    /// In-place (source == destination) is allowed. Runs over 64-row bands in parallel.
    /// </summary>
    public static void Highlight(in PixelTarget source, in PixelTarget destination, byte[] keepMask,
        float dimAmount = 0.65f, uint dimColor = 0xFF808080)
    {
        ArgumentNullException.ThrowIfNull(keepMask);
        if (source.Ids == null) throw new ArgumentException("The source has no ID buffer.", nameof(source));
        int width = Math.Min(source.Width, destination.Width), height = Math.Min(source.Height, destination.Height);
        if (width <= 0 || height <= 0) return;
        int a = Math.Clamp((int)(dimAmount * 256f + 0.5f), 0, 256);
        uint dr = ((dimColor >> 16) & 0xFF) * (uint)a, dg = ((dimColor >> 8) & 0xFF) * (uint)a, db = (dimColor & 0xFF) * (uint)a;
        uint inv = (uint)(256 - a);
        nint sp = (nint)source.Pixels, si = (nint)source.Ids, dp = (nint)destination.Pixels;
        int sps = source.PixelStride, sis = source.IdStride, dps = destination.PixelStride;
        int bands = (height + TreemapRenderer.BandHeight - 1) / TreemapRenderer.BandHeight;
        Parallel.For(0, bands, band =>
        {
            int y0 = band * TreemapRenderer.BandHeight, y1 = Math.Min(y0 + TreemapRenderer.BandHeight, height);
            for (int y = y0; y < y1; y++)
                HighlightRow((uint*)sp + (nint)y * sps, (uint*)si + (nint)y * sis, (uint*)dp + (nint)y * dps, width, keepMask, inv, dr, dg, db);
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void HighlightRow(uint* src, uint* ids, uint* dst, int width, byte[] keepMask, uint inv, uint dr, uint dg, uint db)
    {
        int maskLen = keepMask.Length;
        uint lastId = TreemapRenderer.NoRect;
        bool keep = false;
        for (int x = 0; x < width; x++)
        {
            uint id = ids[x];
            if (id != lastId)
            {
                lastId = id;
                keep = id < (uint)maskLen && keepMask[id] != 0;
            }
            uint c = src[x];
            dst[x] = keep ? c : Blend(c, inv, dr, dg, db);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Blend(uint c, uint inv, uint dr, uint dg, uint db)
    {
        uint r = (((c >> 16) & 0xFF) * inv + dr) >> 8;
        uint g = (((c >> 8) & 0xFF) * inv + dg) >> 8;
        uint b = ((c & 0xFF) * inv + db) >> 8;
        return 0xFF000000u | (r << 16) | (g << 8) | b;
    }

    /// <summary>Copies the pixels of <paramref name="source"/> into <paramref name="destination"/> (rows in parallel).</summary>
    public static void Copy(in PixelTarget source, in PixelTarget destination)
    {
        int width = Math.Min(source.Width, destination.Width), height = Math.Min(source.Height, destination.Height);
        if (width <= 0 || height <= 0) return;
        nint sp = (nint)source.Pixels, dp = (nint)destination.Pixels;
        int sps = source.PixelStride, dps = destination.PixelStride;
        if (sp == dp && sps == dps) return;
        int bands = (height + TreemapRenderer.BandHeight - 1) / TreemapRenderer.BandHeight;
        Parallel.For(0, bands, band =>
        {
            int y0 = band * TreemapRenderer.BandHeight, y1 = Math.Min(y0 + TreemapRenderer.BandHeight, height);
            for (int y = y0; y < y1; y++)
                new ReadOnlySpan<uint>((uint*)sp + (nint)y * sps, width).CopyTo(new Span<uint>((uint*)dp + (nint)y * dps, width));
        });
    }

    /// <summary>Draws a rectangle outline of <paramref name="thickness"/> px inside <c>[x0, x1) x [y0, y1)</c> (clipped).</summary>
    public static void DrawOutline(in PixelTarget destination, int x0, int y0, int x1, int y1, uint color, int thickness = 2)
    {
        x0 = Math.Max(0, x0);
        y0 = Math.Max(0, y0);
        x1 = Math.Min(destination.Width, x1);
        y1 = Math.Min(destination.Height, y1);
        if (x0 >= x1 || y0 >= y1 || thickness <= 0) return;
        int t = Math.Min(thickness, Math.Min(x1 - x0, y1 - y0));
        for (int y = y0; y < y1; y++)
        {
            uint* row = destination.Pixels + (nint)y * destination.PixelStride;
            if (y < y0 + t || y >= y1 - t)
            {
                new Span<uint>(row + x0, x1 - x0).Fill(color);
            }
            else
            {
                new Span<uint>(row + x0, t).Fill(color);
                new Span<uint>(row + x1 - t, t).Fill(color);
            }
        }
    }

    /// <summary>Outlines rect <paramref name="rectIndex"/> of <paramref name="layout"/>.</summary>
    public static void DrawOutline(in PixelTarget destination, TreemapLayout layout, int rectIndex, uint color, int thickness = 2)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if ((uint)rectIndex >= (uint)layout.Count) return;
        var (x0, y0, x1, y1) = TreemapRenderer.GetPixelBounds(layout[rectIndex], destination.Width, destination.Height);
        DrawOutline(destination, x0, y0, x1, y1, color, thickness);
    }
}
