using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Live.Metadata;
using DiskLens.Live.Usn;
using static DiskLens.Live.Tests.SynthStore;
using R = DiskLens.Live.Usn.UsnReason;

namespace DiskLens.Live.Tests;

/// <summary>USN coalescing + application semantics on a synthetic store (no disk, no elevation).</summary>
public sealed class UsnApplyTests : IDisposable
{
    private static readonly ulong A = Frn(100), B = Frn(101), C = Frn(102), Outside = Frn(9999);

    private readonly SynthStore _st = new();
    private readonly FakeMetadataSource _fake = new();
    private readonly FakeEngine _engine;
    private readonly LiveUpdateApplier _applier;
    private readonly UsnFeed _feed = new();
    private readonly UsnChangeBatch _batch = new();
    private readonly HashSet<ulong> _hot = new();

    public UsnApplyTests()
    {
        _st.Dir("A", 100);
        _st.Dir("B", 101);
        _st.Dir("C", 102);
        _st.File(@"A\f1", 200, 1000);
        _st.File(@"A\f2", 201, 2000);
        _st.File(@"B\g", 202, 3000);
        _st.Complete();
        _engine = new FakeEngine(s =>
        {
            StoreMutator.AddFile(s, NodeStore.RootDir, "d1.bin", FileAttr.Archive, 10, 4096, 300);
            StoreMutator.AddFile(s, NodeStore.RootDir, "d2.bin", FileAttr.Archive, 20, 4096, 301);
            uint sub = StoreMutator.AddDirectory(s, NodeStore.RootDir, "sub", FileAttr.Directory, 0);
            StoreMutator.AddFile(s, s.DirIdOf[sub], "s.txt", FileAttr.Archive, 5, 4096, 302);
        });
        _applier = new LiveUpdateApplier(_st.S, _fake, new SubtreeRescanner(_ => _engine));
        _applier.RegisterDirectoryFrns();
        _fake.LockProbe = _st.S;
        _fake.ByPath["X:"] = FakeMetadataSource.Dir(); // the store root exists
    }

    public void Dispose() => _st.Dispose();

    private NodeStore S => _st.S;
    private long Total(string rel) => S.GetTotalSize(_st.Resolve(rel));

    private void Apply()
    {
        Assert.True(_applier.Apply(_batch, _hot)); // complete (not cancelled)
        _batch.Clear();
        StoreSnapshot.AssertConsistent(S);
    }

    private bool Deleted(uint node) => S.GetFlags(node).Has(NodeFlags.Deleted);

    [Fact]
    public void Create_then_delete_in_one_batch_cancels_without_queries()
    {
        _feed.Add(_batch, Frn(300), A, R.FileCreate, "tmp");
        _feed.Add(_batch, Frn(300), A, R.FileCreate | R.DataExtend, "tmp");
        _feed.Add(_batch, Frn(300), A, R.FileCreate | R.DataExtend | R.FileDelete | R.Close, "tmp");
        Assert.True(_batch.Changes[0].CreatedAndDeleted);
        long version = S.Version;
        Apply();
        Assert.Empty(_fake.IdQueries);
        Assert.Equal(NodeStore.None, _st.Resolve(@"A\tmp"));
        Assert.Equal(version, S.Version); // nothing changed, nothing published
    }

    [Fact]
    public void Create_of_a_known_frn_is_an_upsert()
    {
        uint f1 = _st.Nodes[@"A\f1"];
        uint nodes = S.NodeCount;
        _fake.ById[Frn(200)] = FakeMetadataSource.File(5555);
        _feed.Add(_batch, Frn(200), A, R.FileCreate | R.DataExtend | R.Close, "f1");
        Apply();
        Assert.Equal(nodes, S.NodeCount);
        Assert.Equal(5555, S.Size[f1]);
        Assert.Equal(5555 + 2000, Total("A"));
    }

    [Fact]
    public void Reused_record_with_new_sequence_replaces_the_stale_node()
    {
        uint oldF2 = _st.Nodes[@"A\f2"];
        _fake.ById[Frn(201, seq: 2)] = FakeMetadataSource.File(42);
        _feed.Add(_batch, Frn(201, seq: 2), A, R.FileCreate | R.Close, "f2");
        Apply();
        Assert.True(S.GetFlags(oldF2).Has(NodeFlags.Deleted));
        uint now = _st.Resolve(@"A\f2");
        Assert.NotEqual(oldF2, now);
        Assert.Equal(42, S.Size[now]);
        Assert.Equal(1000 + 42, Total("A"));
    }

