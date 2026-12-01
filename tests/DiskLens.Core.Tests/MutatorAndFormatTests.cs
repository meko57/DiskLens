using System.Globalization;
using DiskLens.Core.Format;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Core.Stats;

namespace DiskLens.Core.Tests;

public class MutatorTests
{
    private static void AssertConsistent(NodeStore s)
    {
        var before = SyntheticTree.Snapshot(s);
        Aggregator.RecomputeAll(s);
        Assert.Equal(SyntheticTree.Snapshot(s), before);
    }

    [Fact]
    public void Add_remove_move_rename_update_keep_totals_exact()
    {
        using var s = SyntheticTree.Build(depth: 3, subdirs: 3, files: 4);
        StoreFinalizer.Finalize(s);
        s.Lock.EnterWriteLock();
        try
        {
            var r = new PathResolver(s);
            uint d1 = s.DirIdOf[r.Resolve(@"X:\d1")];
            uint d2 = s.DirIdOf[r.Resolve(@"X:\d2\d0")];

            uint f = StoreMutator.AddFile(s, d1, "new.iso", FileAttr.Archive, 5_000_000, 5_001_984, 999_999);
            AssertConsistent(s);
            Assert.Equal(999_999, s.Dirs.LatestMTime[0]);

            StoreMutator.UpdateFile(s, f, 10, 4096, 50, FileAttr.Archive);
            AssertConsistent(s);

            uint nd = StoreMutator.AddDirectory(s, d2, "yeni klasör", FileAttr.Directory, 0);
            StoreMutator.AddFile(s, s.DirIdOf[nd], "a.txt", 0, 123, 4096, 7);
            AssertConsistent(s);

            Assert.True(StoreMutator.Move(s, r.Resolve(@"X:\d0"), s.DirIdOf[nd]));
            AssertConsistent(s);
            Assert.False(StoreMutator.Move(s, nd, s.DirIdOf[r.ResolveRelative(nd, "d0")])); // cycle refused

            StoreMutator.Rename(s, f, "renamed.MP4");
            Assert.Equal("mp4", s.Extensions.GetName(s.ExtId[f]));

            StoreMutator.Remove(s, r.Resolve(@"X:\d1"));
            AssertConsistent(s);
            Assert.True(s.GetFlags(f).Has(NodeFlags.Deleted));

            for (int i = 0; i < 50; i++) StoreMutator.AddFile(s, d2, $"g{i}", 0, i, 0, 0);
            AssertConsistent(s);
            StoreMutator.CompactIfNeeded(s, 0.0);
            AssertConsistent(s);
            s.BumpVersion();
        }
        finally { s.Lock.ExitWriteLock(); }
    }

    [Fact]
    public void Hard_link_promotion_adjusts_totals()
    {
        using var s = SyntheticTree.Build(depth: 1, subdirs: 2, files: 2);
        s.Lock.EnterWriteLock();
        try
        {
            uint file = s.GetChildren(0).ToArray().First(n => !s.IsDir(n));
            long before = s.Dirs.TotSize[0];
            StoreMutator.SetHardLinkSecondary(s, file, true);
            Assert.Equal(before - s.Size[file], s.Dirs.TotSize[0]);
            StoreMutator.SetHardLinkSecondary(s, file, false);
            Assert.Equal(before, s.Dirs.TotSize[0]);
        }
        finally { s.Lock.ExitWriteLock(); }
    }
}

public class StatsTests
{
    [Fact]
    public void Extension_stats_and_top_files_match_brute_force()
    {
        using var s = SyntheticTree.Build(depth: 3, subdirs: 4, files: 9, threads: 4);
        StoreFinalizer.Finalize(s);
        s.Lock.EnterReadLock();
        try
        {
            var stats = ExtensionStats.Compute(s, NodeStore.RootNode);
            var files = Enumerable.Range(0, (int)s.NodeCount).Select(i => (uint)i).Where(i => !s.IsDir(i)).ToArray();
            var brute = files.GroupBy(i => s.ExtId[i]).ToDictionary(g => g.Key, g => (g.Sum(i => s.Size[i]), g.LongCount()));
            Assert.Equal(brute.Count, stats.Length);
            foreach (var st in stats)
            {
                Assert.Equal(brute[st.ExtId].Item1, st.Size);
                Assert.Equal(brute[st.ExtId].Item2, st.Count);
            }

            var top = TopFiles.Compute(s, NodeStore.RootNode, 25);
            var bruteTop = files.OrderByDescending(i => s.Size[i]).Take(25).Select(i => s.Size[i]).ToArray();
            Assert.Equal(bruteTop, top.Select(i => s.Size[i]).ToArray());

            uint sub = new PathResolver(s).Resolve(@"X:\d2");
            var subTop = TopFiles.Compute(s, sub, 5);
            Assert.All(subTop, n => Assert.True(PathBuilder.IsUnder(s, n, sub)));
            var subStats = ExtensionStats.Compute(s, sub);
            Assert.Equal(s.Dirs.Files[s.DirIdOf[sub]], subStats.Sum(x => x.Count));

            var hits = NameSearch.Find(s, NodeStore.RootNode, "F8.JPG");
            Assert.NotEmpty(hits);
            Assert.All(hits, h => Assert.Equal("f8.Jpg", s.GetNameString(h)));
        }
        finally { s.Lock.ExitReadLock(); }
    }
}

