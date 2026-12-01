using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Live.Apply;
using DiskLens.Live.Metadata;
using DiskLens.Live.Notify;
using DiskLens.Live.Usn;
using R = DiskLens.Live.Usn.UsnReason;

namespace DiskLens.Live.Tests;

/// <summary>
/// Hard links under live updates (synthetic store, fake disk): a value change reaches every link of the file, not only
/// the link an event names; and the counted (primary) link always follows the engines' rule (Core
/// <see cref="HardLinkOrder"/>: smallest parent record number, then ordinal name), as a fresh scan of the same disk would.
/// Folder records: root 5, A 100, B 101, C 102, D 103.
/// </summary>
public sealed class HardLinkLiveTests : IDisposable
{
    private const uint File = 700;

    private readonly SynthStore _st = new();
    private readonly FakeMetadataSource _fake = new();
    private readonly LiveUpdateApplier _applier;
    private readonly PathChangeBatch _batch = new();

    public HardLinkLiveTests()
    {
        _st.Dir("A", 100);
        _st.Dir("B", 101);
        _st.Dir("C", 102);
        _st.Dir("D", 103);
        _st.Complete();
        _applier = new LiveUpdateApplier(_st.S, _fake);
        _fake.ByPath["X:"] = FakeMetadataSource.Dir();
        foreach (string d in new[] { "A", "B", "C", "D" }) _fake.ByPath[@"X:\" + d] = FakeMetadataSource.Dir();
    }

    public void Dispose() => _st.Dispose();

    private NodeStore S => _st.S;

    private static ulong Id(uint record) => SynthStore.Frn(record);

    private static ulong Key => Id(File) & FrnMap.RecordMask;

    private long Total(string rel) => S.GetTotalSize(_st.Resolve(rel));

    private void Apply()
    {
        _batch.Complete();
        _applier.Apply(_batch);
        _batch.Clear();
        StoreSnapshot.AssertConsistent(S);
    }

    /// <summary>A link of the test file in the store (the first one owns the FRN map entry) and on the fake disk.</summary>
    private uint Link(string rel, long size, ushort links, bool secondary, uint? groupOwner = null)
    {
        uint n = _st.File(rel, File, size, links: links, secondary: secondary);
        if (groupOwner is uint owner) S.HardLinks.Add(Key, owner, n);
        _fake.ByPath[@"X:\" + rel] = FakeMetadataSource.File(size, Id(File), links);
        return n;
    }

    private void OnDisk(long size, ushort links, params string[] rels)
    {
        foreach (string rel in rels) _fake.ByPath[@"X:\" + rel] = FakeMetadataSource.File(size, Id(File), links);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // a path answer without a FileId: the links are found through the node's hard-link group
    public void Writing_through_the_uncounted_link_updates_the_counted_one(bool withFileId)
    {
        uint a = Link(@"A\f", 4000, 2, secondary: false);
        uint b = Link(@"B\f", 4000, 2, secondary: true, groupOwner: a);
        Assert.Equal(4000, Total(""));
        var m = FakeMetadataSource.File(9000, withFileId ? Id(File) : 0, links: 2, mtime: 5000);
        _fake.ByPath[@"X:\A\f"] = m;
        _fake.ByPath[@"X:\B\f"] = m;
        _batch.Add(FileAction.Modified, @"B\f"); // a directory watcher reports the change only where it was written
        Apply();
        Assert.Equal(9000, S.Size[a]);
        Assert.Equal(9000, S.Size[b]);
        Assert.Equal(5000, S.MTime[a]);
        Assert.Equal(9000, Total("A"));
        Assert.Equal(0, Total("B"));
        Assert.Equal(9000, Total(""));
        Assert.Equal(5000, S.Dirs.LatestMTime[S.DirIdOf[_st.Resolve("A")]]);
    }

    [Fact]
    public void A_rescan_of_the_folder_with_the_uncounted_link_updates_the_counted_one()
    {
        uint a = Link(@"A\f", 4000, 2, secondary: false);
        uint b = Link(@"B\f", 4000, 2, secondary: true, groupOwner: a);
        using var temp = new NodeStore(@"X:\B", 1u << 12) { EngineName = "Fake" };
        temp.CreateRoot();
        temp.Frn = new FrnMap(1u << 12);
        uint t = StoreMutator.AddFile(temp, NodeStore.RootDir, "f", FileAttr.Archive, 9000, 12288, 5000, linkCount: 2);
        temp.Frn.Set(Id(File), t);

        uint dirB = _st.Resolve("B");
        var ed = new StoreEditor(S, new WriteScope(S, new LiveCounters(), new LiveOptions()));
        ed.Scope.Enter();
        try { Assert.True(SubtreeRescanner.Merge(ed, dirB, temp)); }
        finally { ed.Scope.Exit(); }

        Assert.Equal(9000, S.Size[a]);
        Assert.Equal(9000, S.Size[b]);
        Assert.Equal(9000, Total("A"));
        Assert.Equal(0, Total("B"));
        StoreSnapshot.AssertConsistent(S);
    }

    [Fact]
    public void A_new_link_in_a_folder_with_a_smaller_record_becomes_the_counted_link()
    {
        uint b = Link(@"B\f", 4000, 1, secondary: false);
        OnDisk(4000, 2, @"A\f", @"B\f");
        _batch.Add(FileAction.Added, @"A\f", Id(File));
        Apply();
        uint a = _st.Resolve(@"A\f");
        Assert.NotEqual(NodeStore.None, a);
        Assert.True(S.IsCounted(a));
        Assert.False(S.IsCounted(b));
        Assert.True(S.GetFlags(b).Has(NodeFlags.HardLinkSecondary));
        Assert.Equal(4000, Total("A"));
        Assert.Equal(0, Total("B"));
        Assert.Equal(4000, Total(""));
    }

    [Fact]
    public void Removing_the_counted_link_promotes_the_link_the_rule_picks_not_the_first_in_index_order()
    {
        // Index order A, D, C, B: the first survivor is D; the rule picks B (record 101).
        uint a = Link(@"A\f", 4000, 4, secondary: false);
        uint d = Link(@"D\f", 4000, 4, secondary: true, groupOwner: a);
        uint c = Link(@"C\f", 4000, 4, secondary: true, groupOwner: a);
        uint b = Link(@"B\f", 4000, 4, secondary: true, groupOwner: a);
        _fake.ByPath.Remove(@"X:\A\f");
        OnDisk(4000, 3, @"B\f", @"C\f", @"D\f");
        _batch.Add(FileAction.Removed, @"A\f");
        Apply();
        Assert.True(S.GetFlags(a).Has(NodeFlags.Deleted));
        Assert.True(S.IsCounted(b));
        Assert.False(S.IsCounted(c));
        Assert.False(S.IsCounted(d));
        Assert.Equal(4000, Total("B"));
        Assert.Equal(0, Total("C") + Total("D"));
        Assert.Equal(b, S.Frn!.Get(Id(File))); // the FRN map follows the primary
    }

    [Fact]
    public void Renaming_the_counted_link_past_another_one_in_its_folder_moves_the_count()
    {
        uint first = Link(@"A\b", 4000, 2, secondary: false);
        uint second = Link(@"A\c", 4000, 2, secondary: true, groupOwner: first);
        _fake.ByPath.Remove(@"X:\A\b");
        OnDisk(4000, 2, @"A\c", @"A\d");
        _batch.Add(FileAction.RenamedOldName, @"A\b");
        _batch.Add(FileAction.RenamedNewName, @"A\d");
        Apply();
        Assert.Equal(first, _st.Resolve(@"A\d"));
        Assert.True(S.IsCounted(second)); // "c" < "d" (ordinal)
        Assert.False(S.IsCounted(first));
        Assert.Equal(4000, Total("A"));
    }

    [Fact]
    public void A_usn_move_of_the_uncounted_link_into_a_folder_with_a_smaller_record_moves_the_count()
    {
        _applier.RegisterDirectoryFrns();
        uint h1 = Link(@"B\h1", 4000, 2, secondary: false);
        uint h2 = Link(@"C\h2", 4000, 2, secondary: true, groupOwner: h1);
        _fake.ById[Id(File)] = FakeMetadataSource.File(4000, Id(File), links: 2);
        var feed = new UsnFeed();
        var batch = new UsnChangeBatch();
        feed.Add(batch, Id(File), Id(102), R.RenameOldName, "h2");
        feed.Add(batch, Id(File), Id(100), R.RenameNewName | R.Close, "h2");
        Assert.True(_applier.Apply(batch));
        StoreSnapshot.AssertConsistent(S);
        Assert.Equal(h2, _st.Resolve(@"A\h2"));
        Assert.True(S.IsCounted(h2)); // A (100) < B (101)
        Assert.False(S.IsCounted(h1));
        Assert.Equal(4000, Total("A"));
        Assert.Equal(0, Total("B"));
        Assert.Equal(4000, S.Size[h1]);
        Assert.Equal(4000, S.Size[h2]);
    }

    [Fact]
    public void A_usn_rename_of_a_hard_link_without_a_value_change_keeps_the_file_values()
    {
        // A rename carries no value reason: the file is not re-queried, and its values must stay (not become zero).
        _applier.RegisterDirectoryFrns();
        uint h1 = Link(@"A\h1", 4000, 2, secondary: false);
        uint h2 = Link(@"B\h2", 4000, 2, secondary: true, groupOwner: h1);
        long mtime = S.MTime[h1];
        var feed = new UsnFeed();
        var batch = new UsnChangeBatch();
        feed.Add(batch, Id(File), Id(100), R.RenameOldName, "h1");
        feed.Add(batch, Id(File), Id(100), R.RenameNewName | R.Close, "h1-renamed");
        Assert.True(_applier.Apply(batch));
        StoreSnapshot.AssertConsistent(S);
        Assert.Equal(h1, _st.Resolve(@"A\h1-renamed"));
        Assert.Equal(4000, S.Size[h1]);
        Assert.Equal(4000, S.Size[h2]);
        Assert.Equal(mtime, S.MTime[h1]);
        Assert.Equal(FileAttr.Archive, S.Attr[h1]);
        Assert.Equal(4000, Total("A"));
        Assert.True(S.IsCounted(h1));
    }
}
