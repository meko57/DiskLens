using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Dir;
using Xunit.Abstractions;

namespace DiskLens.Dir.Tests;

/// <summary>Exact-match tests of the directory engine on <see cref="TempTreeFixture"/>.</summary>
public sealed class FixtureTests : IClassFixture<TempTreeFixture>
{
    private readonly TempTreeFixture _fx;
    private readonly ITestOutputHelper _out;

    public FixtureTests(TempTreeFixture fx, ITestOutputHelper output)
    {
        _fx = fx;
        _out = output;
        foreach (string note in fx.Notes) output.WriteLine("fixture: " + note);
    }

    [Fact]
    public void KnownTotals_HardLinksCountedOnce()
    {
        var s = ScanHelpers.ScanDir(_fx.Root, countOnce: true);
        using var store = s.Store!;
        Assert.Equal("Dir", store.EngineName);
        Assert.True(store.CountHardLinksOnce);
        Assert.Equal(_fx.SizeLinksOnce, store.Dirs.TotSize[0]);
        Assert.Equal(_fx.FilesLinksOnce, (int)store.Dirs.Files[0]);
        Assert.Equal(_fx.Dirs, (int)store.Dirs.Dirs[0]);
        Assert.Equal(_fx.HasDenied ? 1u : 0u, store.Dirs.Errors[0]);
        Assert.Equal(ScanPhase.Complete, s.Phase);
        ScanHelpers.AssertTotalsConsistent(store);
    }

    [Fact]
    public void KnownTotals_EveryLinkCounted()
    {
        var s = ScanHelpers.ScanDir(_fx.Root, countOnce: false);
        using var store = s.Store!;
        Assert.False(store.CountHardLinksOnce);
        Assert.Equal(_fx.SizeAllLinks, store.Dirs.TotSize[0]);
        Assert.Equal(_fx.FilesAllLinks, (int)store.Dirs.Files[0]);
        Assert.Equal(_fx.Dirs, (int)store.Dirs.Dirs[0]);
        // Groups are still recorded (link count column), without secondaries.
        foreach (string link in _fx.HardLinks)
        {
            uint node = ScanHelpers.Find(store, link);
            Assert.NotEqual(NodeStore.None, node);
            Assert.False(store.GetFlags(node).Has(NodeFlags.HardLinkSecondary));
            Assert.Equal(TempTreeFixture.HardLinkCount, store.LinkCount[node]);
        }
        ScanHelpers.AssertTotalsConsistent(store);
    }

    [Fact]
    public void MatchesReferenceWalker_NodeByNode()
    {
        var dir = ScanHelpers.ScanDir(_fx.Root, countOnce: false);
        var reference = ScanHelpers.Scan(new ReferenceWalker(), _fx.Root, countOnce: false);
        using var a = reference.Store!;
        using var b = dir.Store!;
        ScanHelpers.AssertSameLogicalTree(a, b, _out);
        Assert.Equal(reference.ErrorCount, dir.ErrorCount);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(32)]
    public void HardLinks_PrimaryIsDeterministic(int threads)
    {
        var s = ScanHelpers.ScanDir(_fx.Root, countOnce: true, threads: threads);
        using var store = s.Store!;
        // Expected primary: minimum (parent directory record number, ordinal name).
        string expected = _fx.HardLinks
            .OrderBy(p => TestNative.GetFileId(Path.GetDirectoryName(p)!).Low & FrnMap.RecordMask)
            .ThenBy(p => Path.GetFileName(p), StringComparer.Ordinal)
            .First();
        int primaries = 0;
        foreach (string link in _fx.HardLinks)
        {
            uint node = ScanHelpers.Find(store, link);
            Assert.NotEqual(NodeStore.None, node);
            bool secondary = store.GetFlags(node).Has(NodeFlags.HardLinkSecondary);
            Assert.Equal(TempTreeFixture.HardLinkCount, store.LinkCount[node]);
            if (!secondary)
            {
                primaries++;
                Assert.Equal(expected, link);
            }
        }
        Assert.Equal(1, primaries);
        Assert.Equal(1, store.HardLinks.Count);
        ScanHelpers.AssertTotalsConsistent(store);
    }

