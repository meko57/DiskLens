using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Dir;
using Xunit.Abstractions;

namespace DiskLens.Dir.Tests;

internal readonly record struct NodeSnapshot(bool IsDir, long Size, long Files, long Dirs, long Errors, long MTime, NodeFlags Flags);

internal static class ScanHelpers
{
    public static ScanSession Scan(IScanEngine engine, string root, bool countOnce = true, int threads = 0, bool skipCloud = true)
    {
        var request = new ScanRequest
        {
            RootPath = PathNormalizer.Normalize(root),
            Options = new ScanOptions { ThreadCount = threads, CountHardLinksOnce = countOnce, SkipUnpopulatedCloudDirs = skipCloud },
        };
        var session = ScanRunner.Run(request, [engine]);
        Assert.True(session.Fault == null, session.Fault?.ToString());
        Assert.NotNull(session.Store);
        return session;
    }

    public static ScanSession ScanDir(string root, bool countOnce = true, int threads = 0, DirEngineSettings? settings = null) =>
        Scan(new DirScanEngine(settings ?? new DirEngineSettings()), root, countOnce, threads);

    /// <summary>Relative path → node data for every live node (root = "").</summary>
    public static Dictionary<string, NodeSnapshot> Snapshot(NodeStore store)
    {
        var map = new Dictionary<string, NodeSnapshot>(StringComparer.Ordinal);
        uint n = store.ReadableNodeCount;
        for (uint i = 0; i < n; i++)
        {
            if (!store.IsLive(i)) continue;
            string rel = i == NodeStore.RootNode ? "" : PathBuilder.GetRelativePath(store, NodeStore.RootNode, i);
            bool dir = store.IsDir(i);
            map[rel] = new NodeSnapshot(dir, store.GetTotalSize(i), store.GetFileCount(i), store.GetDirCount(i),
                dir ? store.Dirs.Errors[store.DirIdOf[i]] : 0, store.MTime[i], store.GetFlags(i));
        }
        return map;
    }

    public static uint Find(NodeStore store, string fullPath)
    {
        var resolver = new PathResolver(store);
        return resolver.Resolve(fullPath);
    }

    /// <summary>Asserts every directory's recorded totals equal an exact bottom-up recomputation.</summary>
    public static void AssertTotalsConsistent(NodeStore store)
    {
        uint dirs = store.Dirs.ReadableCount;
        var size = new long[dirs];
        var alloc = new long[dirs];
        var files = new uint[dirs];
        var subdirs = new uint[dirs];
        var errors = new uint[dirs];
        var mtime = new long[dirs];
        for (uint d = 0; d < dirs; d++)
        {
            size[d] = store.Dirs.TotSize[d];
            alloc[d] = store.Dirs.TotAlloc[d];
            files[d] = store.Dirs.Files[d];
            subdirs[d] = store.Dirs.Dirs[d];
            errors[d] = store.Dirs.Errors[d];
            mtime[d] = store.Dirs.LatestMTime[d];
            Assert.Equal(0, store.Dirs.Pending[d]);
        }
        Aggregator.RecomputeAll(store);
        for (uint d = 0; d < dirs; d++)
        {
            string at = PathBuilder.GetFullPath(store, store.Dirs.Node[d]);
            Assert.True(size[d] == store.Dirs.TotSize[d], $"TotSize mismatch at {at}: {size[d]} vs {store.Dirs.TotSize[d]}");
            Assert.True(alloc[d] == store.Dirs.TotAlloc[d], $"TotAlloc mismatch at {at}");
            Assert.True(files[d] == store.Dirs.Files[d], $"Files mismatch at {at}");
            Assert.True(subdirs[d] == store.Dirs.Dirs[d], $"Dirs mismatch at {at}");
            Assert.True(errors[d] == store.Dirs.Errors[d], $"Errors mismatch at {at}");
            Assert.True(mtime[d] == store.Dirs.LatestMTime[d], $"LatestMTime mismatch at {at}");
        }
    }

    /// <summary>Compares logical sizes, counts and errors of two stores node by node (by relative path).</summary>
    public static void AssertSameLogicalTree(NodeStore expected, NodeStore actual, ITestOutputHelper? output = null, bool compareMTime = true)
    {
        var a = Snapshot(expected);
        var b = Snapshot(actual);
        var problems = new List<string>();
        foreach (var (path, ea) in a)
        {
            if (!b.TryGetValue(path, out var eb)) { problems.Add($"missing in {actual.EngineName}: {path}"); continue; }
            if (ea.IsDir != eb.IsDir || ea.Size != eb.Size || ea.Files != eb.Files || ea.Dirs != eb.Dirs || ea.Errors != eb.Errors)
                problems.Add($"{path}: {ea} vs {eb}");
            else if (compareMTime && !ea.IsDir && ea.MTime != eb.MTime)
                problems.Add($"{path}: mtime {ea.MTime} vs {eb.MTime}");
        }
        foreach (string path in b.Keys)
            if (!a.ContainsKey(path)) problems.Add($"extra in {actual.EngineName}: {path}");
        foreach (string p in problems.Take(20)) output?.WriteLine(p);
        Assert.True(problems.Count == 0, $"{problems.Count} differences; first: {problems.FirstOrDefault()}");
    }
}
