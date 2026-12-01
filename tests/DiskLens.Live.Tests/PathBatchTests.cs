using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Live.Notify;

namespace DiskLens.Live.Tests;

/// <summary>Directory-notification coalescing rules and their application (synthetic store, fake metadata).</summary>
public sealed class PathBatchTests : IDisposable
{
    private readonly SynthStore _st = new();
    private readonly FakeMetadataSource _fake = new();
    private readonly FakeEngine _engine;
    private readonly LiveUpdateApplier _applier;
    private readonly PathChangeBatch _batch = new();

    public PathBatchTests()
    {
        _st.Dir("A", 100);
        _st.Dir("B", 101);
        _st.File(@"A\f1", 200, 1000);
        _st.File(@"A\f2", 201, 2000);
        _st.File(@"B\g", 202, 3000);
        _st.Complete();
        _engine = new FakeEngine(s =>
        {
            uint m = StoreMutator.AddDirectory(s, NodeStore.RootDir, "M", FileAttr.Directory, 0);
            StoreMutator.AddFile(s, s.DirIdOf[m], "x.txt", FileAttr.Archive, 5, 4096, 1000);
        });
        _applier = new LiveUpdateApplier(_st.S, _fake, new SubtreeRescanner(_ => _engine));
        // The disk as it is after the events (paths not listed do not exist).
        _fake.ByPath["X:"] = FakeMetadataSource.Dir();
        _fake.ByPath[@"X:\A"] = FakeMetadataSource.Dir();
        _fake.ByPath[@"X:\B"] = FakeMetadataSource.Dir();
        _fake.ByPath[@"X:\A\f1"] = FakeMetadataSource.File(1000, mtime: 100);
        _fake.ByPath[@"X:\A\f2"] = FakeMetadataSource.File(2000, mtime: 100);
        _fake.ByPath[@"X:\B\g"] = FakeMetadataSource.File(3000, mtime: 100);
    }

    public void Dispose() => _st.Dispose();

    private NodeStore S => _st.S;

    private void Apply(bool replay = false)
    {
        _batch.Complete();
        _applier.Apply(_batch, replay);
        _batch.Clear();
        StoreSnapshot.AssertConsistent(S);
    }

    [Fact]
    public void Added_modified_removed_in_one_batch_cancels()
    {
        _batch.Add(FileAction.Added, @"A\tmp");
        _batch.Add(FileAction.Modified, @"A\tmp");
        _batch.Add(FileAction.Removed, @"A\tmp");
        Assert.Empty(_batch.GetReconcileOrder(replay: false));
        Assert.Single(_batch.GetReconcileOrder(replay: true)); // replay of pre-attach events still checks the disk
        Apply();
        Assert.Empty(_fake.PathQueries);
    }

    [Fact]
    public void Removed_then_added_again_is_not_cancelled()
    {
        uint f1 = _st.Nodes[@"A\f1"];
        _batch.Add(FileAction.Removed, @"A\f1");
        _batch.Add(FileAction.Added, @"A\f1");
        _fake.ByPath[@"X:\A\f1"] = FakeMetadataSource.File(77);
        Apply();
        Assert.Equal(f1, _st.Resolve(@"A\f1")); // same name and kind: updated in place
        Assert.Equal(77, S.Size[f1]);
    }

    [Fact]
    public void Directory_rename_forwards_dirty_children_and_keeps_node_ids()
    {
        uint a = _st.Nodes["A"], f1 = _st.Nodes[@"A\f1"], f2 = _st.Nodes[@"A\f2"];
        _batch.Add(FileAction.Modified, @"A\f1");   // before the rename
        _batch.Add(FileAction.RenamedOldName, "A");
        _batch.Add(FileAction.RenamedNewName, "Z");
        _batch.Add(FileAction.Modified, @"Z\f2");   // after the rename
        _batch.Complete();
        Assert.True(_batch.TryGet(@"Z\f1", out var forwarded));
        Assert.False(forwarded.LastRemoved);
        Assert.False(_batch.TryGet(@"A\f1", out _));
        Assert.True(_batch.TryGet("A", out var oldEntry) && oldEntry.LastRemoved);

        _fake.ByPath.Remove(@"X:\A");
        _fake.ByPath.Remove(@"X:\A\f1");
        _fake.ByPath.Remove(@"X:\A\f2");
        _fake.ByPath[@"X:\Z"] = FakeMetadataSource.Dir();
        _fake.ByPath[@"X:\Z\f1"] = FakeMetadataSource.File(1111);
        _fake.ByPath[@"X:\Z\f2"] = FakeMetadataSource.File(2222);
        Apply();

        Assert.Equal(a, _st.Resolve("Z"));
        Assert.Equal(f1, _st.Resolve(@"Z\f1"));
        Assert.Equal(f2, _st.Resolve(@"Z\f2"));
        Assert.Equal(NodeStore.None, _st.Resolve("A"));
        Assert.Equal(1111 + 2222, S.GetTotalSize(a));
        Assert.Equal(0, _engine.Runs); // a rename is a move, not a rescan
    }

