using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace DiskLens.Treemap;

/// <summary>
/// CPU rasterizer: fills a BGRA32 pixel buffer and a parallel rect-index buffer from a layout.
/// Cushion shading after van Wijk &amp; van de Wetering, or flat tiles with a 1 px darker edge.
/// </summary>
/// <remarks>
/// <para><b>Pipeline.</b> (1) Setup, parallel over rect chunks (count pass + write pass, so the
/// order is deterministic): every rect becomes one draw record with integer pixel bounds
/// (pixel-center rule <c>ceil(e - 0.5)</c>), its base color and per-rect cushion terms; an expanded
/// container becomes up to five frame records (header separator and strip, left, right, bottom
/// padding) because its children cover the content area. The records tile the image exactly.
/// (2) Records are bucketed into 64-row bands (counting sort). (3) <c>Parallel.For</c> over bands;
/// each band sorts its records by X0 and rasterizes them left to right.</para>
/// <para><b>Overrun stores.</b> The vector kernels always store whole 8-pixel vectors, so a tile may
/// write up to 7 pixels past its right edge. Those pixels belong to tiles with a larger X0 in the
/// same band (tiles do not overlap), which are drawn later by the same thread and overwrite them; so
/// no masking or read-modify-write is needed. Only near the row end (<c>x + 8 &gt; stride</c>, or the
/// rendered width when the target is wider than the layout) the scalar code finishes the row.</para>
/// <para><b>Cushion kernel.</b> For pixel center (x, y): <c>n = (-(2*S2x*x + S1x), -(2*S2y*y + S1y), 1)</c>,
/// <c>I = min(1, B * (Ia + Is * max(0, n.L / |n|)))</c> with L normalized and B =
/// <see cref="TreemapOptions.Brightness"/> (1 by default); RGB = base * I (truncated). The y terms are
/// hoisted per row and the x term is linear per tile; vector broadcasts are hoisted per tile. The
/// vector path evaluates 8 pixels with <see cref="Vector256{T}"/>. Both paths use the same operation
/// order without FMA and an exact sqrt and divide, so they produce identical pixels (the scalar
/// path is the test oracle and the fallback when Vector256 is not accelerated).</para>
/// <para><b>Tiles.</b> Files use their key color; folder leaves with <see cref="TmRectFlags.DominantKey"/> use
/// <see cref="ColorMap.GetFolderTint"/>, others <see cref="ColorMap.FolderLeaf"/>. SmallItems tiles are hatched, or with
/// <see cref="TmRectFlags.Textured"/> drawn as a texture of 8 px cells anchored at the tile's top-left: in cushion mode
/// each cell is a small ridge (height <c>TextureCellHeight</c>) whose normal offset <c>h*(u - 3.5)</c> adds to the tile's
/// own normal, exactly like a nested tile, at the cost of one extra vector add per 8 pixels (lane i is cell column i);
/// in flat mode each cell ends with one Color2 row and column. Chained containers without padding emit no records.</para>
/// <para>Not thread-safe: one renderer per render thread (it reuses its buffers).</para>
/// </remarks>
public sealed unsafe class TreemapRenderer
{
    public const int BandHeight = 64;

    /// <summary>ID-buffer value of pixels that no rect covers.</summary>
    public const uint NoRect = uint.MaxValue;

    internal const byte StyleCushion = 0;
    internal const byte StyleFlatEdge = 1;
    internal const byte StyleFill = 2;
    internal const byte StyleHatch = 3;
    internal const byte StyleTexture = 4;

    /// <summary>Cell edge of the SmallItems texture (one vector of 8 pixels per cell row, so lanes are cell columns).</summary>
    public const int TextureCellPx = 8;

    /// <summary>Cushion height of one texture cell (a ridge on top of the tile's own cushion, as for a nested tile).</summary>
    internal const float TextureCellHeight = 0.30f;

    private const int SetupChunk = 8192;

    /// <summary>
    /// Normal offset of a texture cell's own ridge at local pixel u (0..7): for a ridge over <c>[x1, x1 + 8)</c>,
    /// <c>-(2*s2*(x + 0.5) + s1) = h * (u - 3.5)</c> with <c>s1 = 4h(2x1 + 8)/8</c>, <c>s2 = -4h/8</c>. Separable, so the
    /// same table serves rows (v) and columns (u).
    /// </summary>
    private static readonly float[] s_cellNormal = BuildCellNormals();

    private static float[] BuildCellNormals()
    {
        var t = new float[TextureCellPx];
        for (int u = 0; u < TextureCellPx; u++) t[u] = TextureCellHeight * (u - (TextureCellPx - 1) * 0.5f);
        return t;
    }

    internal struct DrawRec
    {
        public int X0, Y0, X1, Y1;
        public int Rect;
        public uint Color;
        public uint Color2;
        public byte Style;
        public float Nx0, Ax, Ny0, Ay;
    }

