using System.Globalization;
using DiskLens.App.Controls;
using DiskLens.App.Localization;
using DiskLens.Core.Model;

namespace DiskLens.App.Tests;

public class RowListTests
{
    private static uint[] Keys(RowList r) => Enumerable.Range(0, r.Count).Select(r.KeyAt).ToArray();
    private static int[] Depths(RowList r) => Enumerable.Range(0, r.Count).Select(r.DepthAt).ToArray();

    [Fact]
    public void Reset_shows_root_children_sorted_by_size_with_files_grouped_in_pseudo_row()
    {
        using var t = new FixtureTree();
        var rows = new RowList();
        rows.Reset(t.Store, NodeStore.RootNode);

        uint rootFiles = RowList.PseudoKeyOf(NodeStore.RootDir);
        // big 8100, [2 files] 750, small 10, empty 0
        Assert.Equal(new[] { NodeStore.RootNode, t.Big, rootFiles, t.Small, t.Empty }, Keys(rows));
        Assert.Equal(new[] { 0, 1, 1, 1, 1 }, Depths(rows));

        var pseudo = rows.GetPseudoInfo(NodeStore.RootDir);
        Assert.Equal(2, pseudo.FileCount);
        Assert.Equal(750, pseudo.Size);
        Assert.Equal(8192, pseudo.Alloc);
        Assert.Equal(600, pseudo.LatestMTime);
        Assert.False(rows.CanExpand(t.Empty));
        Assert.True(rows.CanExpand(rootFiles));
    }

    [Fact]
    public void Expand_and_collapse_insert_and_remove_descendant_rows_and_keep_nested_state()
    {
        using var t = new FixtureTree();
        var rows = new RowList();
        rows.Reset(t.Store, NodeStore.RootNode);
        uint bigFiles = RowList.PseudoKeyOf(t.Store.DirIdOf[t.Big]);

        Assert.Equal(2, rows.Expand(1)); // big → [2 files] 5100, sub 3000
        Assert.Equal(new[] { NodeStore.RootNode, t.Big, bigFiles, t.Sub, RowList.PseudoKeyOf(NodeStore.RootDir), t.Small, t.Empty }, Keys(rows));
        Assert.Equal(2, rows.DepthAt(2));

        int sub = rows.IndexOf(t.Sub);
        Assert.Equal(1, rows.Expand(sub)); // sub → [1 file]
        Assert.Equal(3, rows.Collapse(1)); // big subtree had 3 rows below it ([2 files], sub, sub's [1 file])
        Assert.Equal(5, rows.Count);

        // Re-expanding restores the nested expansion of sub.
        Assert.Equal(3, rows.Expand(1));
        Assert.True(rows.IsExpanded(t.Sub));
        Assert.Equal(0, rows.Expand(1)); // already expanded
    }

    [Fact]
    public void Name_sort_puts_folders_first_and_pseudo_row_last_in_both_directions()
    {
        using var t = new FixtureTree();
        var rows = new RowList { Sort = new TreeSort(TreeColumn.Name, false) };
        rows.Reset(t.Store, NodeStore.RootNode);
        uint rootFiles = RowList.PseudoKeyOf(NodeStore.RootDir);
        Assert.Equal(new[] { NodeStore.RootNode, t.Big, t.Empty, t.Small, rootFiles }, Keys(rows));

        rows.Sort = new TreeSort(TreeColumn.Name, true);
        rows.Rebuild();
        Assert.Equal(new[] { NodeStore.RootNode, t.Small, t.Empty, t.Big, rootFiles }, Keys(rows));

        rows.Sort = new TreeSort(TreeColumn.Size, false);
        rows.Rebuild();
        Assert.Equal(new[] { NodeStore.RootNode, t.Empty, t.Small, rootFiles, t.Big }, Keys(rows));
    }

    [Fact]
    public void Files_in_tree_inlines_files_and_numeric_sorts_mix_them_with_folders()
    {
        using var t = new FixtureTree();
        var rows = new RowList { FilesInTree = true };
        rows.Reset(t.Store, NodeStore.RootNode);
        Assert.Equal(new[] { NodeStore.RootNode, t.Big, t.R1, t.R2, t.Small, t.Empty }, Keys(rows));

        rows.Sort = new TreeSort(TreeColumn.LastModified, true);
        rows.Rebuild();
        // big: max(900,300,1000)=1000, r2 600, r1 500, small 200, empty 0
        Assert.Equal(new[] { NodeStore.RootNode, t.Big, t.R2, t.R1, t.Small, t.Empty }, Keys(rows));
    }

