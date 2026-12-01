using System.Globalization;
using DiskLens.Core.Memory;
using DiskLens.Core.Model;

namespace DiskLens.Core.Tests;

/// <summary>Compact side structures and memory release (wave 4 "mem").</summary>
public class MemoryStructureTests
{
    [Fact]
    public void VirtualArray_growth_is_tight_and_trim_decommits_the_tail()
    {
        using var a = new VirtualArray<long>(1u << 26);
        a.EnsureCommitted(1);
        Assert.Equal(VirtualArray<long>.DefaultMinStep, (uint)a.CommittedBytes); // first step: 1 MB, not 2 MB
        for (uint n = 1; n <= 4_000_000; n += 4093) a.EnsureCommitted(n);
        a.EnsureCommitted(4_000_000);
        long used = 4_000_000L * sizeof(long);
        Assert.True(a.CommittedBytes - used <= used / 8 + 16 * 1024 * 1024, $"slack {a.CommittedBytes - used}");

        a[999] = 7;
        a[3_999_999] = 9;
        long released = a.Trim(1000);
        Assert.True(released > 0);
        Assert.Equal(64 * 1024, a.CommittedBytes); // 1000 longs round up to one 64 KB block
        Assert.Equal(7, a[999]);
        Assert.Equal(0, a.Trim(1000)); // idempotent

        a.EnsureCommitted(4_000_000); // the reservation is kept: grows again, zero-filled
        Assert.Equal(7, a[999]);
        Assert.Equal(0, a[3_999_999]);
    }

    [Fact]
    public void NameStore_dedups_repeated_names_within_and_across_writers()
    {
        // A small pool shares nothing across writers (no 4 MB shared cache for sub-tree rescans and tests)...
        using (var small = new NameStore(1u << 20))
        {
            var s1 = new NameStore.Writer(small);
            var s2 = new NameStore.Writer(small);
            uint p = s1.Append("LICENSE");
            Assert.Equal(p, s1.Append("LICENSE"));    // per-writer cache
            Assert.NotEqual(p, s2.Append("LICENSE")); // no shared cache yet
        }

        // ...a pool past SharedCacheMinChars does.
        using var store = new NameStore(1u << 24);
        store.Reserve((int)NameStore.SharedCacheMinChars);
        var w1 = new NameStore.Writer(store);
        var w2 = new NameStore.Writer(store);
        uint a = w1.Append("LICENSE");
        uint b = w1.Append("LICENSE");          // L1 (same writer)
        uint c = w2.Append("LICENSE");          // L2 (shared)
        uint d = w2.Append("LICENSE.txt");
        uint e = w1.Append("ab");               // too short to de-duplicate: appended as is
        uint f = w1.Append("ab");
        string longName = new('x', 200);       // too long to de-duplicate
        uint g = w1.Append(longName);
        Assert.Equal(a, b);
        Assert.Equal(a, c);
        Assert.NotEqual(a, d);
        Assert.NotEqual(e, f);
        Assert.Equal("LICENSE", store.Get(a, 7).ToString());
        Assert.Equal("LICENSE.txt", store.Get(d, 11).ToString());
        Assert.Equal("ab", store.Get(f, 2).ToString());
        Assert.Equal(longName, store.Get(g, 200).ToString());
        w1.FlushStatistics();
        w2.FlushStatistics();
        Assert.Equal(2, store.DedupHits);
        Assert.Equal(14, store.DedupChars);

        // The store-owned writer (live updates through StoreMutator) de-duplicates too, before and after Trim.
        uint m1 = store.AppendDeduplicated("rename-target.txt");
        store.Trim();
        uint m2 = store.AppendDeduplicated("rename-target.txt");
        uint m3 = store.AppendDeduplicated("other-name.txt");
        Assert.Equal(m1, m2);
        Assert.NotEqual(m1, m3);
        Assert.Equal("other-name.txt", store.Get(m3, 14).ToString());
        Assert.Equal(3, store.DedupHits);
    }

