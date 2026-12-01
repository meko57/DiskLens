using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DiskLens.Treemap;

/// <summary>Kind of a layout rect.</summary>
public enum TmKind : byte
{
    /// <summary>A file, or a container drawn as a folder leaf (see <see cref="TmRectFlags.CollapsedContainer"/>).</summary>
    Leaf = 0,
    /// <summary>An expanded container: children are <c>[FirstChild, FirstChild + ItemCount)</c>.</summary>
    Container = 1,
    /// <summary>"N small items": the culled children of the parent. <see cref="TmRect.Node"/> is the parent node.</summary>
    SmallItems = 2,
    /// <summary>Free-space pseudo tile (root level only). <see cref="TmRect.Node"/> is <see cref="TmRect.NoNode"/>.</summary>
    FreeSpace = 3,
}

[Flags]
public enum TmRectFlags : byte
{
    None = 0,
    /// <summary>A container drawn as a leaf: too small to nest (lazy depth), at MaxDepth, empty, or every child culled.</summary>
    CollapsedContainer = 1,
    /// <summary>Not expanded because <see cref="TreemapOptions.MaxRects"/> was reached.</summary>
    Truncated = 2,
    /// <summary>
    /// <see cref="TmRect.ColorKey"/> holds the dominant content key of a collapsed container or a textured SmallItems
    /// tile (<see cref="TreemapOptions.TintCollapsedFolders"/>); the tile is drawn in <see cref="ColorMap.GetFolderTint"/>.
    /// </summary>
    DominantKey = 4,
    /// <summary>
    /// An expanded container whose header is merged into its parent's header (<see cref="TreemapOptions.MergeHeaderChains"/>):
    /// it is the parent's first (largest) child and fills the parent's content except for a strip thinner than a header.
    /// It has no header of its own, and no padding when it is the parent's only child. The chain's head (the nearest
    /// ancestor with a header) labels the joined path; <see cref="HitTester.ChainTail"/> finds the deepest member.
    /// </summary>
    ChainedHeader = 8,
    /// <summary>A large SmallItems tile drawn as a fine cushion texture (<see cref="TreemapOptions.TextureSmallItems"/>).</summary>
    Textured = 16,
}

/// <summary>
/// One layout rectangle (64 bytes). Edges are stored as <c>X, Y, Right, Bottom</c> so that neighbours
/// share bit-identical float edges; the rasterizer maps an edge <c>e</c> to pixel <c>ceil(e - 0.5)</c>
/// (pixel-center rule), so the tiles of a container partition its content pixels exactly.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct TmRect
{
    /// <summary>Node id of pseudo tiles (free space).</summary>
    public const uint NoNode = uint.MaxValue;

    public float X;
    public float Y;
    public float Right;
    public float Bottom;

    /// <summary>Accumulated cushion coefficients: surface z = S2x*x^2 + S1x*x + S2y*y^2 + S1y*y (pixel coordinates).</summary>
    public float S1x;
    public float S2x;
    public float S1y;
    public float S2y;

    /// <summary>Weight of the tile (for SmallItems: the merged weight).</summary>
    public long Weight;

    /// <summary>Source node (SmallItems: the parent container's node; FreeSpace: <see cref="NoNode"/>).</summary>
    public uint Node;

    /// <summary>Index of the parent rect, -1 for the root.</summary>
    public int Parent;

    /// <summary>Containers: index of the first child rect (children are contiguous), else -1.</summary>
    public int FirstChild;

    /// <summary>Containers: number of child rects (including the SmallItems tile). SmallItems: number of merged children.</summary>
    public int ItemCount;

    public ushort Depth;

    /// <summary>
    /// Leaves: <see cref="ITreemapSource.ColorKey"/>. Collapsed containers and textured SmallItems tiles: the dominant
    /// content key when <see cref="TmRectFlags.DominantKey"/> is set. 0 otherwise (containers, pseudo tiles).
    /// </summary>
    public ushort ColorKey;

    public TmKind Kind;
    public TmRectFlags Flags;

    /// <summary>Header strip height of an expanded container (0 = none).</summary>
    public byte HeaderPx;

    /// <summary>Padding of an expanded container.</summary>
    public byte PadPx;

    public readonly float W
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Right - X;
    }

    public readonly float H
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Bottom - Y;
    }

    public readonly float Area => (Right - X) * (Bottom - Y);

    /// <summary>True for expanded containers and folder leaves.</summary>
    public readonly bool IsFolder => Kind == TmKind.Container || (Flags & TmRectFlags.CollapsedContainer) != 0;

    /// <summary>True when <see cref="ColorKey"/> is a dominant content key (tinted folder leaf or textured SmallItems).</summary>
    public readonly bool HasDominantKey => (Flags & TmRectFlags.DominantKey) != 0;

    /// <summary>True for a container whose header is merged into its parent's header (see <see cref="TmRectFlags.ChainedHeader"/>).</summary>
    public readonly bool IsChained => Kind == TmKind.Container && (Flags & TmRectFlags.ChainedHeader) != 0;

    public readonly bool Contains(float px, float py) => px >= X && px < Right && py >= Y && py < Bottom;

    /// <summary>
    /// Content rect of an expanded container (inside header and padding). The layout builder and the
    /// rasterizer both use this exact expression, so the children's outer edges and the frame's inner
    /// edges are bit-identical.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void GetContent(out float x0, out float y0, out float x1, out float y1)
    {
        float pad = PadPx;
        x0 = X + pad;
        y0 = Y + (HeaderPx != 0 ? HeaderPx : pad);
        x1 = Right - pad;
        y1 = Bottom - pad;
    }
}
