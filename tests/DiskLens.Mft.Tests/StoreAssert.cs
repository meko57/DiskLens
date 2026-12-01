using DiskLens.Core.Model;

namespace DiskLens.Mft.Tests;

internal static class StoreAssert
{
    /// <summary>Compares every directory total and every node against the brute-force model.</summary>
    public static void MatchesModel(NodeStore store, MftModel model, bool showMeta, bool countOnce)
    {
        var (dirs, nodes) = model.Expected(showMeta, countOnce);
        var resolver = new PathResolver(store);
        foreach (var (path, exp) in dirs)
        {
            uint n = resolver.Resolve(path);
            Assert.True(n != NodeStore.None, "missing directory " + path);
            Assert.True(store.IsDir(n), path);
            Assert.Equal((path, exp.Size), (path, store.GetTotalSize(n)));
            Assert.Equal((path, exp.Alloc), (path, store.GetTotalAlloc(n)));
            Assert.Equal((path, exp.Files), (path, store.GetFileCount(n)));
            Assert.Equal((path, exp.Dirs), (path, store.GetDirCount(n)));
        }
        foreach (var (path, exp) in nodes)
        {
            uint n = resolver.Resolve(path);
            Assert.True(n != NodeStore.None, "missing node " + path);
            Assert.Equal((path, exp.IsDir), (path, store.IsDir(n)));
            if (exp.IsDir) continue;
            Assert.Equal((path, exp.Size), (path, store.Size[n]));
            Assert.Equal((path, exp.Alloc), (path, store.Alloc[n]));
            Assert.Equal((path, exp.Secondary), (path, store.GetFlags(n).Has(NodeFlags.HardLinkSecondary)));
            Assert.Equal((path, exp.LinkCount), (path, (int)store.LinkCount[n]));
        }

        int synthetic = dirs.Keys.Count(k => string.Equals(k, MftModel.Orphans, StringComparison.OrdinalIgnoreCase) ||
                                             string.Equals(k, MftModel.Meta, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1 + nodes.Count + synthetic, CountLive(store));
        AssertStructure(store);
    }

    public static int CountLive(NodeStore store)
    {
        int live = 0;
        uint n = store.ReadableNodeCount;
        for (uint i = 0; i < n; i++)
            if (store.IsLive(i)) live++;
        return live;
    }

    /// <summary>Every node appears exactly once in its parent's child block; DirTable rows are consistent.</summary>
    public static void AssertStructure(NodeStore store)
    {
        uint count = store.ReadableNodeCount;
        var seen = new bool[count];
        long children = 0;
        for (uint d = 0; d < store.Dirs.ReadableCount; d++)
        {
            uint owner = store.Dirs.Node[d];
            Assert.Equal(d, store.DirIdOf[owner]);
            if (d != NodeStore.RootDir) Assert.Equal(store.Dirs.ParentDir[d], store.DirIdOf[store.Parent[owner]]);
            foreach (uint c in store.GetChildren(d))
            {
                Assert.Equal(owner, store.Parent[c]);
                Assert.False(seen[c], "node listed twice");
                seen[c] = true;
                children++;
            }
        }
        Assert.Equal(CountLive(store) - 1, children);
        Assert.Equal(0, store.Dirs.Pending[NodeStore.RootDir]);
    }
}
