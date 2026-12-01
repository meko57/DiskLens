using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using DiskLens.App.Services;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Dir;
using DiskLens.Live;
using DiskLens.Live.Metadata;

namespace DiskLens.App.Tests;

/// <summary>
/// The App side of the Live wave-3 contract: the store reference and the metadata sources are released when the watcher
/// reports <see cref="LiveUpdateService.Stopped"/> (never on a timing guess, never by blocking the UI thread), a re-root
/// refreshes the directory watcher's scope, and device removal keeps every watcher closed until QUERYREMOVEFAILED.
/// %TEMP% fixtures, directory engine, not elevated.
/// </summary>
public class LiveLifecycleTests
{
    /// <summary>A UI context that only queues: the test pumps it.</summary>
    private sealed class QueueContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));

        public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();

        public void RunAll()
        {
            while (_queue.TryDequeue(out var w)) w.Callback(w.State);
        }
    }

    /// <summary>Stands in for the MFT engine: the store is rooted above the requested folder, ScanRoot is that folder.</summary>
    private sealed class VolumeRootedEngine(string storeRoot) : IScanEngine
    {
        public string Name => "MFT";

        public bool CanScan(ScanRequest request, VolumeInfo volume, out string? reason)
        {
            reason = null;
            return true;
        }

        public async Task RunAsync(ScanSession session, CancellationToken ct)
        {
            var inner = new ScanSession(session.Request with { RootPath = storeRoot, Engine = ScanEngineKind.Dir }, session.Volume);
            inner.StoreAvailable += (_, s) => session.PublishStore(s);
            await new DirScanEngine().RunAsync(inner, ct).ConfigureAwait(false);
            var store = inner.Store!;
            store.ScanRoot = new PathResolver(store).Resolve(session.Request.RootPath);
            Assert.NotEqual(NodeStore.None, store.ScanRoot);
        }
    }

    /// <summary>The directory engine, then stuck (ignoring cancellation, like a kernel call that cannot be cancelled) until the gate opens.</summary>
    private sealed class StuckAfterScanEngine(ManualResetEventSlim scanned, ManualResetEventSlim gate) : IScanEngine
    {
        public string Name => "Dir";

        public bool CanScan(ScanRequest request, VolumeInfo volume, out string? reason)
        {
            reason = null;
            return true;
        }

        public async Task RunAsync(ScanSession session, CancellationToken ct)
        {
            await new DirScanEngine().RunAsync(session, ct).ConfigureAwait(false);
            scanned.Set();
            gate.Wait();
        }
    }

    /// <summary>The directory engine, then running until cancelled, then still busy for a moment (closing its handles).</summary>
    private sealed class RunsUntilCancelledEngine(ManualResetEventSlim scanned, int windDownMs) : IScanEngine
    {
        public string Name => "Dir";

        public bool CanScan(ScanRequest request, VolumeInfo volume, out string? reason)
        {
            reason = null;
            return true;
        }

        public async Task RunAsync(ScanSession session, CancellationToken ct)
        {
            // Always a complete store, also when the scan was cancelled before it started.
            await new DirScanEngine().RunAsync(session, CancellationToken.None).ConfigureAwait(false);
            scanned.Set();
            ct.WaitHandle.WaitOne();
            Thread.Sleep(windDownMs);
        }
    }

    /// <summary>A rescan engine that blocks before scanning, ignoring cancellation, until the gate opens.</summary>
    private sealed class GatedEngine(IScanEngine inner, ManualResetEventSlim entered, ManualResetEventSlim gate) : IScanEngine
    {
        public string Name => inner.Name;

        public bool CanScan(ScanRequest request, VolumeInfo volume, out string? reason) => inner.CanScan(request, volume, out reason);

        public Task RunAsync(ScanSession session, CancellationToken ct)
        {
            entered.Set();
            gate.Wait();
            return inner.RunAsync(session, ct);
        }
    }

    private static (NodeStore Store, ScanSession Session) ScanDir(string path)
    {
        var request = new ScanRequest { RootPath = path, Engine = ScanEngineKind.Dir };
        var session = ScanRunner.Start(request, VolumeInspector.Inspect(path), [new DirScanEngine()]);
        Assert.True(session.Completion.Wait(30_000), "scan");
        Assert.Equal(ScanPhase.Complete, session.Phase);
        return (session.Store!, session);
    }

    /// <summary>Polls (the test thread never blocks on a task: xUnit1031).</summary>
    private static bool Completes(Task task, int timeoutMs = 20_000) => SpinWait.SpinUntil(() => task.IsCompleted, timeoutMs);

    private static T ResultOf<T>(Task<T> task)
    {
        Assert.True(Completes(task), "the task never completed");
        return task.Result;
    }

    private static List<IDisposable> OwnedSources(LiveHost host) =>
        [.. (List<IDisposable>)typeof(LiveHost).GetField("_owned", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!];

    private static bool Pump(QueueContext ui, Func<bool> done, int timeoutMs = 20_000) =>
        SpinWait.SpinUntil(() =>
        {
            ui.RunAll();
            return done();
        }, timeoutMs);

    private static uint Resolve(NodeStore store, string path)
    {
        using var scope = ReadScope.TryEnter(store, 5000);
        Assert.True(scope.Acquired);
        return new PathResolver(store).Resolve(path);
    }

    /// <summary>
    /// True while another handle with read access to <paramref name="folder"/> is open (the directory watcher's
    /// FILE_LIST_DIRECTORY watch handle; the metadata hint handle has attribute access only): an open that shares
    /// nothing then fails with ERROR_SHARING_VIOLATION.
    /// </summary>
    private static bool WatchHandleHeld(string folder)
    {
        using var h = Kernel32.CreateFile(folder, NtAccess.ListDirectory, 0, 0, NtAccess.OpenExisting, NtAccess.FlagBackupSemantics, 0);
        if (!h.IsInvalid) return false;
        Assert.Equal(32, Marshal.GetLastPInvokeError()); // anything else means the probe itself is broken
        return true;
    }

    /// <summary>No watch handle on the folder (retried briefly: an indexer or antivirus may open it for a moment).</summary>
    private static bool Released(string folder) => SpinWait.SpinUntil(() => !WatchHandleHeld(folder), 3000);

    // ---- store lifetime -----------------------------------------------------------------------

    [Fact]
    public void A_dispose_on_the_watcher_thread_releases_the_store_only_after_the_watcher_has_stopped()
    {
        using var dir = new TempDir();
        File.WriteAllBytes(Path.Combine(dir.Path, "a.bin"), new byte[4096]);
        var (store, session) = ScanDir(dir.Path);
        var lease = new StoreLease(store);
        bool uiReleased = false;
        // No UI context: the service raises its events on the watcher's own thread, where Dispose cannot wait for it.
        var host = new LiveHost(ui: null, session.Volume, session.Request.Options);
        try
        {
            Assert.True(host.Bind(lease));
            host.Service.Start(store, session);
            Assert.True(SpinWait.SpinUntil(() => host.Service.State == LiveState.Watcher, 10_000), "state " + host.Service.State);
            var source = (IFileMetadataSource)Assert.Single(OwnedSources(host));
            Assert.Equal(MetadataStatus.Ok, source.TryQuery(dir.Path, out _));

            var seen = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            int once = 0;
            host.Service.BatchApplied += (_, _) =>
            {
                if (Interlocked.Exchange(ref once, 1) != 0) return;
                string? problem = null;
                host.Dispose(); // on the watcher thread: returns at once, the thread finishes this batch first
                if (!host.IsDisposed) problem = "not disposed";
                else if (host.Service.IsStopped || host.IsStopped) problem = "reported stopped while its thread still runs";
                else
                {
                    Thread.Sleep(300); // still inside the batch: nothing may be released meanwhile
                    if (store.IsDisposed) problem = "the store was freed under the running watcher thread";
                    else if (host.BoundLease == null) problem = "the store reference was dropped before the watcher stopped";
                    else if (source.TryQuery(dir.Path, out _) != MetadataStatus.Ok) problem = "the metadata source was disposed under the running watcher";
                }
                seen.TrySetResult(problem);
            };
            lease.Release(); // the UI's reference: only the host keeps the store alive now
            uiReleased = true;
            File.WriteAllBytes(Path.Combine(dir.Path, "b.bin"), new byte[100]);
            Assert.True(Completes(seen.Task), "no batch was applied");
            Assert.Null(ResultOf(seen.Task));

            Assert.True(Completes(host.Stopped), "the host never reported stopped");
            Assert.True(host.Service.IsStopped);
            Assert.True(host.ReleaseDeferred);
            Assert.Null(host.DisposeFailure);
            Assert.True(store.IsDisposed, "the store must go once the watcher stopped (no leak)");
            Assert.Null(host.BoundLease);
            Assert.Empty(OwnedSources(host));
            Assert.Equal(MetadataStatus.Error, source.TryQuery(dir.Path, out _)); // disposed
            Assert.Same(host.Stopped, host.DisposeInBackground());
        }
        finally
        {
            Completes(host.DisposeInBackground());
            if (!uiReleased) lease.Release();
        }
    }

    [Fact]
    public void Background_dispose_never_blocks_the_caller_and_keeps_the_store_while_a_stuck_rescan_runs()
    {
        using var dir = new TempDir();
        File.WriteAllBytes(Path.Combine(dir.Path, "a.bin"), new byte[4096]);
        var (store, session) = ScanDir(dir.Path);
        var lease = new StoreLease(store);
        bool uiReleased = false;
        using var entered = new ManualResetEventSlim();
        using var gate = new ManualResetEventSlim();
        var ui = new QueueContext();
        var host = new LiveHost(ui, session.Volume, session.Request.Options,
            request => new GatedEngine(LiveHost.CreateRescanEngine(request), entered, gate));
        try
        {
            Assert.True(host.Bind(lease));
            host.Service.Start(store, session);
            Assert.True(Pump(ui, () => host.Service.State == LiveState.Watcher), "state " + host.Service.State);
            // A new folder with content gets a subtree rescan, which now hangs in the engine.
            string sub = Path.Combine(dir.Path, "newdir");
            Directory.CreateDirectory(sub);
            File.WriteAllBytes(Path.Combine(sub, "x.bin"), new byte[1000]);
            Assert.True(entered.Wait(20_000), "no subtree rescan started");
            lease.Release();
            uiReleased = true;

            var sw = Stopwatch.StartNew();
            var stopped = host.DisposeInBackground();
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 1000, "DisposeInBackground blocked its caller for " + sw.ElapsedMilliseconds + " ms");
            Assert.Same(stopped, host.DisposeInBackground());
            Assert.False(Completes(stopped, 1500), "reported stopped while the rescan still runs");
            Assert.True(host.IsDisposed);
            Assert.False(host.IsStopped);
            Assert.False(host.Service.IsStopped);
            Assert.False(store.IsDisposed, "the store was freed while the watcher thread was still in a rescan");
            Assert.NotNull(host.BoundLease);
            Assert.NotEmpty(OwnedSources(host));

            gate.Set(); // the call returns; the cancelled rescan is never grafted and the thread exits
            Assert.True(Completes(stopped), "never stopped");
            Assert.True(host.Service.IsStopped);
            Assert.False(host.ReleaseDeferred); // a pool-thread Dispose returns only after the watcher stopped
            Assert.True(store.IsDisposed);
            Assert.Null(host.BoundLease);
            Assert.Empty(OwnedSources(host));
        }
        finally
        {
            gate.Set();
            Completes(host.DisposeInBackground());
            if (!uiReleased) lease.Release();
            ui.RunAll();
        }
    }

    [Fact]
    public void A_host_that_never_started_releases_its_store_when_disposed()
    {
        using var t = new FixtureTree(); // disposed again below: NodeStore.Dispose is idempotent
        var lease = new StoreLease(t.Store);
        var host = new LiveHost(new QueueContext(), new VolumeInfo { RootPath = @"X:\", FileSystem = "NTFS" });
        Assert.True(host.Bind(lease));
        Assert.False(host.Bind(lease)); // one reference per host
        lease.Release();
        Assert.False(t.Store.IsDisposed);
        Assert.True(Completes(host.DisposeInBackground()));
        Assert.True(host.IsStopped);
        Assert.True(t.Store.IsDisposed);
        var other = new StoreLease(new NodeStore(@"Y:\", 1024));
        Assert.False(host.Bind(other)); // disposed: binds nothing
        other.Release();
        Assert.True(other.Store.IsDisposed); // no reference was taken
    }

    [Fact]
    public void Rescan_capacity_covers_the_re_rooted_subtree_and_never_shrinks()
    {
        Assert.Equal(LiveHost.RescanNodeCapacity, LiveHost.RescanCapacityFor(0));
        Assert.Equal(LiveHost.RescanNodeCapacity, LiveHost.RescanCapacityFor(10_000));
        Assert.Equal(1u << 21, LiveHost.RescanCapacityFor(1_000_000)); // 1.25 M + 64 K
        Assert.Equal(1u << 23, LiveHost.RescanCapacityFor(5_000_000));
        Assert.Equal(NodeStore.DefaultNodeCapacity, LiveHost.RescanCapacityFor(250_000_000));
        Assert.Equal(NodeStore.DefaultNodeCapacity, LiveHost.RescanCapacityFor(long.MaxValue));

        var host = new LiveHost(new QueueContext(), new VolumeInfo { RootPath = @"X:\", FileSystem = "NTFS" });
        try
        {
            Assert.Equal(LiveHost.RescanNodeCapacity, host.RescanCapacity);
            Assert.Equal(1u << 23, host.EnsureRescanCapacity(5_000_000));
            Assert.Equal(1u << 23, host.EnsureRescanCapacity(100)); // re-root to a child: the watch may stay on the larger folder
            Assert.Equal(1u << 23, host.RescanCapacity);
        }
        finally
        {
            Assert.True(Completes(host.DisposeInBackground()));
        }
    }

    // ---- re-root -------------------------------------------------------------------------------

    [Fact]
    public void Re_root_to_a_parent_moves_the_directory_watch_so_changes_outside_the_old_folder_reach_the_store()
    {
        using var tree = new TempDir();
        string alpha = Path.Combine(tree.Path, "alpha"), beta = Path.Combine(tree.Path, "beta");
        Directory.CreateDirectory(alpha);
        Directory.CreateDirectory(beta);
        File.WriteAllBytes(Path.Combine(alpha, "a.bin"), new byte[1000]);
        File.WriteAllBytes(Path.Combine(beta, "b.bin"), new byte[2000]);
        var ui = new QueueContext();
        EngineCatalog.EnginesOverride = _ => [new VolumeRootedEngine(tree.Path)];
        var scan = new ScanController(ui);
        try
        {
            var request = new ScanRequest { RootPath = alpha, Engine = ScanEngineKind.Auto };
            scan.Start(request, live: true);
            Assert.True(Pump(ui, () => scan.Session?.Phase == ScanPhase.Complete && scan.Store != null && scan.Live == LiveMode.Watcher),
                "live: " + scan.Live + " " + scan.LiveNotice);
            var store = scan.Store!;
            Assert.Equal("MFT", store.EngineName);
            uint alphaNode = Resolve(store, alpha), betaNode = Resolve(store, beta);
            Assert.Equal(alphaNode, store.ScanRoot);
            var host = scan.LiveHost!;
            var watcher = Assert.IsType<DirectoryChangeWatcher>(host.Service.Current);
            Assert.Equal(alpha, watcher.RootPath, ignoreCase: true);

            // The watch covers alpha only: a file written in beta is never seen, one written in alpha is.
            File.WriteAllBytes(Path.Combine(beta, "before.bin"), new byte[30_000]);
            File.WriteAllBytes(Path.Combine(alpha, "inside.bin"), new byte[5_000]);
            Assert.True(Pump(ui, () => store.GetTotalSize(alphaNode) == 6_000), "alpha: " + store.GetTotalSize(alphaNode));
            Assert.Equal(2_000, store.GetTotalSize(betaNode));

            // Re-root to the parent (what MainForm.TryReRoot does for a path the store already holds).
            scan.ReRoot(tree.Path, request with { RootPath = tree.Path }, NodeStore.RootNode);
            Assert.Equal(NodeStore.RootNode, store.ScanRoot);
            var refresh = scan.LastWatchScopeRefresh;
            Assert.NotNull(refresh);
            Assert.True(Completes(refresh), "the scope refresh never completed");
            Assert.True(ResultOf(refresh), "the watch did not move to the new root");
            Assert.Equal(tree.Path, watcher.RootPath, ignoreCase: true);
            Assert.Equal(LiveHost.RescanCapacityFor(store.GetFileCount(NodeStore.RootNode) + store.GetDirCount(NodeStore.RootNode) + 1),
                host.RescanCapacity);

            // The moved watch rescans the new root once (what happened outside the old folder) and then follows it live.
            Assert.True(Pump(ui, () => store.GetTotalSize(betaNode) == 32_000), "beta after the move: " + store.GetTotalSize(betaNode));
            File.WriteAllBytes(Path.Combine(beta, "after.bin"), new byte[400_000]);
            Assert.True(Pump(ui, () => store.GetTotalSize(betaNode) == 432_000), "beta live: " + store.GetTotalSize(betaNode));
            Assert.Equal(store.GetTotalSize(alphaNode) + store.GetTotalSize(betaNode), store.GetTotalSize(NodeStore.RootNode));
            Assert.Equal(LiveMode.Watcher, scan.Live);

            // Back down into alpha: inside the watched folder, so the watch stays where it is.
            scan.ReRoot(alpha, request, alphaNode);
            Assert.True(Completes(scan.LastWatchScopeRefresh!));
            Assert.False(ResultOf(scan.LastWatchScopeRefresh!));
            Assert.Equal(tree.Path, watcher.RootPath, ignoreCase: true);
        }
        finally
        {
            EngineCatalog.EnginesOverride = null;
            scan.Dispose();
            ui.RunAll();
        }
    }

    [Fact]
    public void Re_root_without_a_live_watcher_starts_no_scope_refresh()
    {
        using var t = new FixtureTree();
        var lease = new StoreLease(t.Store, initialRefs: 2);
        var scan = new ScanController(new QueueContext());
        try
        {
            typeof(ScanController).GetProperty(nameof(ScanController.Current))!.SetValue(scan, lease);
            scan.ReRoot(@"X:\big", new ScanRequest { RootPath = @"X:\big" }, t.Big);
            Assert.Equal(t.Big, t.Store.ScanRoot);
            Assert.Null(scan.LastWatchScopeRefresh);
        }
        finally
        {
            scan.Dispose();
            lease.Release();
        }
    }

    // ---- device removal ------------------------------------------------------------------------

    [Fact]
    public void Query_remove_cancels_the_scan_on_the_volume_and_waits_for_it_before_answering()
    {
        using var tree = new TempDir();
        File.WriteAllBytes(Path.Combine(tree.Path, "a.bin"), new byte[4096]);
        using var scanned = new ManualResetEventSlim();
        var ui = new QueueContext();
        EngineCatalog.EnginesOverride = _ => [new RunsUntilCancelledEngine(scanned, windDownMs: 400)];
        var scan = new ScanController(ui);
        try
        {
            scan.Start(new ScanRequest { RootPath = tree.Path, Engine = ScanEngineKind.Dir }, live: true);
            Assert.True(scanned.Wait(20_000), "scan");
            Assert.True(Pump(ui, () => scan.Session != null && scan.Store != null && scan.LiveHost != null), "store shown");
            var session = scan.Session!;
            Assert.True(WatchHandleHeld(tree.Path));

            var sw = Stopwatch.StartNew();
            scan.OnDeviceQueryRemove(session.Volume);
            sw.Stop();
            // Answered only after the cancelled scan returned (its engine threads held handles until then), well
            // within the bound; the live handles are closed by then too.
            Assert.True(session.Completion.IsCompleted, "the request was answered while the scan still ran");
            Assert.Equal(ScanPhase.Cancelled, session.Phase);
            Assert.InRange(sw.ElapsedMilliseconds, 350, (long)ScanController.QueryRemoveScanWait.TotalMilliseconds - 500);
            Assert.True(Released(tree.Path), "the watch handle still vetoes the removal");
            Assert.True(Pump(ui, () => scan.Live == LiveMode.Off && scan.LiveHost?.Service.Current is DirectoryChangeWatcher { Store: not null }),
                "attached closed: " + scan.Live);
            Assert.True(Released(tree.Path));
            scan.OnDeviceQueryRemoveFailed(session.Volume);
            Assert.True(Pump(ui, () => scan.Live == LiveMode.Watcher), "reopen: " + scan.Live);
            Assert.True(WatchHandleHeld(tree.Path));
        }
        finally
        {
            EngineCatalog.EnginesOverride = null;
            scan.Dispose();
            ui.RunAll();
        }
    }

    [Fact]
    public void Query_remove_waits_for_the_cancelled_scan_then_closes_and_its_late_attach_opens_nothing()
    {
        using var tree = new TempDir();
        File.WriteAllBytes(Path.Combine(tree.Path, "a.bin"), new byte[4096]);
        using var scanned = new ManualResetEventSlim();
        using var gate = new ManualResetEventSlim();
        var ui = new QueueContext();
        EngineCatalog.EnginesOverride = _ => [new StuckAfterScanEngine(scanned, gate)];
        var scan = new ScanController(ui);
        try
        {
            scan.Start(new ScanRequest { RootPath = tree.Path, Engine = ScanEngineKind.Dir }, live: true);
            Assert.True(scanned.Wait(20_000), "scan");
            Assert.True(Pump(ui, () => scan.Session != null && scan.Store != null && scan.LiveHost != null), "store shown");
            var session = scan.Session!;
            Assert.False(ScanController.IsTerminal(session.Phase));
            Assert.True(WatchHandleHeld(tree.Path), "the early capture watches the folder while the scan runs");
            var volume = session.Volume;

            // The engine ignores the cancel: the wait is bounded, then the live handles are closed anyway.
            var sw = Stopwatch.StartNew();
            scan.OnDeviceQueryRemove(volume);
            sw.Stop();
            Assert.True(session.Cancellation.IsCancellationRequested);
            Assert.InRange(sw.Elapsed, ScanController.QueryRemoveScanWait - TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(15));
            Assert.True(scan.IsRemoving(volume));
            Assert.True(Released(tree.Path), "the watch handle still vetoes the removal");

            // The stuck engine returns now: the session ends Cancelled and the watcher attaches after the close.
            gate.Set();
            Assert.True(Pump(ui, () => session.Phase == ScanPhase.Cancelled && scan.LiveHost?.Service.Current is DirectoryChangeWatcher { Store: not null }),
                "late attach: " + session.Phase);
            Pump(ui, () => false, 300);
            Assert.Equal(LiveMode.Off, scan.Live);
            Assert.True(Released(tree.Path), "the attach after CloseVolumeHandles reopened the watch handle");

            // QUERYREMOVEFAILED: the device stays; the watcher reopens and applies changes again.
            scan.OnDeviceQueryRemoveFailed(volume);
            Assert.False(scan.IsRemoving(volume));
            Assert.True(Pump(ui, () => scan.Live == LiveMode.Watcher), "reopen: " + scan.Live);
            Assert.True(WatchHandleHeld(tree.Path));
            var store = scan.Store!;
            long before = store.GetTotalSize(store.ScanRoot);
            File.WriteAllBytes(Path.Combine(tree.Path, "later.bin"), new byte[70_000]);
            Assert.True(Pump(ui, () => store.GetTotalSize(store.ScanRoot) == before + 70_000), "change after reopen: " + store.GetTotalSize(store.ScanRoot));
        }
        finally
        {
            gate.Set();
            EngineCatalog.EnginesOverride = null;
            Pump(ui, () => scan.Session is { } s && ScanController.IsTerminal(s.Phase), 20_000);
            scan.Dispose();
            ui.RunAll();
        }
    }

    [Fact]
    public void Query_remove_while_a_scan_is_still_being_prepared_cancels_it_and_its_watcher_starts_closed()
    {
        using var tree = new TempDir();
        File.WriteAllBytes(Path.Combine(tree.Path, "a.bin"), new byte[4096]);
        using var scanned = new ManualResetEventSlim();
        var ui = new QueueContext();
        EngineCatalog.EnginesOverride = _ => [new RunsUntilCancelledEngine(scanned, windDownMs: 0)];
        var scan = new ScanController(ui);
        try
        {
            var volume = VolumeInspector.Inspect(tree.Path);
            scan.Start(new ScanRequest { RootPath = tree.Path, Engine = ScanEngineKind.Dir }, live: true);
            Assert.True(scan.IsPreparing); // nothing posted has run: no session, maybe no live host yet
            scan.OnDeviceQueryRemove(volume);
            // The scan only stops when cancelled: it ends Cancelled because of the removal.
            Assert.True(Pump(ui, () => scan.Session is { Phase: ScanPhase.Cancelled } && scan.LiveHost?.Service.Current is DirectoryChangeWatcher { Store: not null }),
                "phase: " + scan.Session?.Phase);
            Assert.Equal(LiveMode.Off, scan.Live);
            Assert.True(Released(tree.Path), "the watcher of a scan started during the removal opened the folder");
            scan.OnDeviceQueryRemoveFailed(volume);
            Assert.True(Pump(ui, () => scan.Live == LiveMode.Watcher), "reopen: " + scan.Live);
            Assert.True(WatchHandleHeld(tree.Path));
        }
        finally
        {
            EngineCatalog.EnginesOverride = null;
            scan.Stop();
            Pump(ui, () => scan.Session is { } s && ScanController.IsTerminal(s.Phase), 20_000);
            scan.Dispose();
            ui.RunAll();
        }
    }

    [Fact]
    public void A_live_start_while_a_removal_is_pending_opens_nothing_until_query_remove_failed()
    {
        using var tree = new TempDir();
        File.WriteAllBytes(Path.Combine(tree.Path, "a.bin"), new byte[4096]);
        var ui = new QueueContext();
        var scan = new ScanController(ui);
        try
        {
            scan.Start(new ScanRequest { RootPath = tree.Path, Engine = ScanEngineKind.Dir }, live: true);
            Assert.True(Pump(ui, () => scan.Session?.Phase == ScanPhase.Complete && scan.Store != null && scan.Live == LiveMode.Watcher), "live: " + scan.Live);
            Assert.True(WatchHandleHeld(tree.Path));
            var volume = scan.Session!.Volume;
            scan.OnDeviceQueryRemove(volume);
            Assert.True(Pump(ui, () => scan.Live == LiveMode.Off), "closed: " + scan.Live);
            Assert.True(Released(tree.Path));

            // Live switched off and on while the removal is pending (the start may wait for the old watcher to stop).
            RestartLive(scan, ui);
            Assert.Equal(LiveMode.Off, scan.Live);
            Assert.True(Released(tree.Path), "a watcher started during the removal opened the folder");

            scan.OnDeviceQueryRemoveFailed(volume);
            Assert.True(Pump(ui, () => scan.Live == LiveMode.Watcher), "reopen: " + scan.Live);
            Assert.True(WatchHandleHeld(tree.Path));

            // After a completed removal nothing stays closed: a re-inserted device is watched normally.
            scan.OnDeviceQueryRemove(volume);
            scan.OnDeviceRemoveComplete(volume);
            Assert.False(scan.IsRemoving(volume));
            RestartLive(scan, ui);
            Assert.True(Pump(ui, () => scan.Live == LiveMode.Watcher), "after remove-complete: " + scan.Live);
            Assert.True(WatchHandleHeld(tree.Path));

            // A new scan of that volume forgets a removal whose outcome never arrived (surprise removal, re-inserted).
            scan.OnDeviceQueryRemove(volume);
            Assert.True(scan.IsRemoving(volume));
            var old = scan.Session;
            scan.Start(new ScanRequest { RootPath = tree.Path, Engine = ScanEngineKind.Dir }, live: true);
            Assert.False(scan.IsRemoving(volume));
            Assert.True(Pump(ui, () => !ReferenceEquals(old, scan.Session) && scan.Session?.Phase == ScanPhase.Complete &&
                ReferenceEquals(scan.Store, scan.Session.Store) && scan.Live == LiveMode.Watcher), "new scan: " + scan.Live);
        }
        finally
        {
            scan.Dispose();
            ui.RunAll();
        }
    }

    private static void RestartLive(ScanController scan, QueueContext ui)
    {
        var old = scan.LiveHost;
        scan.StopLive();
        scan.StartLiveForCurrent();
        Assert.True(Pump(ui, () => scan.LiveHost is { } h && !ReferenceEquals(h, old) && h.Service.Current is DirectoryChangeWatcher { Store: not null }),
            "live restart");
        Assert.True(old!.IsStopped || Pump(ui, () => old.IsStopped), "the old watcher never stopped");
    }
}