    [Fact]
    public void NameStore_dedup_is_exact_under_concurrency_and_after_trim()
    {
        using var store = new NameStore(1u << 26);
        store.Reserve((int)NameStore.SharedCacheMinChars); // large enough for the shared cache
        // A small vocabulary with colliding-prone variants (same length, one char apart, case variants).
        var vocab = new string[5000];
        for (int i = 0; i < vocab.Length; i++)
            vocab[i] = (i % 7) switch
            {
                0 => "index.js",
                1 => "f" + i.ToString(CultureInfo.InvariantCulture) + ".dll",
                2 => "F" + i.ToString(CultureInfo.InvariantCulture) + ".DLL",
                3 => "resources." + (i % 50).ToString("D3", CultureInfo.InvariantCulture) + ".pri",
                4 => new string((char)('a' + i % 26), 3 + i % 90),
                5 => "çğış-" + (i % 11).ToString(CultureInfo.InvariantCulture),
                _ => "amd64_microsoft-windows-component_" + (i % 300).ToString("x8", CultureInfo.InvariantCulture),
            };
        const int Threads = 8, PerThread = 40_000;
        var results = new (int Word, uint Off)[Threads][];
        var threads = new Thread[Threads];
        for (int t = 0; t < Threads; t++)
        {
            int tid = t;
            threads[t] = new Thread(() =>
            {
                var w = new NameStore.Writer(store);
                var rng = new Random(1234 + tid);
                var r = new (int, uint)[PerThread];
                for (int i = 0; i < PerThread; i++)
                {
                    int word = rng.Next(vocab.Length);
                    r[i] = (word, w.Append(vocab[word]));
                }
                w.FlushStatistics();
                results[tid] = r;
            });
            threads[t].Start();
        }
        foreach (var th in threads) th.Join();

        long refChars = 0;
        foreach (var r in results)
            foreach (var (word, off) in r)
            {
                Assert.Equal(vocab[word], store.Get(off, vocab[word].Length).ToString());
                refChars += vocab[word].Length;
            }
        long pooled = store.UsedChars - NameStore.SharedCacheMinChars;
        Assert.True(pooled < refChars / 4, $"pool {pooled} chars for {refChars} referenced");
        Assert.True(store.DedupHits > Threads * PerThread / 2);

        // Trim drops the shared cache and decommits the unused tail; later writers keep working.
        long before = store.CommittedBytes;
        store.Trim();
        Assert.True(store.CommittedBytes <= before);
        var late = new NameStore.Writer(store);
        uint x = late.Append("after-trim.txt");
        uint y = late.Append("after-trim.txt");
        Assert.Equal(x, y);
        Assert.Equal("after-trim.txt", store.Get(x, 14).ToString());
        foreach (var (word, off) in results[0]) Assert.Equal(vocab[word], store.Get(off, vocab[word].Length).ToString());
    }

    [Fact]
    public void LinkCountTable_is_sparse_with_default_one()
    {
        var t = new LinkCountTable();
        Assert.Equal(1, t[0]);
        Assert.Equal(1, t[123_456]);
        t[5] = 1;                    // a 1 on an empty table stores nothing
        Assert.Equal(0, t.Count);
        Assert.Equal(0, t.AllocatedBytes);

        for (uint n = 0; n < 50_000; n += 3) t[n] = (ushort)(2 + n % 7);
        Assert.Equal(16_667, t.Count);
        for (uint n = 0; n < 50_000; n++) Assert.Equal(n % 3 == 0 ? (ushort)(2 + n % 7) : (ushort)1, t[n]);

        t[3] = 1;                    // back to 1: kept in place, reads 1
        t[6] = 40;
        Assert.Equal(1, t[3]);
        Assert.Equal(40, t[6]);
        t[NodeStore.None] = 5;       // ignored
        Assert.Equal(1, t[NodeStore.None]);

        long big = t.AllocatedBytes;
        t.EnsureCapacity(200_000);
        Assert.True(t.AllocatedBytes > big);
        t.Trim();
        Assert.True(t.AllocatedBytes <= big);
        Assert.Equal(40, t[6]);
        Assert.Equal((ushort)(2 + 49_998 % 7), t[49_998]);
    }

    [Fact]
    public void LinkCountTable_concurrent_writers_and_readers()
    {
        var t = new LinkCountTable();
        int readerErrors = 0;
        bool done = false;
        var reader = new Thread(() =>
        {
            while (!Volatile.Read(ref done))
                for (uint n = 0; n < 80_000; n += 101)
                {
                    ushort v = t[n];
                    if (v != 1 && v != (ushort)(2 + n % 5)) Interlocked.Increment(ref readerErrors);
                }
        });
        reader.Start();
        Parallel.For(0, 8, k =>
        {
            for (uint n = (uint)k; n < 80_000; n += 8)
                if (n % 2 == 0) t[n] = (ushort)(2 + n % 5);
        });
        Volatile.Write(ref done, true);
        reader.Join();
        Assert.Equal(0, readerErrors);
        Assert.Equal(40_000, t.Count);
        for (uint n = 0; n < 80_000; n++) Assert.Equal(n % 2 == 0 ? (ushort)(2 + n % 5) : (ushort)1, t[n]);
    }

