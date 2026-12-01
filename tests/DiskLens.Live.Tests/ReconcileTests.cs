using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Live.Metadata;
using DiskLens.Live.Notify;

namespace DiskLens.Live.Tests;

/// <summary>
/// Regression tests for the live-check defect: paths a batch coalesced away (born and removed, the old half of a
/// rename chain or of a move) must still be validated against the disk when the store already has a node there
/// (a subtree rescan of an earlier batch read the disk after that batch's events), and a FileId claimed by a stale
/// single-link node is a move, not a second hard link. Synthetic store, fake disk.
/// </summary>
public sealed class ReconcileTests : IDisposable
{
    private readonly SynthStore _st = new();
    private readonly FakeMetadataSource _fake = new();
    private readonly LiveUpdateApplier _applier;
    private readonly PathChangeBatch _batch = new();

    public ReconcileTests()
    {
        _st.Dir("A", 100);
        _st.Dir("B", 101);
        _st.File(@"A\f1", 200, 1000);
        _st.File(@"A\f2", 201, 2000);
        _st.File(@"B\g", 202, 3000);
        _st.Complete();
        _applier = new LiveUpdateApplier(_st.S, _fake, new SubtreeRescanner(_ => DiskEngine()));
        _fake.ByPath["X:"] = FakeMetadataSource.Dir();
        _fake.ByPath[@"X:\A"] = FakeMetadataSource.Dir();
        _fake.ByPath[@"X:\B"] = FakeMetadataSource.Dir();
        _fake.ByPath[@"X:\A\f1"] = FakeMetadataSource.File(1000, Id(200));
        _fake.ByPath[@"X:\A\f2"] = FakeMetadataSource.File(2000, Id(201));
        _fake.ByPath[@"X:\B\g"] = FakeMetadataSource.File(3000, Id(202));
    }

    public void Dispose() => _st.Dispose();

    private NodeStore S => _st.S;

    private static ulong Id(uint record) => SynthStore.Frn(record);

    private void Apply()
    {
        _batch.Complete();
        _applier.Apply(_batch);
        _batch.Clear();
        StoreSnapshot.AssertConsistent(S);
    }

    private long Total(string rel) => S.GetTotalSize(_st.Resolve(rel));

    private uint Files(string rel) => S.Dirs.Files[S.DirIdOf[_st.Resolve(rel)]];

    private bool Deleted(uint node) => S.GetFlags(node).Has(NodeFlags.Deleted);

    /// <summary>A rescan engine that scans the fake disk below the requested root (with FileIds, like the directory engine).</summary>
    private FakeEngine DiskEngine() => new(s =>
    {
        s.Frn = new FrnMap(1u << 12);
        string root = s.RootPath.TrimEnd('\\');
        var nodes = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase) { [root] = NodeStore.RootNode };
        var below = _fake.ByPath.Where(kv => kv.Key.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
            .OrderBy(kv => kv.Key.Count(c => c == '\\')).ToList();
        foreach (var (path, m) in below)
        {
            int cut = path.LastIndexOf('\\');
            if (m.Status != MetadataStatus.Ok || !nodes.TryGetValue(path[..cut], out uint p)) continue;
            string leaf = path[(cut + 1)..];
            uint n = m.IsDirectory
                ? StoreMutator.AddDirectory(s, s.DirIdOf[p], leaf, m.Attributes, m.MTime, frn: m.FileId)
                : StoreMutator.AddFile(s, s.DirIdOf[p], leaf, m.Attributes, m.Size, m.Alloc, m.MTime);
            if (m.FileId != 0) s.Frn.Set(m.FileId, n);
            nodes[path] = n;
        }
    });

