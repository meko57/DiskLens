using System.Diagnostics;
using DiskLens.Core.Memory;
using DiskLens.Core.Model;
using DiskLens.Core.Interop;

namespace DiskLens.Core.Tests;

public class NodeStoreTests
{
    [Fact]
    public void VirtualArray_grows_and_keeps_pointer()
    {
        using var a = new VirtualArray<long>(1u << 26);
        unsafe
        {
            long* p0 = a.Pointer;
            a.EnsureCommitted(10);
            a[9] = 42;
            a.EnsureCommitted(5_000_000);
            Assert.True(a.CommittedCount >= 5_000_000);
            Assert.Equal((nint)p0, (nint)a.Pointer);
            Assert.Equal(42, a[9]);
            Assert.Equal(0, a[4_999_999]);
        }
    }

    [Fact]
    public void VirtualArray_capacity_exceeded_throws()
    {
        using var a = new VirtualArray<int>(1000);
        Assert.Throws<InsufficientMemoryException>(() => a.EnsureCommitted(1001));
    }

    [Fact]
    public void Single_thread_totals_match_recompute()
    {
        using var s = SyntheticTree.Build(depth: 4, subdirs: 3, files: 5);
        var incremental = SyntheticTree.Snapshot(s);
        Aggregator.RecomputeAll(s);
        var exact = SyntheticTree.Snapshot(s);
        Assert.Equal(exact, incremental);
        Assert.Equal(SyntheticTree.ExpectedFileCount(4, 3, 5), s.Dirs.Files[0]);
        Assert.Equal(0, s.Dirs.Pending[0]);
    }

    [Fact]
    public void Concurrent_writers_with_reader_totals_match_recompute()
    {
        // 12 writers + one reader that checks "published => valid" and monotonic root totals.
        NodeStore? store = null;
        var done = false;
        var readerErrors = 0;
        var reader = new Thread(() =>
        {
            long lastSize = 0;
            while (!Volatile.Read(ref done))
            {
                var s = Volatile.Read(ref store);
                if (s == null || s.NodeCount == 0) continue;
                long size = Volatile.Read(ref s.Dirs.TotSize[0]);
                if (size < lastSize) Interlocked.Increment(ref readerErrors);
                lastSize = size;
                foreach (uint c in s.GetChildren(0))
                    if ((s.Flags[c] & (ushort)NodeFlags.Valid) == 0) Interlocked.Increment(ref readerErrors);
                uint n = s.ReadableNodeCount;
                for (uint i = 0; i < n; i += 997) _ = s.Flags[i];
            }
        });
        reader.Start();
        store = SyntheticTree.Build(depth: 5, subdirs: 4, files: 8, threads: 12);
        Volatile.Write(ref done, true);
        reader.Join();
        using (store)
        {
            Assert.Equal(0, readerErrors);
            var incremental = SyntheticTree.Snapshot(store);
            Aggregator.RecomputeAll(store);
            Assert.Equal(SyntheticTree.Snapshot(store), incremental);
            Assert.Equal(SyntheticTree.ExpectedFileCount(5, 4, 8), store.Dirs.Files[0]);
            for (uint d = 0; d < store.Dirs.Count; d++) Assert.Equal(0, store.Dirs.Pending[d]);
        }
    }

    [Fact]
    public void Finalize_sorts_children_descending()
    {
        using var s = SyntheticTree.Build(depth: 2, subdirs: 3, files: 6);
        StoreFinalizer.Finalize(s);
        Assert.Equal(StorePhase.Complete, s.Phase);
        for (uint d = 0; d < s.Dirs.Count; d++)
        {
            var ch = s.GetChildren(d);
            for (int i = 1; i < ch.Length; i++)
                Assert.True(StoreFinalizer.SortWeight(s, ch[i - 1]) >= StoreFinalizer.SortWeight(s, ch[i]));
        }
    }

    [Fact]
    public void Paths_build_and_resolve_case_insensitively()
    {
        using var s = SyntheticTree.Build(depth: 2, subdirs: 40, files: 2);
        var resolver = new PathResolver(s);
        uint node = resolver.Resolve(@"x:\D3\d39\F1.bin");
        Assert.NotEqual(NodeStore.None, node);
        Assert.Equal(@"X:\d3\d39\f1.BIN", PathBuilder.GetFullPath(s, node));
        Assert.Equal(NodeStore.None, resolver.Resolve(@"X:\d3\nope"));
        Assert.Equal(NodeStore.RootNode, resolver.Resolve(@"X:\"));
    }

    [Fact]
    public void Extension_table_is_case_insensitive_and_turkish_safe()
    {
        var t = new ExtensionTable();
        ushort a = t.GetOrAddForFileName("A.INI");
        ushort b = t.GetOrAddForFileName("b.ini");
        Assert.Equal(a, b);
        Assert.Equal("ini", t.GetName(a)); // never "ını"
        Assert.Equal(ExtensionTable.NoExtension, t.GetOrAddForFileName(".gitignore"));
        Assert.Equal(ExtensionTable.NoExtension, t.GetOrAddForFileName("README"));
        Assert.Equal(ExtensionTable.NoExtension, t.GetOrAddForFileName("x.averyveryverylongext"));
        Assert.Equal("gz", t.GetName(t.GetOrAddForFileName("a.tar.gz")));
        Assert.Equal("çğş", t.GetName(t.GetOrAddForFileName("dosya.ÇĞŞ")));
    }

    [Fact]
    public void Hard_link_dedup_counts_once()
    {
        using var s = new NodeStore(@"X:\", 1u << 16);
        s.CreateRoot();
        s.Frn = new FrnMap(1u << 20);
        var names = new NameStore.Writer(s.Names);
        var batch = new DirectoryBatch();
        ref var a = ref batch.Add("a.dll"); a.Size = 100; a.Alloc = 4096; a.FileId = (1UL << 48) | 77;
        ref var b = ref batch.Add("b.dll"); b.Size = 100; b.Alloc = 4096; b.FileId = (1UL << 48) | 77;
        ref var c = ref batch.Add("c.dll"); c.Size = 5; c.Alloc = 0; c.FileId = 78;
        DirectoryPublisher.Publish(s, 0, batch, names, dedupHardLinks: true);
        Assert.Equal(105, s.Dirs.TotSize[0]);
        Assert.Equal(2u, s.Dirs.Files[0]);
        Assert.True(s.GetFlags(2).Has(NodeFlags.HardLinkSecondary));
        Assert.True(s.HardLinks.TryGetLinks(77, out var links));
        Assert.Equal([1u, 2u], links);
    }

    [Fact]
    [Trait("Category", "Perf")]
    public void Ten_million_synthetic_nodes_fast_and_compact()
    {
        // depth 6, 9 subdirs, 10 files => ~ (1+9+...+9^6)=597,871 dirs * 10 files ≈ 6.0M files + 0.6M dirs
        var sw = Stopwatch.StartNew();
        using var s = SyntheticTree.Build(depth: 6, subdirs: 9, files: 10, threads: Environment.ProcessorCount, capacity: 1u << 25);
        sw.Stop();
        long nodes = s.NodeCount;
        double bytesPerNode = (double)s.CommittedBytes / nodes;
        Assert.True(nodes > 6_000_000, $"nodes={nodes}");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"build took {sw.Elapsed}");
        Assert.True(bytesPerNode < 140, $"bytes/node={bytesPerNode:F1}");
        Assert.Equal(SyntheticTree.ExpectedFileCount(6, 9, 10), s.Dirs.Files[0]);
    }
}