    [Fact]
    public void Rename_chain_collapses_and_keeps_the_node()
    {
        uint f1 = _st.Nodes[@"A\f1"];
        _feed.Add(_batch, Frn(200), A, R.RenameOldName, "f1");
        _feed.Add(_batch, Frn(200), B, R.RenameNewName, "x");
        _feed.Add(_batch, Frn(200), B, R.RenameOldName, "x");
        _feed.Add(_batch, Frn(200), C, R.RenameNewName, "y.MP4");
        _feed.Add(_batch, Frn(200), C, R.RenameNewName | R.Close, "y.MP4");
        var step = Assert.Single(_batch.Changes[0].Renames!);
        Assert.Equal((A, "f1", C, "y.MP4"), (step.OldParentFrn, step.OldName, step.NewParentFrn, step.NewName));
        Apply();
        Assert.Equal(f1, _st.Resolve(@"C\y.MP4"));
        Assert.Equal("mp4", S.Extensions.GetName(S.ExtId[f1]));
        Assert.Equal(2000, Total("A"));
        Assert.Equal(1000, Total("C"));
        Assert.Empty(_fake.IdQueries); // a pure rename needs no re-query
    }

    [Fact]
    public void Move_out_of_the_root_deletes_and_move_in_adds()
    {
        uint g = _st.Nodes[@"B\g"];
        _feed.Add(_batch, Frn(202), B, R.RenameOldName, "g");
        _feed.Add(_batch, Frn(202), Outside, R.RenameNewName | R.Close, "g");

        _fake.ById[Frn(400)] = FakeMetadataSource.File(7000);
        _feed.Add(_batch, Frn(400), Outside, R.RenameOldName, "q");
        _feed.Add(_batch, Frn(400), A, R.RenameNewName | R.Close, "q");

        _fake.ById[Frn(500)] = FakeMetadataSource.Dir();
        _feed.Add(_batch, Frn(500), Outside, R.RenameOldName, "D", FileAttr.Directory);
        _feed.Add(_batch, Frn(500), C, R.RenameNewName | R.Close, "D", FileAttr.Directory);
        Apply();

        Assert.True(S.GetFlags(g).Has(NodeFlags.Deleted));
        Assert.Equal(0, Total("B"));
        Assert.Equal(7000, S.Size[_st.Resolve(@"A\q")]);
        // A directory moved in from outside is rescanned (its content has no records of its own).
        Assert.Equal(1, _engine.Runs);
        Assert.Equal(35, Total(@"C\D"));
        Assert.Equal(3u, S.Dirs.Files[S.DirIdOf[_st.Resolve(@"C\D")]]);
        Assert.NotEqual(NodeStore.None, _st.Resolve(@"C\D\sub\s.txt"));
        Assert.Equal(_st.Resolve(@"C\D"), S.Frn!.Get(Frn(500)));
    }

    [Fact]
    public void Parent_created_in_the_same_batch_is_applied_first()
    {
        _fake.ById[Frn(601)] = FakeMetadataSource.File(11);
        _fake.ById[Frn(600)] = FakeMetadataSource.Dir();
        _feed.Add(_batch, Frn(601), Frn(600), R.FileCreate, "c.txt"); // child listed first
        _feed.Add(_batch, Frn(600), A, R.FileCreate | R.Close, "newdir", FileAttr.Directory);
        _feed.Add(_batch, Frn(601), Frn(600), R.FileCreate | R.DataExtend | R.Close, "c.txt");
        Apply();
        Assert.Equal(11, S.Size[_st.Resolve(@"A\newdir\c.txt")]);
        Assert.Equal(0, _engine.Runs); // a freshly created directory starts empty: no rescan
    }

    [Fact]
    public void Removing_the_primary_hard_link_promotes_the_other_link()
    {
        uint h1 = _st.File(@"A\h1", 700, 4000, links: 2);
        uint h2 = _st.File(@"B\h2", 700, 4000, links: 2, secondary: true);
        S.HardLinks.Add(Frn(700) & FrnMap.RecordMask, h1, h2);
        StoreSnapshot.AssertConsistent(S);
        Assert.Equal(3000, Total("B"));

        _fake.ById[Frn(700)] = FakeMetadataSource.File(4000, links: 1);
        // X:\A\h1 is not in ByPath: the path query says the link is gone.
        _feed.Add(_batch, Frn(700), A, R.HardLinkChange, "h1");
        _feed.Add(_batch, Frn(700), A, R.HardLinkChange | R.Close, "h1");
        Apply();

        Assert.True(S.GetFlags(h1).Has(NodeFlags.Deleted));
        Assert.False(S.GetFlags(h2).Has(NodeFlags.HardLinkSecondary));
        Assert.Equal(3000 + 4000, Total("B"));
        Assert.Equal(1000 + 2000, Total("A"));
        Assert.Equal(h2, S.Frn!.Get(Frn(700)));
        Assert.Equal((ushort)1, S.LinkCount[h2]);
        Assert.Equal(0, _fake.QueriesUnderLock); // link locations are checked on disk before the write lock
    }