    [Fact]
    public void Root_HasAttributesMTimeAndFileId()
    {
        // CreateRoot must carry the root's own attributes, last-write time and FileId (the primary-link rule and
        // live updates resolve the root through it).
        File.SetAttributes(_fx.Root, FileAttributes.Directory | FileAttributes.NotContentIndexed);
        try
        {
            var s = ScanHelpers.ScanDir(_fx.Root);
            using var store = s.Store!;
            var info = new DirectoryInfo(_fx.Root);
            Assert.Equal(info.LastWriteTimeUtc.ToFileTimeUtc(), store.MTime[NodeStore.RootNode]);
            Assert.Equal((uint)info.Attributes, store.Attr[NodeStore.RootNode]);
            var (low, _) = TestNative.GetFileId(_fx.Root);
            Assert.Equal(low, store.Dirs.Frn[NodeStore.RootDir]);
            Assert.NotNull(store.Frn);
            Assert.Equal(NodeStore.RootNode, store.Frn!.Get(low));
        }
        finally
        {
            File.SetAttributes(_fx.Root, FileAttributes.Directory);
        }
    }

    [Fact]
    public void HardLinkResolver_EveryLinkCounted_UndoesScanTimeSecondaries()
    {
        // De-duplication runs during the scan; if the enumeration then falls back to a class without file ids the
        // engine counts every link, so the resolver must promote the secondaries claimed earlier.
        var s = ScanHelpers.ScanDir(_fx.Root, countOnce: true);
        using var store = s.Store!;
        Assert.Equal(_fx.SizeLinksOnce, store.Dirs.TotSize[0]);
        var result = HardLinkResolver.Apply(store, countOnce: false, store.Volume!, CompressedSizeQuery.Auto, requery: false);
        Assert.Equal(TempTreeFixture.HardLinkCount - 1, result.Flips);
        Assert.Equal(_fx.SizeAllLinks, store.Dirs.TotSize[0]);
        Assert.Equal(_fx.FilesAllLinks, (int)store.Dirs.Files[0]);
        foreach (string link in _fx.HardLinks)
            Assert.False(store.GetFlags(ScanHelpers.Find(store, link)).Has(NodeFlags.HardLinkSecondary));
        ScanHelpers.AssertTotalsConsistent(store);
    }

    [Fact]
    public void Junction_IsRecordedButNotFollowed()
    {
        var s = ScanHelpers.ScanDir(_fx.Root);
        using var store = s.Store!;
        uint node = ScanHelpers.Find(store, _fx.JunctionPath);
        Assert.NotEqual(NodeStore.None, node);
        var flags = store.GetFlags(node);
        Assert.True(flags.Has(NodeFlags.IsDir | NodeFlags.Reparse));
        Assert.False(flags.Has(NodeFlags.MountPoint)); // a junction, not a volume mount point
        Assert.True(store.ReparseTags.TryGetValue(node, out uint tag));
        Assert.Equal(ReparseTag.MountPoint, tag);
        Assert.True(store.GetChildrenOfNode(node).IsEmpty);
        Assert.Equal(0, store.GetTotalSize(node));
        Assert.True(store.MountTargets.TryGetValue(node, out string? target));
        Assert.Equal(_fx.JunctionTarget, target, ignoreCase: true);
    }

    [Fact]
    public void LongPathAndTurkishNames()
    {
        var s = ScanHelpers.ScanDir(_fx.Root);
        using var store = s.Store!;
        Assert.True(_fx.LongFile.Length > 300);
        uint longNode = ScanHelpers.Find(store, _fx.LongFile);
        Assert.NotEqual(NodeStore.None, longNode);
        Assert.Equal(777, store.Size[longNode]);
        Assert.Equal(_fx.LongFile, PathBuilder.GetFullPath(store, longNode));

        bool found = false;
        foreach (uint c in store.GetChildrenOfNode(NodeStore.RootNode))
        {
            if (!store.GetName(c).SequenceEqual(TempTreeFixture.TurkishName)) continue;
            found = true;
            Assert.Equal(321, store.Size[c]);
            Assert.Equal("txt", store.Extensions.GetName(store.ExtId[c]));
        }
        Assert.True(found, "Turkish file name not found with exact ordinal match");
    }

