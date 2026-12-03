using System.Text;
using DiskLens.App.Interop;
using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.App.Settings;
using DiskLens.App.Theming;
using DiskLens.Core.Format;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Core.Stats;
using DiskLens.Treemap;
using AppShading = DiskLens.App.Settings.TreemapShading;
using TmShading = DiskLens.Treemap.TreemapShading;

namespace DiskLens.App.Controls.Treemap;

/// <summary>Treemap options of the Options dialog (Ağaç harita tab).</summary>
internal sealed record TreemapViewSettings
{
    public TmShading Shading { get; init; } = TmShading.Cushion;
    public TreemapLayoutMode Layout { get; init; } = TreemapLayoutMode.Nested;
    public bool Headers { get; init; } = true;
    public bool Labels { get; init; } = true;
    public bool Legend { get; init; } = true;
    public bool FreeSpace { get; init; } = true;
    /// <summary>Minimum tile edge in logical pixels (DPI-scaled by the control).</summary>
    public int MinTilePx { get; init; } = 3;

    public static TreemapViewSettings From(AppSettings s)
    {
        ArgumentNullException.ThrowIfNull(s);
        return new TreemapViewSettings
        {
            Shading = s.TreemapShading == AppShading.Flat ? TmShading.Flat : TmShading.Cushion,
            Layout = s.TreemapLayout == TreemapLayoutKind.LeavesOnly ? TreemapLayoutMode.LeavesOnly : TreemapLayoutMode.Nested,
            Headers = s.TreemapHeaders,
            Labels = s.TreemapLabels,
            Legend = s.TreemapLegend,
            FreeSpace = s.TreemapFreeSpace,
            MinTilePx = Math.Clamp(s.TreemapMinTilePx, 1, 32),
        };
    }
}

/// <summary>What a frame was rendered for (frames of a replaced store are dropped on arrival).</summary>
internal sealed record FrameTag(long StoreGen, uint Root, TreemapWeight Weight, bool Complete);

/// <summary>
/// The WinForms treemap (plan §4, design §5, UX critique 2–4), driven exactly as
/// <see cref="TreemapIntegration"/> documents: a <see cref="NodeStoreTreemapSource"/> laid out and rastered by one
/// single-flight <see cref="RenderJobRunner"/> (store read lock inside the layout factory, <see cref="LayoutCache"/> only
/// for complete stores), the frame copied or highlighted into a DIB section, labels drawn with GDI, blitted with
/// SetDIBitsToDevice (the stale frame is stretched during the 50 ms resize debounce). Hover and selection outlines,
/// the tooltip and the legend are painted over the cached image without re-rendering.
/// </summary>
/// <remarks>
/// <para><b>Selection state machine:</b> single click → <see cref="SelectionService.SelectFromTreemap"/>; double-click
/// or Enter → <see cref="SelectionService.DrillFromTreemap"/>; the control re-renders on
/// <see cref="SelectionService.TreemapRootChanged"/> and outlines on <see cref="SelectionService.SelectionChanged"/>.
/// XButton1/2 are handled by the main window's message filter (Back/Forward). Pointer hits go through
/// <see cref="HitTester.HitTestTarget"/>: the header of a merged folder chain ("a\b\c · size") means its deepest folder c
/// for hover, tooltip, click and drill, while the head's frame still means the head.</para>
/// <para><b>Store lifetime:</b> the control holds its own <see cref="StoreLease"/> reference. On a store swap it cancels
/// the runner, waits until the runner is idle and only then releases the old reference, so a layout that is still
/// reading the old store never sees freed memory. Layout-cache keys carry a store generation, so layouts of two stores
/// can never be confused.</para>
/// </remarks>
internal sealed class TreemapControl : Control, IThemedControl
{
    /// <summary>Label cap per frame (they are planned and drawn on the UI thread).</summary>
    public const int MaxLabels = 800;
    private const int StoreGenShift = 40;
    private const long VersionMask = (1L << StoreGenShift) - 1;
    private const int MaxLegendRows = 2; // the strip overlays the map: never more than two rows
    /// <summary>A complete store's map that has not changed for this long gives back its spare frame buffer.</summary>
    internal const int PoolTrimDelayMs = 2000;

    private readonly SelectionService _selection;
    private readonly ViewOptions _view;
    private readonly IconCache? _icons;
    /// <summary>The runner's frame buffers (owned here so idle and hidden phases can give them back).</summary>
    private readonly TreemapFramePool _pool = new(2);
    private readonly RenderJobRunner _runner;
    private readonly LayoutCache _cache = new(8);
    private readonly LabelPlanner _planner = new();
    private readonly List<LabelPlacement> _placements = [];
    private readonly Dictionary<int, string> _labelText = [];
    private readonly System.Windows.Forms.Timer _resizeTimer = new() { Interval = TreemapIntegration.ResizeDebounceMs };
    private readonly System.Windows.Forms.Timer _tipTimer = new() { Interval = TreemapIntegration.TooltipDelayMs };
    private readonly System.Windows.Forms.Timer _relayoutTimer = new() { Interval = TreemapIntegration.LiveRelayoutIntervalMs };
    private readonly System.Windows.Forms.Timer _labelRetry = new() { Interval = 40 };
    private readonly System.Windows.Forms.Timer _poolTrimTimer = new() { Interval = PoolTrimDelayMs };
    private readonly List<(Rectangle Bounds, int Index)> _legendHits = [];

    private StoreLease? _lease;
    private NodeStore? _store;
    private VolumeInfo? _volume;
    private long _storeGen;
    private uint _root = NodeStore.None;

    private TreemapViewSettings _settings = new();
    private Palette _p = ThemeManager.Current;
    private TreemapTheme _theme = ThemeManager.IsDark ? TreemapTheme.Dark : TreemapTheme.Light;

    private ColorMap _colors = ColorMap.Create([], null, ThemeManager.IsDark ? TreemapTheme.Dark : TreemapTheme.Light);
    private ColorCategoryResolver? _resolver;
    private KeyWeight[] _legendWeights = [];
    private LegendItem[] _legendItems = [];
    private (long Gen, uint Root, TreemapWeight Weight) _colorsKey = (-1, NodeStore.None, TreemapWeight.Size);
    private (long Gen, uint Root, TreemapWeight Weight)? _colorJob;

    private TreemapFrame? _frame;
    private FrameTag? _frameTag;
    private DibSection? _display;
    private long _lastSubmitMs = long.MinValue / 2;
    private byte[]? _mask;

    private nint _hfont;
    private int _fontHeight = 15;
    private readonly int[] _charWidths = new int[65536];
    private readonly bool[] _charBlocks = new bool[256];

    private int _hoverRect = -1;
    private int _selRect = -1;
    private Point _mouse;
    private bool _mouseInside;
    private string? _tipText;
    private Rectangle _tipBounds;
    private int _highlightExt = -1;
    private ColorCategory? _highlightCat;
    private int _hoverLegend = -1;
    private Rectangle _legendBounds;
    private bool _legendDirty = true;
    private int _legendWidth = -1, _legendHeight = -1;
    private int _legendReserve; // height of the legend strip below the map (0 = hidden)
    private bool _suspended;

    public TreemapControl(SelectionService selection, ViewOptions view, IconCache? icons = null)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(view);
        _selection = selection;
        _view = view;
        _icons = icons;
        _runner = new RenderJobRunner(_pool);
        SetStyle(ControlStyles.Opaque | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.Selectable | ControlStyles.ResizeRedraw | ControlStyles.StandardClick | ControlStyles.StandardDoubleClick, true);
        TabStop = true;
        AccessibleRole = AccessibleRole.Graphic;
        AccessibleName = Loc.T(S.AccTreemap);
        BackColor = _p.Back;

        _resizeTimer.Tick += (_, _) => { _resizeTimer.Stop(); RequestRender(); };
        _tipTimer.Tick += (_, _) => { _tipTimer.Stop(); ShowTip(); };
        _relayoutTimer.Tick += (_, _) => { _relayoutTimer.Stop(); RequestRender(); };
        _labelRetry.Tick += (_, _) => { _labelRetry.Stop(); ComposeDisplay(); Invalidate(); };
        _poolTrimTimer.Tick += (_, _) =>
        {
            _poolTrimTimer.Stop();
            if (_runner.IsBusy || _inFlight > 0) return;
            _pool.Trim();
        };

