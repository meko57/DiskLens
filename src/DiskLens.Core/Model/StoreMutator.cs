namespace DiskLens.Core.Model;

/// <summary>
/// Structural edits for live updates. <b>Every method requires the caller to hold
/// <see cref="NodeStore.Lock"/> in write mode</b> and to call <see cref="NodeStore.BumpVersion"/> once
/// per batch. Totals stay exact: each edit subtracts/adds the node's contribution along the ancestor chain.
/// </summary>
public static class StoreMutator
{
    /// <summary>Adds a file under directory <paramref name="parentDir"/>; returns the new node.</summary>
    public static uint AddFile(NodeStore s, uint parentDir, ReadOnlySpan<char> name, uint attr,
        long size, long alloc, long mtime, NodeFlags flags = NodeFlags.None, ushort linkCount = 1)
    {
        flags &= ~(NodeFlags.IsDir | NodeFlags.Valid);
        uint node = s.ReserveNodes(1);
        uint nameOff = s.Names.AppendDeduplicated(name);
        ushort ext = s.Extensions.GetOrAddForFileName(name);
        s.WriteNode(node, s.Dirs.Node[parentDir], nameOff, Math.Min(name.Length, NameStore.MaxNameLength), ext,
            attr, flags, NodeStore.None, size, alloc, mtime, linkCount);
        AppendChild(s, parentDir, node);
        if ((flags & NodeFlags.HardLinkSecondary) == 0)
        {
            Aggregator.PropagateUp(s.Dirs, parentDir, size, alloc, 1, 0, 0);
            Aggregator.PropagateMaxMTime(s.Dirs, parentDir, mtime);
        }
        return node;
    }

    /// <summary>Adds an empty, complete directory under <paramref name="parentDir"/>; returns the new node.</summary>
    public static uint AddDirectory(NodeStore s, uint parentDir, ReadOnlySpan<char> name, uint attr, long mtime,
        NodeFlags flags = NodeFlags.None, ulong frn = 0)
    {
        flags = (flags | NodeFlags.IsDir) & ~NodeFlags.Valid;
        uint node = s.ReserveNodes(1);
        uint dir = s.Dirs.Reserve(1);
        uint nameOff = s.Names.AppendDeduplicated(name);
        s.Dirs.Node[dir] = node;
        s.Dirs.ParentDir[dir] = parentDir;
        s.Dirs.Frn[dir] = frn;
        s.Dirs.Pending[dir] = 0;
        s.WriteNode(node, s.Dirs.Node[parentDir], nameOff, Math.Min(name.Length, NameStore.MaxNameLength),
            ExtensionTable.NoExtension, attr | Interop.FileAttr.Directory, flags, dir, 0, 0, mtime);
        AppendChild(s, parentDir, node);
        Aggregator.PropagateUp(s.Dirs, parentDir, 0, 0, 0, 1, 0);
        return node;
    }

    /// <summary>Removes a node (and its subtree) from the tree, tombstoning every removed node.</summary>
    public static void Remove(NodeStore s, uint node)
    {
        if (node == NodeStore.RootNode || !s.IsLive(node)) return;
        var c = Aggregator.ContributionOf(s, node);
        uint parentDir = s.DirIdOf[s.Parent[node]];
        Aggregator.PropagateUp(s.Dirs, parentDir, -c.Size, -c.Alloc, -c.Files, -c.Dirs, -c.Errors);
        RemoveChild(s, parentDir, node);
        MarkDeletedSubtree(s, node);
        if (c.MTime > 0 && c.MTime >= s.Dirs.LatestMTime[parentDir]) RecomputeMTimeUp(s, parentDir);
    }

