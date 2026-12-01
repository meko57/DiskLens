using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Live.Metadata;

namespace DiskLens.Live.Tests;

public class NativeMetadataSourceTests
{
    [Fact]
    public void Path_and_file_id_queries_return_current_values()
    {
        using var t = new TempTree("meta");
        string f = t.File("a.bin", 10_000);
        var vol = VolumeInspector.Inspect(t.Root);
        using var src = new NativeFileMetadataSource(t.Root, vol.ClusterSize, vol.IsNtfs, AllocationPolicy.ClusterRounded, wantFileIds: true);

        Assert.Equal(MetadataStatus.Ok, src.TryQuery(f, out var m));
        Assert.False(m.IsDirectory);
        Assert.Equal(10_000, m.Size);
        Assert.Equal(MetadataFlags.RoundUp(10_000, vol.ClusterSize), m.Alloc);
        Assert.Equal(System.IO.File.GetLastWriteTimeUtc(f).ToFileTimeUtc(), m.MTime);
        Assert.Equal((ushort)1, m.LinkCount);

        Assert.Equal(MetadataStatus.Ok, src.TryQuery(t.Root, out var dir));
        Assert.True(dir.IsDirectory);
        Assert.Equal(0, dir.Size);
        Assert.True(dir.Flags.Has(NodeFlags.IsDir));

        if (vol.IsNtfs)
        {
            Assert.NotEqual(0UL, m.FileId);
            System.IO.File.AppendAllText(f, "more");
            var st = src.TryQuery(m.FileId, 0, out var byId);
            Assert.True(st == MetadataStatus.Ok, $"by-id query: {st}, error {src.LastError}, id 0x{m.FileId:X16}");
            Assert.Equal(10_004, byId.Size);
            Assert.Equal(m.FileId, byId.FileId);

            Assert.NotEqual(0, TestNative.CreateHardLink(t.P("b.bin"), f, 0));
            Assert.Equal(MetadataStatus.Ok, src.TryQuery(f, out var linked));
            Assert.Equal((ushort)2, linked.LinkCount);

            // A dehydrated placeholder hint is never opened.
            Assert.Equal(MetadataStatus.Skipped, src.TryQuery(m.FileId, FileAttr.Archive | FileAttr.RecallOnDataAccess, out _));

            System.IO.File.Delete(t.P("b.bin"));
            System.IO.File.Delete(f);
            Assert.Equal(MetadataStatus.NotFound, src.TryQuery(m.FileId, 0, out _));
        }
        else System.IO.File.Delete(f);
        Assert.Equal(MetadataStatus.NotFound, src.TryQuery(f, out _));
    }

    [Fact]
    public void Reported_policy_treats_small_ntfs_files_as_resident()
    {
        using var t = new TempTree("meta-resident");
        var vol = VolumeInspector.Inspect(t.Root);
        if (!vol.IsNtfs) return;
        string small = t.File("small.txt", 100);
        string large = t.File("large.bin", 10_000);
        using var src = new NativeFileMetadataSource(t.Root, vol.ClusterSize, vol.IsNtfs, AllocationPolicy.Reported);
        Assert.Equal(MetadataStatus.Ok, src.TryQuery(small, out var s));
        Assert.Equal(0, s.Alloc);
        Assert.Equal(MetadataStatus.Ok, src.TryQuery(large, out var l));
        Assert.Equal(MetadataFlags.RoundUp(10_000, vol.ClusterSize), l.Alloc);
    }

    [Fact]
    public void Released_handles_fail_fast_until_reacquired()
    {
        using var t = new TempTree("meta-release");
        string f = t.File("a.bin", 10);
        var vol = VolumeInspector.Inspect(t.Root);
        using var src = new NativeFileMetadataSource(t.Root, vol.ClusterSize, vol.IsNtfs, wantFileIds: true);
        Assert.Equal(MetadataStatus.Ok, src.TryQuery(f, out var m));
        src.ReleaseHandles();
        Assert.Equal(MetadataStatus.Error, src.TryQuery(f, out _));
        Assert.Equal(MetadataStatus.Error, src.TryQuery(m.FileId, 0, out _));
        src.ReacquireHandles();
        Assert.Equal(MetadataStatus.Ok, src.TryQuery(f, out _));
    }
}

public class SubtreeRescannerTests
{
    [Fact]
    public void Merge_rescan_matches_a_fresh_scan_and_keeps_unchanged_node_ids()
    {
        using var t = new TempTree("rescan");
        t.File(@"a\1.txt", 100);
        t.File(@"a\b\2.txt", 200);
        t.File(@"c\3.txt", 300);
        t.File("root.txt", 50);
        t.Dir(@"c\emptydir");
        using var store = StoreSnapshot.FreshScan(t.Root);
        var r = new PathResolver(store);
        uint a = r.ResolveRelative(NodeStore.RootNode, "a");
        uint two = r.ResolveRelative(NodeStore.RootNode, @"a\b\2.txt");
        uint three = r.ResolveRelative(NodeStore.RootNode, @"c\3.txt");
        uint rootTxt = r.ResolveRelative(NodeStore.RootNode, "root.txt");

        // Change the disk behind the store's back.
        System.IO.File.Delete(t.P(@"c\3.txt"));
        t.File(@"c\4.txt", 400);
        System.IO.File.AppendAllText(t.P(@"a\b\2.txt"), new string('x', 1000));
        t.File(@"a\new\x.bin", 10);
        System.IO.File.Delete(t.P("root.txt"));
        t.File(@"root.txt\inside.txt", 7); // a file replaced by a directory of the same name
        System.IO.Directory.Delete(t.P(@"c\emptydir"));

        using var meta = NativeFileMetadataSource.ForStore(store);
        var applier = new LiveUpdateApplier(store, meta);
        applier.RescanDirectories([""]);

        using var fresh = StoreSnapshot.FreshScan(t.Root);
        Assert.Equal("", StoreSnapshot.Diff(StoreSnapshot.Take(fresh), StoreSnapshot.Take(store)));
        StoreSnapshot.AssertConsistent(store);
        r = new PathResolver(store);
        Assert.Equal(a, r.ResolveRelative(NodeStore.RootNode, "a"));
        Assert.Equal(two, r.ResolveRelative(NodeStore.RootNode, @"a\b\2.txt"));
        Assert.Equal(1200, store.Size[two]);
        Assert.True(store.GetFlags(three).Has(NodeFlags.Deleted));
        Assert.True(store.GetFlags(rootTxt).Has(NodeFlags.Deleted));
        Assert.Equal(1, applier.Counters.Rescans);
    }
}