        _selection.TreemapRootChanged += OnRootChanged;
        _selection.SelectionChanged += OnSelectionChanged;
        _selection.ExtensionHighlightChanged += OnExtensionHighlightChanged;
        _view.Changed += OnViewChanged;
    }

    // ---- public surface ------------------------------------------------------------------------

    /// <summary>
    /// Right-click on a tile, or Apps / Shift+F10 (screen point, node, what was hit; SmallItems: the node is the container
    /// of the merged items). The owner shows the shared menu.
    /// </summary>
    public event Action<Point, uint, TreemapHitKind>? ContextMenuRequested;

    /// <summary>
    /// Del (Keys.Delete), Shift+Del (Keys.Shift | Keys.Delete), Ctrl+C (Keys.C) or Alt+Enter (Keys.Enter) on the
    /// selection: node, and whether it was selected through an "N small items" tile (the container then stands for the
    /// merged items, so neither Del nor Shift+Del may delete it).
    /// </summary>
    public event Action<Keys, uint, bool>? ShellKeyRequested;

    /// <summary>
    /// The free bytes of a volume for the free-space tile (null: the scan-time <see cref="VolumeInfo.FreeBytes"/>); the
    /// owner supplies the value it refreshes while live updates run.
    /// </summary>
    public Func<VolumeInfo, long>? FreeBytesOf { get; set; }

    /// <summary>Test switch (<c>--inject-fault render</c>): every layout job throws on the render thread.</summary>
    internal bool InjectRenderFault { get; set; }

    /// <summary>The selection came from an "N small items" tile (its container), and is still selected.</summary>
    internal bool SelectionIsAggregate => _aggregateSelection != NodeStore.None && _aggregateSelection == _selection.Selection;

    private uint _aggregateSelection = NodeStore.None;

    /// <summary>The color map changed (File Types swatches repaint).</summary>
    public event Action? ColorsChanged;

    /// <summary>A new frame is on screen (diagnostics and tests).</summary>
    public event Action? FrameShown;

    /// <summary>The render job faulted (the previous frame stays).</summary>
    public event Action<Exception>? RenderFailed;

    public uint Root => _root;
    public NodeStore? Store => _store;
    public ColorMap Colors => _colors;
    public IReadOnlyList<LegendItem> Legend => _legendItems;
    public TreemapViewSettings Settings => _settings;

    /// <summary>Frames shown so far (tests).</summary>
    internal int FramesShown { get; private set; }

    internal TreemapFrame? CurrentFrame => _frame;
    internal FrameTag? CurrentFrameTag => _frameTag;
    internal int HoverRect => _hoverRect;
    internal int SelectionRect => _selRect;
    internal int LabelCount => _placements.Count;
    internal string? TooltipText => _tipText;

    /// <summary>The label drawn on rect <paramref name="rectIndex"/> of the current frame, or null (tests).</summary>
    internal string? LabelTextOf(int rectIndex) => _labelText.TryGetValue(rectIndex, out string? t) ? t : null;

    /// <summary>Client bounds of legend entry <paramref name="index"/> (tests), or empty when it is not shown.</summary>
    internal Rectangle LegendItemBounds(int index)
    {
        LayoutLegend();
        foreach (var (r, i) in _legendHits)
            if (i == index) return r;
        return Rectangle.Empty;
    }

    /// <summary>Client bounds of the whole legend strip (tests), or empty when it is not shown.</summary>
    internal Rectangle LegendBounds
    {
        get
        {
            LayoutLegend();
            return _legendBounds;
        }
    }

    internal int HighlightedExtension => _highlightExt;
    internal ColorCategory? HighlightedCategory => _highlightCat;

    /// <summary>UI-thread time of the last frame composition (copy/highlight + labels), in ms.</summary>
    internal double LastComposeMs { get; private set; }
    /// <summary>A render or color job is running, or a finished frame has not been received on the UI thread yet.</summary>
    internal bool IsRenderBusy => _inFlight > 0 || _colorJob != null || _runner.IsBusy;

    private int _inFlight;

    /// <summary>Weight of the tiles (the view mode; Percent uses Size).</summary>
    public TreemapWeight Weight => NodeStoreTreemapSource.WeightFor(_view.Mode);

    /// <summary>Swatch color of an extension, exactly as the tiles are colored (File Types view).</summary>
    public Color GetSwatchColor(ushort extId) => ToColor(_colors.GetKeyColor(extId));

    /// <summary>Attaches the store to show (or detaches with null). The root starts at the store's ScanRoot.</summary>
    public void SetStore(StoreLease? lease, VolumeInfo? volume)
    {
        double t0 = Startup.TraceTiming.NowMs;
        try { SetStoreCore(lease, volume); }
        finally { Startup.TraceTiming.Span("treemapSetStore", t0); }
    }

    private void SetStoreCore(StoreLease? lease, VolumeInfo? volume)
    {
        if (ReferenceEquals(lease, _lease))
        {
            if (volume != null) _volume = volume;
            return;
        }
        var old = _lease;
        if (lease != null && !lease.TryAddRef()) lease = null;
        _lease = lease;
        _store = lease?.Store;
        _volume = volume ?? _store?.Volume;
        _storeGen++;
        _root = _store?.ScanRoot ?? NodeStore.None;
        _runner.Cancel();
        var oldFrame = _frame;
        _frame = null;
        _frameTag = null;
        oldFrame?.Dispose();
        _resolver = _store != null ? ExtensionCategories.ResolverFor(_store) : null;
        _colors = ColorMap.Create([], _resolver, _theme);
        _colorsKey = (-1, NodeStore.None, TreemapWeight.Size);
        _colorJob = null;
        _legendWeights = [];
        _legendItems = [];
        _legendDirty = true;
        _hoverRect = _selRect = -1;
        _highlightCat = null;
        _aggregateSelection = NodeStore.None; // node ids of another store
        _placements.Clear();
        HideTip();
        if (_store == null)
        {
            _display?.Dispose();
            _display = null;
        }
        _ = ReleaseWhenIdleAsync(old, _storeGen);
        ColorsChanged?.Invoke();
        RequestRender();
        Invalidate();
    }

    /// <summary>Applies the Options dialog's treemap settings (re-renders when something changed).</summary>
    public void ApplySettings(TreemapViewSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings == _settings) return;
        bool legendOnly = settings with { Legend = _settings.Legend } == _settings;
        _settings = settings;
        _legendDirty = true;
        if (legendOnly) Invalidate();
        else RequestRender();
    }

    /// <summary>The UI language changed: labels ("N küçük öğe", "Boş alan"), legend and tooltip texts are rebuilt.</summary>
    public void RefreshTexts()
    {
        AccessibleName = Loc.T(S.AccTreemap);
        _legendDirty = true;
        HideTip();
        if (_frame != null) ComposeDisplay();
        Invalidate();
    }

    /// <summary>Scan progress tick (the owner calls it at most once per second while a scan writes the store).</summary>
    public void OnScanProgress() => RequestRender();

    /// <summary>The store changed outside a live batch (scan completed, items recycled): recolor and re-render.</summary>
    public void OnStoreChanged()
    {
        _colorsKey = (-1, NodeStore.None, TreemapWeight.Size);
        RequestRender();
    }

    /// <summary>
    /// A live batch was applied (plan §3 "Uygulama"): relayout only when it touches a visible container (a structural
    /// change in an expanded folder or the root) or the root weight moved by more than 1 %, at most once per second.
    /// </summary>
    public void OnLiveBatch(long version, IReadOnlyCollection<uint> affectedDirIds)
    {
        ArgumentNullException.ThrowIfNull(affectedDirIds);
        var store = _store;
        var layout = _frame?.Layout;
        var tag = _frameTag;
        if (store == null) return;
        if (layout == null || tag == null || layout.IsReleased) { ScheduleRelayout(); return; }
        if (NeedsLiveRelayout(store, layout, tag.Weight, affectedDirIds)) ScheduleRelayout();
    }

    internal bool NeedsLiveRelayout(NodeStore store, TreemapLayout layout, TreemapWeight weight, IReadOnlyCollection<uint> affectedDirIds)
    {
        using var scope = ReadScope.TryEnter(store);
        if (!scope.Acquired) return true;
        uint dirCount = store.Dirs.ReadableCount;
        foreach (uint d in affectedDirIds)
        {
            if (d >= dirCount) continue;
            uint node = store.Dirs.Node[d];
            if (node == _root) return true;
            if (layout.TryGetRect(node, out int i) && layout[i].Kind == TmKind.Container) return true;
        }
        if (_root >= store.ReadableNodeCount) return true;
        long before = layout.TotalWeight - layout.Options.FreeSpaceWeight;
        long now = new NodeStoreTreemapSource(store, weight).Weight(_root);
        return Math.Abs(now - before) > Math.Max(1, Math.Abs(before)) * 0.01;
    }

    /// <summary>Renders the current view into a bitmap (screenshots, tests): the same paint path as the screen.</summary>
    internal Bitmap Snapshot()
    {
        var bmp = new Bitmap(Math.Max(1, ClientSize.Width), Math.Max(1, ClientSize.Height), System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(bmp);
        PaintCore(g);
        return bmp;
    }

    /// <summary>Client point at the center of <paramref name="node"/>'s tile (tests), or null when it has none.</summary>
    internal Point? PointOf(uint node)
    {
        var layout = _frame?.Layout;
        if (layout == null || !layout.TryGetRect(node, out int i)) return null;
        var b = ClientBoundsOf(i);
        if (b.IsEmpty) return null;
        if (layout[i].Kind == TmKind.Container && layout[i].HeaderPx > 0)
            return new Point(b.X + b.Width / 2, b.Y + Math.Max(1, layout[i].HeaderPx / 2)); // the header strip is the container's own pixels
        return new Point(b.X + b.Width / 2, b.Y + b.Height / 2);
    }

    // ---- input entry points (also used by tests) -------------------------------------------------

    internal void HandleClick(Point p, MouseButtons button)
    {
        if (button == MouseButtons.Left)
        {
            int li = LegendHit(p);
            if (li >= 0) { LegendClicked(li); return; }
            if (li != -1) return; // on the legend strip between entries
            var (node, kind, ok) = NodeAt(p);
            if (!ok) return;
            NoteAggregate(node, kind);
            _selection.SelectFromTreemap(node, kind);
        }
        else if (button == MouseButtons.Right)
        {
            if (LegendHit(p) != -1) return;
            var (node, kind, ok) = NodeAt(p);
            if (!ok || kind == TreemapHitKind.FreeSpace || node == NodeStore.None) return;
            NoteAggregate(node, kind);
            _selection.SelectFromTreemap(node, kind);
            ContextMenuRequested?.Invoke(PointToScreen(p), node, kind);
        }
    }

    /// <summary>Remembers (before the selection changes) whether the next selection stands for an "N small items" tile.</summary>
    private void NoteAggregate(uint node, TreemapHitKind kind)
    {
        if (kind == TreemapHitKind.FreeSpace) return; // never selected: the selection stays what it was
        _aggregateSelection = kind == TreemapHitKind.SmallItems ? node : NodeStore.None;
    }

    internal void HandleDoubleClick(Point p)
    {
        if (LegendHit(p) != -1) return;
        var (node, kind, ok) = NodeAt(p);
        if (!ok) return;
        NoteAggregate(node, kind);
        _selection.DrillFromTreemap(node, kind);
    }

    internal void HandleMouseMove(Point p)
    {
        _mouse = p;
        _mouseInside = true;
        int li = LegendHit(p);
        if (li != _hoverLegend)
        {
            _hoverLegend = li;
            Invalidate(_legendBounds);
            Cursor = li >= 0 ? Cursors.Hand : Cursors.Default;
        }
        int hit = li != -1 ? -1 : HitRect(p); // no tile hover under the legend strip
        if (hit == _hoverRect) return;
        InvalidateRectOf(_hoverRect);
        _hoverRect = hit;
        InvalidateRectOf(hit);
        HideTip();
        _tipTimer.Stop();
        if (hit >= 0) _tipTimer.Start();
    }

    /// <summary>Shows the tooltip for the hovered tile now (the 400 ms timer calls this).</summary>
    internal void ShowTip()
    {
        if (!_mouseInside || _hoverRect < 0) return;
        string? text = BuildTipText(_hoverRect);
        if (string.IsNullOrEmpty(text)) return;
        HideTip();
        _tipText = text;
        _tipBounds = LayoutTip(text);
        Invalidate(_tipBounds);
    }

    // ---- selection service events ----------------------------------------------------------------

    private void OnRootChanged(uint root, RootChangeKind kind)
    {
        if (root == _root) return;
        _root = root;
        _selRect = -1;
        _hoverRect = -1;
        HideTip();
        _legendDirty = true;
        RequestRender();
    }

    private void OnSelectionChanged(uint node, SelectionSource source)
    {
        if (node != _aggregateSelection) _aggregateSelection = NodeStore.None; // selected some other way since
        int old = _selRect;
        UpdateSelectionRect();
        if (old != _selRect)
        {
            InvalidateRectOf(old);
            InvalidateRectOf(_selRect);
        }
    }

    private void OnExtensionHighlightChanged(int extId)
    {
        if (_highlightExt == extId && _highlightCat == null) return;
        _highlightExt = extId;
        _highlightCat = null;
        ComposeDisplay();
        Invalidate();
    }

    private void OnViewChanged(bool formattingOnly)
    {
        _legendDirty = true;
        if (!formattingOnly && _frameTag != null && _frameTag.Weight != Weight)
        {
            RequestRender();
            return;
        }
        if (_frame != null) ComposeDisplay(); // header labels carry sizes in the chosen unit
        Invalidate();
    }

    // ---- rendering -------------------------------------------------------------------------------

    private static bool IsComplete(NodeStore store) => store.Phase is StorePhase.Complete or StorePhase.Stale;

    private bool CanRender => !_suspended && IsHandleCreated && !IsDisposed && Visible && ClientSize.Width > 0 && ClientSize.Height > 0 &&
                              _store != null && _root != NodeStore.None && !_store.IsDisposed;

    /// <summary>True while the window is minimized: no renders, and the frames and their buffers are given back.</summary>
    internal bool IsSuspended => _suspended;

    /// <summary>Native bytes parked in the frame pool (tests).</summary>
    internal long PooledFrameBytes => _pool.FreeBytes;

    /// <summary>
    /// The window was minimized: stop rendering and release the frame, the display DIB and the pooled buffers (a
    /// 4K pane holds ~100 MB of them). <see cref="Resume"/> renders a fresh frame.
    /// </summary>
    public void Suspend()
    {
        if (_suspended) return;
        _suspended = true;
        _resizeTimer.Stop();
        _relayoutTimer.Stop();
        _labelRetry.Stop();
        _poolTrimTimer.Stop();
        _runner.Cancel();
        HideTip();
        _hoverRect = _selRect = -1;
        _placements.Clear();
        _labelText.Clear();
        var frame = _frame;
        _frame = null;
        _frameTag = null;
        frame?.Dispose();
        _display?.Dispose();
        _display = null;
        _mask = null;
        _ = TrimPoolWhenIdleAsync();
    }

    /// <summary>The window is visible again: render the current view.</summary>
    public void Resume()
    {
        if (!_suspended) return;
        _suspended = false;
        RequestRender();
        Invalidate();
    }

    private async Task TrimPoolWhenIdleAsync()
    {
        try { await _runner.WaitForIdleAsync().ConfigureAwait(true); }
        catch (ObjectDisposedException) { return; }
        if (_suspended && !IsDisposed) _pool.Trim(); // a cancelled job returned its frame to the pool meanwhile
    }

    /// <summary>Submits a render for the current store/root/size/options (a complete store first gets exact colors).</summary>
    public void RequestRender()
    {
        if (!CanRender) { Invalidate(); return; }
        var store = _store!;
        bool complete = IsComplete(store);
        var weight = Weight;
        var key = (_storeGen, _root, weight);
        if (complete && _colorsKey != key)
        {
            StartColorJob(key);
            return;
        }
        Submit(store, weight, complete);
    }

    private void Submit(NodeStore store, TreemapWeight weight, bool complete)
    {
        int w = ClientSize.Width, h = MapHeight; // first: a changed legend strip restarts the resize timer, which is stopped next
        _resizeTimer.Stop();
        _relayoutTimer.Stop();
        var options = BuildOptions(store, weight);
        var source = new NodeStoreTreemapSource(store, weight);
        long version = (_storeGen << StoreGenShift) | (store.Version & VersionMask);
        var rw = store.Lock;
        var request = new RenderRequest
        {
            Width = w,
            Height = h,
            Options = options,
            Colors = _colors,
            // Read lock inside the factory (render thread; blocking is fine there). The cache only once the store is
            // complete: scan writers change sizes without bumping the version (treemap review #2).
            Layout = InjectRenderFault
                ? static (_, _, _) => throw new InvalidOperationException("Injected render fault (--inject-fault render).")
                : LayoutFactories.FromSource(source, _root, complete ? _cache : null, (int)weight, version, () => new ReadLockScope(rw)),
            Tag = new FrameTag(_storeGen, _root, weight, complete),
        };
        _lastSubmitMs = Environment.TickCount64;
        Task<TreemapFrame?> task;
        try { task = _runner.Submit(request); }
        catch (ObjectDisposedException) { return; }
        _inFlight++;
        _ = ReceiveAsync(task);
    }

    private TreemapOptions BuildOptions(NodeStore store, TreemapWeight weight)
    {
        float s = DeviceDpi / 96f;
        EnsureFont();
        long free = FreeSpaceWeight(store, weight);
        return new TreemapOptions
        {
            Shading = _settings.Shading,
            Layout = _settings.Layout,
            ShowHeaders = _settings.Headers,
            ShowLabels = _settings.Labels,
            MinTilePx = Math.Max(1f, _settings.MinTilePx * s),
            HeaderHeightPx = Math.Clamp(_fontHeight + 2, 8, 255),
            PaddingPx = Math.Max(1, (int)MathF.Round(3 * s)),
            NestedMinWidthPx = Math.Max(16, (int)MathF.Round(40 * s)),
            NestedMinHeightPx = Math.Max(12, (int)MathF.Round(24 * s)),
            FreeSpaceWeight = free,
            MaxLabels = MaxLabels,
            // A little brighter than the plain van Wijk formula (raster only, not part of the layout key).
            Brightness = _theme == TreemapTheme.Dark ? 1.12f : 1.22f,
            // Folder tiles take the color of their dominant content, single-child folder chains share one header, and
            // large "N small items" tiles become a fine cushion texture labeled with count and size.
            TintCollapsedFolders = true,
            MergeHeaderChains = true,
            TextureSmallItems = true,
            TextureMinPx = Math.Max(16, (int)MathF.Round(64 * s)),
        };
    }

    /// <summary>Weight of the free-space tile (volume roots only; 0 = no tile), with the owner's current free bytes.</summary>
    private long FreeSpaceWeight(NodeStore store, TreemapWeight weight)
    {
        if (!_settings.FreeSpace || weight == TreemapWeight.FileCount || _root != NodeStore.RootNode || !IsVolumeRoot(store)) return 0;
        var volume = store.Volume ?? _volume;
        if (volume == null) return 0;
        return Math.Max(0, FreeBytesOf?.Invoke(volume) ?? volume.FreeBytes);
    }

    /// <summary>
    /// The owner's free-space value changed (live updates): relayout (at most once per second) when the free-space tile
    /// of the shown frame is more than 1 % of the map off.
    /// </summary>
    public void OnFreeSpaceChanged()
    {
        var store = _store;
        var layout = _frame?.Layout;
        var tag = _frameTag;
        if (store == null || layout == null || tag == null || layout.IsReleased) return;
        long shown = layout.Options.FreeSpaceWeight;
        long now = FreeSpaceWeight(store, tag.Weight);
        if (Math.Abs(now - shown) > Math.Max(1, layout.TotalWeight) * 0.01) ScheduleRelayout();
    }

    private bool IsVolumeRoot(NodeStore store)
    {
        var v = store.Volume ?? _volume;
        return v != null && string.Equals(store.RootPath.TrimEnd('\\'), v.RootPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    private async Task ReceiveAsync(Task<TreemapFrame?> task)
    {
        TreemapFrame? frame;
        try
        {
            frame = await task.ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _inFlight--;
            RenderFailed?.Invoke(ex);
            return;
        }
        _inFlight--;
        if (frame == null) return; // superseded or cancelled
        if (IsDisposed || _suspended || frame.Tag is not FrameTag tag || tag.StoreGen != _storeGen || _store == null || frame.Layout == null)
        {
            frame.Dispose();
            if (_suspended && !IsDisposed && !_runner.IsBusy) _pool.Trim(); // landed after Suspend: its buffer goes too
            return;
        }
        double t0 = Startup.TraceTiming.NowMs;
        var old = _frame;
        _frame = frame;
        _frameTag = tag;
        old?.Dispose();
        FramesShown++;
        // A scanning-phase frame that lands after the store completed must not replace the exact colors.
        if (!tag.Complete && !IsComplete(_store)) AdoptLayoutColors(frame.Layout);
        ComposeDisplay();
        UpdateSelectionRect();
        _hoverRect = _mouseInside ? HitRect(_mouse) : -1;
        if (_tipText != null) HideTip();
        _legendDirty = true;
        Invalidate();
        // A complete map that stays put no longer needs the spare buffer the next frame would render into. During a
        // scan (a frame per second) and while resizing the buffer is kept, so it is not reallocated every frame.
        _poolTrimTimer.Stop();
        if (tag.Complete) _poolTrimTimer.Start();
        FrameShown?.Invoke();
        Startup.TraceTiming.Span("treemapFrame", t0);
    }

    private async Task ReleaseWhenIdleAsync(StoreLease? old, long gen)
    {
        try
        {
            await _runner.WaitForIdleAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
        // Layouts hold no store memory, but entries of older stores are useless now.
        _cache.RemoveWhere(k => (k.SourceVersion >> StoreGenShift) < gen);
        old?.Release();
    }

    private void ScheduleRelayout()
    {
        long since = Environment.TickCount64 - _lastSubmitMs;
        if (since >= TreemapIntegration.LiveRelayoutIntervalMs)
        {
            RequestRender();
            return;
        }
        if (_relayoutTimer.Enabled) return;
        _relayoutTimer.Interval = (int)Math.Clamp(TreemapIntegration.LiveRelayoutIntervalMs - since, 10, TreemapIntegration.LiveRelayoutIntervalMs);
        _relayoutTimer.Start();
    }

    // ---- colors ----------------------------------------------------------------------------------

    /// <summary>Exact colors for a complete store: Core ExtensionStats under the root (off the UI thread).</summary>
    private void StartColorJob((long Gen, uint Root, TreemapWeight Weight) key)
    {
        if (_colorJob == key) return;
        var lease = _lease;
        var store = _store;
        if (lease == null || store == null || !lease.TryAddRef())
        {
            _colorsKey = key;
            return;
        }
        _colorJob = key;
        var resolver = _resolver;
        var theme = _theme;
        Task.Run(() =>
        {
            KeyWeight[] w = [];
            ColorMap? map = null;
            try
            {
                if (store.Lock.TryEnterReadLock(TimeSpan.FromSeconds(10)))
                {
                    try
                    {
                        if (key.Root < store.ReadableNodeCount && store.IsLive(key.Root))
                            w = ToKeyWeights(ExtensionStatsCache.Get(store, key.Root), key.Weight);
                    }
                    finally { store.Lock.ExitReadLock(); }
                }
                map = ColorMap.Create(w, resolver, theme);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException || ex is InsufficientMemoryException)
            {
                // Store gone, lock disposed, or an unexpected failure: the category colors stay (no top-12 hues).
                w = [];
            }
            finally
            {
                lease.Release();
                // Always report back: a job that never cleared _colorJob blocked every later render of this key (the
                // control kept waiting for exact colors) and kept IsRenderBusy true forever.
                var result = map;
                var weights = w;
                BeginInvokeSafe(() => ApplyColors(key, result ?? ColorMap.Create([], resolver, _theme), weights));
            }
        });
    }

    internal static KeyWeight[] ToKeyWeights(ExtensionStat[] stats, TreemapWeight weight)
    {
        var result = new KeyWeight[stats.Length];
        for (int i = 0; i < stats.Length; i++)
        {
            var s = stats[i];
            result[i] = new KeyWeight(s.ExtId, weight switch
            {
                TreemapWeight.Allocated => s.Alloc,
                TreemapWeight.FileCount => s.Count,
                _ => s.Size,
            });
        }
        return result;
    }

    private void ApplyColors((long Gen, uint Root, TreemapWeight Weight) key, ColorMap map, KeyWeight[] weights)
    {
        if (_colorJob == key) _colorJob = null;
        if (IsDisposed || key.Gen != _storeGen) return;
        if (key != (_storeGen, _root, Weight))
        {
            RequestRender(); // root/mode moved on meanwhile: start the job for the current key
            return;
        }
        _colorsKey = key;
        _colors = map.WithTheme(_theme);
        SetLegendWeights(weights);
        ColorsChanged?.Invoke();
        RequestRender();
    }

    /// <summary>During a scan the colors follow the visible leaves of the last layout (cheap; exact once complete).</summary>
    private void AdoptLayoutColors(TreemapLayout layout)
    {
        var weights = KeyWeights.FromLayout(layout);
        // ColorMap.Create allocates a 64K-entry table: build a new map only when the top keys really changed.
        if (!TopKeysOf(weights).AsSpan().SequenceEqual(_colors.TopKeys))
        {
            _colors = ColorMap.Create(weights, _resolver, _theme);
            ColorsChanged?.Invoke();
        }
        SetLegendWeights(weights);
    }

    /// <summary>The keys <see cref="ColorMap.Create"/> gives distinct hues (same order: weight desc, then key).</summary>
    internal static ushort[] TopKeysOf(KeyWeight[] weights)
    {
        var sorted = weights.Where(w => w.Weight > 0).ToArray();
        Array.Sort(sorted, static (a, b) => a.Weight != b.Weight ? b.Weight.CompareTo(a.Weight) : a.Key.CompareTo(b.Key));
        int n = Math.Min(ColorMap.DistinctCount, sorted.Length);
        var top = new ushort[n];
        for (int i = 0; i < n; i++) top[i] = sorted[i].Key;
        return top;
    }

    private void SetLegendWeights(KeyWeight[] weights)
    {
        _legendWeights = weights;
        var store = _store;
        _legendItems = store == null ? [] : TreemapLegend.Build(_colors, weights, store.Extensions);
        _legendDirty = true;
    }

    // ---- composition (display DIB) ---------------------------------------------------------------

    /// <summary>Frame → display buffer (plain copy or extension highlight), then labels. No relayout, no re-raster.</summary>
    private void ComposeDisplay()
    {
        _labelRetry.Stop();
        var frame = _frame;
        if (frame == null || frame.IsDisposed || frame.Layout == null) return;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        ComposeCore(frame);
        LastComposeMs = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    private void ComposeCore(TreemapFrame frame)
    {
        int w = frame.Width, h = frame.Height;
        if (_display == null || _display.Width != w || _display.Height != h)
        {
            _display?.Dispose();
            _display = DibSection.TryCreate(w, h);
            if (_display == null) return;
        }
        var dst = _display.Target;
        var keys = HighlightKeys();
        if (keys != null)
        {
            _mask = TreemapOverlay.BuildKeyMask(frame.Layout!, keys, _mask);
            uint dim = _theme == TreemapTheme.Dark ? 0xFF181818u : 0xFFF2F2F2u;
            TreemapOverlay.Highlight(frame.Target, dst, _mask, 0.78f, dim);
        }
        else
        {
            _mask = null;
            TreemapOverlay.Copy(frame.Target, dst);
        }
        DrawLabels(frame, keys != null);
    }

    private ushort[]? HighlightKeys()
    {
        var store = _store;
        if (store == null) return null;
        if (_highlightCat is ColorCategory cat) return TreemapLegend.KeysOf(cat, _colors, store.Extensions);
        if (_highlightExt is >= 0 and <= ushort.MaxValue) return [(ushort)_highlightExt];
        return null;
    }

    private unsafe void DrawLabels(TreemapFrame frame, bool highlighted)
    {
        _placements.Clear();
        _labelText.Clear();
        var layout = frame.Layout;
        var display = _display;
        var store = _store;
        if (!_settings.Labels || layout == null || display == null || store == null) return;
        using var scope = ReadScope.TryEnter(store);
        if (!scope.Acquired)
        {
            _labelRetry.Start(); // a write slice holds the lock: labels follow in a moment
            return;
        }
        EnsureFont();
        nint hdc = display.Hdc;
        nint oldFont = Gdi32.SelectObject(hdc, _hfont);
        try
        {
            var colors = frame.Colors ?? _colors;
            var options = frame.Options ?? layout.Options;
            byte[]? mask = highlighted ? _mask : null;
            uint readable = store.ReadableNodeCount;
            var weight = _frameTag?.Weight ?? Weight;
            _planner.Plan(layout, colors, options, _fontHeight, (int i, in TmRect r) =>
            {
                if (mask != null && r.Kind == TmKind.Leaf && (i >= mask.Length || mask[i] == 0)) return 0;
                float maxW = r.W - 2 * LabelPlanner.Margin;
                string fitted;
                float width;
                if (r.Kind == TmKind.Container)
                {
                    fitted = HeaderLabel(hdc, store, readable, layout, i, weight, maxW, out width);
                }
                else
                {
                    string? text = LabelText(store, readable, i, in r, weight);
                    if (string.IsNullOrEmpty(text)) return 0;
                    fitted = Fit(hdc, text, maxW, out width);
                    if (r.Kind == TmKind.SmallItems && TextWidth(hdc, text) > maxW)
                    {
                        // "N small items · size" does not fit whole: the count alone, as before.
                        string count = Loc.Plural(r.ItemCount, S.TmSmallItems, S.TmSmallItemsOne, SizeFormatter.FormatCount(r.ItemCount, Loc.Culture));
                        fitted = Fit(hdc, count, maxW, out width);
                    }
                }
                if (width <= 0) return 0;
                _labelText[i] = fitted;
                return width;
            }, _placements);

            Gdi32.SetBkMode(hdc, Gdi32.TRANSPARENT);
            foreach (var p in _placements)
            {
                if (!_labelText.TryGetValue(p.RectIndex, out string? text)) continue;
                var (x0, y0, x1, y1) = TreemapRenderer.GetPixelBounds(layout[p.RectIndex], frame.Width, frame.Height);
                var clip = new RECT { Left = x0, Top = y0, Right = x1, Bottom = y1 };
                // Cushion shading darkens a tile toward its edges: pick the text color from the rendered pixels under
                // the label, not from the tile's base color.
                Gdi32.SetTextColor(hdc, Gdi32.ToColorRef(TextColorUnder(display, p, colors)));
                fixed (char* t = text)
                    Gdi32.ExtTextOut(hdc, (int)MathF.Round(p.X), (int)MathF.Round(p.Y), Gdi32.ETO_CLIPPED, &clip, t, (uint)text.Length, null);
            }
        }
        finally
        {
            Gdi32.SelectObject(hdc, oldFont);
        }
    }

    /// <summary>Dark or light text by the average luminance of 9 samples of the composed image under the label box.</summary>
    private static unsafe uint TextColorUnder(DibSection display, in LabelPlacement p, ColorMap colors)
    {
        float lum = 0;
        int n = 0;
        for (int sy = 0; sy < 3; sy++)
        {
            int y = (int)(p.Y + p.Height * (0.25f + 0.25f * sy));
            if ((uint)y >= (uint)display.Height) continue;
            for (int sx = 0; sx < 3; sx++)
            {
                int x = (int)(p.X + p.Width * (0.15f + 0.35f * sx));
                if ((uint)x >= (uint)display.Width) continue;
                lum += ColorMap.Luminance(display.Bits[(nint)y * display.Stride + x]);
                n++;
            }
        }
        if (n == 0) return p.TextColor;
        return lum / n > 0.55f ? colors.DarkText : colors.LightText;
    }

    private static string NodeName(NodeStore store, uint readable, uint node) =>
        node < readable && store.IsLive(node) ? store.GetNameString(node) : "";

    /// <summary>
    /// Header text of expanded container <paramref name="index"/>, fitted to <paramref name="maxWidth"/>. A chain head
    /// (see <see cref="TmRectFlags.ChainedHeader"/>) shows the joined path down to the chain's deepest folder and that
    /// folder's size ("UE_5.8\Engine\Binaries · 6,4 GB"); when the whole path does not fit, leading folders give way to
    /// "…\" first, so the deepest name and the size stay. Then the name alone, then the old ellipsis cut.
    /// </summary>
    private string HeaderLabel(nint hdc, NodeStore store, uint readable, TreemapLayout layout, int index, TreemapWeight weight,
        float maxWidth, out float width)
    {
        int tail = HitTester.ChainTail(layout, index);
        if (tail < 0) tail = index;
        string size = " · " + FormatWeight(layout[tail].Weight, weight);
        string tailName = NodeName(store, readable, layout[tail].Node);
        width = 0;
        if (tailName.Length == 0) return "";
        if (tail != index)
        {
            var parts = new List<string>(8);
            for (int i = tail; ; i = layout[i].Parent)
            {
                parts.Add(NodeName(store, readable, layout[i].Node));
                if (i == index || layout[i].Parent < 0) break;
            }
            parts.Reverse();
            string[] names = [.. parts];
            for (int skip = 0; skip < names.Length; skip++)
            {
                string path = (skip == 0 ? "" : "…\\") + string.Join('\\', names, skip, names.Length - skip);
                string candidate = path + size;
                width = TextWidth(hdc, candidate);
                if (width <= maxWidth) return candidate;
            }
        }
        string full = tailName + size;
        string fitted = Fit(hdc, full, maxWidth, out width);
        if (width <= 0) fitted = Fit(hdc, tailName, maxWidth, out width); // "name · size" cut below two characters: the name
        return fitted;
    }

    private string? LabelText(NodeStore store, uint readable, int index, in TmRect r, TreemapWeight weight)
    {
        switch (r.Kind)
        {
            case TmKind.SmallItems:
                // Count and total size ("25.702 küçük öğe · 1,2 GB"); the label planner centers it on the tile.
                return Loc.Plural(r.ItemCount, S.TmSmallItems, S.TmSmallItemsOne, SizeFormatter.FormatCount(r.ItemCount, Loc.Culture)) + " · " + FormatWeight(r.Weight, weight);
            case TmKind.FreeSpace:
                return Loc.T(S.TmFreeSpace) + " · " + FormatWeight(r.Weight, TreemapWeight.Size);
            case TmKind.Container:
                {
                    string name = NodeName(store, readable, r.Node);
                    return name.Length == 0 ? null : name + " · " + FormatWeight(r.Weight, weight);
                }
            default:
                return NodeName(store, readable, r.Node);
        }
    }

    private string FormatWeight(long value, TreemapWeight weight) =>
        weight == TreemapWeight.FileCount ? SizeFormatter.FormatCount(value, Loc.Culture) : _view.FormatSize(value);

    /// <summary>Text cut to <paramref name="maxWidth"/> pixels with an ellipsis (at least two characters), or "".</summary>
    private string Fit(nint hdc, string text, float maxWidth, out float width)
    {
        width = TextWidth(hdc, text);
        if (width <= maxWidth) return text;
        float ell = CharWidth(hdc, '…');
        float acc = 0;
        int n = 0;
        while (n < text.Length)
        {
            float cw = CharWidth(hdc, text[n]);
            if (acc + cw + ell > maxWidth) break;
            acc += cw;
            n++;
        }
        if (n < 2) { width = 0; return ""; }
        width = acc + ell;
        return string.Concat(text.AsSpan(0, n), "…");
    }

    private float TextWidth(nint hdc, string text)
    {
        int w = 0;
        foreach (char c in text) w += CharWidth(hdc, c);
        return w;
    }

    private unsafe int CharWidth(nint hdc, char c)
    {
        int block = c >> 8;
        if (!_charBlocks[block])
        {
            fixed (int* p = &_charWidths[block << 8])
            {
                if (Gdi32.GetCharWidth32(hdc, (uint)(block << 8), (uint)((block << 8) + 255), p) == 0)
                    new Span<int>(p, 256).Fill(_fontHeight / 2);
            }
            _charBlocks[block] = true;
        }
        return _charWidths[c];
    }

    private void EnsureFont()
    {
        if (_hfont != 0) return;
        _fontHeight = Math.Max(8, Font.Height);
        _hfont = Font.ToHfont();
        Array.Clear(_charBlocks);
    }

    private void DropLabelFont()
    {
        if (_hfont != 0) Gdi32.DeleteObject(_hfont);
        _hfont = 0;
        Array.Clear(_charBlocks);
    }

    // ---- painting --------------------------------------------------------------------------------

    protected override void OnPaintBackground(PaintEventArgs pevent)
    {
        // Opaque: everything is painted in OnPaint.
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        PaintCore(e.Graphics);
    }

    private void PaintCore(Graphics g)
    {
        double t0 = Startup.TraceTiming.NowMs;
        try { PaintCoreInner(g); }
        finally { Startup.TraceTiming.Span("treemapPaint", t0); }
    }

    private void PaintCoreInner(Graphics g)
    {
        int cw = ClientSize.Width, ch = ClientSize.Height, mh = MapHeight;
        var d = _display;
        if (mh < ch)
        {
            // The legend strip sits below the map (it no longer covers a band of tiles).
            using var strip = new SolidBrush(_p.Back);
            g.FillRectangle(strip, 0, mh, cw, ch - mh);
        }
        if (d != null && _store != null)
        {
            nint hdc = g.GetHdc();
            try
            {
                if (d.Width == cw && d.Height == mh) d.Blit(hdc, 0, 0);
                else d.StretchTo(hdc, new Rectangle(0, 0, cw, mh)); // resize debounce: the stale frame, stretched
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
            var layout = _frame?.Layout;
            if (layout != null && layout.TotalWeight <= 0) DrawCenteredText(g, Loc.T(S.TmEmpty));
        }
        else
        {
            using (var b = new SolidBrush(_p.Back)) g.FillRectangle(b, 0, 0, cw, mh);
            if (_store == null) DrawCenteredText(g, Loc.T(S.TreemapPlaceholder));
        }
        if (_frame != null)
        {
            if (_hoverRect >= 0 && _hoverRect != _selRect) DrawOutline(g, _hoverRect, ToColor(_colors.Hover), null);
            if (_selRect > 0) DrawOutline(g, _selRect, ToColor(_colors.Selection), _theme == TreemapTheme.Dark ? Color.Black : Color.White);
        }
        DrawLegend(g);
        DrawTip(g);
    }

    private void DrawCenteredText(Graphics g, string text) =>
        TextRenderer.DrawText(g, text, Font, new Rectangle(0, 0, ClientSize.Width, ClientSize.Height), _p.TextDim,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);

    private void DrawOutline(Graphics g, int rectIndex, Color color, Color? inner)
    {
        var r = ClientBoundsOf(rectIndex);
        if (r.Width <= 0 || r.Height <= 0) return;
        int t = Math.Max(2, LogicalToDeviceUnits(2));
        if (r.Width <= 2 * t || r.Height <= 2 * t) t = 1;
        using (var b = new SolidBrush(color)) FillFrame(g, b, r, t);
        if (inner is Color ic && r.Width > 2 * t + 2 && r.Height > 2 * t + 2)
        {
            using var b2 = new SolidBrush(ic);
            FillFrame(g, b2, Rectangle.Inflate(r, -t, -t), 1);
        }
    }

    private static void FillFrame(Graphics g, Brush b, Rectangle r, int t)
    {
        g.FillRectangle(b, r.X, r.Y, r.Width, t);
        g.FillRectangle(b, r.X, r.Bottom - t, r.Width, t);
        g.FillRectangle(b, r.X, r.Y + t, t, r.Height - 2 * t);
        g.FillRectangle(b, r.Right - t, r.Y + t, t, r.Height - 2 * t);
    }

    private void InvalidateRectOf(int rectIndex)
    {
        if (rectIndex < 0) return;
        var r = ClientBoundsOf(rectIndex);
        if (r.Width > 0 && r.Height > 0) Invalidate(Rectangle.Inflate(r, 2, 2));
    }

    private Rectangle ClientBoundsOf(int rectIndex)
    {
        var f = _frame;
        var layout = f?.Layout;
        if (f == null || layout == null || layout.IsReleased || (uint)rectIndex >= (uint)layout.Count) return Rectangle.Empty;
        var (x0, y0, x1, y1) = TreemapRenderer.GetPixelBounds(layout[rectIndex], f.Width, f.Height);
        int cw = ClientSize.Width, ch = MapHeight;
        if (f.Width != cw || f.Height != ch)
        {
            x0 = (int)((long)x0 * cw / Math.Max(1, f.Width));
            x1 = (int)((long)x1 * cw / Math.Max(1, f.Width));
            y0 = (int)((long)y0 * ch / Math.Max(1, f.Height));
            y1 = (int)((long)y1 * ch / Math.Max(1, f.Height));
        }
        return Rectangle.FromLTRB(x0, y0, x1, y1);
    }

    // ---- hit testing -----------------------------------------------------------------------------

    /// <summary>
    /// The rect a pointer at client point <paramref name="p"/> means (hover, tooltip, click, drill): the rect under it, or
    /// on the header strip of a chain head the chain's deepest folder, whose path and size that header shows.
    /// </summary>
    private int HitRect(Point p)
    {
        var f = _frame;
        if (f == null || f.Layout == null || f.IsDisposed) return -1;
        int cw = ClientSize.Width, ch = MapHeight;
        int x = p.X, y = p.Y;
        if (f.Width != cw || f.Height != ch)
        {
            // A stretched (stale) frame: scale the coordinates into it.
            x = (int)((long)x * f.Width / Math.Max(1, cw));
            y = (int)((long)y * f.Height / Math.Max(1, ch));
        }
        return HitTester.HitTestTarget(f, x, y);
    }

    private (uint Node, TreemapHitKind Kind, bool Ok) NodeAt(Point p)
    {
        int i = HitRect(p);
        var layout = _frame?.Layout;
        if (i < 0 || layout == null) return (NodeStore.None, TreemapHitKind.Node, false);
        ref readonly TmRect r = ref layout[i];
        return r.Kind switch
        {
            TmKind.SmallItems => (r.Node, TreemapHitKind.SmallItems, true),
            TmKind.FreeSpace => (NodeStore.None, TreemapHitKind.FreeSpace, true),
            _ => (r.Node, TreemapHitKind.Node, true),
        };
    }

    private void UpdateSelectionRect()
    {
        _selRect = -1;
        var layout = _frame?.Layout;
        var store = _store;
        uint sel = _selection.Selection;
        if (layout == null || store == null || sel == NodeStore.None) return;
        using var scope = ReadScope.TryEnter(store);
        if (!scope.Acquired) return;
        uint readable = store.ReadableNodeCount;
        if (sel >= readable) return;
        uint root = _root;
        _selRect = HitTester.FindRect(layout, sel, n => n == root || n == NodeStore.RootNode || n >= readable ? TmRect.NoNode : store.Parent[n]);
    }

    // ---- tooltip ---------------------------------------------------------------------------------

    private string? BuildTipText(int rectIndex)
    {
        var layout = _frame?.Layout;
        var store = _store;
        if (layout == null || store == null || (uint)rectIndex >= (uint)layout.Count) return null;
        TmRect r = layout[rectIndex];
        using var scope = ReadScope.TryEnter(store);
        if (!scope.Acquired) return null;
        var c = Loc.Culture;
        uint readable = store.ReadableNodeCount;
        var weight = _frameTag?.Weight ?? Weight;
        switch (r.Kind)
        {
            case TmKind.FreeSpace:
                return Loc.F(S.TmFreeSpaceTip, _view.FormatSize(r.Weight));
            case TmKind.SmallItems:
                {
                    string tip = Loc.Plural(r.ItemCount, S.TmSmallItemsTip, S.TmSmallItemsTipOne, SizeFormatter.FormatCount(r.ItemCount, c), FormatWeight(r.Weight, weight));
                    return r.Node < readable ? tip + "\n" + PathBuilder.GetFullPath(store, r.Node) : tip;
                }
        }
        uint n = r.Node;
        if (n >= readable || !store.IsLive(n)) return null;
        bool dir = store.IsDir(n);
        var sb = new StringBuilder(256);
        sb.Append(PathBuilder.GetFullPath(store, n));
        sb.Append('\n').Append(Loc.F(S.TipSize, _view.FormatSize(store.GetTotalSize(n))));
        sb.Append('\n').Append(Loc.F(S.TipAllocated, _view.FormatSize(store.GetTotalAlloc(n))));
        if (n != _root && n != NodeStore.RootNode)
        {
            uint parent = store.Parent[n];
            if (parent < readable)
            {
                var src = new NodeStoreTreemapSource(store, weight);
                long pw = src.Weight(parent);
                double frac = pw > 0 ? Math.Clamp(src.Weight(n) / (double)pw, 0, 1) : 0;
                sb.Append('\n').Append(Loc.F(S.TipPercent, SizeFormatter.FormatPercent(frac, c)));
            }
        }
        if (dir) sb.Append('\n').Append(Loc.F(S.TipFiles, SizeFormatter.FormatCount(store.GetFileCount(n), c)));
        long mtime = store.GetLatestMTime(n);
        if (mtime > 0) sb.Append('\n').Append(Loc.F(S.TipModified, FileTimeFormatter.Format(mtime, c)));
        string type;
        if (dir) type = Loc.T(S.TypeFolder);
        else
        {
            string ext = store.Extensions.GetName(store.ExtId[n]);
            type = _icons != null && _icons.TryGetTypeName(ext, out string t) && t.Length > 0 ? t : (ext.Length > 0 ? "." + ext : Loc.T(S.NoExtension));
        }
        sb.Append('\n').Append(Loc.F(S.TipType, type));
        return sb.ToString();
    }

    private Rectangle LayoutTip(string text)
    {
        int pad = LogicalToDeviceUnits(6);
        var size = TextRenderer.MeasureText(text, Font, Size.Empty, TextFormatFlags.NoPrefix);
        int w = Math.Min(size.Width + 2 * pad, Math.Max(80, ClientSize.Width - 8));
        int h = size.Height + 2 * pad;
        int x = _mouse.X + LogicalToDeviceUnits(14), y = _mouse.Y + LogicalToDeviceUnits(18);
        if (x + w > ClientSize.Width - 2) x = Math.Max(2, _mouse.X - w - LogicalToDeviceUnits(6));
        if (y + h > ClientSize.Height - 2) y = Math.Max(2, _mouse.Y - h - LogicalToDeviceUnits(6));
        return new Rectangle(x, y, w, h);
    }

    private void DrawTip(Graphics g)
    {
        if (_tipText == null) return;
        var r = _tipBounds;
        using (var b = new SolidBrush(_p.Surface)) g.FillRectangle(b, r);
        using (var pen = new Pen(_p.Border)) g.DrawRectangle(pen, r.X, r.Y, r.Width - 1, r.Height - 1);
        int pad = LogicalToDeviceUnits(6);
        TextRenderer.DrawText(g, _tipText, Font, Rectangle.Inflate(r, -pad, -pad), _p.Text,
            TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis);
    }

    private void HideTip()
    {
        if (_tipText == null) return;
        _tipText = null;
        Invalidate(Rectangle.Inflate(_tipBounds, 1, 1));
    }

    // ---- legend ----------------------------------------------------------------------------------

    private void LayoutLegend()
    {
        int cw = ClientSize.Width, ch = ClientSize.Height;
        if (!_legendDirty && _legendWidth == cw && _legendHeight == ch) return;
        _legendDirty = false;
        _legendWidth = cw;
        _legendHeight = ch;
        _legendHits.Clear();
        _legendBounds = Rectangle.Empty;
        if (!_settings.Legend || _legendItems.Length == 0 || _store == null || ch < LogicalToDeviceUnits(140) || cw < LogicalToDeviceUnits(160))
        {
            SetLegendReserve(0);
            return;
        }
        int pad = LogicalToDeviceUnits(6), sw = LogicalToDeviceUnits(10), gap = LogicalToDeviceUnits(14), lineH = Font.Height + LogicalToDeviceUnits(4);
        int x = pad, row = 0;
        var weight = _frameTag?.Weight ?? Weight;
        var rects = new List<(Rectangle, int)>();
        for (int i = 0; i < _legendItems.Length; i++)
        {
            string text = LegendText(i, weight);
            int tw = TextRenderer.MeasureText(text, Font, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding).Width;
            int iw = sw + LogicalToDeviceUnits(5) + tw;
            if (x + iw > cw - pad && x > pad)
            {
                // Check before moving on: incrementing first left row == MaxLegendRows after the break, so the strip
                // reserved an empty third row that covered (and swallowed clicks on) a band of tiles.
                if (row + 1 >= MaxLegendRows) break;
                row++;
                x = pad;
            }
            if (x + iw > cw - pad) iw = cw - pad - x; // a single entry wider than the strip: clip it
            rects.Add((new Rectangle(x, row * lineH, iw, lineH), i));
            x += iw + gap;
        }
        int height = (row + 1) * lineH + pad;
        int top = ch - height;
        _legendBounds = new Rectangle(0, top, cw, height);
        foreach (var (r, i) in rects) _legendHits.Add((new Rectangle(r.X, r.Y + top + pad / 2, r.Width, r.Height), i));
        SetLegendReserve(height);
    }

    /// <summary>
    /// Height of the map: the client area minus the legend strip below it. The legend used to overlay the bottom rows
    /// of tiles; now the map is laid out and rendered above it.
    /// </summary>
    private int MapHeight
    {
        get
        {
            LayoutLegend();
            return Math.Max(1, ClientSize.Height - _legendReserve);
        }
    }

    private void SetLegendReserve(int height)
    {
        if (height == _legendReserve) return;
        _legendReserve = height;
        // The frame on screen was rendered for another map height: the stale one is stretched until the new one arrives.
        if (_frame != null && IsHandleCreated)
        {
            _resizeTimer.Stop();
            _resizeTimer.Start();
        }
    }

    private string LegendText(int index, TreemapWeight weight)
    {
        var item = _legendItems[index];
        return TreemapLegend.NameOf(in item) + "  " + FormatWeight(item.Weight, weight);
    }

    private void DrawLegend(Graphics g)
    {
        LayoutLegend();
        if (_legendBounds.IsEmpty) return;
        using (var bg = new SolidBrush(Color.FromArgb(232, _p.Surface))) g.FillRectangle(bg, _legendBounds);
        using (var pen = new Pen(_p.Border)) g.DrawLine(pen, _legendBounds.Left, _legendBounds.Top, _legendBounds.Right, _legendBounds.Top);
        int sw = LogicalToDeviceUnits(10);
        var weight = _frameTag?.Weight ?? Weight;
        foreach (var (r, i) in _legendHits)
        {
            var item = _legendItems[i];
            bool active = item.IsCategory ? _highlightCat == item.Category : _highlightExt == item.ExtId;
            if (active || i == _hoverLegend)
            {
                using var hb = new SolidBrush(active ? _p.Sel : _p.Hover);
                g.FillRectangle(hb, Rectangle.Inflate(r, LogicalToDeviceUnits(3), 0));
            }
            var swatch = new Rectangle(r.X, r.Y + (r.Height - sw) / 2, sw, sw);
            using (var b = new SolidBrush(ToColor(item.Color))) g.FillRectangle(b, swatch);
            using (var pen = new Pen(_p.Border)) g.DrawRectangle(pen, swatch.X, swatch.Y, swatch.Width - 1, swatch.Height - 1);
            var textRect = new Rectangle(swatch.Right + LogicalToDeviceUnits(5), r.Y, Math.Max(0, r.Right - swatch.Right - LogicalToDeviceUnits(5)), r.Height);
            TextRenderer.DrawText(g, LegendText(i, weight), Font, textRect, active ? _p.SelText : _p.Text,
                TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }
    }

    private int LegendHit(Point p)
    {
        LayoutLegend();
        if (_legendBounds.IsEmpty || !_legendBounds.Contains(p)) return -1;
        foreach (var (r, i) in _legendHits)
            if (r.Contains(p)) return i;
        return -2; // on the strip but between entries: still not a tile
    }

    private void LegendClicked(int index)
    {
        if (index < 0 || index >= _legendItems.Length) return;
        var item = _legendItems[index];
        if (item.IsCategory)
        {
            _highlightCat = _highlightCat == item.Category ? null : item.Category;
            if (_highlightCat != null && _selection.HighlightedExtension >= 0) _selection.HighlightExtension(-1);
            _highlightExt = -1;
            ComposeDisplay();
            Invalidate();
            return;
        }
        // Same highlight as a click in Dosya Türleri (the service notifies every view, including this one).
        _highlightCat = null;
        _selection.HighlightExtension(_selection.HighlightedExtension == item.ExtId ? -1 : item.ExtId);
        ComposeDisplay();
        Invalidate();
    }

    // ---- WinForms overrides ----------------------------------------------------------------------

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        HandleMouseMove(e.Location);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _mouseInside = false;
        _tipTimer.Stop();
        HideTip();
        InvalidateRectOf(_hoverRect);
        _hoverRect = -1;
        if (_hoverLegend != -1)
        {
            _hoverLegend = -1;
            Invalidate(_legendBounds);
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!Focused) Focus();
        _tipTimer.Stop();
        HideTip();
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        HandleClick(e.Location, e.Button);
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button == MouseButtons.Left) HandleDoubleClick(e.Location);
    }

    protected override bool IsInputKey(Keys keyData) =>
        (keyData & Keys.KeyCode) is Keys.Enter or Keys.Back or Keys.Escape or Keys.Apps or Keys.Delete || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.KeyCode)
        {
            case Keys.Enter:
                {
                    uint sel = _selection.Selection;
                    if (sel != NodeStore.None) _selection.DrillFromTreemap(sel, TreemapHitKind.Node);
                    e.Handled = true;
                    break;
                }
            case Keys.Back:
                _selection.Up();
                e.Handled = true;
                break;
            case Keys.Escape:
                if (_highlightCat != null || _selection.HighlightedExtension >= 0)
                {
                    _highlightCat = null;
                    _selection.HighlightExtension(-1);
                    ComposeDisplay();
                    Invalidate();
                }
                HideTip();
                e.Handled = true;
                break;
            case Keys.Apps:
            case Keys.F10 when e.Shift:
                {
                    uint sel = _selection.Selection;
                    var r = ClientBoundsOf(_selRect >= 0 ? _selRect : 0);
                    if (sel != NodeStore.None && !r.IsEmpty)
                        ContextMenuRequested?.Invoke(PointToScreen(new Point(r.X + r.Width / 2, r.Y + r.Height / 2)), sel,
                            SelectionIsAggregate ? TreemapHitKind.SmallItems : TreemapHitKind.Node);
                    e.Handled = true;
                    break;
                }
            case Keys.Delete when e.Modifiers == Keys.None:
            case Keys.C when e.Modifiers == Keys.Control:
                RaiseShellKey(e.KeyCode);
                e.Handled = true;
                break;
            case Keys.Delete when e.Modifiers == Keys.Shift:
                RaiseShellKey(Keys.Shift | Keys.Delete);
                e.Handled = true;
                break;
        }
    }

    /// <summary>The shortcut keys the shared context menu shows act on the selection here too.</summary>
    private void RaiseShellKey(Keys key)
    {
        uint sel = _selection.Selection;
        if (sel != NodeStore.None) ShellKeyRequested?.Invoke(key, sel, SelectionIsAggregate);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Alt | Keys.Enter))
        {
            RaiseShellKey(Keys.Enter);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        _legendDirty = true;
        HideTip();
        if (_frame == null) { RequestRender(); return; }
        // Debounce: the stale frame is stretched until the new one arrives.
        _resizeTimer.Stop();
        _resizeTimer.Start();
        Invalidate();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _colorJob = null; // a job that finished while the handle was gone could not post its result
        RequestRender();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) RequestRender();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        DropLabelFont();
        _legendDirty = true;
        RequestRender();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        DropLabelFont();
        _legendDirty = true;
        RequestRender();
    }

    public void ApplyTheme(Palette palette)
    {
        ArgumentNullException.ThrowIfNull(palette);
        _p = palette;
        BackColor = palette.Back;
        var theme = palette.IsDark ? TreemapTheme.Dark : TreemapTheme.Light;
        if (theme != _theme)
        {
            _theme = theme;
            _colors = _colors.WithTheme(theme);
            var store = _store;
            if (store != null) _legendItems = TreemapLegend.Build(_colors, _legendWeights, store.Extensions);
            ColorsChanged?.Invoke();
            RequestRender();
        }
        _legendDirty = true;
        Invalidate();
    }

    private void BeginInvokeSafe(Action a)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(a); }
        catch (InvalidOperationException) { }
    }

    private static Color ToColor(uint argb) => Color.FromArgb(unchecked((int)(argb | 0xFF000000u)));

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _selection.TreemapRootChanged -= OnRootChanged;
            _selection.SelectionChanged -= OnSelectionChanged;
            _selection.ExtensionHighlightChanged -= OnExtensionHighlightChanged;
            _view.Changed -= OnViewChanged;
            _resizeTimer.Dispose();
            _tipTimer.Dispose();
            _relayoutTimer.Dispose();
            _labelRetry.Dispose();
            _poolTrimTimer.Dispose();
            _runner.Cancel();
            var lease = _lease;
            _lease = null;
            _store = null;
            _frame?.Dispose();
            _frame = null;
            _display?.Dispose();
            _display = null;
            DropLabelFont();
            // Release the store and free the runner only once no layout reads it any more.
            var runner = _runner;
            var cache = _cache;
            var pool = _pool;
            runner.WaitForIdleAsync().ContinueWith(_ =>
            {
                lease?.Release();
                runner.Dispose();
                pool.Dispose(); // the runner does not own it; frames still out there are freed when they return
                cache.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        base.Dispose(disposing);
    }

    /// <summary>EnterReadLock / ExitReadLock on the render thread (the layout factory's scope).</summary>
    private sealed class ReadLockScope : IDisposable
    {
        private ReaderWriterLockSlim? _lock;

        public ReadLockScope(ReaderWriterLockSlim rw)
        {
            rw.EnterReadLock();
            _lock = rw;
        }

        public void Dispose()
        {
            _lock?.ExitReadLock();
            _lock = null;
        }
    }
}
