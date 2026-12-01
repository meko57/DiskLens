using DiskLens.App.Services;
using DiskLens.Core.Model;

namespace DiskLens.App.Tests;

/// <summary>
/// The selection / treemap-root state machine (plan §5, UX critique #2) with a fake topology and fake views that
/// react the way MainForm wires the real ones.
/// </summary>
public class SelectionServiceTests
{
    //  0 (root)
    //  ├─ 1 dir A
    //  │   ├─ 3 dir A1
    //  │   │   └─ 6 file a1.bin
    //  │   └─ 4 file a.txt
    //  ├─ 2 dir B
    //  │   └─ 5 file b.txt
    //  └─ 7 file r.dat
    private sealed class FakeTopology : ITreeTopology
    {
        private readonly Dictionary<uint, uint> _parent = new() { [1] = 0, [2] = 0, [3] = 1, [4] = 1, [5] = 2, [6] = 3, [7] = 0 };
        private readonly HashSet<uint> _dirs = [0, 1, 2, 3];
        public readonly HashSet<uint> Deleted = [];
        public uint Root => 0;
        public uint ParentOf(uint node) => _parent.TryGetValue(node, out uint p) ? p : NodeStore.None;
        public bool IsDirectory(uint node) => _dirs.Contains(node);
        public bool IsLive(uint node) => (node == 0 || _parent.ContainsKey(node)) && !Deleted.Contains(node);
    }

    /// <summary>Records what each view would do: the tree reveals foreign selections, the treemap re-roots/outlines.</summary>
    private sealed class FakeViews
    {
        public readonly List<string> TreeReveals = [];
        public readonly List<(uint Root, RootChangeKind Kind)> TreemapRoots = [];
        public readonly List<(uint Node, SelectionSource Source)> Selections = [];

        public FakeViews(SelectionService s)
        {
            s.SelectionChanged += (n, src) =>
            {
                Selections.Add((n, src));
                if (src is not (SelectionSource.Tree or SelectionSource.TreeKeyboard)) TreeReveals.Add(n.ToString(System.Globalization.CultureInfo.InvariantCulture));
            };
            s.TreemapRootChanged += (r, k) => TreemapRoots.Add((r, k));
        }

        public void Clear()
        {
            TreeReveals.Clear();
            TreemapRoots.Clear();
            Selections.Clear();
        }
    }

    private static (SelectionService S, FakeTopology T, FakeViews V) Create()
    {
        var s = new SelectionService();
        var t = new FakeTopology();
        var v = new FakeViews(s);
        s.Reset(t);
        v.Clear();
        return (s, t, v);
    }

    [Fact]
    public void Reset_puts_root_in_both_states_and_history()
    {
        var (s, _, _) = Create();
        Assert.Equal(0u, s.TreemapRoot);
        Assert.Equal(0u, s.Selection);
        Assert.Equal(new[] { 0u }, s.History.Entries);
        Assert.False(s.CanGoBack);
        Assert.False(s.CanGoUp);
    }

    [Fact]
    public void Treemap_single_click_selects_only_and_never_changes_the_root()
    {
        var (s, _, v) = Create();
        s.SelectFromTreemap(3, TreemapHitKind.Node);
        Assert.Equal(3u, s.Selection);
        Assert.Equal(0u, s.TreemapRoot);
        Assert.Empty(v.TreemapRoots);
        Assert.Equal(new[] { "3" }, v.TreeReveals); // tree reveals the tile's node
        Assert.Equal(1, s.History.Count);
    }

    [Fact]
    public void Small_items_tile_selects_its_container_and_free_space_is_not_selectable()
    {
        var (s, _, v) = Create();
        s.SelectFromTreemap(1, TreemapHitKind.SmallItems); // node = container of the merged children
        Assert.Equal(1u, s.Selection);
        s.SelectFromTreemap(2, TreemapHitKind.FreeSpace);
        Assert.Equal(1u, s.Selection);
        s.DrillFromTreemap(2, TreemapHitKind.FreeSpace);
        Assert.Equal(0u, s.TreemapRoot);
        Assert.Single(v.Selections);
    }

    [Fact]
    public void Double_click_drills_and_pushes_history_back_forward_change_root_only()
    {
        var (s, _, v) = Create();
        s.DrillFromTreemap(1, TreemapHitKind.Node);
        Assert.Equal(1u, s.TreemapRoot);
        s.DrillFromTreemap(3, TreemapHitKind.Node);
        Assert.Equal(3u, s.TreemapRoot);
        Assert.Equal(new[] { 0u, 1u, 3u }, s.History.Entries);
        uint selected = s.Selection;

        Assert.True(s.Back());
        Assert.Equal(1u, s.TreemapRoot);
        Assert.Equal(selected, s.Selection); // Back never touches the selection
        Assert.True(s.Back());
        Assert.Equal(0u, s.TreemapRoot);
        Assert.False(s.Back());
        Assert.True(s.Forward());
        Assert.Equal(1u, s.TreemapRoot);
        Assert.Equal(RootChangeKind.Forward, v.TreemapRoots[^1].Kind);

        // A new drill from the middle discards the forward entries.
        s.DrillFromTreemap(2, TreemapHitKind.Node);
        Assert.Equal(new[] { 0u, 1u, 2u }, s.History.Entries);
        Assert.False(s.CanGoForward);
    }