    [Fact]
    public void Link_then_unlink_moves_a_single_link_file()
    {
        // CreateHardLink(C\f1-new) + DeleteFile(A\f1): only HARD_LINK_CHANGE records, no RENAME, link count 1 again.
        _fake.ById[Frn(200)] = FakeMetadataSource.File(1000, links: 1);
        _fake.ByPath[@"X:\C\f1-new"] = FakeMetadataSource.File(1000, id: Frn(200));
        _feed.Add(_batch, Frn(200), C, R.HardLinkChange, "f1-new");
        _feed.Add(_batch, Frn(200), A, R.HardLinkChange, "f1");
        _feed.Add(_batch, Frn(200), A, R.HardLinkChange | R.Close, "f1");
        Apply();
        uint moved = _st.Resolve(@"C\f1-new");
        Assert.NotEqual(NodeStore.None, moved);
        Assert.Equal(NodeStore.None, _st.Resolve(@"A\f1"));
        Assert.Equal(1000, Total("C"));
        Assert.Equal(2000, Total("A"));
        Assert.False(S.GetFlags(moved).Has(NodeFlags.HardLinkSecondary));
        Assert.Equal(moved, S.Frn!.Get(Frn(200)));
        Assert.Equal(0, _fake.QueriesUnderLock);
    }

    [Fact]
    public void File_created_and_linked_in_one_batch_keeps_both_links()
    {
        ulong id = Frn(710);
        _fake.ById[id] = FakeMetadataSource.File(500, links: 2);
        _fake.ByPath[@"X:\A\orig"] = FakeMetadataSource.File(500, id: id, links: 2);
        _fake.ByPath[@"X:\B\link"] = FakeMetadataSource.File(500, id: id, links: 2);
        _feed.Add(_batch, id, A, R.FileCreate, "orig");
        _feed.Add(_batch, id, A, R.FileCreate | R.DataExtend, "orig");
        _feed.Add(_batch, id, B, R.FileCreate | R.DataExtend | R.HardLinkChange, "link");
        _feed.Add(_batch, id, B, R.FileCreate | R.DataExtend | R.HardLinkChange | R.Close, "link");
        Apply();
        uint orig = _st.Resolve(@"A\orig"), link = _st.Resolve(@"B\link");
        Assert.NotEqual(NodeStore.None, orig);
        Assert.NotEqual(NodeStore.None, link);
        Assert.Equal(3000 + 3000 + 500, Total("A") + Total("B")); // counted once
        Assert.Equal((ushort)2, S.LinkCount[orig]);
        Assert.Equal((ushort)2, S.LinkCount[link]);
    }

    [Fact]
    public void Deleting_a_directory_promotes_a_link_outside_it()
    {
        uint h1 = _st.File(@"A\h1", 700, 4000, links: 2);
        uint h2 = _st.File(@"B\h2", 700, 4000, links: 2, secondary: true);
        S.HardLinks.Add(Frn(700) & FrnMap.RecordMask, h1, h2);
        _feed.Add(_batch, A, Frn(RootRecord), R.FileDelete | R.Close, "A", FileAttr.Directory);
        Apply();
        Assert.True(Deleted(h1));
        Assert.False(S.GetFlags(h2).Has(NodeFlags.HardLinkSecondary));
        Assert.Equal(3000 + 4000, Total("B"));
        Assert.Equal(h2, S.Frn!.Get(Frn(700)));
        Assert.False(S.HardLinks.TryGetLinks(Frn(700) & FrnMap.RecordMask, out _));
    }

