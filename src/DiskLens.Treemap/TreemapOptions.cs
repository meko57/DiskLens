namespace DiskLens.Treemap;

/// <summary>Shading of leaf tiles.</summary>
public enum TreemapShading : byte
{
    /// <summary>Cushion (van Wijk &amp; van de Wetering) shading.</summary>
    Cushion = 0,
    /// <summary>Solid fill with a 1 px darker edge.</summary>
    Flat = 1,
}

/// <summary>How containers are shown.</summary>
public enum TreemapLayoutMode : byte
{
    /// <summary>Containers of at least NestedMinWidthPx x NestedMinHeightPx get padding and a header strip; smaller ones are drawn as folder leaves.</summary>
    Nested = 0,
    /// <summary>Classic cushion treemap: containers have no frame; only leaves are visible.</summary>
    LeavesOnly = 1,
}

/// <summary>
/// Immutable treemap settings. Every pixel value is in device pixels: the caller scales them for DPI
/// (for example <c>MinTilePx = 3 * dpi / 96</c>, <c>HeaderHeightPx = fontHeight + 2</c>).
/// </summary>
public sealed record TreemapOptions
{
    /// <summary>Defaults from the plan (cushion, nested, headers on, 3 px minimum tile).</summary>
    public static TreemapOptions Default { get; } = new();

    public TreemapShading Shading { get; init; } = TreemapShading.Cushion;
    public TreemapLayoutMode Layout { get; init; } = TreemapLayoutMode.Nested;

    /// <summary>Header strips on nested containers (drawn only when the container is at least 3x the header height tall).</summary>
    public bool ShowHeaders { get; init; } = true;

    /// <summary>Whether the UI draws labels (consumed by <see cref="LabelPlanner"/>).</summary>
    public bool ShowLabels { get; init; } = true;

    /// <summary>Children whose area would be below MinTilePx^2 are merged into one "N small items" tile.</summary>
    public float MinTilePx { get; init; } = 3f;

    /// <summary>Header strip height (font height + 2, DPI-scaled). Capped at 255.</summary>
    public int HeaderHeightPx { get; init; } = 16;

    /// <summary>Nested padding at depth 1; depth d gets <c>max(1, PaddingPx - d/2)</c>. 0 disables padding.</summary>
    public int PaddingPx { get; init; } = 3;

    /// <summary>Minimum container width for nesting (smaller containers are drawn as folder leaves).</summary>
    public int NestedMinWidthPx { get; init; } = 40;

    /// <summary>Minimum container height for nesting.</summary>
    public int NestedMinHeightPx { get; init; } = 24;

    /// <summary>Containers at this depth (root = 0) are not expanded.</summary>
    public int MaxDepth { get; init; } = 255;

    /// <summary>Upper bound for the rect count; containers that would exceed it are drawn as leaves.</summary>
    public int MaxRects { get; init; } = 1 << 20;

    /// <summary>Cushion height H.</summary>
    public float CushionHeight { get; init; } = 0.38f;

    /// <summary>Cushion falloff F per depth level (h = H * F^depth).</summary>
    public float CushionFalloff { get; init; } = 0.91f;

    /// <summary>Ambient intensity Ia.</summary>
    public float AmbientLight { get; init; } = 0.15f;

    /// <summary>Diffuse intensity Is.</summary>
    public float DiffuseLight { get; init; } = 0.85f;

    /// <summary>
    /// Raster-only multiplier on the cushion intensity (result clamped to 1). 1 keeps the plain
    /// van Wijk formula; values around 1.2-1.4 give the brighter WinDirStat-like look.
    /// </summary>
    public float Brightness { get; init; } = 1f;

    public float LightX { get; init; } = -1f;
    public float LightY { get; init; } = -1f;
    public float LightZ { get; init; } = 10f;

    /// <summary>When &gt; 0, the root gets a pseudo "free space" child of this weight (volume roots in Size/Allocated mode).</summary>
    public long FreeSpaceWeight { get; init; }

    /// <summary>Label cap for <see cref="LabelPlanner"/>.</summary>
    public int MaxLabels { get; init; } = 1500;

    /// <summary>
    /// Tint folder leaves (containers drawn as one tile) by their dominant content: the color key at the end of the
    /// largest-weight child chain (<see cref="ITreemapSource.DominantColorKey"/>), drawn a little desaturated and darker
    /// than a real file (<see cref="ColorMap.GetFolderTint"/>). Off: the plain <see cref="ColorMap.FolderLeaf"/> gray.
    /// </summary>
    public bool TintCollapsedFolders { get; init; } = true;

    /// <summary>
    /// Merge chains of nested containers whose content is (almost) only one child container into one header showing
    /// the joined path (see <see cref="TmRectFlags.ChainedHeader"/>). Needs <see cref="ShowHeaders"/>.
    /// </summary>
    public bool MergeHeaderChains { get; init; } = true;

    /// <summary>
    /// Draw large SmallItems tiles (each side at least a third of <see cref="TextureMinPx"/>, and an area of at least
    /// <c>TextureMinPx²</c> or 2 % of the view) as a fine cushion texture of 8 px cells, tinted by the dominant key of
    /// their largest merged items, instead of the hatch. Smaller and thin ones keep the hatch.
    /// </summary>
    public bool TextureSmallItems { get; init; } = true;

    /// <summary>Size threshold of <see cref="TextureSmallItems"/> (device pixels; clamped to 8..4096).</summary>
    public int TextureMinPx { get; init; } = 64;

    /// <summary>
    /// Deterministic hash of every field that changes the layout geometry or cushion coefficients
    /// (not shading, lights or labels). Used in <see cref="LayoutKey"/>.
    /// </summary>
    public long LayoutHash
    {
        get
        {
            ulong h = 14695981039346656037UL;
            Mix(ref h, (ulong)Layout);
            Mix(ref h, ShowHeaders ? 1UL : 0UL);
            Mix(ref h, BitConverter.SingleToUInt32Bits(MinTilePx));
            Mix(ref h, (ulong)(uint)HeaderHeightPx);
            Mix(ref h, (ulong)(uint)PaddingPx);
            Mix(ref h, (ulong)(uint)NestedMinWidthPx);
            Mix(ref h, (ulong)(uint)NestedMinHeightPx);
            Mix(ref h, (ulong)(uint)MaxDepth);
            Mix(ref h, (ulong)(uint)MaxRects);
            Mix(ref h, BitConverter.SingleToUInt32Bits(CushionHeight));
            Mix(ref h, BitConverter.SingleToUInt32Bits(CushionFalloff));
            Mix(ref h, (ulong)FreeSpaceWeight);
            Mix(ref h, (TintCollapsedFolders ? 1UL : 0UL) | (MergeHeaderChains ? 2UL : 0UL) | (TextureSmallItems ? 4UL : 0UL));
            Mix(ref h, (ulong)(uint)TextureMinPx);
            return (long)h;
        }
    }

    private static void Mix(ref ulong h, ulong v)
    {
        h ^= v;
        h *= 1099511628211UL;
        h ^= h >> 31;
    }
}