    /// <summary>Moves <paramref name="node"/> under <paramref name="newParentDir"/> (no-op if it would create a cycle).</summary>
    public static bool Move(NodeStore s, uint node, uint newParentDir)
    {
        if (node == NodeStore.RootNode || !s.IsLive(node)) return false;
        uint newParentNode = s.Dirs.Node[newParentDir];
        if (PathBuilder.IsUnder(s, newParentNode, node)) return false;
        uint oldParentDir = s.DirIdOf[s.Parent[node]];
        if (oldParentDir == newParentDir) return true;

        var c = Aggregator.ContributionOf(s, node);
        Aggregator.PropagateUp(s.Dirs, oldParentDir, -c.Size, -c.Alloc, -c.Files, -c.Dirs, -c.Errors);
        RemoveChild(s, oldParentDir, node);
        if (c.MTime > 0 && c.MTime >= s.Dirs.LatestMTime[oldParentDir]) RecomputeMTimeUp(s, oldParentDir);

        s.Parent[node] = newParentNode;
        if (s.IsDir(node)) s.Dirs.ParentDir[s.DirIdOf[node]] = newParentDir;
        AppendChild(s, newParentDir, node);
        Aggregator.PropagateUp(s.Dirs, newParentDir, c.Size, c.Alloc, c.Files, c.Dirs, c.Errors);
        Aggregator.PropagateMaxMTime(s.Dirs, newParentDir, c.MTime);
        return true;
    }

    /// <summary>Renames a node (new name appended to the pool, or an identical name reused; extension id recomputed for files).</summary>
    public static void Rename(NodeStore s, uint node, ReadOnlySpan<char> newName)
    {
        uint off = s.Names.AppendDeduplicated(newName);
        s.NameOff[node] = off;
        s.NameLen[node] = (ushort)Math.Min(newName.Length, NameStore.MaxNameLength);
        if (!s.IsDir(node)) s.ExtId[node] = s.Extensions.GetOrAddForFileName(newName);
    }

    /// <summary>Updates a file's sizes/time/attributes and fixes ancestor totals.</summary>
    public static void UpdateFile(NodeStore s, uint node, long size, long alloc, long mtime, uint attr)
    {
        if (s.IsDir(node) || !s.IsLive(node)) return;
        uint parentDir = s.DirIdOf[s.Parent[node]];
        long oldMtime = s.MTime[node];
        if (s.IsCounted(node))
        {
            long dSize = size - s.Size[node], dAlloc = alloc - s.Alloc[node];
            if (dSize != 0 || dAlloc != 0) Aggregator.PropagateUp(s.Dirs, parentDir, dSize, dAlloc, 0, 0, 0);
        }
        s.Size[node] = size;
        s.Alloc[node] = alloc;
        s.MTime[node] = mtime;
        s.Attr[node] = attr;
        if (!s.IsCounted(node)) return;
        if (mtime > oldMtime) Aggregator.PropagateMaxMTime(s.Dirs, parentDir, mtime);
        else if (mtime < oldMtime && oldMtime >= s.Dirs.LatestMTime[parentDir]) RecomputeMTimeUp(s, parentDir);
    }

    /// <summary>Updates a directory's own attributes and last-write time (does not affect totals).</summary>
    public static void UpdateDirectory(NodeStore s, uint node, uint attr, long mtime)
    {
        if (!s.IsDir(node) || !s.IsLive(node)) return;
        s.Attr[node] = attr | Interop.FileAttr.Directory;
        s.MTime[node] = mtime;
    }

    /// <summary>Promotes/demotes a hard link (secondaries are excluded from totals).</summary>
    public static void SetHardLinkSecondary(NodeStore s, uint node, bool secondary)
    {
        if (s.IsDir(node) || !s.IsLive(node)) return;
        bool isSecondary = s.GetFlags(node).Has(NodeFlags.HardLinkSecondary);
        if (isSecondary == secondary) return;
        uint parentDir = s.DirIdOf[s.Parent[node]];
        if (secondary)
        {
            Aggregator.PropagateUp(s.Dirs, parentDir, -s.Size[node], -s.Alloc[node], -1, 0, 0);
            s.SetFlags(node, NodeFlags.HardLinkSecondary);
            if (s.MTime[node] >= s.Dirs.LatestMTime[parentDir]) RecomputeMTimeUp(s, parentDir);
        }
        else
        {
            s.SetFlags(node, NodeFlags.None, NodeFlags.HardLinkSecondary);
            Aggregator.PropagateUp(s.Dirs, parentDir, s.Size[node], s.Alloc[node], 1, 0, 0);
            Aggregator.PropagateMaxMTime(s.Dirs, parentDir, s.MTime[node]);
        }
    }