    [Fact]
    public void Reveal_expands_ancestors_and_the_pseudo_row_of_a_file()
    {
        using var t = new FixtureTree();
        var rows = new RowList();
        rows.Reset(t.Store, NodeStore.RootNode);

        int row = rows.Reveal(t.C);
        Assert.True(row > 0);
        Assert.Equal(t.C, rows.KeyAt(row));
        Assert.Equal(4, rows.DepthAt(row)); // root, big, sub, [1 file], c.jpg
        Assert.True(rows.IsExpanded(t.Big));
        Assert.True(rows.IsExpanded(t.Sub));
        Assert.True(rows.IsExpanded(RowList.PseudoKeyOf(t.Store.DirIdOf[t.Sub])));
        Assert.Equal(t.Sub, rows.NodeOf(RowList.PseudoKeyOf(t.Store.DirIdOf[t.Sub])));

        Assert.Equal(-1, rows.Reveal(NodeStore.None));
    }

    [Fact]
    public void Expand_to_level_and_row_budget()
    {
        using var t = new FixtureTree();
        var rows = new RowList();
        rows.Reset(t.Store, NodeStore.RootNode);

        Assert.True(rows.ExpandToLevel(2));
        // root, big, [big files], sub, [root files], small, [small files], empty
        Assert.Equal(8, rows.Count);
        Assert.False(rows.IsExpanded(t.Sub));

        var before = Keys(rows);
        Assert.False(rows.ExpandToLevel(int.MaxValue, maxRows: 4)); // over budget: unchanged
        Assert.Equal(before, Keys(rows));

        Assert.True(rows.ExpandToLevel(1));
        Assert.Equal(5, rows.Count);

        Assert.True(rows.ExpandSubtree(rows.IndexOf(t.Big), int.MaxValue));
        Assert.True(rows.IsExpanded(t.Sub));
    }

    [Fact]
    public void Sort_cache_follows_store_version_after_a_live_mutation()
    {
        using var t = new FixtureTree();
        var rows = new RowList();
        rows.Reset(t.Store, NodeStore.RootNode);
        Assert.Equal(t.Big, rows.KeyAt(1));

        t.Store.Lock.EnterWriteLock();
        try
        {
            StoreMutator.AddFile(t.Store, t.Store.DirIdOf[t.Small], "huge.iso", 0, 1_000_000, 1_000_000, 5000);
            t.Store.BumpVersion();
        }
        finally { t.Store.Lock.ExitWriteLock(); }

        rows.Rebuild();
        Assert.Equal(t.Small, rows.KeyAt(1));

        // Epoch bump (1 Hz re-sort during scans) also invalidates.
        rows.Epoch++;
        Assert.True(rows.Rebuild());
    }

    [Fact]
    public void Cells_are_formatted_with_the_ui_culture_via_SizeFormatter()
    {
        using var t = new FixtureTree();
        var rows = new RowList();
        rows.Reset(t.Store, NodeStore.RootNode);
        long root = rows.MetricOf(NodeStore.RootNode, MetricKind.Size);
        Assert.Equal(8860, root);

        Loc.Initialize(Loc.Turkish);
        var tr = CultureInfo.GetCultureInfo("tr-TR");
        var en = CultureInfo.GetCultureInfo("en-US");
        var big = TreeRowReader.Read(t.Store, rows, 1, MetricKind.Size, root, wantPath: true);
        Assert.Equal("big", CellFormatter.Format(big, TreeColumn.Name, Core.Format.SizeUnit.Auto, 1, tr));
        Assert.Equal("7,9 KB", CellFormatter.Format(big, TreeColumn.Size, Core.Format.SizeUnit.Auto, 1, tr));
        Assert.Equal("7.9 KB", CellFormatter.Format(big, TreeColumn.Size, Core.Format.SizeUnit.Auto, 1, en));
        Assert.Equal("8.100 B", CellFormatter.Format(big, TreeColumn.Size, Core.Format.SizeUnit.B, 1, tr));
        Assert.Equal("91,4 %", CellFormatter.Format(big, TreeColumn.PercentParent, Core.Format.SizeUnit.Auto, 1, tr));
        Assert.Equal("3", CellFormatter.Format(big, TreeColumn.Files, Core.Format.SizeUnit.Auto, 1, tr));
        Assert.Equal("1", CellFormatter.Format(big, TreeColumn.Folders, Core.Format.SizeUnit.Auto, 1, tr));
        Assert.Equal(@"X:\big", CellFormatter.Format(big, TreeColumn.FullPath, Core.Format.SizeUnit.Auto, 1, tr));
        Assert.True(big.TotalFraction >= 0.15); // bold rule

        var pseudo = TreeRowReader.Read(t.Store, rows, 2, MetricKind.Size, root, wantPath: false);
        Assert.True(pseudo.IsPseudo);
        Assert.Equal("[2 dosya]", CellFormatter.Format(pseudo, TreeColumn.Name, Core.Format.SizeUnit.Auto, 1, tr));
        Assert.Equal("", CellFormatter.Format(pseudo, TreeColumn.Folders, Core.Format.SizeUnit.Auto, 1, tr));

        rows.Expand(rows.IndexOf(RowList.PseudoKeyOf(NodeStore.RootDir)));
        int r1 = rows.IndexOf(t.R1);
        var file = TreeRowReader.Read(t.Store, rows, r1, MetricKind.Size, root, wantPath: false);
        Assert.Equal("700 B", CellFormatter.Format(file, TreeColumn.Size, Core.Format.SizeUnit.Auto, 1, tr));
        Assert.Equal("", CellFormatter.Format(file, TreeColumn.Files, Core.Format.SizeUnit.Auto, 1, tr));
        Assert.Equal("dat", CellFormatter.Format(file, TreeColumn.Extension, Core.Format.SizeUnit.Auto, 1, tr));
        Assert.Equal("A", CellFormatter.Format(file, TreeColumn.Attributes, Core.Format.SizeUnit.Auto, 1, tr));
        // % of parent for a file is its share of the directory (not of the pseudo row).
        Assert.Equal("7,9 %", CellFormatter.Format(file, TreeColumn.PercentParent, Core.Format.SizeUnit.Auto, 1, tr));

        Loc.Initialize(Loc.English);
        Assert.Equal("[2 files]", CellFormatter.PseudoLabel(2, en));
        Assert.Equal("[1,234 files]", CellFormatter.PseudoLabel(1234, en));
        Loc.Initialize(Loc.Turkish);
        Assert.Equal("[1.234 dosya]", CellFormatter.PseudoLabel(1234, tr));
    }