    [Fact]
    public void Ads_IsNotCounted()
    {
        // Directory enumeration does not report named streams: the Dir engine counts the unnamed stream only
        // (Explorer semantics for Size); the MFT engine adds ADS to Allocated.
        var s = ScanHelpers.ScanDir(_fx.Root);
        using var store = s.Store!;
        uint node = ScanHelpers.Find(store, _fx.AdsFile);
        Assert.Equal(100, store.Size[node]);
        Assert.False(store.GetFlags(node).Has(NodeFlags.HasAds));
        Assert.Empty(store.AdsInfo);
    }

    [Fact]
    public void AccessDeniedDirectory_IsInaccessibleAndReported()
    {
        if (!_fx.HasDenied)
        {
            _out.WriteLine("SKIPPED: could not create a deny-ACL directory here");
            return;
        }
        var s = ScanHelpers.ScanDir(_fx.Root);
        using var store = s.Store!;
        uint node = ScanHelpers.Find(store, _fx.DeniedDir);
        Assert.NotEqual(NodeStore.None, node);
        Assert.True(store.GetFlags(node).Has(NodeFlags.Inaccessible));
        Assert.Equal(1u, store.Dirs.Errors[0]);
        Assert.Equal(1, s.ErrorCount);
        Assert.True(s.Errors.TryPeek(out var err));
        Assert.Equal(node, err.Node);
        Assert.Equal(NtStatus.AccessDenied, err.NtStatus);
    }