    [Fact]
    public void HardLinkIndex_frozen_groups_and_live_changes()
    {
        using var h = new HardLinkIndex();
        h.Add(77, 1, 2);
        h.Add(10, 5, 6);
        h.Add(77, 1, 3);
        h.Add(77, 1, 2);             // duplicate sighting
        h.Add(10, 5, 7);
        h.Add(99, 8, 9);
        h.Compact();

        Assert.Equal(3, h.Count);
        Assert.Equal(8, h.MemberCount);
        Assert.True(h.TryGetLinks(77, out var g77));
        Assert.Equal([1u, 2u, 3u], g77);
        Assert.True(h.TryGetLinks(10, out var g10));
        Assert.Equal([5u, 6u, 7u], g10);
        Assert.False(h.TryGetLinks(11, out _));

        // Removing down to one member dissolves the group.
        h.Remove(99, 9);
        Assert.False(h.TryGetLinks(99, out _));
        Assert.Equal(2, h.Count);

        // Live changes after the freeze: an existing frozen group moves to the dictionary, a new one is created.
        h.Add(77, 1, 4);
        h.Add(500, 20, 21);
        Assert.True(h.TryGetLinks(77, out g77));
        Assert.Equal([1u, 2u, 3u, 4u], g77);
        Assert.True(h.TryGetLinks(500, out var g500));
        Assert.Equal([20u, 21u], g500);
        h.Remove(10, 6);
        Assert.True(h.TryGetLinks(10, out g10));
        Assert.Equal([5u, 7u], g10);
        Assert.Equal(3, h.Count);
        Assert.Equal(8, h.MemberCount);

        var snap = h.Snapshot().ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.Equal(3, snap.Count);
        Assert.Equal([1u, 2u, 3u, 4u], snap[77]);
        var visited = new Dictionary<ulong, uint[]>();
        h.ForEachGroup(ref visited, static (ref Dictionary<ulong, uint[]> v, ulong id, ReadOnlySpan<uint> m) => v[id] = m.ToArray());
        Assert.Equal(snap.Keys.Order(), visited.Keys.Order());
        foreach (var kv in snap) Assert.Equal(kv.Value, visited[kv.Key]);
        Assert.True(h.AllocatedBytes > 0);
    }

    [Fact]
    public void HardLinkIndex_many_groups_keep_insertion_order()
    {
        using var h = new HardLinkIndex();
        const int Groups = 20_000;
        for (int round = 1; round <= 3; round++)
            for (int g = Groups - 1; g >= 0; g--)
                h.Add((ulong)g * 7919, (uint)(g * 10), (uint)(g * 10 + round));
        Assert.Equal(Groups, h.Count);
        Assert.Equal(Groups * 4, h.MemberCount);
        for (int g = 0; g < Groups; g += 37)
        {
            Assert.True(h.TryGetLinks((ulong)g * 7919, out var m));
            Assert.Equal([(uint)(g * 10), (uint)(g * 10 + 1), (uint)(g * 10 + 2), (uint)(g * 10 + 3)], m);
        }
    }

    [Fact]
    public void FrnMap_trim_keeps_claimed_and_bulk_filled_records()
    {
        using var claimed = new FrnMap(1u << 24);
        Assert.True(claimed.TryClaim((3UL << 48) | 100_000, 7, out _));
        claimed.Trim();
        Assert.Equal(7u, claimed.Get(100_000));
        Assert.Equal(7u, claimed.GetExact((3UL << 48) | 100_000));

        // Bulk builders (MFT) write the arrays directly; EnsureRecords makes the trim keep those records.
        using var bulk = new FrnMap(1u << 24);
        bulk.EnsureRecords(300_000);
        bulk.NodePlusOne[250_000] = 42 + 1;
        bulk.Seq[250_000] = 9;
        Assert.Equal(300_000, bulk.RecordEnd);
        long released = bulk.Trim();
        Assert.True(released >= 0);
        Assert.True(bulk.NodePlusOne.CommittedCount >= 300_000);
        Assert.Equal(42u, bulk.Get(250_000));
        Assert.Equal(42u, bulk.GetExact((9UL << 48) | 250_000));
        Assert.Equal(NodeStore.None, bulk.Get(299_999));
    }