    [Fact]
    public void Drilling_a_file_tile_roots_at_its_folder()
    {
        var (s, _, _) = Create();
        s.DrillFromTreemap(6, TreemapHitKind.Node);
        Assert.Equal(3u, s.TreemapRoot);
        Assert.Equal(6u, s.Selection);
    }

    [Fact]
    public void Tree_selection_reroots_only_when_outside_the_current_root()
    {
        var (s, _, v) = Create();
        s.Drill(1); // root = A
        v.Clear();

        s.SelectFromTree(4, viaKeyboard: false); // inside A
        Assert.Equal(1u, s.TreemapRoot);
        Assert.Empty(v.TreemapRoots);
        Assert.Empty(v.TreeReveals); // tree-originated: the tree is not asked to reveal again

        s.SelectFromTree(2, viaKeyboard: false); // B is outside A → follow
        Assert.Equal(2u, s.TreemapRoot);
        Assert.Equal(RootChangeKind.FollowTree, v.TreemapRoots[^1].Kind);
        Assert.Equal(new[] { 0u, 1u, 2u }, s.History.Entries); // mouse pushes history

        s.SelectFromTree(6, viaKeyboard: true); // file outside B via arrows → its folder, no history push
        Assert.Equal(3u, s.TreemapRoot);
        Assert.Equal(new[] { 0u, 1u, 2u }, s.History.Entries);

        // Back first returns to the last recorded root (B), not past it; the selection stays.
        Assert.True(s.CanGoBack);
        Assert.True(s.Back());
        Assert.Equal(2u, s.TreemapRoot);
        Assert.Equal(6u, s.Selection);
        Assert.True(s.Back());
        Assert.Equal(1u, s.TreemapRoot);
        Assert.True(s.Forward());
        Assert.Equal(2u, s.TreemapRoot);
    }

    [Fact]
    public void Arrow_keys_inside_the_root_never_touch_history_or_root()
    {
        var (s, _, v) = Create();
        foreach (uint n in new uint[] { 1, 3, 6, 4, 2, 5, 7 }) s.SelectFromTree(n, viaKeyboard: true);
        Assert.Equal(0u, s.TreemapRoot);
        Assert.Equal(1, s.History.Count);
        Assert.Empty(v.TreemapRoots);
        Assert.Equal(7u, s.Selection);
    }

    [Fact]
    public void Up_and_breadcrumb_change_the_root_only()
    {
        var (s, _, _) = Create();
        s.Drill(3);
        s.SelectFromTreemap(6, TreemapHitKind.Node);
        Assert.True(s.Up());
        Assert.Equal(1u, s.TreemapRoot);
        Assert.Equal(6u, s.Selection);
        Assert.True(s.Up());
        Assert.Equal(0u, s.TreemapRoot);
        Assert.False(s.Up()); // already at the top

        s.NavigateTo(3); // breadcrumb
        Assert.Equal(3u, s.TreemapRoot);
        Assert.Equal(6u, s.Selection);
        s.NavigateTo(4); // a file is not a valid root
        Assert.Equal(3u, s.TreemapRoot);
        Assert.Equal(new[] { 0u, 3u, 1u, 0u, 3u }, s.History.Entries);
    }

    [Fact]
    public void Enter_in_the_tree_drills_a_folder_or_a_files_folder()
    {
        var (s, _, _) = Create();
        s.Drill(5); // file b.txt → root B
        Assert.Equal(2u, s.TreemapRoot);
        s.Drill(2); // same root: no extra history entry
        Assert.Equal(new[] { 0u, 2u }, s.History.Entries);
    }

    [Fact]
    public void Search_reveal_outside_root_follows_and_highlight_is_separate_state()
    {
        var (s, _, v) = Create();
        s.Drill(2);
        s.SelectFrom(6, SelectionSource.Search);
        Assert.Equal(6u, s.Selection);
        Assert.Equal(3u, s.TreemapRoot);
        Assert.Contains("6", v.TreeReveals);

        int highlighted = -2;
        s.ExtensionHighlightChanged += e => highlighted = e;
        s.HighlightExtension(5);
        Assert.Equal(5, highlighted);
        Assert.Equal(6u, s.Selection);
    }

    [Fact]
    public void Repair_moves_selection_and_root_to_live_ancestors_and_prunes_history()
    {
        var (s, t, _) = Create();
        s.Drill(1);
        s.Drill(3);
        s.SelectFromTreemap(6, TreemapHitKind.Node);
        t.Deleted.Add(3);
        t.Deleted.Add(6);
        s.Repair();
        Assert.Equal(1u, s.Selection);
        Assert.Equal(1u, s.TreemapRoot);
        Assert.DoesNotContain(3u, s.History.Entries);
        Assert.True(s.Back());
        Assert.Equal(0u, s.TreemapRoot);
    }

    [Fact]
    public void Navigation_history_is_bounded()
    {
        var h = new NavigationHistory();
        h.Reset(0);
        for (uint i = 1; i <= 150; i++) h.Push(i);
        Assert.Equal(NavigationHistory.MaxEntries, h.Count);
        Assert.Equal(150u, h.Current);
        h.Push(150); // duplicate of current is ignored
        Assert.Equal(NavigationHistory.MaxEntries, h.Count);
    }
}