    [Fact]
    public void Move_between_directories_keeps_the_node()
    {
        uint f1 = _st.Nodes[@"A\f1"];
        _batch.Add(FileAction.RenamedOldName, @"A\f1");
        _batch.Add(FileAction.RenamedNewName, @"B\f1.moved");
        _fake.ByPath.Remove(@"X:\A\f1");
        _fake.ByPath[@"X:\B\f1.moved"] = FakeMetadataSource.File(1000, mtime: 100);
        Apply();
        Assert.Equal(f1, _st.Resolve(@"B\f1.moved"));
        Assert.Equal(2000, S.GetTotalSize(_st.Nodes["A"]));
        Assert.Equal(4000, S.GetTotalSize(_st.Nodes["B"]));
    }

    [Fact]
    public void Case_only_rename_keeps_the_new_spelling()
    {
        uint f1 = _st.Nodes[@"A\f1"];
        uint b = _st.Nodes["B"];
        _batch.Add(FileAction.RenamedOldName, @"A\f1");
        _batch.Add(FileAction.RenamedNewName, @"A\F1");   // the fake disk is case-insensitive, like NTFS
        _batch.Add(FileAction.RenamedOldName, "B");
        _batch.Add(FileAction.RenamedNewName, "b");
        Apply();
        Assert.Equal("F1", S.GetNameString(f1));
        Assert.Equal("b", S.GetNameString(b));
        Assert.Equal(f1, _st.Resolve(@"A\F1"));
        Assert.Equal(3000, S.GetTotalSize(b));
    }

    [Fact]
    public void Rename_halves_without_partner_mean_moved_out_and_moved_in()
    {
        _batch.Add(FileAction.RenamedOldName, @"B\g");        // moved out of the watched tree
        _batch.Add(FileAction.Added, @"A\new.txt");
        _batch.Complete();
        Assert.True(_batch.TryGet(@"B\g", out var g) && g.LastRemoved && !g.Born);
        _batch.Clear();
        _batch.Add(FileAction.RenamedNewName, @"A\in.txt");   // moved in from outside
        Assert.True(_batch.TryGet(@"A\in.txt", out var moved) && !moved.Born && !moved.LastRemoved);
        _batch.Add(FileAction.Removed, @"A\in.txt");
        Assert.Single(_batch.GetReconcileOrder(replay: false)); // not cancelled: it may have replaced a file
        _batch.Clear();

        uint g0 = _st.Nodes[@"B\g"];
        _batch.Add(FileAction.RenamedOldName, @"B\g");
        _fake.ByPath.Remove(@"X:\B\g");
        Apply();
        Assert.True(S.GetFlags(g0).Has(NodeFlags.Deleted));
        Assert.Equal(0, S.GetTotalSize(_st.Nodes["B"]));
    }

    [Fact]
    public void New_directory_tree_is_rescanned_once_at_its_top()
    {
        _batch.Add(FileAction.Added, "N");
        _batch.Add(FileAction.Added, @"N\M");
        _batch.Add(FileAction.Added, @"N\M\x.txt");
        _fake.ByPath[@"X:\N"] = FakeMetadataSource.Dir();
        _fake.ByPath[@"X:\N\M"] = FakeMetadataSource.Dir();
        _fake.ByPath[@"X:\N\M\x.txt"] = FakeMetadataSource.File(5);
        Apply();
        Assert.Equal(1, _engine.Runs);
        Assert.Equal(5, S.GetTotalSize(_st.Resolve("N")));
        Assert.Equal(1u, S.Dirs.Files[S.DirIdOf[_st.Resolve("N")]]);
    }

    [Fact]
    public void Type_change_replaces_the_node()
    {
        uint g = _st.Nodes[@"B\g"];
        _batch.Add(FileAction.Removed, @"B\g");
        _batch.Add(FileAction.Added, @"B\g");
        _fake.ByPath[@"X:\B\g"] = FakeMetadataSource.Dir();
        Apply();
        uint now = _st.Resolve(@"B\g");
        Assert.NotEqual(g, now);
        Assert.True(S.IsDir(now));
        Assert.True(S.GetFlags(g).Has(NodeFlags.Deleted));
        // The new directory was rescanned (the fake engine yields M\x.txt, 5 bytes); the 3000-byte file is gone.
        Assert.Equal(1, _engine.Runs);
        Assert.Equal(5, S.GetTotalSize(_st.Nodes["B"]));
    }

    [Fact]
    public void A_moved_root_is_detected_instead_of_deleting_what_events_touch()
    {
        uint f1 = _st.Nodes[@"A\f1"];
        foreach (string k in _fake.ByPath.Keys.ToList()) _fake.ByPath.Remove(k); // the root folder was renamed away
        _batch.Add(FileAction.Modified, @"A\f1");
        _batch.Complete();
        _applier.Apply(_batch);
        Assert.True(_applier.RootLost);
        Assert.False(S.GetFlags(f1).Has(NodeFlags.Deleted));
        Assert.Equal(f1, _st.Resolve(@"A\f1"));
    }

    [Fact]
    public void Hot_set_minimization_keeps_top_most_directories()
    {
        var r = DirectoryChangeWatcher.Minimize([@"a\b", "a", @"c\d", @"a\b\c", @"C\D\e", "cx"]);
        Assert.Equal(["a", @"c\d", "cx"], r.OrderBy(x => x, StringComparer.Ordinal).ToList());
        Assert.Equal([""], DirectoryChangeWatcher.Minimize(["x", "", @"y\z"]));
    }
}