    [Fact]
    [Trait("Requires", "Admin")]
    public void Elevated_BackupIntentReadsDeniedDirectory()
    {
        if (!Privileges.IsElevated)
        {
            _out.WriteLine("SKIPPED: requires an elevated process");
            return;
        }
        string dir = Path.Combine(Path.GetTempPath(), "DiskLens.Admin-" + Guid.NewGuid().ToString("N"));
        string denied = Path.Combine(dir, "denied");
        Directory.CreateDirectory(denied);
        File.WriteAllBytes(Path.Combine(denied, "secret.txt"), new byte[123]);
        var info = new DirectoryInfo(denied);
        var rule = new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny);
        var sec = info.GetAccessControl();
        sec.AddAccessRule(rule);
        info.SetAccessControl(sec);
        try
        {
            var s = ScanHelpers.ScanDir(dir);
            using var store = s.Store!;
            Assert.Equal(0, s.ErrorCount);
            Assert.Equal(123, store.Dirs.TotSize[0]);
        }
        finally
        {
            sec = info.GetAccessControl();
            sec.RemoveAccessRuleSpecific(rule);
            info.SetAccessControl(sec);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Allocation_ResidentCompressedSparseWof()
    {
        var s = ScanHelpers.ScanDir(_fx.Root);
        using var store = s.Store!;
        var engineVolume = store.Volume!;
        long cluster = engineVolume.ClusterSize;

        uint tiny = ScanHelpers.Find(store, _fx.TinyFile);
        Assert.Equal(10, store.Size[tiny]);
        if (engineVolume.IsNtfs)
        {
            Assert.Equal(0, store.Alloc[tiny]);
            Assert.True(store.GetFlags(tiny).Has(NodeFlags.Resident));
        }

        if (_fx.HasCompression)
        {
            uint n = ScanHelpers.Find(store, _fx.CompressedFile);
            Assert.True(store.GetFlags(n).Has(NodeFlags.Compressed));
            Assert.Equal(256 * 1024, store.Size[n]);
            long truth = RoundUp(TestNative.GetCompressedFileSize(_fx.CompressedFile), cluster);
            _out.WriteLine($"compressed: alloc {store.Alloc[n]}, GetCompressedFileSize {truth}");
            Assert.Equal(truth, store.Alloc[n]);
            Assert.True(store.Alloc[n] < 256 * 1024);
        }
        if (_fx.HasSparse)
        {
            uint n = ScanHelpers.Find(store, _fx.SparseFile);
            Assert.True(store.GetFlags(n).Has(NodeFlags.Sparse));
            Assert.Equal(64L << 20, store.Size[n]);
            long truth = RoundUp(TestNative.GetCompressedFileSize(_fx.SparseFile), cluster);
            _out.WriteLine($"sparse: alloc {store.Alloc[n]}, GetCompressedFileSize {truth}");
            Assert.Equal(truth, store.Alloc[n]);
            Assert.True(store.Alloc[n] <= 128 * 1024);
        }
        if (_fx.HasWof)
        {
            uint n = ScanHelpers.Find(store, _fx.WofFile);
            var flags = store.GetFlags(n);
            Assert.Equal(500_000, store.Size[n]);
            long truth = RoundUp(TestNative.GetCompressedFileSize(_fx.WofFile), cluster);
            _out.WriteLine($"wof: flags {flags}, alloc {store.Alloc[n]}, GetCompressedFileSize {truth}");
            Assert.True(flags.Has(NodeFlags.Wof));
            Assert.Equal(truth, store.Alloc[n]);
        }
        Assert.True(store.CountHardLinksOnce);
    }

    /// <summary>
    /// Measurement behind <see cref="CompressedSizeQuery.Auto"/>: with no extra opens at all, does the class-60
    /// AllocationSize already equal the real on-disk size for LZNT1-compressed and sparse files?
    /// </summary>
    [Fact]
    public void Measurement_Class60AllocationSize_vs_CompressedFileSize()
    {
        var engine = new DirScanEngine(new DirEngineSettings { CompressedSize = CompressedSizeQuery.Never });
        var s = ScanHelpers.Scan(engine, _fx.Root);
        using var store = s.Store!;
        Assert.Equal(0, engine.LastStats!.CompressedQueries);
        long cluster = store.Volume!.ClusterSize;
        foreach (var (path, has) in new[] { (_fx.CompressedFile, _fx.HasCompression), (_fx.SparseFile, _fx.HasSparse), (_fx.WofFile, _fx.HasWof) })
        {
            if (!has) continue;
            uint n = ScanHelpers.Find(store, path);
            long truth = RoundUp(TestNative.GetCompressedFileSize(path), cluster);
            _out.WriteLine($"{Path.GetFileName(path)}: class60 AllocationSize {store.Alloc[n]}, GetCompressedFileSize {truth}, flags {store.GetFlags(n)}");
            if (path != _fx.WofFile) Assert.Equal(truth, store.Alloc[n]); // finding: NTFS keeps TotalAllocated in the index entry
        }
    }

    [Theory]
    [InlineData(DirEnumMode.IdBoth)]
    [InlineData(DirEnumMode.Full)]
    [InlineData(DirEnumMode.FindFirst)]
    public void FallbackModes_GiveSameLogicalTree(DirEnumMode mode)
    {
        var engine = new DirScanEngine(new DirEngineSettings { StartMode = mode, UseVolumeModeCache = false });
        var forced = ScanHelpers.Scan(engine, _fx.Root, countOnce: false);
        var best = ScanHelpers.ScanDir(_fx.Root, countOnce: false);
        using var a = best.Store!;
        using var b = forced.Store!;
        Assert.Equal(mode, engine.LastStats!.Mode);
        ScanHelpers.AssertSameLogicalTree(a, b, _out);
        ScanHelpers.AssertTotalsConsistent(b);

        // Compressed/sparse Allocated must be the real on-disk size in every mode (FindFirstFileExW reports no
        // allocation at all, so that mode has to ask GetCompressedFileSize).
        long cluster = b.Volume!.ClusterSize;
        foreach (var (path, has) in new[] { (_fx.CompressedFile, _fx.HasCompression), (_fx.SparseFile, _fx.HasSparse) })
        {
            if (!has) continue;
            uint n = ScanHelpers.Find(b, path);
            long truth = RoundUp(TestNative.GetCompressedFileSize(path), cluster);
            Assert.True(truth == b.Alloc[n], $"{mode} {Path.GetFileName(path)}: alloc {b.Alloc[n]}, on disk {truth}");
        }

        // Hard-link de-duplication needs file ids: only classes 60 and 37 provide them.
        var once = ScanHelpers.Scan(new DirScanEngine(new DirEngineSettings { StartMode = mode, UseVolumeModeCache = false }), _fx.Root, countOnce: true);
        using var c = once.Store!;
        Assert.Equal(mode == DirEnumMode.IdBoth, c.CountHardLinksOnce);
        Assert.Equal(mode == DirEnumMode.IdBoth ? _fx.SizeLinksOnce : _fx.SizeAllLinks, c.Dirs.TotSize[0]);
    }

    private static long RoundUp(long v, long cluster) => (v + cluster - 1) / cluster * cluster;
}