    [Fact]
    public void HardLinkIndex_freeze_matches_a_dictionary_of_lists()
    {
        // Reference model: the former Dictionary<fileId, List<node>> (first link first, insertion order, no duplicates).
        var rng = new Random(7);
        var model = new Dictionary<ulong, List<uint>>();
        using var h = new HardLinkIndex();
        for (int i = 0; i < 60_000; i++)
        {
            ulong id = (ulong)rng.Next(4000) * 0x1_0000_0001UL; // ids above 32 bits, many sightings per group
            uint first = (uint)(id % 7919);
            uint node = (uint)rng.Next(5000);
            h.Add(id, first, node);
            if (!model.TryGetValue(id, out var list)) model[id] = list = [first];
            if (!list.Contains(node)) list.Add(node);
        }
        Assert.Equal(model.Count, h.Count);
        Assert.Equal(model.Values.Sum(l => l.Count), h.MemberCount);
        foreach (var (id, list) in model)
        {
            Assert.True(h.TryGetLinks(id, out var got));
            Assert.Equal(list, got);
        }
        var seen = 0;
        h.ForEachGroup(ref seen, (ref int s, ulong id, ReadOnlySpan<uint> m) =>
        {
            Assert.Equal(model[id], m.ToArray());
            s++;
        });
        Assert.Equal(model.Count, seen);
    }

    [Fact]
    public void HardLinkIndex_node_lookup_follows_frozen_and_live_changes()
    {
        using var h = new HardLinkIndex();
        h.Add(77, 1, 2);
        h.Add(77, 1, 3);
        h.Add(10, 5, 6);
        h.Add(99, 8, 9);
        h.Add(40, 30, 31);
        h.Compact();
        Assert.False(h.TryGetGroupOf(4, out _));
        h.PrepareNodeLookup();
        h.PrepareNodeLookup(); // idempotent
        foreach (uint n in new uint[] { 1, 2, 3 }) Assert.Equal(77UL, GroupOf(h, n));
        Assert.Equal(10UL, GroupOf(h, 5));
        Assert.Equal(10UL, GroupOf(h, 6));
        Assert.False(h.IsMember(4));
        Assert.False(h.IsMember(uint.MaxValue - 1));

        // Frozen removals: the removed member leaves; a dissolved group's survivor too.
        h.Remove(77, 2);
        Assert.False(h.IsMember(2));
        Assert.Equal(77UL, GroupOf(h, 1));
        h.Remove(99, 9);
        Assert.False(h.IsMember(9));
        Assert.False(h.IsMember(8));

        // A frozen group changed live moves to the dictionary: its members are still found, the new one too.
        h.Add(10, 5, 7);
        foreach (uint n in new uint[] { 5, 6, 7 }) Assert.Equal(10UL, GroupOf(h, n));
        // A new live group, then its dissolution.
        h.Add(500, 20, 21);
        Assert.Equal(500UL, GroupOf(h, 20));
        Assert.Equal(500UL, GroupOf(h, 21));
        h.Remove(500, 21);
        Assert.False(h.IsMember(21));
        Assert.False(h.IsMember(20));
        Assert.False(h.TryGetLinks(500, out _));
        // A live group losing one of three members keeps the others.
        h.Remove(10, 6);
        Assert.False(h.IsMember(6));
        Assert.Equal(10UL, GroupOf(h, 5));
        Assert.Equal(10UL, GroupOf(h, 7));

        // A node in two groups (frozen 40 and live 600, then live 700): reported one group at a time, live first.
        h.Add(600, 30, 60);
        Assert.Equal(600UL, GroupOf(h, 30));
        h.Add(700, 30, 70);
        Assert.Equal(600UL, GroupOf(h, 30));
        h.Remove(600, 30);
        Assert.Equal(700UL, GroupOf(h, 30));
        Assert.False(h.IsMember(60)); // 600 dissolved
        h.Remove(700, 30);
        Assert.Equal(40UL, GroupOf(h, 30));
        h.Remove(40, 30);
        Assert.False(h.IsMember(30));
        Assert.False(h.IsMember(31));
        Assert.True(h.AllocatedBytes > 0);

        static ulong GroupOf(HardLinkIndex h, uint node)
        {
            Assert.True(h.TryGetGroupOf(node, out ulong id), $"node {node} is in a group");
            return id;
        }
    }

