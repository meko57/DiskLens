using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Dir;
using DiskLens.Live.Apply;
using DiskLens.Live.Metadata;
using DiskLens.Live.Notify;

namespace DiskLens.Live.Tests;

/// <summary>
/// Rescan engine wrapper like the App's capacity-hint engine: runs the inner engine with the node capacity
/// <c>capacity(run, requested hint)</c> chooses (run counts from 1) and forwards its store and notice.
/// </summary>
internal sealed class CapacityEngine(IScanEngine inner, Func<int, uint, uint> capacity) : IScanEngine
{
    public int Runs;
    public readonly List<uint> Hints = new();
    public string Name => inner.Name;

    public bool CanScan(ScanRequest request, VolumeInfo volume, out string? reason) => inner.CanScan(request, volume, out reason);

    public async Task RunAsync(ScanSession session, CancellationToken ct)
    {
        int run = Interlocked.Increment(ref Runs);
        uint hint = capacity(run, session.Request.NodeCapacityHint);
        lock (Hints) Hints.Add(session.Request.NodeCapacityHint);
        var innerSession = new ScanSession(session.Request with { NodeCapacityHint = hint }, session.Volume);
        innerSession.StoreAvailable += (_, s) => session.PublishStore(s);
        try
        {
            await inner.RunAsync(innerSession, ct).ConfigureAwait(false);
        }
        finally
        {
            if (innerSession.Notice != null) session.Notice = innerSession.Notice;
        }
    }
}

/// <summary>Engine whose scan fails with <see cref="InsufficientMemoryException"/> (a store pool's capacity, the commit limit).</summary>
internal sealed class OutOfMemoryEngine : IScanEngine
{
    public int Runs;
    public string Name => "Oom";

    public bool CanScan(ScanRequest request, VolumeInfo volume, out string? reason)
    {
        reason = null;
        return true;
    }

    public Task RunAsync(ScanSession session, CancellationToken ct)
    {
        Interlocked.Increment(ref Runs);
        var s = new NodeStore(session.Request.RootPath, 1u << 12) { EngineName = Name };
        s.CreateRoot();
        session.PublishStore(s);
        throw new InsufficientMemoryException("The node capacity of the store is exhausted.");
    }
}

/// <summary>
/// A subtree rescan that stops early (out of temporary-store capacity or memory) must never be merged: the merge would
/// delete everything the scan did not reach. Its store is sized from the live subtree, retried once with the largest
/// capacity, and otherwise reported (<see cref="LiveUpdateApplier.StaleReason"/>, watcher state Stale).
/// </summary>
public class RescanCapacityTests
{
    // 3005 files: a temporary store of 1024 nodes runs out (its arrays are reserved in 64 KB steps, so the real limit
    // lies above 1024 nodes; this tree passes it).
    private const int Dirs = 30, FilesPerDir = 100;

    private static void BuildTree(TempTree t)
    {
        for (int d = 0; d < Dirs; d++)
            for (int f = 0; f < FilesPerDir; f++)
                t.File($@"d{d:D2}\f{f:D3}.txt", 100);
        for (int f = 0; f < 5; f++) t.File($"root{f}.txt", 10);
    }

    private static string Diff(NodeStore expected, NodeStore actual) =>
        StoreSnapshot.Diff(StoreSnapshot.Take(expected), StoreSnapshot.Take(actual));

    [Fact]
    public void A_rescan_that_runs_out_of_capacity_is_not_merged_and_reports_the_store_stale()
    {
        using var t = new TempTree("rescan-oom");
        BuildTree(t);
        using var store = StoreSnapshot.FreshDirScan(t.Root);
        var before = StoreSnapshot.Take(store);
        t.File(@"d00\new.txt", 10); // a change the failed rescan cannot bring in
        var engine = new CapacityEngine(new DirScanEngine(), (_, _) => 1024); // never enough, also on the retry
        using var meta = NativeFileMetadataSource.ForStore(store);
        var applier = new LiveUpdateApplier(store, meta, new SubtreeRescanner(_ => engine));

        Assert.True(applier.RescanDirectories([""])); // not cancelled
        Assert.Equal("", StoreSnapshot.Diff(before, StoreSnapshot.Take(store))); // nothing merged, nothing lost
        Assert.Equal(Dirs * FilesPerDir + 5, store.GetFileCount(NodeStore.RootNode));
        Assert.NotNull(applier.StaleReason);
        Assert.Contains("stopped early", applier.Counters.LastError, StringComparison.Ordinal);
        Assert.Equal(2, engine.Runs); // retried once with the largest capacity
        Assert.Equal(NodeStore.DefaultNodeCapacity, engine.Hints[1]);
        StoreSnapshot.AssertConsistent(store);
    }

