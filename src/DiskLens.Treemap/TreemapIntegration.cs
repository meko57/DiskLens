namespace DiskLens.Treemap;

/// <summary>
/// How a WinForms <c>TreemapControl</c> (DiskLens.App) drives this library. This type only carries
/// documentation and a few recommended constants.
/// </summary>
/// <remarks>
/// <para><b>1. Source.</b> Implement <see cref="ITreemapSource"/> as a struct over <c>NodeStore</c>
/// (<c>NodeStoreTreemapSource { NodeStore Store; WeightMode Mode; }</c>): <c>GetChildren</c> =
/// <c>store.GetChildrenOfNode(n)</c> (skip nothing: deleted/secondary children report weight 0),
/// <c>Weight</c> = total Size / Alloc / FileCount by mode (Percent uses Size), <c>IsContainer</c> =
/// <c>IsDir</c>, <c>ColorKey</c> = <c>ExtId</c>, <c>IsSortedDescending</c> = <c>Mode == Size &amp;&amp;
/// Phase == Complete</c>.</para>
/// <para><b>2. Requests.</b> On resize (debounced by <see cref="ResizeDebounceMs"/>), root/mode/option
/// change, theme change or <c>StoreChanged</c> (at most <see cref="LiveRelayoutIntervalMs"/>), submit a
/// <see cref="RenderRequest"/> to one <see cref="RenderJobRunner"/> owned by the control. The layout
/// factory enters <c>store.Lock</c> for reading (blocking is fine on the render thread), builds the key
/// with <see cref="LayoutKey.Create"/> (<c>store.Version</c> as source version) and calls
/// <see cref="LayoutCache.GetOrBuild"/> on the control's <see cref="LayoutCache"/>
/// (<see cref="LayoutFactories.FromSource"/> does exactly this). <b>While the store is scanning</b>
/// (<c>Phase != Complete</c>) the scan writers change sizes and children without bumping
/// <c>store.Version</c>, so a version-keyed cache would keep returning the first layout: pass
/// <c>cache: null</c> (or a per-refresh version) during the scan and use the cache once it is complete.
/// Options are DPI-scaled by the control:
/// <c>MinTilePx = 3 * DeviceDpi / 96</c>, <c>HeaderHeightPx = font height + 2</c>,
/// <c>PaddingPx = 3 * DeviceDpi / 96</c>; set <c>FreeSpaceWeight</c> for volume roots in Size/Allocated mode.
/// The <see cref="ColorMap"/> is created per root (top keys from Core's <c>ExtensionStats</c> of the
/// root, category resolver from the extension name) and per theme (<see cref="ColorMap.WithTheme"/>).</para>
/// <para><b>3. Frames.</b> <c>var frame = await runner.Submit(req)</c> on the UI thread; <c>null</c> means
/// superseded: ignore. Otherwise swap it in and dispose the previous frame. The frame's pixels are
/// top-down BGRA32 rows of <see cref="TreemapFrame.Stride"/> pixels.</para>
/// <para><b>4. Blit.</b> Either keep a DIB section (<c>CreateDIBSection</c>, 32 bpp, <c>biHeight = -height</c>)
/// as the display buffer and copy/compose the frame into it once per frame
/// (<see cref="TreemapOverlay.Copy"/> or <see cref="TreemapOverlay.Highlight"/>), then <c>BitBlt</c> it in
/// <c>OnPaint</c>; or blit the frame directly with <c>SetDIBitsToDevice</c> using a BITMAPINFOHEADER with
/// <c>biWidth = Stride</c>, <c>biHeight = -Height</c>, <c>biBitCount = 32</c>, <c>BI_RGB</c>, source rect
/// <c>Width x Height</c>. While a resize is pending, show the last frame stretched with
/// <c>StretchBlt</c> (<c>SetStretchBltMode(HALFTONE)</c> or COLORONCOLOR for speed) from the DIB section
/// until the new frame arrives. Set <c>ControlStyles.Opaque | AllPaintingInWmPaint | UserPaint</c>
/// and skip <c>OnPaintBackground</c>.</para>
/// <para><b>5. Overlays without re-render.</b> Hover and selection outlines: GDI rectangles over the
/// blitted image at <see cref="TreemapRenderer.GetPixelBounds"/> of the rect (invalidate only the old and
/// new outline areas). Selection from the tree: <see cref="HitTester.FindRect"/> with the store's parent
/// function outlines the node, or its nearest visible ancestor / SmallItems tile when culled.
/// Extension highlight (Dosya Türleri / legend click): <see cref="TreemapOverlay.BuildKeyMask"/> +
/// <see cref="TreemapOverlay.Highlight"/> from the frame into the DIB section; clearing it copies the
/// frame back. Labels: <see cref="LabelPlanner.Plan"/> after each frame (cache text widths per node),
/// then <c>TextRenderer.DrawText</c> into the DIB section's DC.</para>
/// <para><b>5b. Polish.</b> Folder leaves are tinted by their dominant content (implement
/// <see cref="ITreemapSource.DominantColorKey"/> over the store for an O(depth) walk, or let the builder walk). A chain
/// head's header (<see cref="TmRectFlags.ChainedHeader"/>) is labeled with the joined path from the head down to
/// <see cref="HitTester.ChainTail"/> and the tail's size; resolve pointer hits with <see cref="HitTester.HitTestTarget"/>
/// so the header means the tail (hover, tooltip, click, drill) and the frame means the head. Label SmallItems tiles
/// with count and total size; a <see cref="TmRectFlags.Textured"/> one is large enough to show it.</para>
/// <para><b>6. Input.</b> Mouse move: <see cref="TreemapFrame.HitTest"/> (O(1)) → hover rect; start a
/// <see cref="TooltipDelayMs"/> timer for the tooltip (path, Size, Allocated, % of parent, Files, Last
/// Modified, type; SmallItems: "N küçük öğe · X GB" from <see cref="TmRect.ItemCount"/> and
/// <see cref="TmRect.Weight"/>). Single click selects (SmallItems selects its parent =
/// <see cref="TmRect.Node"/>; FreeSpace is not selectable). Double-click / Enter re-roots and pushes
/// history; XButton1/2 = Back/Forward. Coordinates from a stretched (stale) frame must be scaled by
/// <c>frame.Width / ClientSize.Width</c> before hit testing.</para>
/// <para><b>7. Threading.</b> The runner owns its builder and renderer; never call
/// <see cref="TreemapLayoutBuilder"/> or <see cref="TreemapRenderer"/> instances from two threads. The UI
/// thread never takes the store's write lock and paints only cached frames, so a busy store
/// (finalize, live batch) cannot stall painting. Before disposing a store that a submitted factory
/// reads (new scan, window close): <c>runner.Cancel()</c>, <c>await runner.WaitForIdleAsync()</c>, clear
/// the <see cref="LayoutCache"/>, then dispose the store; a cancelled build keeps reading the source
/// until its next cancellation check, and the store's arrays are native memory.</para>
/// </remarks>
public static class TreemapIntegration
{
    /// <summary>Debounce for resize-driven renders (the stretched old frame is shown meanwhile).</summary>
    public const int ResizeDebounceMs = 50;

    /// <summary>Hover delay before the tooltip appears.</summary>
    public const int TooltipDelayMs = 400;

    /// <summary>Minimum interval between live-update relayouts.</summary>
    public const int LiveRelayoutIntervalMs = 1000;
}
