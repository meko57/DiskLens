namespace DiskLens.Treemap;

/// <summary>O(1) hit testing through the ID buffer, and node-to-rect lookups for outlines.</summary>
public static class HitTester
{
    public const int None = -1;

    /// <summary>Rect index under pixel (x, y) of a rendered frame, or -1.</summary>
    public static unsafe int HitTest(TreemapFrame frame, int x, int y)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.IsDisposed || (uint)x >= (uint)frame.Width || (uint)y >= (uint)frame.Height) return None;
        uint id = frame.Ids[(nint)y * frame.Stride + x];
        var layout = frame.Layout;
        if (id == TreemapRenderer.NoRect || layout == null || id >= (uint)layout.Count) return None;
        return (int)id;
    }

    /// <summary>Rect index under pixel (x, y) of a caller-owned target, or -1.</summary>
    public static unsafe int HitTest(in PixelTarget target, int x, int y)
    {
        if (target.Ids == null || (uint)x >= (uint)target.Width || (uint)y >= (uint)target.Height) return None;
        uint id = target.Ids[(nint)y * target.IdStride + x];
        return id == TreemapRenderer.NoRect ? None : (int)id;
    }

    /// <summary>Node under pixel (x, y): the rect's node (SmallItems: the parent container; FreeSpace: <see cref="TmRect.NoNode"/>).</summary>
    public static uint HitTestNode(TreemapFrame frame, int x, int y)
    {
        int i = HitTest(frame, x, y);
        return i < 0 ? TmRect.NoNode : frame.Layout![i].Node;
    }

    /// <summary>
    /// Deepest member of the header chain that starts at <paramref name="rectIndex"/>: follows the first child while it is
    /// an expanded container marked <see cref="TmRectFlags.ChainedHeader"/> (O(chain length)). Returns the index itself
    /// when nothing is chained to it, and -1 for an invalid index.
    /// </summary>
    public static int ChainTail(TreemapLayout layout, int rectIndex)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if ((uint)rectIndex >= (uint)layout.Count) return None;
        int i = rectIndex;
        while (true)
        {
            ref readonly TmRect r = ref layout[i];
            if (r.Kind != TmKind.Container || r.ItemCount <= 0) return i;
            int c = r.FirstChild;
            if ((uint)c >= (uint)layout.Count || !layout[c].IsChained) return i;
            i = c;
        }
    }

    /// <summary>
    /// The rect a click at layout pixel (x, y) on rect <paramref name="rectIndex"/> means: inside the header strip of a
    /// chain head, the chain's deepest container (the header labels its path and size); otherwise the rect itself.
    /// </summary>
    public static int ResolveTarget(TreemapLayout layout, int rectIndex, float x, float y)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if ((uint)rectIndex >= (uint)layout.Count) return None;
        ref readonly TmRect r = ref layout[rectIndex];
        if (r.Kind != TmKind.Container || r.HeaderPx == 0) return rectIndex;
        // Pixel-center rule, as the rasterizer: header rows are [Y0, ceil(Y + HeaderPx - 0.5)).
        int y1 = TreemapRenderer.PixelEdge(r.Y + r.HeaderPx, layout.Height);
        return y < y1 ? ChainTail(layout, rectIndex) : rectIndex;
    }

    /// <summary>Rect under pixel (x, y) of a rendered frame resolved by <see cref="ResolveTarget"/>, or -1.</summary>
    public static int HitTestTarget(TreemapFrame frame, int x, int y)
    {
        int i = HitTest(frame, x, y);
        return i < 0 ? None : ResolveTarget(frame.Layout!, i, x, y);
    }

    /// <summary>
    /// Rect that represents <paramref name="node"/>: its own rect, or for a node without one (culled,
    /// or inside a collapsed folder) the nearest ancestor's rect. When that ancestor is expanded the
    /// node was merged into its SmallItems tile, which is returned instead. -1 when no ancestor of
    /// the node is in the layout.
    /// </summary>
    /// <param name="parentOf">Parent of a node, <paramref name="noNode"/> for the top.</param>
    public static int FindRect(TreemapLayout layout, uint node, Func<uint, uint> parentOf, uint noNode = TmRect.NoNode)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(parentOf);
        if (layout.TryGetRect(node, out int self)) return self;
        uint cur = node;
        for (int guard = 0; guard < 1 << 16; guard++)
        {
            uint p = parentOf(cur);
            if (p == noNode || p == cur) return None;
            if (layout.TryGetRect(p, out int idx))
            {
                ref readonly TmRect r = ref layout[idx];
                if (r.Kind == TmKind.Container && r.ItemCount > 0)
                {
                    ref readonly TmRect last = ref layout[r.FirstChild + r.ItemCount - 1];
                    if (last.Kind == TmKind.SmallItems) return r.FirstChild + r.ItemCount - 1;
                }
                return idx;
            }
            cur = p;
        }
        return None;
    }
}