    [Fact]
    public void HardLinkIndex_node_lookup_matches_a_model_under_random_changes()
    {
        // Model: file id → members (first link first, no duplicates); a group of one or none dissolves.
        var rng = new Random(11);
        var model = new Dictionary<ulong, List<uint>>();
        using var h = new HardLinkIndex();
        void Add(ulong id, uint first, uint node)
        {
            h.Add(id, first, node);
            if (!model.TryGetValue(id, out var list)) model[id] = list = [first];
            if (!list.Contains(node)) list.Add(node);
        }
        void Remove(ulong id, uint node)
        {
            h.Remove(id, node);
            if (!model.TryGetValue(id, out var list)) return;
            list.Remove(node);
            if (list.Count <= 1) model.Remove(id);
        }
        // Scan: 3000 groups of 2..4 links over 20k nodes, a few nodes in two groups.
        for (int g = 0; g < 3000; g++)
        {
            ulong id = (ulong)g * 0x1_0000_0003UL + 5;
            uint first = (uint)rng.Next(20_000);
            int links = 1 + rng.Next(3);
            for (int i = 0; i < links; i++) Add(id, first, (uint)rng.Next(20_000));
        }
        h.Compact();
        Check();
        h.PrepareNodeLookup();
        // Live: adds to existing and new groups, removals of members and non-members.
        for (int step = 0; step < 6000; step++)
        {
            ulong id = rng.Next(4) == 0 ? (ulong)(10_000 + rng.Next(500)) : (ulong)rng.Next(3000) * 0x1_0000_0003UL + 5;
            uint node = (uint)rng.Next(20_000);
            if (rng.Next(2) == 0) Add(id, (uint)rng.Next(20_000), node);
            else if (model.TryGetValue(id, out var list) && rng.Next(4) != 0) Remove(id, list[rng.Next(list.Count)]);
            else Remove(id, node);
            if (step % 1000 == 999) Check();
        }
        Check();

        void Check()
        {
            var groupsOf = new Dictionary<uint, HashSet<ulong>>();
            foreach (var (id, list) in model)
                foreach (uint n in list)
                {
                    if (!groupsOf.TryGetValue(n, out var set)) groupsOf[n] = set = [];
                    set.Add(id);
                }
            Assert.Equal(model.Count, h.Count);
            for (uint n = 0; n < 20_000; n++)
            {
                bool member = h.TryGetGroupOf(n, out ulong id);
                Assert.Equal(groupsOf.ContainsKey(n), member);
                if (member) Assert.Contains(id, groupsOf[n]);
            }
        }
    }

    [Fact]
    public void ReparseTagTable_behaves_like_a_dictionary()
    {
        var t = new ReparseTagTable();
        Assert.False(t.TryGetValue(1, out _));
        Assert.Throws<KeyNotFoundException>(() => t[1]);
        var expected = new Dictionary<uint, uint>();
        for (uint n = 0; n < 30_000; n += 2)
        {
            t[n] = 0x8000_0017u + n;
            expected[n] = 0x8000_0017u + n;
        }
        for (uint n = 0; n < 30_000; n += 6)
        {
            Assert.True(t.TryRemove(n, out uint tag));
            Assert.Equal(0x8000_0017u + n, tag);
            expected.Remove(n);
        }
        Assert.False(t.TryRemove(1, out _));
        for (uint n = 0; n < 3000; n += 6)  // re-add over tombstones
        {
            t[n] = 0xA000_0003u;
            expected[n] = 0xA000_0003u;
        }
        t[4] = 0x9000_001Au;          // overwrite
        expected[4] = 0x9000_001Au;

        Assert.Equal(expected.Count, t.Count);
        foreach (var kv in expected) Assert.Equal(kv.Value, t[kv.Key]);
        Assert.True(t.ContainsKey(4));
        Assert.False(t.ContainsKey(6 * 1000 + 6));
        var enumerated = t.ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.Equal(expected.Count, enumerated.Count);
        foreach (var kv in expected) Assert.Equal(kv.Value, enumerated[kv.Key]);
        Assert.Throws<ArgumentOutOfRangeException>(() => t[NodeStore.None] = 1);
    }