public class FormatTests
{
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en-US");

    [Theory]
    [InlineData(0L, "0 B")]
    [InlineData(1023L, "1.023 B")]
    [InlineData(1536L, "1,5 KB")]
    [InlineData(1610612736L, "1,5 GB")]
    public void Size_auto_tr(long bytes, string expected) =>
        Assert.Equal(expected, SizeFormatter.Format(bytes, SizeUnit.Auto, 1, Tr));

    [Fact]
    public void Size_fixed_units_en()
    {
        Assert.Equal("1,536.0 KB", SizeFormatter.Format(1536 * 1024, SizeUnit.KB, 1, En));
        Assert.Equal("1.50 MB", SizeFormatter.Format(1536 * 1024, SizeUnit.MB, 2, En));
        Assert.Equal("1.234.567", SizeFormatter.FormatCount(1234567, Tr));
    }

    [Fact]
    public void Attributes_use_standard_letters()
    {
        Assert.Equal("RHSA", AttributeFormatter.Format(FileAttr.ReadOnly | FileAttr.Hidden | FileAttr.System | FileAttr.Archive, NodeFlags.None));
        Assert.Equal("DL", AttributeFormatter.Format(FileAttr.Directory | FileAttr.ReparsePoint, NodeFlags.IsDir));
        Assert.Equal("ACPZ", AttributeFormatter.Format(FileAttr.Archive | FileAttr.Compressed | FileAttr.SparseFile, NodeFlags.HasAds));
    }

    [Theory]
    [InlineData("C:\"", @"C:\")]
    [InlineData("C:", @"C:\")]
    [InlineData(@"""D:\Projects\""", @"D:\Projects")]
    [InlineData(@"\\?\D:\Projects", @"D:\Projects")]
    [InlineData(@"D:\Projects\", @"D:\Projects")]
    public void Path_normalize(string input, string expected) =>
        Assert.Equal(expected, PathNormalizer.Normalize(input));

    [Fact]
    public void Extended_prefix_round_trip()
    {
        Assert.Equal(@"\\?\UNC\srv\share\x", PathNormalizer.ToExtended(@"\\srv\share\x"));
        Assert.Equal(@"\\srv\share\x", PathNormalizer.StripExtendedPrefix(@"\\?\UNC\srv\share\x"));
        Assert.Equal(@"\\?\C:\a", PathNormalizer.ToExtended(@"C:\a"));
    }
}

public class ReferenceWalkerTests
{
    [Fact]
    public void Reference_walker_matches_directory_info()
    {
        string root = Path.Combine(Path.GetTempPath(), "dl-ref-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "a", "b"));
        Directory.CreateDirectory(Path.Combine(root, "çğıöşü İI"));
        File.WriteAllBytes(Path.Combine(root, "x.bin"), new byte[12345]);
        File.WriteAllBytes(Path.Combine(root, "a", "y.txt"), new byte[10]);
        File.WriteAllBytes(Path.Combine(root, "a", "b", "z.dat"), new byte[70000]);
        File.WriteAllBytes(Path.Combine(root, "çğıöşü İI", "İ.txt"), new byte[3]);
        try
        {
            var s = ScanRunner.Run(new ScanRequest { RootPath = PathNormalizer.Normalize(root) }, [new ReferenceWalker()]);
            Assert.Equal(ScanPhase.Complete, s.Phase);
            using var store = s.Store!;
            Assert.Equal(12345 + 10 + 70000 + 3, store.Dirs.TotSize[0]);
            Assert.Equal(4u, store.Dirs.Files[0]);
            Assert.Equal(3u, store.Dirs.Dirs[0]);
            // OrdinalIgnoreCase (like NTFS) folds ç/Ç, ğ/Ğ, ö/Ö, ş/Ş, ü/Ü but keeps dotless ı distinct from I.
            Assert.NotEqual(NodeStore.None, new PathResolver(store).Resolve(Path.Combine(root, "ÇĞıÖŞÜ İI", "İ.TXT")));
            Assert.Equal(NodeStore.None, new PathResolver(store).Resolve(Path.Combine(root, "ÇĞIÖŞÜ İI", "İ.TXT")));
        }
        finally { Directory.Delete(root, true); }
    }
}