    internal readonly struct Shade
    {
        public readonly float Lx, Ly, Lz, Ia, Is;

        public Shade(TreemapOptions o)
        {
            double lx = o.LightX, ly = o.LightY, lz = o.LightZ;
            double len = Math.Sqrt(lx * lx + ly * ly + lz * lz);
            if (!(len > 0))
            {
                lx = 0;
                ly = 0;
                lz = 1;
                len = 1;
            }
            Lx = (float)(lx / len);
            Ly = (float)(ly / len);
            Lz = (float)(lz / len);
            float b = o.Brightness > 0 ? o.Brightness : 1f;
            Ia = o.AmbientLight * b;
            Is = o.DiffuseLight * b;
        }
    }

    private DrawRec[] _draws = new DrawRec[1024];
    private int _drawCount;
    private int[] _chunkStart = new int[16];
    private int[] _bandOffsets = new int[64];
    private int[] _bandCursor = new int[64];
    private int[] _bandItems = new int[2048];
    private long[] _bandKeys = new long[2048];
    private readonly Action<int> _bandBody;
    private readonly Action<int> _countBody;
    private readonly Action<int> _writeBody;

    // Per-render state, read-only while a parallel pass runs.
    private TreemapLayout? _layout;
    private ColorMap? _colors;
    private nint _pix, _ids;
    private int _pixStride, _idStride, _limit, _width, _height;
    private bool _vector, _cushion;
    private Shade _shade;
    private CancellationToken _ct;

    public TreemapRenderer()
    {
        _bandBody = RasterBand;
        _countBody = CountChunk;
        _writeBody = WriteChunk;
    }

    /// <summary>Forces the scalar path (tests, diagnostics).</summary>
    public bool ForceScalar { get; set; }

    /// <summary>Parallelism of the setup and band passes (-1 = default, 1 = single-threaded).</summary>
    public int MaxDegreeOfParallelism { get; set; } = -1;

    /// <summary>True when the Vector256 path will be used.</summary>
    public bool UsesVectorPath => !ForceScalar && Vector256.IsHardwareAccelerated;

    /// <summary>Setup + bucketing time of the last render.</summary>
    public TimeSpan LastSetupTime { get; private set; }

    /// <summary>Band pass time of the last render.</summary>
    public TimeSpan LastRasterTime { get; private set; }

    public int LastDrawCount => _drawCount;

    /// <summary>
    /// Renders <paramref name="layout"/> into <paramref name="target"/> (clipped to the smaller of the two
    /// sizes; normally they match). Target pixels outside the layout are filled with
    /// <see cref="ColorMap.Background"/> and <see cref="NoRect"/>, so a reused (pooled) buffer never keeps
    /// stale pixels or rect ids there. Raster parameters (shading, lights) come from <paramref name="options"/>,
    /// so shading can change without a relayout.
    /// </summary>
    /// <exception cref="OperationCanceledException">When cancelled (checked per band and every 256 tiles).</exception>
    public void Render(TreemapLayout layout, ColorMap colors, TreemapOptions options, in PixelTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(colors);
        ArgumentNullException.ThrowIfNull(options);
        if (layout.IsReleased) throw new ObjectDisposedException(nameof(TreemapLayout));
        int width = Math.Min(target.Width, layout.Width), height = Math.Min(target.Height, layout.Height);
        if (width <= 0 || height <= 0)
        {
            LastSetupTime = LastRasterTime = default;
            _drawCount = 0;
            if (target.Pixels != null) ClearOutside(in target, 0, 0, colors.Background);
            return;
        }
        if (target.Pixels == null) throw new ArgumentException("The target has no pixel buffer.", nameof(target));
        cancellationToken.ThrowIfCancellationRequested();

        long t0 = Stopwatch.GetTimestamp();
        var po = new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = MaxDegreeOfParallelism };
        _layout = layout;
        _colors = colors;
        _width = width;
        _height = height;
        _cushion = options.Shading == TreemapShading.Cushion;
        _ct = cancellationToken;
        try
        {
            Setup(po);
            Bucket(height);
            long t1 = Stopwatch.GetTimestamp();

            _pix = (nint)target.Pixels;
            _ids = (nint)target.Ids;
            _pixStride = target.PixelStride;
            _idStride = target.IdStride;
            int stride = target.Ids == null ? target.PixelStride : Math.Min(target.PixelStride, target.IdStride);
            // Overrun stores may use the row padding, but never pixels of a wider target that this layout does not cover.
            _limit = width == target.Width ? stride : width;
            _vector = UsesVectorPath;
            _shade = new Shade(options);
            int bands = (height + BandHeight - 1) / BandHeight;
            if (bands == 1 || MaxDegreeOfParallelism == 1)
            {
                for (int b = 0; b < bands; b++) RasterBand(b);
            }
            else
            {
                Parallel.For(0, bands, po, _bandBody);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (width < target.Width || height < target.Height) ClearOutside(in target, width, height, colors.Background);
            LastSetupTime = Stopwatch.GetElapsedTime(t0, t1);
            LastRasterTime = Stopwatch.GetElapsedTime(t1);
        }
        finally
        {
            _layout = null;
            _colors = null;
            _pix = 0;
            _ids = 0;
            _ct = default;
        }
    }