    [Fact]
    public void Unmapped_nodes_are_deleted_and_renamed_by_parent_and_name()
    {
        // Nodes grafted by a reference rescan carry no FRN mapping.
        uint gone = _st.File(@"A\grafted.txt", 300, 111, mapFrn: false);
        uint kept = _st.File(@"A\replaced.txt", 301, 222, mapFrn: false);
        uint dir = _st.Dir(@"B\gd", 302, mapFrn: false);
        uint inner = _st.File(@"B\gd\inner.txt", 303, 333, mapFrn: false);
        _fake.ByPath[@"X:\A\replaced.txt"] = FakeMetadataSource.File(222); // the name was taken by another file
        _fake.ById[Frn(302)] = FakeMetadataSource.Dir();
        _feed.Add(_batch, Frn(300), A, R.FileDelete | R.Close, "grafted.txt");
        _feed.Add(_batch, Frn(301), A, R.FileDelete | R.Close, "replaced.txt");
        _feed.Add(_batch, Frn(302), B, R.RenameOldName, "gd", FileAttr.Directory);
        _feed.Add(_batch, Frn(302), C, R.RenameNewName | R.Close, "gd2", FileAttr.Directory);
        Apply();
        Assert.True(Deleted(gone));
        Assert.False(Deleted(kept));
        Assert.Equal(dir, _st.Resolve(@"C\gd2"));        // adopted, moved with its subtree
        Assert.Equal(inner, _st.Resolve(@"C\gd2\inner.txt"));
        Assert.Equal(NodeStore.None, _st.Resolve(@"B\gd"));
        Assert.Equal(0, _engine.Runs);                    // no duplicate + rescan
        Assert.Equal(dir, S.Frn!.Get(Frn(302)));
        Assert.Equal(333, Total("C"));
        Assert.Equal(0, _fake.QueriesUnderLock);
    }

    [Fact]
    public void Replayed_delete_of_a_previous_record_owner_keeps_the_new_files_links()
    {
        // Record 720 now belongs to a hard-linked file of sequence 2 (seen by the scan); the journal replay
        // (the MFT engine starts before the scan) still carries the delete of the sequence-1 file.
        uint h1 = _st.File(@"A\h1", 720, 4000, links: 2);
        uint h2 = _st.File(@"B\h2", 720, 4000, links: 2, secondary: true);
        S.Frn!.Set(Frn(720, seq: 2), h1);
        S.HardLinks.Add(Frn(720) & FrnMap.RecordMask, h1, h2);
        _feed.Add(_batch, Frn(720, seq: 1), A, R.FileDelete | R.Close, "old-name");
        Apply();
        Assert.False(Deleted(h1));
        Assert.False(Deleted(h2));
        Assert.Equal(h1, S.Frn.Get(Frn(720, seq: 2)));
        Assert.Equal(3000 + 4000, Total("A"));
    }

    [Fact]
    public void A_renamed_store_root_stops_path_based_application()
    {
        uint gone = _st.File(@"A\grafted.txt", 300, 111, mapFrn: false);
        _fake.ByPath.Remove("X:"); // the scanned folder is no longer at X:\ — every path query says "not found"
        _feed.Add(_batch, Frn(RootRecord), Frn(4), R.RenameOldName, "X", FileAttr.Directory);
        _feed.Add(_batch, Frn(RootRecord), Frn(4), R.RenameNewName | R.Close, "Y", FileAttr.Directory);
        _feed.Add(_batch, Frn(300), A, R.FileDelete | R.Close, "grafted.txt");
        long version = S.Version;
        Assert.False(_applier.Apply(_batch, _hot));
        Assert.True(_applier.RootLost);
        Assert.False(Deleted(gone));
        Assert.Equal(version, S.Version);
        _batch.Clear();
    }

