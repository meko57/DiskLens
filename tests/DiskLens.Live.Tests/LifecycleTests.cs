using System.Diagnostics;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Live.Metadata;
using Xunit.Abstractions;

namespace DiskLens.Live.Tests;

/// <summary>Store lifetime (Dispose / Stopped), device-removal ordering and re-rooting of the directory watcher.</summary>
public class LifecycleTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private static ScanRequest Request(string root) => new() { RootPath = root, Engine = ScanEngineKind.Reference };

    private static uint Resolve(NodeStore s, string rel)
    {
        s.Lock.EnterReadLock();
        try { return rel.Length == 0 ? NodeStore.RootNode : new PathResolver(s).ResolveRelative(NodeStore.RootNode, rel); }
        finally { s.Lock.ExitReadLock(); }
    }

    private static string VolumeId(VolumeInfo v) => v.VolumeGuidPath ?? v.RootPath;

    private static async Task<bool> CompletesWithin(Task task, TimeSpan timeout) =>
        await Task.WhenAny(task, Task.Delay(timeout)).ConfigureAwait(false) == task;

    private static void WaitUntil(Func<bool> condition, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > Timeout) Assert.Fail("Timed out waiting for " + what);
            Thread.Sleep(20);
        }
    }

    // ---- Dispose / Stopped ---------------------------------------------------------------------

    [Fact]
    public async Task Dispose_waits_for_a_blocked_rescan_and_nothing_is_grafted_after_it_returns()
    {
        using var t = new TempTree("life-dispose");
        t.File(@"a\x.txt", 10);
        var engine = new GatedEngine(build: s => StoreMutator.AddFile(s, NodeStore.RootDir, "graft-marker.bin", FileAttr.Archive, 77, 4096, 1));
        engine.Gate.Reset();
        var watcher = new DirectoryChangeWatcher(rescanner: new SubtreeRescanner(_ => engine));
        var session = ScanRunner.Run(Request(t.Root), [new ReferenceWalker()], s => watcher.StartEarly(s));
        var store = session.Store!;
        using var cleanup = new Cleanup(watcher, store, engine.Gate);
        watcher.Attach(store);
        t.File(@"n\y.txt", 5); // a new folder: its rescan blocks in the engine
        Assert.True(engine.Entered.Wait(Timeout), "the rescan did not start");

        var dispose = Task.Run(watcher.Dispose);
        Assert.False(await CompletesWithin(dispose, TimeSpan.FromMilliseconds(800)), "Dispose returned while a rescan could still graft into the store");
        Assert.False(watcher.IsStopped);
        Assert.False(watcher.Stopped.IsCompleted);

        engine.Gate.Set(); // the stuck scan finally returns a store (it ignored the cancellation)
        await dispose.WaitAsync(Timeout); // Dispose returns once the rescan has ended
        Assert.True(watcher.IsStopped);
        Assert.True(watcher.Stopped.IsCompleted);
        Assert.Equal(LiveState.Off, watcher.State);
        long version = store.Version;
        Thread.Sleep(300);
        Assert.Equal(version, store.Version); // no writer after Dispose returned
        Assert.Equal(NodeStore.None, Resolve(store, @"n\graft-marker.bin")); // the late scan was never grafted
        StoreSnapshot.AssertConsistent(store);
    }

    [Fact]
    public async Task Dispose_from_a_handler_on_the_watcher_thread_returns_and_Stopped_completes_when_the_thread_exits()
    {
        using var t = new TempTree("life-selfdispose");
        t.File(@"a\x.txt", 10);
        var watcher = new DirectoryChangeWatcher();
        var session = ScanRunner.Run(Request(t.Root), [new ReferenceWalker()], s => watcher.StartEarly(s));
        var store = session.Store!;
        using var cleanup = new Cleanup(watcher, store);
        var inHandler = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.BatchApplied += (_, _) =>
        {
            watcher.Dispose(); // on the apply thread: cannot wait for itself
            inHandler.TrySetResult(watcher.IsStopped);
        };
        watcher.Attach(store);
        t.File(@"a\y.txt", 20);
        bool stoppedInHandler = await inHandler.Task.WaitAsync(Timeout); // a batch was applied
        Assert.False(stoppedInHandler); // still running when Dispose returned on its own thread
        await watcher.Stopped.WaitAsync(Timeout);
        Assert.True(watcher.IsStopped);
    }

    [Fact]
    public async Task Watchers_that_never_started_are_stopped_after_dispose()
    {
        var dir = new DirectoryChangeWatcher();
        Assert.False(dir.IsStopped);
        dir.Dispose();
        Assert.True(dir.IsStopped);

        var usn = new UsnJournalWatcher();
        usn.Dispose();
        Assert.True(usn.IsStopped);
        Assert.False(await usn.RefreshWatchScope()); // the journal covers the whole volume

        var service = new LiveUpdateService();
        Assert.False(service.IsStopped);
        service.Dispose();
        await service.Stopped.WaitAsync(Timeout);
    }

    [Fact]
    public async Task Service_Stopped_completes_once_its_watcher_has_stopped()
    {
        using var t = new TempTree("life-service");
        t.File(@"s\one.txt", 1);
        var service = new LiveUpdateService();
        var session = ScanRunner.Run(Request(t.Root), [new ReferenceWalker()], s => service.AttachWhenComplete(s));
        var store = session.Store!;
        using var cleanup = new Cleanup(service, store);
        var watcher = Assert.IsType<DirectoryChangeWatcher>(service.Current);
        Assert.False(service.IsStopped);
        service.Dispose();
        Assert.True(watcher.IsStopped); // Dispose returned: the thread has exited
        await service.Stopped.WaitAsync(Timeout);
    }

    // ---- Dispose on the UI thread, concurrent Dispose, handler failures --------------------------

    [Fact]
    public async Task Dispose_on_the_UI_thread_does_not_deadlock_with_events_the_watcher_posts_to_it_meanwhile()
    {
        using var t = new TempTree("life-ui-dispose");
        t.File(@"a\x.txt", 10);
        var engine = new GatedEngine(build: s => StoreMutator.AddFile(s, NodeStore.RootDir, "late.bin", FileAttr.Archive, 5, 4096, 1));
        engine.Gate.Reset();
        using var ui = new UiThreadContext();
        var service = new LiveUpdateService(new LiveOptions { EventContext = ui }, _ => engine);
        int offUiThread = 0, batches = 0;
        service.BatchApplied += (_, _) =>
        {
            if (!ui.IsUiThread) Interlocked.Increment(ref offUiThread);
            Interlocked.Increment(ref batches);
        };
        service.StateChanged += _ =>
        {
            if (!ui.IsUiThread) Interlocked.Increment(ref offUiThread);
        };
        var session = ScanRunner.Run(Request(t.Root), [new ReferenceWalker()], s => service.AttachWhenComplete(s));
        var store = session.Store!;
        using var cleanup = new Cleanup(service, store, engine.Gate);
        t.File(@"n\y.txt", 5); // a new folder: its rescan blocks in the engine while the batch is in flight
        Assert.True(engine.Entered.Wait(Timeout), "the rescan did not start");

        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Post(_ =>
        {
            ui.Blocked = true; // the UI thread waits in Dispose and pumps nothing
            try { service.Dispose(); }
            finally { ui.Blocked = false; }
            disposed.SetResult();
        }, null);
        Assert.False(await CompletesWithin(disposed.Task, TimeSpan.FromMilliseconds(500)), "Dispose returned while the rescan could still graft");

        // The stuck scan returns: the watcher finishes its batch (no graft) and raises BatchApplied, which the service
        // posts to the UI thread that is still blocked in Dispose. That post must not wait for the UI thread.
        engine.Gate.Set();
        Assert.True(await CompletesWithin(disposed.Task, Timeout), "Dispose on the UI thread deadlocked with the watcher's posts");
        Assert.True(service.IsStopped || await CompletesWithin(service.Stopped, Timeout));
        Assert.True(ui.PostsFromOtherThreadsWhileBlocked > 0, "the watcher should have posted while the UI thread was blocked");
        await ui.Drain().WaitAsync(Timeout); // ... and those events are delivered afterwards, on the UI thread
        Assert.True(batches > 0);
        Assert.Equal(0, offUiThread);
        Assert.Equal(0, ui.Sends);
        Assert.Null(ui.Fault);
        Assert.Equal(NodeStore.None, Resolve(store, @"n\late.bin")); // cancelled: never grafted
        StoreSnapshot.AssertConsistent(store);
    }

    [Fact]
    public async Task A_second_Dispose_made_while_the_first_waits_also_waits_for_the_thread()
    {
        using var t1 = new TempTree("life-dispose-twice-w");
        using var t2 = new TempTree("life-dispose-twice-s");
        t1.File(@"a\x.txt", 10);
        t2.File(@"a\x.txt", 10);
        static GatedEngine Gated()
        {
            var e = new GatedEngine(build: s => StoreMutator.AddFile(s, NodeStore.RootDir, "late.bin", FileAttr.Archive, 5, 4096, 1));
            e.Gate.Reset();
            return e;
        }
        var e1 = Gated();
        var e2 = Gated();
        var watcher = new DirectoryChangeWatcher(rescanner: new SubtreeRescanner(_ => e1));
        var service = new LiveUpdateService(rescanEngineFactory: _ => e2);
        var store1 = ScanRunner.Run(Request(t1.Root), [new ReferenceWalker()], s => watcher.StartEarly(s)).Store!;
        var store2 = ScanRunner.Run(Request(t2.Root), [new ReferenceWalker()], s => service.AttachWhenComplete(s)).Store!;
        bool stopped = false;
        try
        {
            watcher.Attach(store1);
            t1.File(@"n\y.txt", 5);
            t2.File(@"n\y.txt", 5);
            Assert.True(e1.Entered.Wait(Timeout) && e2.Entered.Wait(Timeout), "the rescans did not start");

            var first = Task.Run(watcher.Dispose);
            var firstService = Task.Run(service.Dispose);
            await Task.Delay(200);
            // Another owner disposes too (the scan thread's attach-failure path, the App): each may free the store
            // as soon as its own call returns.
            var second = Task.Run(watcher.Dispose);
            var secondService = Task.Run(service.Dispose);
            Assert.False(await CompletesWithin(Task.WhenAny(second, secondService), TimeSpan.FromMilliseconds(800)),
                "a second Dispose returned while the watcher thread could still write the store");
            Assert.False(watcher.IsStopped);
            Assert.False(service.IsStopped);

            e1.Gate.Set();
            e2.Gate.Set();
            await Task.WhenAll(first, second, firstService, secondService).WaitAsync(Timeout);
            Assert.True(watcher.IsStopped);
            Assert.Null(service.Current);
            Assert.True(service.IsStopped || await CompletesWithin(service.Stopped, Timeout));
            Assert.Equal(NodeStore.None, Resolve(store1, @"n\late.bin"));
            Assert.Equal(NodeStore.None, Resolve(store2, @"n\late.bin"));
            stopped = true;
        }
        finally
        {
            e1.Gate.Set();
            e2.Gate.Set();
            watcher.Dispose();
            service.Dispose();
            if (stopped || (await CompletesWithin(watcher.Stopped, Timeout) && await CompletesWithin(service.Stopped, Timeout)))
            {
                store1.Dispose();
                store2.Dispose();
            }
        }
    }

    [Fact]
    public void A_watcher_the_service_creates_while_it_is_being_disposed_is_disposed_too()
    {
        using var t = new TempTree("life-service-race");
        t.File(@"s\one.txt", 1);
        var volume = VolumeInspector.Inspect(t.Root);
        var service = new LiveUpdateService();
        ILiveWatcher? created = null;
        service.TestBeforeUse = w =>
        {
            created = w;
            service.Dispose(); // the App's background dispose wins the race against StartEarly / the attach fallback
        };
        Assert.Throws<ObjectDisposedException>(() => service.StartEarly(new ScanSession(Request(t.Root), volume)));
        Assert.NotNull(created);
        Assert.True(created!.IsStopped, "a watcher registered after Dispose would never be stopped");
        Assert.Null(service.Current);
        Assert.True(service.IsStopped);
    }

    [Fact]
    public void Throwing_event_handlers_end_neither_the_watcher_nor_the_process()
    {
        using var t = new TempTree("life-handler-throws");
        t.File(@"w\a.txt", 10);
        var session = ScanRunner.Run(Request(t.P("w")), [new ReferenceWalker()]);
        var store = session.Store!;
        var watcher = new DirectoryChangeWatcher();
        int thrown = 0;
        watcher.BatchApplied += (_, _) =>
        {
            Interlocked.Increment(ref thrown);
            throw new InvalidOperationException("handler failure (batch)");
        };
        using var cleanup = new Cleanup(watcher, store);
        watcher.Start(store, session);
        watcher.StateChanged += _ =>
        {
            Interlocked.Increment(ref thrown);
            throw new InvalidOperationException("handler failure (state)"); // also raised on an I/O completion thread
        };
        t.File(@"w\b.txt", 20);
        t.File(@"w\sub\c.txt", 30);
        StoreSnapshot.AssertEventuallyMatches(watcher, store, t.P("w"), Timeout); // the batches are still applied in full
        Assert.True(Volatile.Read(ref thrown) > 0);
        Assert.Contains("handler threw", watcher.Counters.LastError ?? "", StringComparison.Ordinal);

        // Deleting the watched folder completes the pending read with an error on an I/O completion thread, which
        // turns the state Off there: the throwing StateChanged handler must not take the process down.
        System.IO.Directory.Delete(t.P("w"), recursive: true);
        WaitUntil(() => watcher.State != LiveState.Watcher, "the watch to break");
        Thread.Sleep(300); // a late completion-thread state change has time to throw (and, unguarded, to end the process)
        output.WriteLine($"state={watcher.State} lastError={watcher.Counters.LastError}");
    }

    [Fact]
    public async Task RefreshWatchScope_called_while_a_check_runs_is_answered_by_a_check_that_sees_its_reroot()
    {
        using var t = new TempTree("life-reroot-race");
        t.File(@"w\a.txt", 100);
        t.File(@"other\o.txt", 300);
        var (store, watcher) = WatchFolderOfWholeStore(t, attach: false);
        using (new Cleanup(watcher, store))
        {
            Task<bool>? second = null;
            int checks = 0;
            watcher.TestAfterScopeRead = () =>
            {
                if (Interlocked.Increment(ref checks) != 1) return;
                // The attach-time check has read ScanRoot (= the watched folder). Now the App re-roots and asks.
                store.ScanRoot = NodeStore.RootNode;
                Volatile.Write(ref second, watcher.RefreshWatchScope());
            };
            watcher.Attach(store);
            WaitUntil(() => Volatile.Read(ref second) != null, "the first scope check");
            Assert.True(await second!.WaitAsync(Timeout), "answered by the check that started before the re-root");
            Assert.Equal(t.Root.TrimEnd('\\'), watcher.RootPath!.TrimEnd('\\'), ignoreCase: true);
            Assert.Equal("", watcher.WatchPrefixInStore);
            t.File(@"other\later.txt", 9);
            StoreSnapshot.AssertEventuallyMatches(watcher, store, t.Root, Timeout);
        }
    }

    // ---- device removal ordering ---------------------------------------------------------------

    [Fact]
    public void Attach_after_CloseVolumeHandles_opens_nothing_and_applies_nothing_until_Reopen()
    {
        using var t = new TempTree("life-close-attach");
        t.File(@"d\first.txt", 10);
        RecordingMetadataSource? source = null;
        var watcher = new DirectoryChangeWatcher(metadataFactory: s =>
            source = new RecordingMetadataSource(NativeFileMetadataSource.ForStore(s)));
        NodeStore? store = null;
        try
        {
            var session = ScanRunner.Run(Request(t.Root), [new ReferenceWalker()], s => watcher.StartEarly(s));
            store = session.Store!;
            Assert.True(watcher.HasWatchHandle);
            t.File(@"d\captured.txt", 20); // queued by the watch before the close
            Thread.Sleep(300);

            watcher.CloseVolumeHandles(VolumeId(store.Volume!)); // DBT_DEVICEQUERYREMOVE before the scan finished
            Assert.Equal(LiveState.Off, watcher.State);
            Assert.False(watcher.HasWatchHandle);

            watcher.Attach(store);
            Assert.NotNull(source);
            Assert.True(source!.Released, "the metadata source must start released");
            Assert.False(watcher.HasWatchHandle, "Attach reopened the watch handle");
            Assert.Equal(LiveState.Off, watcher.State);
            t.File(@"d\while-closed.txt", 30); // no notification can arrive now
            Thread.Sleep(1000);
            Assert.Equal(0, watcher.Counters.Batches);
            Assert.Equal(0, source.Queries);
            Assert.Equal(NodeStore.None, Resolve(store, @"d\captured.txt"));

            watcher.Reopen();
            Assert.Equal(LiveState.Watcher, watcher.State);
            Assert.True(watcher.HasWatchHandle);
            Assert.Equal(1, source.Reacquires);
            StoreSnapshot.AssertEventuallyMatches(watcher, store, t.Root, Timeout); // replay + hot-set rescan
            Assert.NotEqual(NodeStore.None, Resolve(store, @"d\captured.txt"));
            Assert.NotEqual(NodeStore.None, Resolve(store, @"d\while-closed.txt"));
            Assert.Equal(0, source.QueriesWhileReleased);
        }
        finally
        {
            watcher.Dispose(); // the store is released only after the watcher stopped
            source?.Dispose();
            store?.Dispose();
        }
    }

    [Fact]
    public void CloseVolumeHandles_before_the_watcher_starts_is_applied_when_it_starts()
    {
        using var t = new TempTree("life-preclose");
        t.File(@"d\a.txt", 10);
        var volume = VolumeInspector.Inspect(t.Root);
        var watcher = new DirectoryChangeWatcher();
        watcher.CloseVolumeHandles(VolumeId(volume));
        var session = ScanRunner.Run(Request(t.Root), [new ReferenceWalker()], s => watcher.StartEarly(s));
        var store = session.Store!;
        using var cleanup = new Cleanup(watcher, store);
        Assert.Equal(LiveState.Off, watcher.State);
        Assert.False(watcher.HasWatchHandle);
        watcher.Attach(store);
        Assert.False(watcher.HasWatchHandle);

        watcher.Reopen();
        Assert.Equal(LiveState.Watcher, watcher.State);
        Assert.True(watcher.HasWatchHandle);
        t.File(@"d\b.txt", 20);
        StoreSnapshot.AssertEventuallyMatches(watcher, store, t.Root, Timeout);
    }

    [Fact]
    public void Service_remembers_CloseVolumeHandles_for_the_watchers_it_creates_later()
    {
        using var t = new TempTree("life-service-close");
        t.File(@"s\one.txt", 1);
        var volume = VolumeInspector.Inspect(t.Root);
        var service = new LiveUpdateService();
        service.CloseVolumeHandles(VolumeId(volume)); // before any watcher exists
        var session = ScanRunner.Run(Request(t.Root), [new ReferenceWalker()], s => service.AttachWhenComplete(s));
        var store = session.Store!;
        using var cleanup = new Cleanup(service, store);
        var dir = Assert.IsType<DirectoryChangeWatcher>(service.Current);
        Assert.Same(store, dir.Store);
        Assert.Equal(LiveState.Off, service.State);
        Assert.False(dir.HasWatchHandle);

        service.Reopen();
        Assert.Equal(LiveState.Watcher, service.State);
        Assert.True(dir.HasWatchHandle);
        t.File(@"s\two.txt", 2222);
        StoreSnapshot.AssertEventuallyMatches(service, store, t.Root, Timeout);
    }

    [Fact]
    public void CloseVolumeHandles_landing_while_the_service_creates_a_watcher_still_closes_that_watcher()
    {
        using var t = new TempTree("life-service-close-race");
        t.File(@"s\one.txt", 1);
        var volume = VolumeInspector.Inspect(t.Root);
        var service = new LiveUpdateService();
        service.TestBeforeUse = _ =>
        {
            service.TestBeforeUse = null;
            // DBT_DEVICEQUERYREMOVE after StartEarly's PreClose found nothing to apply, before the watcher is current.
            service.CloseVolumeHandles(VolumeId(volume));
        };
        var session = ScanRunner.Run(Request(t.Root), [new ReferenceWalker()], s => service.AttachWhenComplete(s));
        var store = session.Store!;
        using var cleanup = new Cleanup(service, store);
        var dir = Assert.IsType<DirectoryChangeWatcher>(service.Current);
        Assert.False(dir.HasWatchHandle, "the new watcher opened a handle on a volume being removed");
        Assert.Equal(LiveState.Off, service.State);
        Assert.Same(store, dir.Store); // attached, nothing applied until Reopen

        service.Reopen();
        Assert.Equal(LiveState.Watcher, service.State);
        Assert.True(dir.HasWatchHandle);
        t.File(@"s\two.txt", 2222);
        StoreSnapshot.AssertEventuallyMatches(service, store, t.Root, Timeout);
    }

    [Fact]
    public void Usn_watcher_closed_before_it_starts_never_opens_the_volume()
    {
        using var t = new TempTree("life-usn-preclose");
        var volume = VolumeInspector.Inspect(t.Root);
        using var usn = new UsnJournalWatcher();
        usn.CloseVolumeHandles(VolumeId(volume));
        usn.StartEarly(new ScanSession(Request(t.Root), volume));
        Assert.Equal(LiveState.Off, usn.State);
        Assert.True(usn.IsClosedForDevice);
        Assert.Null(usn.Counters.LastError); // it did not even try (unelevated it would fail with error 5)
    }

    // ---- re-root (RefreshWatchScope) -----------------------------------------------------------

    /// <summary>A whole-tree store whose ScanRoot is the watched folder <c>w</c> (like an MFT store of a folder).</summary>
    private static (NodeStore Store, DirectoryChangeWatcher Watcher) WatchFolderOfWholeStore(TempTree t, bool attach = true)
    {
        var whole = ScanRunner.Run(Request(t.Root), [new ReferenceWalker()]);
        var store = whole.Store!;
        store.ScanRoot = Resolve(store, "w");
        var watcher = new DirectoryChangeWatcher(new LiveOptions { HotSetWindow = TimeSpan.FromMinutes(2) });
        watcher.StartEarly(new ScanSession(Request(t.P("w")), store.Volume!));
        if (attach) watcher.Attach(store);
        return (store, watcher);
    }

    [Fact]
    public async Task RefreshWatchScope_moves_the_watch_to_a_parent_root_and_rescans_it()
    {
        using var t = new TempTree("life-reroot-parent");
        t.File(@"w\a.txt", 100);
        t.File(@"other\o.txt", 300);
        var (store, watcher) = WatchFolderOfWholeStore(t);
        using (new Cleanup(watcher, store))
        {
            Assert.False(await watcher.RefreshWatchScope().WaitAsync(Timeout)); // nothing to move yet
            Assert.Equal("w", watcher.WatchPrefixInStore);
            t.File(@"other\before.txt", 44); // outside the watched folder: never notified
            Thread.Sleep(300);

            store.ScanRoot = NodeStore.RootNode; // the App re-roots to the parent folder
            Assert.True(await watcher.RefreshWatchScope().WaitAsync(Timeout));
            Assert.Equal(t.Root.TrimEnd('\\'), watcher.RootPath!.TrimEnd('\\'), ignoreCase: true);
            Assert.Equal("", watcher.WatchPrefixInStore);
            Assert.Equal(LiveState.Watcher, watcher.State);

            t.File(@"other\after.txt", 55);
            System.IO.File.AppendAllText(t.P(@"w\a.txt"), "more");
            StoreSnapshot.AssertEventuallyMatches(watcher, store, t.Root, Timeout);
            Assert.NotEqual(NodeStore.None, Resolve(store, @"other\before.txt")); // the gap was rescanned
            output.WriteLine($"rescans={watcher.Counters.Rescans} batches={watcher.Counters.Batches}");
        }
    }

    [Fact]
    public async Task RefreshWatchScope_keeps_the_watch_when_the_new_root_is_inside_the_watched_folder()
    {
        using var t = new TempTree("life-reroot-child");
        t.File(@"w\a.txt", 100);
        t.File(@"w\sub\b.txt", 200);
        var (store, watcher) = WatchFolderOfWholeStore(t);
        using (new Cleanup(watcher, store))
        {
            string? root = watcher.RootPath;
            store.ScanRoot = Resolve(store, @"w\sub");
            Assert.False(await watcher.RefreshWatchScope().WaitAsync(Timeout));
            Assert.Equal(root, watcher.RootPath);
            Assert.Equal("w", watcher.WatchPrefixInStore);
            t.File(@"w\sub\c.txt", 7);
            t.File(@"w\d.txt", 8); // still watched (outside the new root, inside the watch)
            uint w = Resolve(store, "w");
            StoreSnapshot.AssertEventuallyMatches(watcher, store, t.P("w"), Timeout, liveStart: w);
        }
    }

    [Fact]
    public async Task RefreshWatchScope_moves_the_watch_to_a_sibling_root()
    {
        using var t = new TempTree("life-reroot-sibling");
        t.File(@"w\a.txt", 100);
        t.File(@"other\o.txt", 300);
        var (store, watcher) = WatchFolderOfWholeStore(t);
        using (new Cleanup(watcher, store))
        {
            store.ScanRoot = Resolve(store, "other");
            Assert.True(await watcher.RefreshWatchScope().WaitAsync(Timeout));
            Assert.Equal(t.P("other").TrimEnd('\\'), watcher.RootPath!.TrimEnd('\\'), ignoreCase: true);
            Assert.Equal("other", watcher.WatchPrefixInStore);
            t.File(@"other\new.txt", 66);
            System.IO.File.Delete(t.P(@"other\o.txt"));
            uint other = Resolve(store, "other");
            StoreSnapshot.AssertEventuallyMatches(watcher, store, t.P("other"), Timeout, liveStart: other);
            Assert.Equal(other, Resolve(store, "other"));
        }
    }

    [Fact]
    public async Task A_reroot_before_attach_is_picked_up_by_the_attach()
    {
        using var t = new TempTree("life-reroot-early");
        t.File(@"w\a.txt", 100);
        t.File(@"other\o.txt", 300);
        var (store, watcher) = WatchFolderOfWholeStore(t, attach: false);
        using (new Cleanup(watcher, store))
        {
            store.ScanRoot = NodeStore.RootNode; // re-rooted between the scan's completion and Attach
            watcher.Attach(store);
            await watcher.RefreshWatchScope().WaitAsync(Timeout); // completes after the attach-time check
            WaitUntil(() => string.Equals(watcher.WatchPrefixInStore, "", StringComparison.Ordinal), "the watch to move to the store root");
            Assert.Equal(t.Root.TrimEnd('\\'), watcher.RootPath!.TrimEnd('\\'), ignoreCase: true);
            t.File(@"other\later.txt", 9);
            t.File(@"w\later.txt", 9);
            StoreSnapshot.AssertEventuallyMatches(watcher, store, t.Root, Timeout);
        }
    }

    [Fact]
    public async Task Service_forwards_RefreshWatchScope()
    {
        using var t = new TempTree("life-service-scope");
        t.File(@"s\one.txt", 1);
        var service = new LiveUpdateService();
        Assert.False(await service.RefreshWatchScope()); // no watcher yet
        var session = ScanRunner.Run(Request(t.Root), [new ReferenceWalker()], s => service.AttachWhenComplete(s));
        var store = session.Store!;
        using var cleanup = new Cleanup(service, store);
        Assert.False(await service.RefreshWatchScope().WaitAsync(Timeout)); // a folder store: ScanRoot is its root
    }

    /// <summary>Disposes the watcher (which waits for its thread) and only then the store it writes.</summary>
    private sealed class Cleanup(ILiveWatcher watcher, NodeStore store, ManualResetEventSlim? gate = null) : IDisposable
    {
        public void Dispose()
        {
            gate?.Set();
            watcher.Dispose();
            if (watcher.Stopped.Wait(Timeout)) store.Dispose(); // a self-disposed watcher may still be finishing
        }
    }
}
