using DiskLens.Core.Model;

namespace DiskLens.Core.Tests;

/// <summary>Builds deterministic synthetic trees through the real publication path.</summary>
internal static class SyntheticTree
{
    /// <summary>
    /// Builds a tree of <paramref name="depth"/> levels where each directory has <paramref name="subdirs"/>
    /// sub-directories and <paramref name="files"/> files, using <paramref name="threads"/> concurrent writers.
    /// </summary>
    public static NodeStore Build(int depth, int subdirs, int files, int threads = 1, uint capacity = 1u << 24)
    {
        var store = new NodeStore(@"X:\", capacity);
        store.CreateRoot();
        var queue = new System.Collections.Concurrent.BlockingCollection<(uint Dir, int Level)>();
        int outstanding = 1;
        queue.Add((NodeStore.RootDir, 0));
        var workers = new Thread[threads];
        for (int t = 0; t < threads; t++)
        {
            workers[t] = new Thread(() =>
            {
                var names = new NameStore.Writer(store.Names);
                var batch = new DirectoryBatch();
                foreach (var (dir, level) in queue.GetConsumingEnumerable())
                {
                    batch.Clear();
                    int sd = level < depth ? subdirs : 0;
                    for (int i = 0; i < sd; i++)
                    {
                        ref var e = ref batch.Add($"d{i}");
                        e.Flags = NodeFlags.IsDir;
                        e.Attributes = Interop.FileAttr.Directory;
                    }
                    for (int i = 0; i < files; i++)
                    {
                        ref var e = ref batch.Add($"f{i}.{(i % 3 == 0 ? "txt" : i % 3 == 1 ? "BIN" : "Jpg")}");
                        e.Size = 1000 + i + level;
                        e.Alloc = 4096;
                        e.MTime = 100 + level * 10 + i;
                    }
                    var r = DirectoryPublisher.Publish(store, dir, batch, names, dedupHardLinks: false);
                    for (int i = 0; i < r.SubdirCount; i++)
                    {
                        Interlocked.Increment(ref outstanding);
                        queue.Add((r.FirstChildDir + (uint)i, level + 1));
                    }
                    if (Interlocked.Decrement(ref outstanding) == 0) queue.CompleteAdding();
                }
            }) { IsBackground = true };
            workers[t].Start();
        }
        foreach (var w in workers) w.Join();
        return store;
    }

    /// <summary>Snapshot of every directory's totals for comparisons.</summary>
    public static (long Size, long Alloc, uint Files, uint Dirs, long MTime)[] Snapshot(NodeStore s)
    {
        uint n = s.Dirs.ReadableCount;
        var r = new (long, long, uint, uint, long)[n];
        for (uint d = 0; d < n; d++)
            r[d] = (s.Dirs.TotSize[d], s.Dirs.TotAlloc[d], s.Dirs.Files[d], s.Dirs.Dirs[d], s.Dirs.LatestMTime[d]);
        return r;
    }

    public static long ExpectedFileCount(int depth, int subdirs, int files)
    {
        long dirs = 0, level = 1;
        for (int i = 0; i <= depth; i++) { dirs += level; level *= subdirs; }
        return dirs * files;
    }
}
