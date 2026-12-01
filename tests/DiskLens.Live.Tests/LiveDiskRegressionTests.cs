using System.Diagnostics;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Dir;
using DiskLens.Live.Apply;
using DiskLens.Live.Metadata;
using DiskLens.Live.Notify;
using Xunit.Abstractions;

namespace DiskLens.Live.Tests;

/// <summary>
/// End-to-end regressions on %TEMP% fixtures, scanned and watched with the directory engine (non-elevated): hard links
/// under the directory watcher, WOF files under re-queries, and out-of-memory on the apply thread.
/// </summary>
public class LiveDiskRegressionTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private static ScanRequest Request(string root) => new() { RootPath = root, Engine = ScanEngineKind.Dir };

    private static uint Resolve(NodeStore s, string rel)
    {
        s.Lock.EnterReadLock();
        try { return new PathResolver(s).ResolveRelative(NodeStore.RootNode, rel); }
        finally { s.Lock.ExitReadLock(); }
    }

    private static (NodeStore Store, DirectoryChangeWatcher Watcher) Watch(TempTree t, Func<NodeStore, IFileMetadataSource>? metadata = null)
    {
        var watcher = new DirectoryChangeWatcher(rescanner: new SubtreeRescanner(_ => new DirScanEngine()), metadataFactory: metadata);
        var session = ScanRunner.Run(Request(t.Root), [new DirScanEngine()], s => watcher.StartEarly(s));
        var store = session.Store!;
        watcher.Attach(store);
        StoreSnapshot.WaitForQuiescence(watcher, TimeSpan.FromMilliseconds(500), Timeout);
        return (store, watcher);
    }

    private bool Ntfs(TempTree t)
    {
        if (VolumeInspector.Inspect(t.Root).IsNtfs) return true;
        output.WriteLine("Skipped: %TEMP% is not on NTFS.");
        return false;
    }

    private static ulong FileIdOf(string path)
    {
        var vol = VolumeInspector.Inspect(path);
        using var src = new NativeFileMetadataSource(path, vol.ClusterSize, vol.IsNtfs, wantFileIds: true);
        Assert.Equal(MetadataStatus.Ok, src.TryQuery(path, out var m));
        return m.FileId;
    }

    [Fact]
    public void Appending_through_the_uncounted_hard_link_updates_the_counted_link()
    {
        using var t = new TempTree("links-append");
        if (!Ntfs(t)) return;
        string p3 = t.File(@"p3\f.bin", 300_000);
        t.Dir("p2");
        Assert.NotEqual(0, TestNative.CreateHardLink(t.P(@"p2\f.bin"), p3, 0));
        var (store, watcher) = Watch(t);
        try
        {
            Assert.True(store.CountHardLinksOnce);
            uint n2 = Resolve(store, @"p2\f.bin"), n3 = Resolve(store, @"p3\f.bin");
            Assert.True(store.IsCounted(n2) != store.IsCounted(n3));
            uint uncountedNode = store.IsCounted(n2) ? n3 : n2;
            string uncounted = store.IsCounted(n2) ? p3 : t.P(@"p2\f.bin");
            using (var fs = new FileStream(uncounted, FileMode.Append, FileAccess.Write)) fs.Write(new byte[700_000]);
            // The notification names only the folder of the link written through. Check right after that batch: much
            // later (~30 s) another notification may reach the counted link's folder, which would hide the defect.
            var deadline = DateTime.UtcNow + Timeout;
            while (Volatile.Read(ref store.Size[uncountedNode]) != 1_000_000 && DateTime.UtcNow < deadline) Thread.Sleep(20);
            StoreSnapshot.WaitForQuiescence(watcher, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(10));
            using (var fresh = StoreSnapshot.FreshDirScan(t.Root))
                Assert.Equal("", StoreSnapshot.Diff(StoreSnapshot.Take(fresh), StoreSnapshot.Take(store)));
            Assert.Equal(1_000_000, store.GetTotalSize(NodeStore.RootNode));
            StoreSnapshot.AssertConsistent(store);
        }
        finally
        {
            watcher.Dispose();
            store.Dispose();
        }
    }

    [Fact]
    public void A_new_hard_link_is_counted_where_a_fresh_scan_counts_it()
    {
        using var t = new TempTree("links-primary");
        if (!Ntfs(t)) return;
        string d1 = t.Dir("d1"), d2 = t.Dir("d2");
        bool d1First = (FileIdOf(d1) & FrnMap.RecordMask) < (FileIdOf(d2) & FrnMap.RecordMask);
        string low = d1First ? "d1" : "d2", high = d1First ? "d2" : "d1";
        string original = t.File(high + @"\f.bin", 100_000);
        var (store, watcher) = Watch(t);
        try
        {
            Assert.True(store.IsCounted(Resolve(store, high + @"\f.bin")));
            // The new link's folder has the smaller record: the engines count the file there.
            Assert.NotEqual(0, TestNative.CreateHardLink(t.P(low + @"\f.bin"), original, 0));
            StoreSnapshot.AssertEventuallyMatches(watcher, store, t.Root, Timeout, freshScan: StoreSnapshot.FreshDirScan);
            Assert.True(store.IsCounted(Resolve(store, low + @"\f.bin")));
            Assert.False(store.IsCounted(Resolve(store, high + @"\f.bin")));
            // And back: the link that took the count is removed.
            System.IO.File.Delete(t.P(low + @"\f.bin"));
            StoreSnapshot.AssertEventuallyMatches(watcher, store, t.Root, Timeout, freshScan: StoreSnapshot.FreshDirScan);
            Assert.True(store.IsCounted(Resolve(store, high + @"\f.bin")));
            StoreSnapshot.AssertConsistent(store);
        }
        finally
        {
            watcher.Dispose();
            store.Dispose();
        }
    }

    private static bool TryCompactWof(string path)
    {
        try
        {
            var psi = new ProcessStartInfo("compact.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("/exe:xpress4k");
            psi.ArgumentList.Add(path);
            using var p = Process.Start(psi)!;
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            return p.WaitForExit(30_000) && p.ExitCode == 0;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    [Fact]
    public void Re_queries_keep_the_wof_flag_the_directory_engine_detected()
    {
        using var t = new TempTree("meta-wof");
        if (!Ntfs(t)) return;
        string f = t.File("wof.txt", 500_000); // one repeated byte: compresses well
        t.File("plain.txt", 500_000);
        if (!TryCompactWof(f))
        {
            output.WriteLine("Skipped: compact /exe is not available here.");
            return;
        }
        using var store = StoreSnapshot.FreshDirScan(t.Root);
        uint n = Resolve(store, "wof.txt");
        if (!store.GetFlags(n).Has(NodeFlags.Wof))
        {
            output.WriteLine("Skipped: the directory engine did not see a WOF file.");
            return;
        }
        output.WriteLine($"scan: alloc {store.Alloc[n]}, flags {store.GetFlags(n)}");
        Assert.True(store.Alloc[n] < 500_000);

        using var src = NativeFileMetadataSource.ForStore(store);
        Assert.Equal(MetadataStatus.Ok, src.TryQuery(f, out var byPath));
        Assert.True(byPath.Flags.Has(NodeFlags.Wof), $"flags {byPath.Flags}, alloc {byPath.Alloc}");
        Assert.Equal(store.Alloc[n], byPath.Alloc);
        Assert.Equal(MetadataStatus.Ok, src.TryQuery(byPath.FileId, 0, out var byId));
        Assert.True(byId.Flags.Has(NodeFlags.Wof));
        Assert.Equal(store.Alloc[n], byId.Alloc);
        Assert.Equal(MetadataStatus.Ok, src.TryQuery(t.P("plain.txt"), out var plain));
        Assert.False(plain.Flags.Has(NodeFlags.Wof));

        // A metadata-only change (a rename) re-queries the file: it stays a WOF file.
        System.IO.File.Move(f, t.P("wof2.txt"));
        var applier = new LiveUpdateApplier(store, src);
        var batch = new PathChangeBatch();
        batch.Add(FileAction.RenamedOldName, "wof.txt");
        batch.Add(FileAction.RenamedNewName, "wof2.txt");
        batch.Complete();
        Assert.True(applier.Apply(batch));
        Assert.Equal(n, Resolve(store, "wof2.txt"));
        Assert.True(store.GetFlags(n).Has(NodeFlags.Wof));
        using var fresh = StoreSnapshot.FreshDirScan(t.Root);
        Assert.Equal("", StoreSnapshot.Diff(StoreSnapshot.Take(fresh), StoreSnapshot.Take(store)));
        Assert.Equal(fresh.GetFlags(Resolve(fresh, "wof2.txt")) & MetadataFlags.DerivedMask, store.GetFlags(n) & MetadataFlags.DerivedMask);
    }

    /// <summary>A metadata source that fails with <see cref="InsufficientMemoryException"/> while <see cref="Throw"/> is set.</summary>
    private sealed class ThrowingSource(NativeFileMetadataSource inner) : IFileMetadataSource, IDisposable
    {
        public volatile bool Throw;

        public MetadataStatus TryQuery(ulong fileId, uint attributesHint, out FileMetadata meta)
        {
            if (Throw) throw new InsufficientMemoryException("commit limit reached");
            return inner.TryQuery(fileId, attributesHint, out meta);
        }

        public MetadataStatus TryQuery(string fullPath, out FileMetadata meta)
        {
            if (Throw) throw new InsufficientMemoryException("commit limit reached");
            return inner.TryQuery(fullPath, out meta);
        }

        public void Dispose() => inner.Dispose();
    }

    [Fact]
    public void Out_of_memory_on_the_apply_thread_marks_the_store_stale_and_the_watcher_keeps_running()
    {
        using var t = new TempTree("oom-apply");
        t.File("a.txt", 10);
        ThrowingSource? source = null;
        var (store, watcher) = Watch(t, s => source = new ThrowingSource(NativeFileMetadataSource.ForStore(s)));
        try
        {
            Assert.NotNull(source);
            Assert.Equal(LiveState.Watcher, watcher.State);
            source!.Throw = true;
            t.File("b.txt", 20);
            var deadline = DateTime.UtcNow + Timeout;
            while (watcher.State != LiveState.Stale && DateTime.UtcNow < deadline) Thread.Sleep(50);
            Assert.Equal(LiveState.Stale, watcher.State);
            Assert.Contains("InsufficientMemoryException", watcher.Counters.LastError, StringComparison.Ordinal);
            source.Throw = false;
            t.File("c.txt", 30);
            while (Resolve(store, "c.txt") == NodeStore.None && DateTime.UtcNow < deadline) Thread.Sleep(50);
            Assert.NotEqual(NodeStore.None, Resolve(store, "c.txt")); // a stale directory watcher still applies changes
            StoreSnapshot.AssertConsistent(store);
        }
        finally
        {
            watcher.Dispose();
            store.Dispose();
            source?.Dispose();
        }
    }
}

/// <summary>The watcher threads never let an exception end the process (plan: every dedicated thread's entry in try/catch).</summary>
public class ThreadFaultTests
{
    [Fact]
    public async Task An_exception_escaping_a_worker_thread_body_is_reported_not_rethrown()
    {
        Exception? seen = null;
        var worker = new WorkerThread("DL-Test", () => throw new InsufficientMemoryException("capacity"), ex => seen = ex);
        worker.Start();
        await worker.Exited.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsType<InsufficientMemoryException>(seen);
    }

    [Fact]
    public void Out_of_memory_on_the_usn_thread_marks_the_store_stale()
    {
        using var usn = new UsnJournalWatcher();
        LiveState? raised = null;
        usn.StateChanged += s => raised = s;
        usn.OnThreadFault(new InsufficientMemoryException("The node capacity of the store is exhausted."));
        Assert.Equal(LiveState.Stale, usn.State);
        Assert.Equal(LiveState.Stale, raised);
        Assert.Contains("Out of memory", usn.Counters.LastError, StringComparison.Ordinal);
        usn.OnThreadFault(new InvalidOperationException("later failure"));
        Assert.Equal(LiveState.Stale, usn.State); // stale stays stale (offered for a rescan)

        using var other = new UsnJournalWatcher();
        other.OnThreadFault(new InvalidOperationException("bug"));
        Assert.Equal(LiveState.Off, other.State);
    }
}