    [Fact]
    public void A_rescan_store_is_sized_from_the_live_subtree()
    {
        using var t = new TempTree("rescan-size");
        BuildTree(t);
        using var store = StoreSnapshot.FreshDirScan(t.Root);
        t.File(@"d00\new.txt", 10);
        System.IO.File.Delete(t.P(@"d01\f000.txt"));
        // Like the App: 1024 nodes unless the request carries a hint.
        var engine = new CapacityEngine(new DirScanEngine(), (_, hint) => hint != 0 ? hint : 1024);
        using var meta = NativeFileMetadataSource.ForStore(store);
        var applier = new LiveUpdateApplier(store, meta, new SubtreeRescanner(_ => engine));

        Assert.True(applier.RescanDirectories([""]));
        using var fresh = StoreSnapshot.FreshDirScan(t.Root);
        Assert.Equal("", Diff(fresh, store));
        Assert.Null(applier.StaleReason);
        Assert.Equal(1, engine.Runs);
        Assert.True(engine.Hints[0] >= Dirs * FilesPerDir + Dirs, $"hint {engine.Hints[0]}");
        StoreSnapshot.AssertConsistent(store);
    }

    [Fact]
    public void A_rescan_that_runs_out_of_capacity_once_is_retried_with_the_largest_capacity()
    {
        using var t = new TempTree("rescan-retry");
        BuildTree(t);
        using var store = StoreSnapshot.FreshDirScan(t.Root);
        t.File(@"d02\new.txt", 10);
        var engine = new CapacityEngine(new DirScanEngine(), (run, hint) => run == 1 ? 1024 : hint);
        using var meta = NativeFileMetadataSource.ForStore(store);
        var applier = new LiveUpdateApplier(store, meta, new SubtreeRescanner(_ => engine));

        Assert.True(applier.RescanDirectories([""]));
        using var fresh = StoreSnapshot.FreshDirScan(t.Root);
        Assert.Equal("", Diff(fresh, store));
        Assert.Null(applier.StaleReason);
        Assert.Equal(2, engine.Runs);
    }

    [Fact]
    public void The_directory_watcher_marks_the_store_stale_when_a_rescan_cannot_complete()
    {
        using var t = new TempTree("rescan-oom-watch");
        t.File("keep.txt", 10);
        using var outside = new TempTree("rescan-oom-src");
        for (int d = 0; d < 30; d++)
            for (int f = 0; f < 100; f++)
                outside.File($@"big\d{d:D2}\f{f:D3}.txt", 100);
        var engine = new CapacityEngine(new DirScanEngine(), (_, _) => 1024);
        var watcher = new DirectoryChangeWatcher(rescanner: new SubtreeRescanner(_ => engine));
        var session = ScanRunner.Run(new ScanRequest { RootPath = t.Root, Engine = ScanEngineKind.Dir }, [new DirScanEngine()],
            s => watcher.StartEarly(s));
        var store = session.Store!;
        try
        {
            watcher.Attach(store);
            StoreSnapshot.WaitForQuiescence(watcher, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(30));
            Assert.Equal(LiveState.Watcher, watcher.State);
            System.IO.Directory.Move(outside.P("big"), t.P("big")); // moved in: the watcher rescans it
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (watcher.State != LiveState.Stale && DateTime.UtcNow < deadline) Thread.Sleep(100);
            Assert.Equal(LiveState.Stale, watcher.State);
            Assert.Equal(StorePhase.Stale, store.Phase);
            Assert.True(engine.Runs >= 2);
            store.Lock.EnterReadLock();
            try
            {
                uint big = new PathResolver(store).ResolveRelative(NodeStore.RootNode, "big");
                Assert.NotEqual(NodeStore.None, big);
                Assert.Equal(0, store.GetFileCount(big)); // no partial graft
            }
            finally
            {
                store.Lock.ExitReadLock();
            }
            StoreSnapshot.AssertConsistent(store);
        }
        finally
        {
            watcher.Dispose();
            store.Dispose();
        }
    }
}