    /// <summary>Span overload: <paramref name="pixels"/> and <paramref name="ids"/> (may be empty) must hold <c>stride * height</c> elements.</summary>
    public void Render(TreemapLayout layout, ColorMap colors, TreemapOptions options, Span<uint> pixels, Span<uint> ids,
        int width, int height, int stride, CancellationToken cancellationToken = default)
    {
        long need = (long)stride * height;
        if (pixels.Length < need) throw new ArgumentException("Pixel buffer is smaller than stride * height.", nameof(pixels));
        if (!ids.IsEmpty && ids.Length < need) throw new ArgumentException("ID buffer is smaller than stride * height.", nameof(ids));
        fixed (uint* p = pixels)
        fixed (uint* i = ids)
        {
            var t = new PixelTarget(p, stride, ids.IsEmpty ? null : i, stride, width, height);
            Render(layout, colors, options, t, cancellationToken);
        }
    }

    /// <summary>Fills the target outside <c>[0, width) x [0, height)</c> with <paramref name="background"/> and <see cref="NoRect"/>.</summary>
    private static void ClearOutside(in PixelTarget t, int width, int height, uint background)
    {
        for (int y = 0; y < t.Height; y++)
        {
            int from = y < height ? width : 0;
            if (from >= t.Width) continue;
            int n = t.Width - from;
            new Span<uint>(t.Pixels + (nint)y * t.PixelStride + from, n).Fill(background);
            if (t.Ids != null) new Span<uint>(t.Ids + (nint)y * t.IdStride + from, n).Fill(NoRect);
        }
    }

    /// <summary>Pixel-center rule: first pixel column/row at or after edge <paramref name="e"/>, clamped to [0, max].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int PixelEdge(float e, int max)
    {
        float v = MathF.Ceiling(e - 0.5f);
        if (!(v > 0)) return 0; // also maps NaN to 0
        return v >= max ? max : (int)v;
    }

    /// <summary>Integer pixel bounds <c>[X0, X1) x [Y0, Y1)</c> of a rect, consistent with the rasterizer.</summary>
    public static (int X0, int Y0, int X1, int Y1) GetPixelBounds(in TmRect rect, int width, int height) =>
        (PixelEdge(rect.X, width), PixelEdge(rect.Y, height), PixelEdge(rect.Right, width), PixelEdge(rect.Bottom, height));

    // ---- setup -----------------------------------------------------------------------------------

    private void Setup(ParallelOptions po)
    {
        int n = _layout!.Count;
        int chunks = (n + SetupChunk - 1) / SetupChunk;
        if (_chunkStart.Length < chunks + 1) _chunkStart = new int[chunks + 1];
        if (chunks <= 1 || MaxDegreeOfParallelism == 1)
        {
            for (int c = 0; c < chunks; c++) CountChunk(c);
        }
        else
        {
            Parallel.For(0, chunks, po, _countBody);
        }
        // _chunkStart[c + 1] holds the count of chunk c: prefix-sum into start offsets.
        _chunkStart[0] = 0;
        for (int c = 0; c < chunks; c++) _chunkStart[c + 1] += _chunkStart[c];
        int total = _chunkStart[chunks];
        if (_draws.Length < total) _draws = new DrawRec[Math.Max(total, _draws.Length * 2)];
        _drawCount = total;
        if (chunks <= 1 || MaxDegreeOfParallelism == 1)
        {
            for (int c = 0; c < chunks; c++) WriteChunk(c);
        }
        else
        {
            Parallel.For(0, chunks, po, _writeBody);
        }
    }

    private void CountChunk(int chunk) => _chunkStart[chunk + 1] = EmitChunk(chunk, null);

    private void WriteChunk(int chunk)
    {
        if (_chunkStart[chunk + 1] == _chunkStart[chunk]) return;
        fixed (DrawRec* d = &_draws[_chunkStart[chunk]])
            EmitChunk(chunk, d);
    }