    /// <summary>A file a rescan grafted with its FileId (mapped like the directory engine does).</summary>
    private uint Grafted(string rel, uint record, long size)
    {
        uint n = _st.File(rel, record, size);
        _fake.ByPath[@"X:\" + rel] = FakeMetadataSource.File(size, Id(record));
        return n;
    }

    [Fact]
    public void Born_and_removed_path_the_store_already_has_is_removed()
    {
        uint tmp = Grafted(@"A\tmp", 300, 500); // grafted by an earlier batch's rescan, after its events
        _fake.ByPath.Remove(@"X:\A\tmp");
        _batch.Add(FileAction.Added, @"A\tmp");
        _batch.Add(FileAction.Modified, @"A\tmp");
        _batch.Add(FileAction.Removed, @"A\tmp");
        _batch.Complete();
        Assert.True(_batch.TryGet(@"A\tmp", out var e) && e.Cancelled);
        Apply();
        Assert.True(Deleted(tmp));
        Assert.Equal(3000, Total("A"));
        Assert.Equal(2u, Files("A"));
        Assert.Contains(@"X:\A\tmp", _fake.PathQueries);
    }

    [Fact]
    public void Born_and_removed_path_the_store_does_not_have_costs_no_query()
    {
        _batch.Add(FileAction.Added, @"A\tmp");
        _batch.Add(FileAction.Removed, @"A\tmp");
        Apply();
        Assert.Empty(_fake.PathQueries);
        Assert.Equal(0, _applier.Counters.Queries);
    }

    [Fact]
    public void Born_then_renamed_keeps_the_grafted_node_at_the_new_name()
    {
        uint n = Grafted(@"A\new", 301, 700);
        _fake.ByPath.Remove(@"X:\A\new");
        _fake.ByPath[@"X:\A\new2"] = FakeMetadataSource.File(700, Id(301));
        _batch.Add(FileAction.Added, @"A\new");
        _batch.Add(FileAction.RenamedOldName, @"A\new");
        _batch.Add(FileAction.RenamedNewName, @"A\new2");
        _batch.Complete();
        Assert.True(_batch.TryGet(@"A\new", out var old) && old.Cancelled);
        Apply();
        Assert.Equal(n, _st.Resolve(@"A\new2"));
        Assert.False(Deleted(n));
        Assert.Equal(NodeStore.None, _st.Resolve(@"A\new"));
        Assert.Equal(3700, Total("A"));
    }

    [Fact]
    public void Rename_chain_of_a_grafted_file_ends_at_the_last_name_with_its_node()
    {
        uint n = Grafted(@"A\c1", 302, 800);
        _fake.ByPath.Remove(@"X:\A\c1");
        _fake.ByPath[@"X:\A\c3"] = FakeMetadataSource.File(800, Id(302));
        _batch.Add(FileAction.Added, @"A\c1");
        _batch.Add(FileAction.RenamedOldName, @"A\c1");
        _batch.Add(FileAction.RenamedNewName, @"A\c2");
        _batch.Add(FileAction.RenamedOldName, @"A\c2");
        _batch.Add(FileAction.RenamedNewName, @"A\c3");
        Apply();
        Assert.Equal(n, _st.Resolve(@"A\c3"));
        Assert.Equal(NodeStore.None, _st.Resolve(@"A\c1"));
        Assert.Equal(NodeStore.None, _st.Resolve(@"A\c2"));
        Assert.Equal(3800, Total("A"));
        Assert.Equal(3u, Files("A"));
    }

    [Fact]
    public void Rename_into_a_directory_created_in_the_same_batch_counts_the_file_once()
    {
        // ApplyRename cannot place the node (its new parent does not exist yet); the reconcile pass must neither keep
        // the old location nor add a second, uncounted link at the new one. The new directory is rescanned too.
        uint n = Grafted(@"B\x", 303, 900);
        _fake.ByPath.Remove(@"X:\B\x");
        _fake.ByPath[@"X:\A\N"] = FakeMetadataSource.Dir(Id(120));
        _fake.ByPath[@"X:\A\N\x"] = FakeMetadataSource.File(900, Id(303));
        _batch.Add(FileAction.Added, @"B\x");
        _batch.Add(FileAction.Added, @"A\N");
        _batch.Add(FileAction.RenamedOldName, @"B\x");
        _batch.Add(FileAction.RenamedNewName, @"A\N\x");
        Apply();
        uint now = _st.Resolve(@"A\N\x");
        Assert.NotEqual(NodeStore.None, now);
        Assert.Equal(NodeStore.None, _st.Resolve(@"B\x"));
        Assert.True(S.IsCounted(now));
        Assert.False(S.GetFlags(now).Has(NodeFlags.HardLinkSecondary));
        Assert.Equal(3000, Total("B"));
        Assert.Equal(3900, Total("A"));
        Assert.True(Deleted(n)); // B\x (depth 2) is validated before A\N\x (depth 3): removed there, added here
        Assert.Equal(now, S.Frn!.GetExact(Id(303)));
    }

    [Theory]
    [InlineData(false)] // old path sorts first: removed, then added at the new path
    [InlineData(true)]  // new path sorts first: the stale node is moved (keeps its NodeId)
    public void Move_between_directories_reported_as_removed_and_added_counts_the_file_once(bool newSortsFirst)
    {
        // ReadDirectoryChanges reports a move between two watched directories as Removed (old) + Added (new).
        string from = newSortsFirst ? @"B\g" : @"A\f1";
        string to = newSortsFirst ? @"A\g" : @"B\f1";
        uint node = _st.Nodes[from];
        long size = S.Size[node];
        ulong id = Id(newSortsFirst ? 202u : 200u);
        _fake.ByPath.Remove(@"X:\" + from);
        _fake.ByPath[@"X:\" + to] = FakeMetadataSource.File(size, id);
        _batch.Add(FileAction.Removed, from, id);
        _batch.Add(FileAction.Added, to, id);
        Apply();
        uint now = _st.Resolve(to);
        Assert.NotEqual(NodeStore.None, now);
        Assert.Equal(NodeStore.None, _st.Resolve(from));
        Assert.True(S.IsCounted(now));
        Assert.False(S.GetFlags(now).Has(NodeFlags.HardLinkSecondary));
        Assert.Equal(6000, S.GetTotalSize(NodeStore.RootNode));
        Assert.Equal(3u, S.Dirs.Files[NodeStore.RootDir]);
        if (newSortsFirst) Assert.Equal(node, now);
        Assert.Equal(now, S.Frn!.GetExact(id));
    }

    [Fact]
    public void Move_whose_old_half_was_coalesced_away_counts_the_file_once()
    {
        // Created (and grafted by a rescan) then moved within one batch: the old path is born and removed.
        uint n = Grafted(@"B\h", 304, 400);
        _fake.ByPath.Remove(@"X:\B\h");
        _fake.ByPath[@"X:\A\h"] = FakeMetadataSource.File(400, Id(304));
        _batch.Add(FileAction.Added, @"B\h", Id(304));
        _batch.Add(FileAction.Removed, @"B\h", Id(304));
        _batch.Add(FileAction.Added, @"A\h", Id(304));
        Apply();
        Assert.Equal(n, _st.Resolve(@"A\h")); // A\h sorts before B\h: moved by FileId
        Assert.Equal(NodeStore.None, _st.Resolve(@"B\h"));
        Assert.True(S.IsCounted(n));
        Assert.Equal(3400, Total("A"));
        Assert.Equal(3000, Total("B"));
    }

    [Fact]
    public void Coalesced_path_a_rename_moves_a_node_onto_is_validated_after_the_rename()
    {
        // D exists (empty); E\x was grafted. In one batch: D\x is created and deleted, D is deleted, E is renamed to D,
        // and D\x (the former E\x) is deleted. D\x is coalesced and had no node before the rename.
        _st.Dir("D", 111);
        _st.Dir("E", 110);
        uint x = Grafted(@"E\x", 210, 600);
        uint e = _st.Nodes["E"];
        _fake.ByPath[@"X:\D"] = FakeMetadataSource.Dir(Id(110));
        _fake.ByPath.Remove(@"X:\E\x");
        _batch.Add(FileAction.Added, @"D\x");
        _batch.Add(FileAction.Removed, @"D\x");
        _batch.Add(FileAction.Removed, "D");
        _batch.Add(FileAction.RenamedOldName, "E");
        _batch.Add(FileAction.RenamedNewName, "D");
        _batch.Add(FileAction.Removed, @"D\x");
        _batch.Complete();
        Assert.True(_batch.TryGet(@"D\x", out var dx) && dx.Cancelled);
        Apply();
        Assert.Equal(e, _st.Resolve("D"));
        Assert.True(Deleted(x));
        Assert.Equal(0, Total("D"));
        Assert.Contains(@"X:\D\x", _fake.PathQueries);
    }

    [Fact]
    public void A_file_id_claimed_by_a_stale_node_is_a_move_even_without_an_event_for_the_old_path()
    {
        uint f1 = _st.Nodes[@"A\f1"];
        _fake.ByPath.Remove(@"X:\A\f1");
        _fake.ByPath[@"X:\B\f1"] = FakeMetadataSource.File(1000, Id(200));
        _batch.Add(FileAction.Added, @"B\f1", Id(200)); // the old path's Removed was lost (e.g. an overflow)
        Apply();
        Assert.Equal(f1, _st.Resolve(@"B\f1"));
        Assert.Equal(NodeStore.None, _st.Resolve(@"A\f1"));
        Assert.Equal(2000, Total("A"));
        Assert.Equal(4000, Total("B"));
        Assert.Contains(@"X:\A\f1", _fake.PathQueries); // the old location was verified on disk
    }

    [Fact]
    public void A_second_hard_link_is_not_mistaken_for_a_move()
    {
        uint f1 = _st.Nodes[@"A\f1"];
        _fake.ByPath[@"X:\A\f1"] = FakeMetadataSource.File(1000, Id(200), links: 2);
        _fake.ByPath[@"X:\B\link"] = FakeMetadataSource.File(1000, Id(200), links: 2);
        _batch.Add(FileAction.Added, @"B\link", Id(200));
        Apply();
        uint link = _st.Resolve(@"B\link");
        Assert.NotEqual(NodeStore.None, link);
        Assert.False(Deleted(f1));
        Assert.True(S.GetFlags(link).Has(NodeFlags.HardLinkSecondary)); // counted once (CountHardLinksOnce)
        Assert.Equal(3000, Total("A"));
        Assert.Equal(3000, Total("B"));
        Assert.DoesNotContain(@"X:\A\f1", _fake.PathQueries); // a real hard link needs no probe
    }

    [Fact]
    public void A_file_left_alone_by_a_dissolved_link_group_moves_like_a_single_link_file()
    {
        // Another group stays, so the hard-link index is not empty (as on any system volume).
        _fake.ByPath[@"X:\B\g"] = FakeMetadataSource.File(3000, Id(202), links: 2);
        _fake.ByPath[@"X:\B\g2"] = FakeMetadataSource.File(3000, Id(202), links: 2);
        _batch.Add(FileAction.Added, @"B\g2", Id(202));
        // A second link of A\f1 ...
        _fake.ByPath[@"X:\A\f1"] = FakeMetadataSource.File(1000, Id(200), links: 2);
        _fake.ByPath[@"X:\B\link"] = FakeMetadataSource.File(1000, Id(200), links: 2);
        _batch.Add(FileAction.Added, @"B\link", Id(200));
        Apply();
        uint f1 = _st.Nodes[@"A\f1"];
        Assert.True(S.HardLinks.TryGetGroupOf(f1, out _));
        // ... unlinked again: A\f1 is the file's only link, its group dissolves.
        _fake.ByPath.Remove(@"X:\B\link");
        _fake.ByPath[@"X:\A\f1"] = FakeMetadataSource.File(1000, Id(200));
        _batch.Add(FileAction.Removed, @"B\link", Id(200));
        Apply();
        Assert.False(S.HardLinks.TryGetGroupOf(f1, out _));
        Assert.Equal(1, S.HardLinks.Count);
        Assert.Equal((ushort)1, S.LinkCount[f1]);

        // Moved to B, the old path's Removed lost: the stale node is the moved file, not another link of it.
        _fake.ByPath.Remove(@"X:\A\f1");
        _fake.ByPath[@"X:\B\f1"] = FakeMetadataSource.File(1000, Id(200));
        _batch.Add(FileAction.Added, @"B\f1", Id(200));
        Apply();
        Assert.Equal(f1, _st.Resolve(@"B\f1"));
        Assert.Equal(NodeStore.None, _st.Resolve(@"A\f1"));
        Assert.True(S.IsCounted(f1));
        Assert.Equal(2000, Total("A"));
        Assert.Equal(4000, Total("B")); // g 3000 + f1 1000 (g2 is g's uncounted second link)
    }

    [Fact]
    public void An_owner_whose_path_still_holds_the_file_is_kept_even_if_the_link_count_says_one()
    {
        uint f1 = _st.Nodes[@"A\f1"];
        _fake.ByPath[@"X:\B\link"] = FakeMetadataSource.File(1000, Id(200)); // inconsistent answer: 1 link
        _batch.Add(FileAction.Added, @"B\link", Id(200));
        Apply();
        Assert.False(Deleted(f1)); // the disk still has the file at A\f1 with that id: not stale
        Assert.Equal(f1, _st.Resolve(@"A\f1"));
        Assert.NotEqual(NodeStore.None, _st.Resolve(@"B\link"));
        Assert.Contains(@"X:\A\f1", _fake.PathQueries);
    }

    [Theory]
    [InlineData(false)] // the old path sorts first: its node is reconciled to the new file before the move is seen
    [InlineData(true)]  // the new path sorts first
    public void A_file_moved_away_and_replaced_by_a_new_file_at_its_old_path_keeps_both(bool newSortsFirst)
    {
        // Log rotation / safe-save: the file moves to another directory and a new file takes its old name. The moved
        // file's FileId still maps to the node at the old path, which now holds (or is about to be updated to) the new
        // file: that node is not a stale location to move away, it is the new file's node.
        string from = newSortsFirst ? @"B\g" : @"A\f1";
        string to = newSortsFirst ? @"A\g" : @"B\f1";
        uint old = _st.Nodes[from];
        long size = S.Size[old];
        ulong id = Id(newSortsFirst ? 202u : 200u);
        _fake.ByPath[@"X:\" + from] = FakeMetadataSource.File(50, Id(500)); // the new file
        _fake.ByPath[@"X:\" + to] = FakeMetadataSource.File(size, id);
        _batch.Add(FileAction.Removed, from, id);
        _batch.Add(FileAction.Added, to, id);
        _batch.Add(FileAction.Added, from, Id(500));
        Apply();
        uint atFrom = _st.Resolve(from), atTo = _st.Resolve(to);
        Assert.NotEqual(NodeStore.None, atFrom);
        Assert.NotEqual(NodeStore.None, atTo);
        Assert.Equal(50, S.Size[atFrom]);
        Assert.Equal(size, S.Size[atTo]);
        foreach (uint n in new[] { atFrom, atTo })
        {
            Assert.True(S.IsCounted(n));
            Assert.False(S.GetFlags(n).Has(NodeFlags.HardLinkSecondary));
        }
        Assert.Equal(6050, S.GetTotalSize(NodeStore.RootNode));
        Assert.Equal(4u, S.Dirs.Files[NodeStore.RootDir]);
        Assert.Equal(atTo, S.Frn!.GetExact(id));
        Assert.Equal(atFrom, S.Frn.GetExact(Id(500)));
    }

    [Fact]
    public void A_graft_does_not_remove_a_node_whose_path_now_holds_another_file()
    {
        // A\f1 moved into the new folder B\N (only its rescan sees it there) and a new file took the name A\f1.
        uint f1 = _st.Nodes[@"A\f1"];
        _fake.ByPath[@"X:\A\f1"] = FakeMetadataSource.File(50, Id(500));
        _fake.ByPath[@"X:\B\N"] = FakeMetadataSource.Dir(Id(121));
        var engine = new FakeEngine(s =>
        {
            s.Frn = new FrnMap(1u << 12);
            uint m = StoreMutator.AddFile(s, NodeStore.RootDir, "moved.bin", FileAttr.Archive, 1000, 4096, 100);
            s.Frn.Set(Id(200), m);
        });
        var applier = new LiveUpdateApplier(S, _fake, new SubtreeRescanner(_ => engine));
        _batch.Add(FileAction.Added, @"B\N");
        _batch.Complete();
        Assert.True(applier.Apply(_batch));
        StoreSnapshot.AssertConsistent(S);
        Assert.False(Deleted(f1)); // A\f1 exists on disk: its node stays (its own event updates its values)
        Assert.Equal(f1, _st.Resolve(@"A\f1"));
        uint moved = _st.Resolve(@"B\N\moved.bin");
        Assert.True(S.IsCounted(moved));
        Assert.False(S.GetFlags(moved).Has(NodeFlags.HardLinkSecondary));
        Assert.Equal(moved, S.Frn!.GetExact(Id(200)));
    }

    [Fact]
    public void A_rescan_graft_whose_file_id_a_stale_node_claims_removes_the_stale_node()
    {
        uint f1 = _st.Nodes[@"A\f1"];
        _fake.ByPath.Remove(@"X:\A\f1"); // moved into the new folder B\N; only the rescan of B\N sees it
        _fake.ByPath[@"X:\B\N"] = FakeMetadataSource.Dir(Id(121));
        var engine = new FakeEngine(s =>
        {
            s.Frn = new FrnMap(1u << 12);
            uint m = StoreMutator.AddFile(s, NodeStore.RootDir, "moved.bin", FileAttr.Archive, 1000, 4096, 100);
            s.Frn.Set(Id(200), m);
        });
        var applier = new LiveUpdateApplier(S, _fake, new SubtreeRescanner(_ => engine));
        _batch.Add(FileAction.Added, @"B\N");
        _batch.Complete();
        Assert.True(applier.Apply(_batch));
        StoreSnapshot.AssertConsistent(S);
        Assert.Equal(1, engine.Runs);
        Assert.True(Deleted(f1));
        uint moved = _st.Resolve(@"B\N\moved.bin");
        Assert.NotEqual(NodeStore.None, moved);
        Assert.True(S.IsCounted(moved));
        Assert.False(S.GetFlags(moved).Has(NodeFlags.HardLinkSecondary));
        Assert.Equal(2000, Total("A"));
        Assert.Equal(4000, Total("B"));
        Assert.Equal(moved, S.Frn!.GetExact(Id(200)));
    }

    [Fact]
    public void A_cancelled_rescan_is_neither_started_nor_lost()
    {
        var engine = new FakeEngine(_ => { });
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var applier = new LiveUpdateApplier(S, _fake, new SubtreeRescanner(_ => engine)) { Cancellation = cts.Token };
        _fake.ByPath[@"X:\A\N"] = FakeMetadataSource.Dir(Id(122));
        _batch.Add(FileAction.Added, @"A\N");
        _batch.Complete();
        Assert.False(applier.Apply(_batch)); // the new folder is added, its rescan is skipped
        Assert.Equal(0, engine.Runs);
        Assert.Equal([@"A\N"], applier.TakeInterruptedRescans());
        Assert.Empty(applier.TakeInterruptedRescans());
        StoreSnapshot.AssertConsistent(S);
    }

    [Fact]
    public void A_scan_that_finishes_after_cancellation_is_never_grafted()
    {
        using var cts = new CancellationTokenSource();
        var engine = new FakeEngine(s =>
        {
            StoreMutator.AddFile(s, NodeStore.RootDir, "late.bin", FileAttr.Archive, 5, 4096, 1);
            cts.Cancel(); // dispose / device removal while the scan ran; this engine ignores the token
        });
        var applier = new LiveUpdateApplier(S, _fake, new SubtreeRescanner(_ => engine)) { Cancellation = cts.Token };
        _fake.ByPath[@"X:\A\N"] = FakeMetadataSource.Dir(Id(122));
        _batch.Add(FileAction.Added, @"A\N");
        _batch.Complete();
        long version = -1;
        applier.BatchApplied += (v, _) => version = v;
        Assert.False(applier.Apply(_batch));
        Assert.Equal(1, engine.Runs);
        Assert.Equal(NodeStore.None, _st.Resolve(@"A\N\late.bin"));
        Assert.Equal(version, S.Version); // nothing was written after the batch reported
        Assert.Equal([@"A\N"], applier.TakeInterruptedRescans());
    }

    [Fact]
    public void A_cancelled_merge_stops_between_complete_edits()
    {
        // B is rescanned into a temporary store without B\g but with 50 new files. The first copied file claims g's
        // FileId, so the editor asks the owner probe, which cancels: the merge must stop right after that edit.
        using var cts = new CancellationTokenSource();
        using var temp = new NodeStore(@"X:\B", 1u << 10) { EngineName = "Fake", Frn = new FrnMap(1u << 10) };
        temp.CreateRoot();
        temp.Lock.EnterWriteLock();
        try
        {
            for (int i = 0; i < 50; i++)
            {
                uint n = StoreMutator.AddFile(temp, NodeStore.RootDir, $"n{i}", FileAttr.Archive, 10, 4096, 1);
                temp.Frn.Set(Id(400 + (uint)i), n);
            }
            temp.Frn.Set(Id(202), temp.GetChildrenOfNode(NodeStore.RootNode)[0]);
        }
        finally { temp.Lock.ExitWriteLock(); }
        var ed = new DiskLens.Live.Apply.StoreEditor(S, new DiskLens.Live.Apply.WriteScope(S, new LiveCounters(), new LiveOptions()))
        {
            ProbeOwner = (_, _) =>
            {
                cts.Cancel();
                return DiskLens.Live.Apply.OwnerLocation.Holds;
            },
        };
        bool merged;
        ed.Scope.Enter();
        try { merged = SubtreeRescanner.Merge(ed, _st.Nodes["B"], temp, cts.Token); }
        finally { ed.Scope.Exit(); }
        Assert.False(merged);
        Assert.True(cts.IsCancellationRequested);
        int added = 0;
        for (int i = 0; i < 50; i++)
            if (_st.Resolve($@"B\n{i}") != NodeStore.None) added++;
        Assert.Equal(1, added); // the edit in progress completed, nothing after it
        Assert.Equal(_st.Nodes[@"B\g"], _st.Resolve(@"B\g")); // the "gone" pass never ran
        StoreSnapshot.AssertConsistent(S);
    }
}