    [Fact]
    public void Adopting_a_background_build_keeps_a_sort_chosen_while_it_ran()
    {
        using var t = new FixtureTree();
        var rows = new RowList();
        rows.Reset(t.Store, NodeStore.RootNode);
        var clone = rows.CloneConfiguration();          // built with Size ↓
        Assert.True(clone.ExpandToLevel(int.MaxValue));

        rows.Sort = new TreeSort(TreeColumn.Name, false); // header click while the build ran
        rows.Rebuild();
        rows.Adopt(clone);

        Assert.Equal(new TreeSort(TreeColumn.Name, false), rows.Sort);
        var expected = new RowList { Sort = new TreeSort(TreeColumn.Name, false) };
        expected.Reset(t.Store, NodeStore.RootNode);
        Assert.True(expected.ExpandToLevel(int.MaxValue));
        Assert.Equal(Keys(expected), Keys(rows));          // the adopted expansion, in the current order
        Assert.True(rows.IsExpanded(t.Sub));
    }

    [Fact]
    public void Synchronous_expansions_are_budgeted_by_rows_and_leave_state_unchanged_when_over()
    {
        using var t = new FixtureTree();
        var rows = new RowList();
        rows.Reset(t.Store, NodeStore.RootNode);
        var before = Keys(rows);

        // Full expansion = 9 rows (root, big, [2], sub, [1], [2], small, [1], empty).
        Assert.False(rows.ExpandToLevel(int.MaxValue, maxRows: 8));
        Assert.Equal(before, Keys(rows));
        Assert.False(rows.IsExpanded(t.Big));
        Assert.True(rows.ExpandToLevel(int.MaxValue, maxRows: 9));
        Assert.Equal(9, rows.Count);

        // '*' on big adds [2 files], sub, sub's [1 file] = 3 rows.
        Assert.True(rows.ExpandToLevel(1));
        int big = rows.IndexOf(t.Big);
        Assert.False(rows.ExpandSubtree(big, maxRows: 2));
        Assert.False(rows.IsExpanded(t.Big));
        Assert.False(rows.IsExpanded(t.Sub));
        Assert.Equal(5, rows.Count);
        Assert.True(rows.ExpandSubtree(big, maxRows: 3));
        Assert.Equal(8, rows.Count);
    }

    [Fact]
    public void Background_build_can_be_adopted()
    {
        using var t = new FixtureTree();
        var rows = new RowList();
        rows.Reset(t.Store, NodeStore.RootNode);
        var clone = rows.CloneConfiguration();
        Assert.True(clone.ExpandToLevel(int.MaxValue));
        rows.Adopt(clone);
        Assert.Equal(clone.Count, rows.Count);
        Assert.True(rows.IsExpanded(t.Sub));
        Assert.Equal(9, rows.Count); // root, big, [2 files], sub, [1 file], [2 files], small, [1 file], empty
    }
}