/// <summary>Rescans on a synthetic store: engine failures, synthetic nodes, MFT size rules.</summary>
public sealed class RescanMergeTests : IDisposable
{
    private readonly SynthStore _st = new();
    private readonly FakeMetadataSource _fake = new();
    private readonly PathChangeBatch _batch = new();

    public RescanMergeTests()
    {
        _st.Dir("A", 100);
        _fake.ByPath["X:"] = FakeMetadataSource.Dir();
        _fake.ByPath[@"X:\A"] = FakeMetadataSource.Dir(Id(100));
    }

    public void Dispose() => _st.Dispose();

    private NodeStore S => _st.S;

    private static ulong Id(uint record) => SynthStore.Frn(record);

    private static FileMetadata FileAt(long size, uint record, long alloc, long mtime = 100)
    {
        var m = FakeMetadataSource.File(size, Id(record), mtime: mtime);
        m.Alloc = alloc;
        return m;
    }

    /// <summary>A rescan engine that scans the fake disk below the requested root (with FileIds, like the directory engine).</summary>
    private FakeEngine DiskEngine() => new(s =>
    {
        s.Frn = new FrnMap(1u << 12);
        string root = s.RootPath.TrimEnd('\\');
        var nodes = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase) { [root] = NodeStore.RootNode };
        var below = _fake.ByPath.Where(kv => kv.Key.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
            .OrderBy(kv => kv.Key.Count(c => c == '\\')).ToList();
        foreach (var (path, m) in below)
        {
            int cut = path.LastIndexOf('\\');
            if (m.Status != MetadataStatus.Ok || !nodes.TryGetValue(path[..cut], out uint p)) continue;
            string leaf = path[(cut + 1)..];
            uint n = m.IsDirectory
                ? StoreMutator.AddDirectory(s, s.DirIdOf[p], leaf, m.Attributes, m.MTime, frn: m.FileId)
                : StoreMutator.AddFile(s, s.DirIdOf[p], leaf, m.Attributes, m.Size, m.Alloc, m.MTime);
            if (m.FileId != 0) s.Frn.Set(m.FileId, n);
            nodes[path] = n;
        }
    });

    private void Apply(LiveUpdateApplier applier)
    {
        _batch.Complete();
        applier.Apply(_batch);
        _batch.Clear();
        StoreSnapshot.AssertConsistent(S);
    }