    /// <summary>Counts (dst == null) or writes the draw records of one rect chunk.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int EmitChunk(int chunk, DrawRec* dst)
    {
        ReadOnlySpan<TmRect> rects = _layout!.Rects;
        ColorMap colors = _colors!;
        int width = _width, height = _height;
        bool cushion = _cushion;
        int start = chunk * SetupChunk, end = Math.Min(rects.Length, start + SetupChunk);
        int k = 0;
        for (int i = start; i < end; i++)
        {
            ref readonly TmRect r = ref rects[i];
            int x0 = PixelEdge(r.X, width), x1 = PixelEdge(r.Right, width);
            if (x0 >= x1) continue;
            int y0 = PixelEdge(r.Y, height), y1 = PixelEdge(r.Bottom, height);
            if (y0 >= y1) continue;

            if (r.Kind == TmKind.Container)
            {
                if (r.PadPx == 0 && r.HeaderPx == 0) continue; // children cover the whole rect
                r.GetContent(out float fx0, out float fy0, out float fx1, out float fy1);
                int cx0 = PixelEdge(fx0, width), cx1 = PixelEdge(fx1, width);
                int cy0 = PixelEdge(fy0, height), cy1 = PixelEdge(fy1, height);
                uint frame = dst != null ? colors.GetFrameColor(r.Depth) : 0;
                if (cx0 >= cx1 || cy0 >= cy1)
                {
                    Fill(dst, ref k, x0, y0, x1, y1, i, frame);
                    continue;
                }
                if (cy0 > y0)
                {
                    if (r.HeaderPx != 0 && cy0 - y0 >= 3)
                    {
                        // 1 px separator in the frame color keeps stacked nested headers apart.
                        Fill(dst, ref k, x0, y0, x1, y0 + 1, i, frame);
                        Fill(dst, ref k, x0, y0 + 1, x1, cy0, i, dst != null ? colors.GetHeaderColor(r.Depth) : 0);
                    }
                    else
                    {
                        Fill(dst, ref k, x0, y0, x1, cy0, i, r.HeaderPx != 0 && dst != null ? colors.GetHeaderColor(r.Depth) : frame);
                    }
                }
                if (cx0 > x0) Fill(dst, ref k, x0, cy0, cx0, cy1, i, frame);
                if (x1 > cx1) Fill(dst, ref k, cx1, cy0, x1, cy1, i, frame);
                if (y1 > cy1) Fill(dst, ref k, x0, cy1, x1, y1, i, frame);
                continue;
            }

            if (dst == null)
            {
                k++;
                continue;
            }
            uint color, color2;
            byte style;
            switch (r.Kind)
            {
                case TmKind.SmallItems:
                    if ((r.Flags & TmRectFlags.Textured) != 0)
                    {
                        color = (r.Flags & TmRectFlags.DominantKey) != 0 ? colors.GetFolderTint(r.ColorKey) : colors.SmallItemsTexture;
                        color2 = ColorMap.Darken(color, 0.78f);
                        style = StyleTexture;
                    }
                    else
                    {
                        color = colors.SmallItems;
                        color2 = colors.SmallItemsHatch;
                        style = StyleHatch;
                    }
                    break;
                case TmKind.FreeSpace:
                    color = colors.FreeSpace;
                    color2 = colors.FreeSpaceHatch;
                    style = StyleHatch;
                    break;
                default:
                    if ((r.Flags & TmRectFlags.CollapsedContainer) == 0) color = colors.GetKeyColor(r.ColorKey);
                    else color = (r.Flags & TmRectFlags.DominantKey) != 0 ? colors.GetFolderTint(r.ColorKey) : colors.FolderLeaf;
                    color2 = ColorMap.Darken(color, 0.7f);
                    style = cushion ? StyleCushion : StyleFlatEdge;
                    break;
            }
            ref DrawRec d = ref dst[k++];
            d.X0 = x0;
            d.Y0 = y0;
            d.X1 = x1;
            d.Y1 = y1;
            d.Rect = i;
            d.Color = color;
            d.Color2 = color2;
            d.Style = style;
            d.Nx0 = (float)-(2.0 * r.S2x * (x0 + 0.5) + r.S1x);
            d.Ax = -2f * r.S2x;
            d.Ny0 = (float)-(2.0 * r.S2y * (y0 + 0.5) + r.S1y);
            d.Ay = -2f * r.S2y;
        }
        return k;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fill(DrawRec* dst, ref int k, int x0, int y0, int x1, int y1, int rect, uint color)
    {
        if (dst != null)
        {
            ref DrawRec d = ref dst[k];
            d.X0 = x0;
            d.Y0 = y0;
            d.X1 = x1;
            d.Y1 = y1;
            d.Rect = rect;
            d.Color = color;
            d.Color2 = color;
            d.Style = StyleFill;
            d.Nx0 = d.Ax = d.Ny0 = d.Ay = 0;
        }
        k++;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Bucket(int height)
    {
        int bands = (height + BandHeight - 1) / BandHeight;
        if (_bandOffsets.Length < bands + 1)
        {
            _bandOffsets = new int[bands + 1];
            _bandCursor = new int[bands + 1];
        }
        Span<int> off = _bandOffsets.AsSpan(0, bands + 1);
        off.Clear();
        DrawRec[] draws = _draws;
        int n = _drawCount;
        for (int i = 0; i < n; i++)
        {
            int b0 = draws[i].Y0 / BandHeight, b1 = (draws[i].Y1 - 1) / BandHeight;
            for (int b = b0; b <= b1; b++) off[b + 1]++;
        }
        for (int b = 0; b < bands; b++) off[b + 1] += off[b];
        int total = off[bands];
        if (_bandItems.Length < total)
        {
            int cap = Math.Max(total, _bandItems.Length * 2);
            _bandItems = new int[cap];
            _bandKeys = new long[cap];
        }
        Span<int> cur = _bandCursor.AsSpan(0, bands + 1);
        off.CopyTo(cur);
        int[] items = _bandItems;
        for (int i = 0; i < n; i++)
        {
            int b0 = draws[i].Y0 / BandHeight, b1 = (draws[i].Y1 - 1) / BandHeight;
            for (int b = b0; b <= b1; b++) items[cur[b]++] = i;
        }
    }

    // ---- band pass -------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void RasterBand(int band)
    {
        CancellationToken ct = _ct;
        if (ct.IsCancellationRequested) return;
        int by0 = band * BandHeight, by1 = Math.Min(by0 + BandHeight, _height);
        int start = _bandOffsets[band], end = _bandOffsets[band + 1];
        DrawRec[] draws = _draws;
        int[] items = _bandItems;
        long[] keys = _bandKeys;

        // Left-to-right order makes the vector overrun stores safe (see remarks).
        for (int k = start; k < end; k++) keys[k] = ((long)draws[items[k]].X0 << 32) | (uint)items[k];
        keys.AsSpan(start, end - start).Sort();

        uint* pix = (uint*)_pix;
        uint* ids = (uint*)_ids;
        int ps = _pixStride, iss = _idStride, limit = _limit;
        bool vec = _vector, cushion = _cushion;
        Shade s = _shade;
        for (int k = start; k < end; k++)
        {
            if ((k & 255) == 0 && ct.IsCancellationRequested) return;
            ref DrawRec d = ref draws[(int)keys[k]];
            int ya = Math.Max(d.Y0, by0), yb = Math.Min(d.Y1, by1);
            switch (d.Style)
            {
                case StyleCushion:
                    if (vec) CushionTileVector(pix, ps, ids, iss, limit, ref d, ya, yb, in s);
                    else CushionTileScalar(pix, ps, ids, iss, ref d, ya, yb, in s);
                    break;
                case StyleFill:
                    FillTile(pix, ps, ids, iss, limit, ref d, ya, yb, vec);
                    break;
                case StyleFlatEdge:
                    FlatEdgeTile(pix, ps, ids, iss, limit, ref d, ya, yb, vec);
                    break;
                case StyleTexture:
                    if (vec) TextureTileVector(pix, ps, ids, iss, limit, ref d, ya, yb, cushion, in s);
                    else TextureTileScalar(pix, ps, ids, iss, ref d, ya, yb, cushion, in s);
                    break;
                default:
                    if (vec) HatchTileVector(pix, ps, ids, iss, limit, ref d, ya, yb, cushion, in s);
                    else HatchTileScalar(pix, ps, ids, iss, ref d, ya, yb, cushion, in s);
                    break;
            }
        }
    }

    // ---- kernels ---------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Pack(int r, int g, int b) => 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;

    /// <summary>Cushion intensity of one pixel (scalar oracle of the vector expression).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Intensity(float nx, float nyL, float ny2, in Shade s)
    {
        float dot = nx * s.Lx + nyL;
        float len2 = nx * nx + ny2;
        float cos = dot / MathF.Sqrt(len2);
        return MathF.Min(s.Ia + s.Is * MathF.Max(cos, 0f), 1f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ShadeColor(uint c, float inten)
    {
        float cr = (c >> 16) & 0xFF, cg = (c >> 8) & 0xFF, cb = c & 0xFF;
        return Pack((int)(inten * cr), (int)(inten * cg), (int)(inten * cb));
    }

    /// <summary>Scalar cushion pixels <c>[from, d.X1)</c> of row <paramref name="y"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CushionRowScalar(uint* prow, uint* irow, int from, ref DrawRec d, int y, in Shade s)
    {
        float ny = d.Ny0 + d.Ay * (float)(y - d.Y0);
        float nyL = ny * s.Ly + s.Lz;
        float ny2 = ny * ny + 1f;
        uint c = d.Color, id = (uint)d.Rect;
        float cr = (c >> 16) & 0xFF, cg = (c >> 8) & 0xFF, cb = c & 0xFF;
        for (int x = from; x < d.X1; x++)
        {
            float inten = Intensity(d.Nx0 + d.Ax * (float)(x - d.X0), nyL, ny2, in s);
            prow[x] = Pack((int)(inten * cr), (int)(inten * cg), (int)(inten * cb));
            if (irow != null) irow[x] = id;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void CushionTileScalar(uint* pix, int ps, uint* ids, int iss, ref DrawRec d, int ya, int yb, in Shade s)
    {
        for (int y = ya; y < yb; y++)
            CushionRowScalar(pix + (nint)y * ps, ids == null ? null : ids + (nint)y * iss, d.X0, ref d, y, in s);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void CushionTileVector(uint* pix, int ps, uint* ids, int iss, int limit, ref DrawRec d, int ya, int yb, in Shade s)
    {
        var eight = Vector256.Create(8f);
        var lane = Vector256.Create(0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f);
        var vnx0 = Vector256.Create(d.Nx0);
        var vax = Vector256.Create(d.Ax);
        var vlx = Vector256.Create(s.Lx);
        var via = Vector256.Create(s.Ia);
        var vis = Vector256.Create(s.Is);
        var one = Vector256.Create(1f);
        uint c = d.Color;
        var vr = Vector256.Create((float)((c >> 16) & 0xFF));
        var vg = Vector256.Create((float)((c >> 8) & 0xFF));
        var vb = Vector256.Create((float)(c & 0xFF));
        var alpha = Vector256.Create(unchecked((int)0xFF000000));
        var vid = Vector256.Create((uint)d.Rect);
        int x0 = d.X0, x1 = d.X1;
        for (int y = ya; y < yb; y++)
        {
            float ny = d.Ny0 + d.Ay * (float)(y - d.Y0);
            var vnyL = Vector256.Create(ny * s.Ly + s.Lz);
            var vny2 = Vector256.Create(ny * ny + 1f);
            uint* prow = pix + (nint)y * ps;
            uint* irow = ids == null ? null : ids + (nint)y * iss;
            var k = lane;
            for (int x = x0; x < x1; x += 8)
            {
                if (x + 8 > limit)
                {
                    CushionRowScalar(prow, irow, x, ref d, y, in s);
                    break;
                }
                var nx = vnx0 + vax * k;
                var dot = nx * vlx + vnyL;
                var len2 = nx * nx + vny2;
                var cos = dot / Vector256.Sqrt(len2);
                var inten = Vector256.Min(via + vis * Vector256.Max(cos, Vector256<float>.Zero), one);
                var ri = Vector256.ConvertToInt32(inten * vr);
                var gi = Vector256.ConvertToInt32(inten * vg);
                var bi = Vector256.ConvertToInt32(inten * vb);
                (alpha | (ri << 16) | (gi << 8) | bi).AsUInt32().Store(prow + x);
                if (irow != null) vid.Store(irow + x);
                k += eight;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FillTile(uint* pix, int ps, uint* ids, int iss, int limit, ref DrawRec d, int ya, int yb, bool vec)
    {
        for (int y = ya; y < yb; y++)
            FillRow(pix + (nint)y * ps, ids == null ? null : ids + (nint)y * iss, d.X0, d.X1, limit, d.Color, (uint)d.Rect, vec);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FlatEdgeTile(uint* pix, int ps, uint* ids, int iss, int limit, ref DrawRec d, int ya, int yb, bool vec)
    {
        uint id = (uint)d.Rect;
        for (int y = ya; y < yb; y++)
        {
            uint* prow = pix + (nint)y * ps;
            uint* irow = ids == null ? null : ids + (nint)y * iss;
            if (y == d.Y0 || y == d.Y1 - 1)
            {
                FillRow(prow, irow, d.X0, d.X1, limit, d.Color2, id, vec);
            }
            else
            {
                FillRow(prow, irow, d.X0, d.X1, limit, d.Color, id, vec);
                prow[d.X0] = d.Color2;
                prow[d.X1 - 1] = d.Color2;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillRow(uint* prow, uint* irow, int x0, int x1, int limit, uint color, uint id, bool vec)
    {
        int x = x0;
        if (vec)
        {
            var vc = Vector256.Create(color);
            var vid = Vector256.Create(id);
            for (; x < x1 && x + 8 <= limit; x += 8)
            {
                vc.Store(prow + x);
                if (irow != null) vid.Store(irow + x);
            }
        }
        for (; x < x1; x++)
        {
            prow[x] = color;
            if (irow != null) irow[x] = id;
        }
    }

    /// <summary>Scalar hatch pixels <c>[from, d.X1)</c> of row <paramref name="y"/> (diagonal stripes, optionally cushioned).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HatchRowScalar(uint* prow, uint* irow, int from, ref DrawRec d, int y, bool cushion, in Shade s)
    {
        uint id = (uint)d.Rect;
        float ny = d.Ny0 + d.Ay * (float)(y - d.Y0);
        float nyL = ny * s.Ly + s.Lz;
        float ny2 = ny * ny + 1f;
        for (int x = from; x < d.X1; x++)
        {
            uint c = ((x + y) & 7) < 2 ? d.Color2 : d.Color;
            if (cushion) c = ShadeColor(c, Intensity(d.Nx0 + d.Ax * (float)(x - d.X0), nyL, ny2, in s));
            prow[x] = c;
            if (irow != null) irow[x] = id;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void HatchTileScalar(uint* pix, int ps, uint* ids, int iss, ref DrawRec d, int ya, int yb, bool cushion, in Shade s)
    {
        for (int y = ya; y < yb; y++)
            HatchRowScalar(pix + (nint)y * ps, ids == null ? null : ids + (nint)y * iss, d.X0, ref d, y, cushion, in s);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void HatchTileVector(uint* pix, int ps, uint* ids, int iss, int limit, ref DrawRec d, int ya, int yb, bool cushion, in Shade s)
    {
        var eight = Vector256.Create(8f);
        var lane = Vector256.Create(0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f);
        var laneI = Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7);
        var seven = Vector256.Create(7);
        var two = Vector256.Create(2);
        var vnx0 = Vector256.Create(d.Nx0);
        var vax = Vector256.Create(d.Ax);
        var vlx = Vector256.Create(s.Lx);
        var via = Vector256.Create(s.Ia);
        var vis = Vector256.Create(s.Is);
        var one = Vector256.Create(1f);
        uint c1 = d.Color, c2 = d.Color2;
        var c1v = Vector256.Create(c1);
        var c2v = Vector256.Create(c2);
        var r1 = Vector256.Create((float)((c1 >> 16) & 0xFF));
        var g1 = Vector256.Create((float)((c1 >> 8) & 0xFF));
        var b1 = Vector256.Create((float)(c1 & 0xFF));
        var r2 = Vector256.Create((float)((c2 >> 16) & 0xFF));
        var g2 = Vector256.Create((float)((c2 >> 8) & 0xFF));
        var b2 = Vector256.Create((float)(c2 & 0xFF));
        var alpha = Vector256.Create(unchecked((int)0xFF000000));
        var vid = Vector256.Create((uint)d.Rect);
        int x0 = d.X0, x1 = d.X1;
        for (int y = ya; y < yb; y++)
        {
            float ny = d.Ny0 + d.Ay * (float)(y - d.Y0);
            var vnyL = Vector256.Create(ny * s.Ly + s.Lz);
            var vny2 = Vector256.Create(ny * ny + 1f);
            uint* prow = pix + (nint)y * ps;
            uint* irow = ids == null ? null : ids + (nint)y * iss;
            var k = lane;
            for (int x = x0; x < x1; x += 8)
            {
                if (x + 8 > limit)
                {
                    HatchRowScalar(prow, irow, x, ref d, y, cushion, in s);
                    break;
                }
                var stripe = Vector256.LessThan((Vector256.Create(x + y) + laneI) & seven, two); // all-ones lanes use Color2
                Vector256<uint> p;
                if (cushion)
                {
                    var nx = vnx0 + vax * k;
                    var dot = nx * vlx + vnyL;
                    var len2 = nx * nx + vny2;
                    var cos = dot / Vector256.Sqrt(len2);
                    var inten = Vector256.Min(via + vis * Vector256.Max(cos, Vector256<float>.Zero), one);
                    var m = stripe.AsSingle();
                    var ri = Vector256.ConvertToInt32(inten * Vector256.ConditionalSelect(m, r2, r1));
                    var gi = Vector256.ConvertToInt32(inten * Vector256.ConditionalSelect(m, g2, g1));
                    var bi = Vector256.ConvertToInt32(inten * Vector256.ConditionalSelect(m, b2, b1));
                    p = (alpha | (ri << 16) | (gi << 8) | bi).AsUInt32();
                }
                else
                {
                    p = Vector256.ConditionalSelect(stripe.AsUInt32(), c2v, c1v);
                }
                p.Store(prow + x);
                if (irow != null) vid.Store(irow + x);
                k += eight;
            }
        }
    }

    /// <summary>
    /// Scalar texture pixels <c>[from, d.X1)</c> of row <paramref name="y"/>: a grid of 8 px cells anchored at the tile's
    /// top-left. Cushion: every cell is a small ridge on top of the tile's cushion (its normal offsets add, as for a
    /// nested tile). Flat: the last row and column of each cell use Color2.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TextureRowScalar(uint* prow, uint* irow, int from, ref DrawRec d, int y, bool cushion, in Shade s)
    {
        uint id = (uint)d.Rect;
        int v = (y - d.Y0) & (TextureCellPx - 1);
        float[] cell = s_cellNormal;
        if (cushion)
        {
            float ny = d.Ny0 + d.Ay * (float)(y - d.Y0);
            ny = ny + cell[v];
            float nyL = ny * s.Ly + s.Lz;
            float ny2 = ny * ny + 1f;
            uint c = d.Color;
            float cr = (c >> 16) & 0xFF, cg = (c >> 8) & 0xFF, cb = c & 0xFF;
            for (int x = from; x < d.X1; x++)
            {
                float nx = d.Nx0 + d.Ax * (float)(x - d.X0);
                nx = nx + cell[(x - d.X0) & (TextureCellPx - 1)];
                float inten = Intensity(nx, nyL, ny2, in s);
                prow[x] = Pack((int)(inten * cr), (int)(inten * cg), (int)(inten * cb));
                if (irow != null) irow[x] = id;
            }
        }
        else
        {
            bool edgeRow = v == TextureCellPx - 1;
            for (int x = from; x < d.X1; x++)
            {
                prow[x] = edgeRow || ((x - d.X0) & (TextureCellPx - 1)) == TextureCellPx - 1 ? d.Color2 : d.Color;
                if (irow != null) irow[x] = id;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void TextureTileScalar(uint* pix, int ps, uint* ids, int iss, ref DrawRec d, int ya, int yb, bool cushion, in Shade s)
    {
        for (int y = ya; y < yb; y++)
            TextureRowScalar(pix + (nint)y * ps, ids == null ? null : ids + (nint)y * iss, d.X0, ref d, y, cushion, in s);
    }

    /// <summary>Vector texture kernel: x steps from X0 by 8, so lane i is cell column i and the cell offsets are one constant vector.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void TextureTileVector(uint* pix, int ps, uint* ids, int iss, int limit, ref DrawRec d, int ya, int yb, bool cushion, in Shade s)
    {
        var eight = Vector256.Create(8f);
        var lane = Vector256.Create(0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f);
        var vcell = Vector256.Create(s_cellNormal.AsSpan());
        var vnx0 = Vector256.Create(d.Nx0);
        var vax = Vector256.Create(d.Ax);
        var vlx = Vector256.Create(s.Lx);
        var via = Vector256.Create(s.Ia);
        var vis = Vector256.Create(s.Is);
        var one = Vector256.Create(1f);
        uint c = d.Color;
        var vr = Vector256.Create((float)((c >> 16) & 0xFF));
        var vg = Vector256.Create((float)((c >> 8) & 0xFF));
        var vb = Vector256.Create((float)(c & 0xFF));
        var alpha = Vector256.Create(unchecked((int)0xFF000000));
        var vid = Vector256.Create((uint)d.Rect);
        // Flat: cells end with one Color2 column (lane 7) and one Color2 row.
        var flatRow = Vector256.Create(d.Color, d.Color, d.Color, d.Color, d.Color, d.Color, d.Color, d.Color2);
        var edgeRow = Vector256.Create(d.Color2);
        float[] cell = s_cellNormal;
        int x0 = d.X0, x1 = d.X1;
        for (int y = ya; y < yb; y++)
        {
            int v = (y - d.Y0) & (TextureCellPx - 1);
            uint* prow = pix + (nint)y * ps;
            uint* irow = ids == null ? null : ids + (nint)y * iss;
            if (!cushion)
            {
                var pv = v == TextureCellPx - 1 ? edgeRow : flatRow;
                for (int x = x0; x < x1; x += 8)
                {
                    if (x + 8 > limit)
                    {
                        TextureRowScalar(prow, irow, x, ref d, y, false, in s);
                        break;
                    }
                    pv.Store(prow + x);
                    if (irow != null) vid.Store(irow + x);
                }
                continue;
            }
            float ny = d.Ny0 + d.Ay * (float)(y - d.Y0);
            ny = ny + cell[v];
            var vnyL = Vector256.Create(ny * s.Ly + s.Lz);
            var vny2 = Vector256.Create(ny * ny + 1f);
            var k = lane;
            for (int x = x0; x < x1; x += 8)
            {
                if (x + 8 > limit)
                {
                    TextureRowScalar(prow, irow, x, ref d, y, true, in s);
                    break;
                }
                var nx = vnx0 + vax * k;
                nx = nx + vcell;
                var dot = nx * vlx + vnyL;
                var len2 = nx * nx + vny2;
                var cos = dot / Vector256.Sqrt(len2);
                var inten = Vector256.Min(via + vis * Vector256.Max(cos, Vector256<float>.Zero), one);
                var ri = Vector256.ConvertToInt32(inten * vr);
                var gi = Vector256.ConvertToInt32(inten * vg);
                var bi = Vector256.ConvertToInt32(inten * vb);
                (alpha | (ri << 16) | (gi << 8) | bi).AsUInt32().Store(prow + x);
                if (irow != null) vid.Store(irow + x);
                k += eight;
            }
        }
    }
}