    [Fact]
    public void ScanRunner_reports_finalize_stats_and_releases_memory_on_request()
    {
        string root = Path.Combine(Path.GetTempPath(), "dl-mem-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "a"));
        File.WriteAllBytes(Path.Combine(root, "a", "x.bin"), new byte[100]);
        File.WriteAllBytes(Path.Combine(root, "y.bin"), new byte[10]);
        try
        {
            foreach (bool release in new[] { true, false })
            {
                var request = new Scanning.ScanRequest
                {
                    RootPath = Scanning.PathNormalizer.Normalize(root),
                    Options = new Scanning.ScanOptions { ReleaseMemoryAfterScan = release },
                };
                var s = Scanning.ScanRunner.Run(request, [new Scanning.ReferenceWalker()]);
                using var store = s.Store!;
                Assert.Equal(Scanning.ScanPhase.Complete, s.Phase);
                Assert.Equal(StorePhase.Complete, store.Phase);
                Assert.True(s.FinalizeStats.Slices >= 1);
                Assert.True(s.FinalizeStats.MaxLockTime <= s.FinalizeStats.TotalLockTime);
                Assert.True(s.FinalizeStats.ReleasedBytes > 0); // a tiny store commits far more than it uses
                if (release) Assert.True(s.ReleaseMemoryMs > 0);
                else Assert.Equal(0, s.ReleaseMemoryMs);
                Assert.Equal(110, store.Dirs.TotSize[0]);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Finalize_sorts_big_and_sliced_directories_in_place_and_trims()
    {
        // One directory bigger than a whole slice, then enough small directories to need several slices.
        int bigCount = StoreFinalizer.SliceSlots + 1234;
        using var s = new NodeStore(@"X:\", 1u << 22);
        s.CreateRoot();
        var names = new NameStore.Writer(s.Names);
        using var batch = new DirectoryBatch();
        batch.Clear();
        ref var bigDir = ref batch.Add("big");
        bigDir.Flags = NodeFlags.IsDir;
        for (int i = 0; i < 600; i++)
        {
            ref var e = ref batch.Add("d" + i.ToString(CultureInfo.InvariantCulture));
            e.Flags = NodeFlags.IsDir;
        }
        var root = DirectoryPublisher.Publish(s, NodeStore.RootDir, batch, names, dedupHardLinks: false);

        var rng = new Random(42);
        for (int d = 0; d < root.SubdirCount; d++)
        {
            batch.Clear();
            int files = d == 0 ? bigCount : 1 + rng.Next(3000);
            for (int i = 0; i < files; i++)
            {
                ref var e = ref batch.Add("f" + (i % 5000).ToString(CultureInfo.InvariantCulture) + ".bin");
                e.Size = rng.Next(1_000_000);
                e.Alloc = e.Size;
            }
            DirectoryPublisher.Publish(s, root.FirstChildDir + (uint)d, batch, names, dedupHardLinks: false);
        }

        var before = new Dictionary<uint, uint[]>();
        for (uint d = 0; d < s.Dirs.Count; d++) before[d] = s.GetChildren(d).ToArray();
        long committedBefore = s.CommittedBytes;

        StoreFinalizer.Finalize(s, out var stats);

        Assert.Equal(StorePhase.Complete, s.Phase);
        Assert.True(stats.Slices >= 2, $"slices={stats.Slices}");
        Assert.True(stats.ReleasedBytes > 0);
        Assert.True(s.CommittedBytes < committedBefore);
        for (uint d = 0; d < s.Dirs.Count; d++)
        {
            var ch = s.GetChildren(d);
            Assert.Equal(before[d].Order(), ch.ToArray().Order()); // same members
            for (int i = 1; i < ch.Length; i++)
                Assert.True(StoreFinalizer.SortWeight(s, ch[i - 1]) >= StoreFinalizer.SortWeight(s, ch[i]));
        }

        // The store keeps growing after the trim (live updates).
        s.Lock.EnterWriteLock();
        try
        {
            uint f = StoreMutator.AddFile(s, root.FirstChildDir + 1, "late.txt", 0, 5, 4096, 1);
            Assert.Equal("late.txt", s.GetNameString(f));
        }
        finally
        {
            s.Lock.ExitWriteLock();
        }
    }
}
