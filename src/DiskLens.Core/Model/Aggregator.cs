using System.Runtime.CompilerServices;

namespace DiskLens.Core.Model;

/// <summary>Maintains the recursive directory totals in <see cref="DirTable"/>.</summary>
public static class Aggregator
{
    /// <summary>
    /// Adds deltas to <paramref name="dirId"/> and every ancestor (thread-safe, O(depth)).
    /// Scanners call this once per enumerated directory with that directory's local sums.
    /// </summary>
    public static void PropagateUp(DirTable dirs, uint dirId, long dSize, long dAlloc, int dFiles, int dDirs, int dErrors)
    {
        for (uint d = dirId; d != NodeStore.None; d = dirs.ParentDir[d])
        {
            if (dSize != 0) Interlocked.Add(ref dirs.TotSize[d], dSize);
            if (dAlloc != 0) Interlocked.Add(ref dirs.TotAlloc[d], dAlloc);
            if (dFiles != 0) Interlocked.Add(ref dirs.Files[d], unchecked((uint)dFiles));
            if (dDirs != 0) Interlocked.Add(ref dirs.Dirs[d], unchecked((uint)dDirs));
            if (dErrors != 0) Interlocked.Add(ref dirs.Errors[d], unchecked((uint)dErrors));
        }
    }

    /// <summary>
    /// Raises LatestMTime on <paramref name="dirId"/> and ancestors to at least <paramref name="mtime"/>.
    /// Stops at the first ancestor that already has a value ≥ mtime (whoever set it carries it upward).
    /// </summary>
    public static void PropagateMaxMTime(DirTable dirs, uint dirId, long mtime)
    {
        if (mtime <= 0) return;
        for (uint d = dirId; d != NodeStore.None; d = dirs.ParentDir[d])
        {
            ref long slot = ref dirs.LatestMTime[d];
            while (true)
            {
                long cur = Volatile.Read(ref slot);
                if (cur >= mtime) return;
                if (Interlocked.CompareExchange(ref slot, mtime, cur) == cur) break;
            }
        }
    }

    /// <summary>
    /// Drops one pending token of <paramref name="dirId"/>. When a directory reaches 0 its subtree is
    /// complete and its parent's token is dropped in turn.
    /// </summary>
    public static void CompleteOne(DirTable dirs, uint dirId)
    {
        for (uint d = dirId; d != NodeStore.None; d = dirs.ParentDir[d])
        {
            if (Interlocked.Decrement(ref dirs.Pending[d]) != 0) return;
        }
    }

    /// <summary>
    /// Exact bottom-up recomputation of every directory total reachable from node 0, by levels
    /// (parallel within a level). Used by the MFT tree builder, by tests as an oracle, and after
    /// bulk repairs. Sets <c>Pending</c> to 0 everywhere. Caller must ensure no concurrent writers.
    /// </summary>
    public static void RecomputeAll(NodeStore store)
    {
        var dirs = store.Dirs;
        if (store.NodeCount == 0) return;
        // Level order (BFS) over directories.
        var levels = new List<uint[]>();
        var current = new List<uint> { store.DirIdOf[NodeStore.RootNode] };
        var next = new List<uint>();
        while (current.Count > 0)
        {
            levels.Add(current.ToArray());
            next.Clear();
            foreach (uint d in current)
            {
                foreach (uint child in store.GetChildren(d))
                {
                    ushort f = store.Flags[child];
                    if ((f & (ushort)NodeFlags.IsDir) == 0 || (f & (ushort)NodeFlags.Deleted) != 0) continue;
                    uint cd = store.DirIdOf[child];
                    if (cd != NodeStore.None) next.Add(cd);
                }
            }
            (current, next) = (next, current);
        }

        for (int level = levels.Count - 1; level >= 0; level--)
        {
            uint[] items = levels[level];
            if (items.Length > 256)
                Parallel.For(0, items.Length, i => RecomputeOne(store, items[i]));
            else
                foreach (uint d in items) RecomputeOne(store, d);
        }
    }

    /// <summary>Recomputes one directory from its children (children must already be correct).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void RecomputeOne(NodeStore store, uint dirId)
    {
        var dirs = store.Dirs;
        uint self = dirs.Node[dirId];
        long size = store.Size[self], alloc = store.Alloc[self], mtime = 0;
        uint files = 0, subdirs = 0, errors = (store.Flags[self] & (ushort)NodeFlags.Inaccessible) != 0 ? 1u : 0u;
        foreach (uint c in store.GetChildren(dirId))
        {
            ushort f = store.Flags[c];
            if ((f & (ushort)NodeFlags.Valid) == 0 || (f & (ushort)NodeFlags.Deleted) != 0) continue;
            if ((f & (ushort)NodeFlags.IsDir) != 0)
            {
                uint cd = store.DirIdOf[c];
                if (cd == NodeStore.None) continue;
                size += dirs.TotSize[cd];
                alloc += dirs.TotAlloc[cd];
                files += dirs.Files[cd];
                subdirs += dirs.Dirs[cd] + 1;
                errors += dirs.Errors[cd];
                if (dirs.LatestMTime[cd] > mtime) mtime = dirs.LatestMTime[cd];
            }
            else if ((f & (ushort)NodeFlags.HardLinkSecondary) == 0)
            {
                size += store.Size[c];
                alloc += store.Alloc[c];
                files++;
                if (store.MTime[c] > mtime) mtime = store.MTime[c];
            }
        }
        dirs.TotSize[dirId] = size;
        dirs.TotAlloc[dirId] = alloc;
        dirs.Files[dirId] = files;
        dirs.Dirs[dirId] = subdirs;
        dirs.Errors[dirId] = errors;
        dirs.LatestMTime[dirId] = mtime;
        dirs.Pending[dirId] = 0;
    }

    /// <summary>Contribution of one node to its parent's totals.</summary>
    public readonly record struct Contribution(long Size, long Alloc, int Files, int Dirs, int Errors, long MTime);

    public static Contribution ContributionOf(NodeStore store, uint node)
    {
        ushort f = store.Flags[node];
        if ((f & (ushort)NodeFlags.Valid) == 0 || (f & (ushort)NodeFlags.Deleted) != 0) return default;
        if ((f & (ushort)NodeFlags.IsDir) != 0)
        {
            uint d = store.DirIdOf[node];
            if (d == NodeStore.None) return default;
            var dirs = store.Dirs;
            return new(dirs.TotSize[d], dirs.TotAlloc[d], (int)dirs.Files[d], (int)dirs.Dirs[d] + 1, (int)dirs.Errors[d], dirs.LatestMTime[d]);
        }
        if ((f & (ushort)NodeFlags.HardLinkSecondary) != 0) return default;
        return new(store.Size[node], store.Alloc[node], 1, 0, 0, store.MTime[node]);
    }
}