    [Fact]
    public void Cancelled_rescans_report_an_incomplete_batch()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        _applier.Cancellation = cts.Token;
        _fake.ById[Frn(500)] = FakeMetadataSource.Dir();
        _feed.Add(_batch, Frn(500), Outside, R.RenameOldName, "D", FileAttr.Directory);
        _feed.Add(_batch, Frn(500), C, R.RenameNewName | R.Close, "D", FileAttr.Directory);
        Assert.False(_applier.Apply(_batch, _hot)); // the watcher keeps its journal position: replayed after Reopen
        Assert.Equal(0, _engine.Runs);
        _batch.Clear();
    }

    [Fact]
    public void Renaming_a_secondary_link_is_resolved_by_parent_and_name()
    {
        uint h1 = _st.File(@"A\h1", 700, 4000, links: 2);
        uint h2 = _st.File(@"B\h2", 700, 4000, links: 2, secondary: true);
        S.HardLinks.Add(Frn(700) & FrnMap.RecordMask, h1, h2);
        _fake.ById[Frn(700)] = FakeMetadataSource.File(4000, links: 2);
        _feed.Add(_batch, Frn(700), B, R.RenameOldName, "h2");
        _feed.Add(_batch, Frn(700), C, R.RenameNewName | R.Close, "h2-renamed");
        Apply();
        Assert.Equal(h2, _st.Resolve(@"C\h2-renamed"));
        Assert.Equal(h1, _st.Resolve(@"A\h1")); // the primary did not move
        Assert.True(S.GetFlags(h2).Has(NodeFlags.HardLinkSecondary));
        Assert.Equal(0, Total("C"));
    }

    [Fact]
    public void Open_hot_files_are_polled_until_close()
    {
        uint f1 = _st.Nodes[@"A\f1"];
        _fake.ById[Frn(200)] = FakeMetadataSource.File(1500);
        _feed.Add(_batch, Frn(200), A, R.DataExtend, "f1"); // no CLOSE: NTFS will not repeat DATA_EXTEND
        Apply();
        Assert.Contains(Frn(200), _hot);
        Assert.Equal(1500, S.Size[f1]);

        _fake.ById[Frn(200)] = FakeMetadataSource.File(9000);
        _applier.PollOpenHot(_hot);
        Assert.Equal(9000, S.Size[f1]);
        StoreSnapshot.AssertConsistent(S);

        _fake.ById[Frn(200)] = FakeMetadataSource.File(9100);
        _feed.Add(_batch, Frn(200), A, R.DataExtend | R.Close, "f1");
        Apply();
        Assert.DoesNotContain(Frn(200), _hot);
        Assert.Equal(9100, S.Size[f1]);
    }

    [Fact]
    public void Deleting_a_directory_removes_the_subtree()
    {
        _feed.Add(_batch, Frn(201), A, R.FileDelete | R.Close, "f2");
        _feed.Add(_batch, Frn(200), A, R.FileDelete | R.Close, "f1");
        _feed.Add(_batch, A, Frn(RootRecord), R.FileDelete | R.Close, "A", FileAttr.Directory);
        Apply();
        Assert.Equal(NodeStore.None, _st.Resolve("A"));
        Assert.Equal(3000, S.Dirs.TotSize[NodeStore.RootDir]);
        Assert.Equal(1u, S.Dirs.Files[NodeStore.RootDir]);
        Assert.Equal(2u, S.Dirs.Dirs[NodeStore.RootDir]);
    }

    [Fact]
    public void Records_outside_the_store_are_ignored_without_queries()
    {
        _feed.Add(_batch, Frn(800), Outside, R.FileCreate | R.DataExtend | R.Close, "noise.tmp");
        _feed.Add(_batch, Frn(801), Frn(800), R.FileCreate | R.Close, "deeper.tmp");
        Apply();
        Assert.Empty(_fake.IdQueries);
    }

    [Fact]
    public void Dehydrated_placeholders_are_queried_by_path_never_opened()
    {
        uint attr = FileAttr.Archive | FileAttr.RecallOnDataAccess | FileAttr.ReparsePoint;
        _fake.ById[Frn(900)] = new FileMetadata { Status = MetadataStatus.Skipped };
        _fake.ByPath[@"X:\A\cloud.docx"] = new FileMetadata
        {
            Status = MetadataStatus.Ok, Size = 5_000_000, Alloc = 0, Attributes = attr, LinkCount = 1,
            Flags = MetadataFlags.FromAttributes(attr, 0, false),
        };
        _feed.Add(_batch, Frn(900), A, R.FileCreate | R.Close, "cloud.docx", attr);
        Apply();
        uint n = _st.Resolve(@"A\cloud.docx");
        Assert.Equal(5_000_000, S.Size[n]);
        Assert.Equal(0, S.Alloc[n]);
        Assert.True(S.GetFlags(n).Has(NodeFlags.CloudPlaceholder));
        Assert.Contains(@"X:\A\cloud.docx", _fake.PathQueries);
    }

    [Fact]
    public void Batch_events_report_affected_directories_and_bump_the_version()
    {
        long before = S.Version;
        (long Version, IReadOnlyCollection<uint> Dirs)? seen = null;
        _applier.BatchApplied += (v, d) => seen = (v, d);
        _fake.ById[Frn(201)] = FakeMetadataSource.File(1);
        _feed.Add(_batch, Frn(201), A, R.DataTruncation | R.Close, "f2");
        Apply();
        Assert.NotNull(seen);
        Assert.True(seen.Value.Version > before);
        Assert.Contains(S.DirIdOf[_st.Resolve("A")], seen.Value.Dirs);
    }
}