    /// <summary>Recomputes LatestMTime from children, walking up while values change.</summary>
    public static void RecomputeMTimeUp(NodeStore s, uint dirId)
    {
        for (uint d = dirId; d != NodeStore.None; d = s.Dirs.ParentDir[d])
        {
            long max = 0;
            foreach (uint c in s.GetChildren(d))
            {
                ushort f = s.Flags[c];
                if ((f & (ushort)NodeFlags.Deleted) != 0) continue;
                long m;
                if ((f & (ushort)NodeFlags.IsDir) != 0)
                {
                    uint cd = s.DirIdOf[c];
                    m = cd == NodeStore.None ? 0 : s.Dirs.LatestMTime[cd];
                }
                else if ((f & (ushort)NodeFlags.HardLinkSecondary) != 0) continue;
                else m = s.MTime[c];
                if (m > max) max = m;
            }
            if (s.Dirs.LatestMTime[d] == max) return;
            s.Dirs.LatestMTime[d] = max;
        }
    }

    /// <summary>Appends <paramref name="node"/> to the child block of <paramref name="dirId"/>, relocating a full block.</summary>
    public static void AppendChild(NodeStore s, uint dirId, uint node)
    {
        var dirs = s.Dirs;
        var pool = s.Children;
        uint count = dirs.ChildCount[dirId];
        uint cap = dirs.ChildCap[dirId];
        if (count == cap)
        {
            uint newCap = Math.Max(4u, count * 2);
            uint start = pool.Reserve((int)newCap);
            if (count > 0) pool.Slots.AsSpan(dirs.ChildStart[dirId], (int)count).CopyTo(pool.Slots.AsSpan(start, (int)count));
            pool.AddWasted(cap);
            dirs.ChildStart[dirId] = start;
            dirs.ChildCap[dirId] = newCap;
        }
        pool.Slots[dirs.ChildStart[dirId] + count] = node;
        Volatile.Write(ref dirs.ChildCount[dirId], count + 1);
    }

    /// <summary>Removes <paramref name="node"/> from the child block of <paramref name="dirId"/> (order preserved).</summary>
    public static bool RemoveChild(NodeStore s, uint dirId, uint node)
    {
        var dirs = s.Dirs;
        uint count = dirs.ChildCount[dirId];
        if (count == 0) return false;
        Span<uint> block = s.Children.Slots.AsSpan(dirs.ChildStart[dirId], (int)count);
        int idx = block.IndexOf(node);
        if (idx < 0) return false;
        block[(idx + 1)..].CopyTo(block[idx..]);
        Volatile.Write(ref dirs.ChildCount[dirId], count - 1);
        return true;
    }

    /// <summary>Tombstones <paramref name="node"/> and every node below it.</summary>
    public static void MarkDeletedSubtree(NodeStore s, uint node)
    {
        var stack = new Stack<uint>();
        stack.Push(node);
        while (stack.Count > 0)
        {
            uint n = stack.Pop();
            s.SetFlags(n, NodeFlags.Deleted);
            if (!s.IsDir(n)) continue;
            uint d = s.DirIdOf[n];
            if (d == NodeStore.None) continue;
            foreach (uint c in s.GetChildren(d)) stack.Push(c);
        }
    }

    /// <summary>Rebuilds the child pool when relocation waste exceeds <paramref name="maxWasteRatio"/>.</summary>
    public static bool CompactIfNeeded(NodeStore s, double maxWasteRatio = 0.25)
    {
        var pool = s.Children;
        if (pool.Used == 0 || pool.Wasted < pool.Used * maxWasteRatio) return false;
        var dirs = s.Dirs;
        uint dirCount = dirs.ReadableCount;
        var fresh = new ChildPool(pool.Slots.Capacity);
        for (uint d = 0; d < dirCount; d++)
        {
            uint count = dirs.ChildCount[d];
            uint cap = Math.Max(count, Math.Min(dirs.ChildCap[d], count + 4));
            uint start = fresh.Reserve((int)cap);
            if (count > 0) pool.Slots.AsSpan(dirs.ChildStart[d], (int)count).CopyTo(fresh.Slots.AsSpan(start, (int)count));
            dirs.ChildStart[d] = start;
            dirs.ChildCap[d] = cap;
        }
        s.SwapChildren(fresh).Dispose();
        return true;
    }
}