    [Fact]
    public void A_rescan_engine_out_of_memory_is_reported_instead_of_escaping()
    {
        _st.Complete();
        var engine = new OutOfMemoryEngine();
        var applier = new LiveUpdateApplier(S, _fake, new SubtreeRescanner(_ => engine));
        _fake.ByPath[@"X:\A\moved-in"] = FakeMetadataSource.Dir(Id(150));
        _batch.Add(FileAction.Added, @"A\moved-in"); // a folder that appeared: rescanned
        Apply(applier); // the exception would end the USN thread (and the process)
        Assert.Equal(2, engine.Runs);
        Assert.NotNull(applier.StaleReason);
        Assert.NotEqual(NodeStore.None, _st.Resolve(@"A\moved-in"));

        var scanner = new SubtreeRescanner(_ => new OutOfMemoryEngine());
        Assert.Null(scanner.Scan(@"X:\A", S.Volume, 4096, CancellationToken.None, out string? error, out bool incomplete));
        Assert.True(incomplete);
        Assert.Contains("Out of memory", error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_merge_keeps_synthetic_nodes()
    {
        using var t = new TempTree("rescan-synthetic");
        t.File(@"a\x.bin", 10_000);
        using var store = StoreSnapshot.FreshDirScan(t.Root);
        uint syn, lost;
        store.Lock.EnterWriteLock();
        try
        {
            // The MFT engine's [Orphans] / [NTFS metadata] folders: on no disk listing.
            syn = StoreMutator.AddDirectory(store, NodeStore.RootDir, "[Orphans]", FileAttr.Directory, 0, NodeFlags.Synthetic);
            lost = StoreMutator.AddFile(store, store.DirIdOf[syn], "lost.bin", FileAttr.Archive, 123_456, 126_976, 0);
        }
        finally
        {
            store.Lock.ExitWriteLock();
        }
        long total = store.GetTotalSize(NodeStore.RootNode);
        Assert.Equal(133_456, total);
        t.File(@"a\y.bin", 500);
        using var meta = NativeFileMetadataSource.ForStore(store);
        var applier = new LiveUpdateApplier(store, meta, new SubtreeRescanner(_ => new DirScanEngine()));
        Assert.True(applier.RescanDirectories([""]));
        Assert.True(store.IsLive(syn));
        Assert.True(store.IsLive(lost));
        Assert.Equal(total + 500, store.GetTotalSize(NodeStore.RootNode));
        StoreSnapshot.AssertConsistent(store);
    }

    [Fact]
    public void A_path_answer_on_an_mft_store_is_re_read_by_file_id()
    {
        S.EngineName = "MFT";
        uint f = _st.File(@"A\f", 200, 1000);
        _st.Complete();
        var applier = new LiveUpdateApplier(S, _fake);
        _fake.ByPath[@"X:\A\f"] = FileAt(1500, 200, alloc: 4096); // the unnamed stream only
        _fake.ById[Id(200)] = FileAt(1500, 200, alloc: 12288);    // the MFT record: a non-resident ADS too
        _batch.Add(FileAction.Modified, @"A\f");
        Apply(applier);
        Assert.Equal(1500, S.Size[f]);
        Assert.Equal(12288, S.Alloc[f]);
        Assert.Contains(Id(200), _fake.IdQueries);
    }

    [Fact]
    public void A_directory_engine_rescan_of_an_mft_store_keeps_mft_sizes()
    {
        S.EngineName = "MFT";
        uint same = _st.File(@"A\same", 200, 1000, mtime: 100);
        S.Lock.EnterWriteLock();
        try { StoreMutator.UpdateFile(S, same, 1000, 8192, 100, FileAttr.Archive); } // ADS allocation (MFT rules)
        finally { S.Lock.ExitWriteLock(); }
        uint changed = _st.File(@"A\changed", 201, 2000, mtime: 100);
        _st.Complete();
        var engine = DiskEngine();
        var applier = new LiveUpdateApplier(S, _fake, new SubtreeRescanner(_ => engine));
        // The disk as the directory engine sees it.
        _fake.ByPath[@"X:\A\same"] = FileAt(1000, 200, alloc: 4096);
        _fake.ByPath[@"X:\A\changed"] = FileAt(2500, 201, alloc: 4096, mtime: 200);
        _fake.ByPath[@"X:\A\new"] = FileAt(300, 203, alloc: 4096);
        // Their MFT records.
        _fake.ById[Id(201)] = FileAt(2500, 201, alloc: 16384, mtime: 200);
        _fake.ById[Id(203)] = FileAt(300, 203, alloc: 8192);
        // A removed 8.3 name cannot be mapped: its folder is rescanned.
        _batch.Add(FileAction.Removed, @"A\GONE~1.TXT");
        Apply(applier);
        Assert.Equal(1, engine.Runs);
        uint added = _st.Resolve(@"A\new");
        Assert.NotEqual(NodeStore.None, added);
        Assert.Equal(8192, S.Alloc[same]);      // unchanged: the live (MFT) value stays
        Assert.Equal(2500, S.Size[changed]);
        Assert.Equal(16384, S.Alloc[changed]);  // changed: re-read by FileId
        Assert.Equal(8192, S.Alloc[added]);     // copied: re-read by FileId
        Assert.Equal(8192 + 16384 + 8192, S.Dirs.TotAlloc[S.DirIdOf[_st.Resolve("A")]]);
    }
}
