using System.Diagnostics;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Live.Metadata;
using DiskLens.Live.Notify;
using Xunit.Abstractions;

namespace DiskLens.Live.Tests;

/// <summary>End-to-end: a %TEMP% fixture scanned with the reference walker, then changed on disk while watched.</summary>
public class DirectoryChangeWatcherTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private static ScanRequest Request(string root) => new() { RootPath = root, Engine = ScanEngineKind.Reference };

    private static uint Resolve(NodeStore s, string rel)
    {
        s.Lock.EnterReadLock();
        try { return new PathResolver(s).ResolveRelative(NodeStore.RootNode, rel); }
        finally { s.Lock.ExitReadLock(); }
    }

    private static void WriteLarge(string path, long bytes)
    {
        var chunk = new byte[1 << 20];
        Array.Fill(chunk, (byte)0xC3);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
        for (long done = 0; done < bytes; done += chunk.Length) fs.Write(chunk, 0, (int)Math.Min(chunk.Length, bytes - done));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Live_store_tracks_creates_appends_renames_moves_deletes_and_a_large_file(bool extended)
    {
        using var t = new TempTree(extended ? "rdcw-ex" : "rdcw");
        t.File(@"docs\a.txt", 1000);
        t.File(@"docs\b.txt", 2000);
        t.File(@"src\x\y\z.cs", 300);
        t.Dir("big");
        t.File(@"old\keep.txt", 10);
        t.File(@"old\sub\deep.txt", 20);
        t.File("mover.txt", 5);

        using var watcher = new DirectoryChangeWatcher(new LiveOptions { UseExtendedNotifications = extended });
        var sw = Stopwatch.StartNew();
        var session = ScanRunner.Run(Request(t.Root), [new ReferenceWalker()], s => watcher.StartEarly(s));
        var store = session.Store!;
        Assert.Equal(LiveState.Watcher, watcher.State);

        // Changes between the scan and Attach are queued and replayed.
        t.File(@"docs\pre-attach.txt", 123);
        System.IO.File.Delete(t.P(@"src\x\y\z.cs"));
        Thread.Sleep(300);
        watcher.Attach(store);

        uint aNode = Resolve(store, @"docs\a.txt");
        uint bNode = Resolve(store, @"docs\b.txt");
        uint yNode = Resolve(store, @"src\x\y");
        Assert.NotEqual(NodeStore.None, aNode);

        t.File(@"new\n1.txt", 11);
        t.File(@"new\deeper\n2.txt", 22);
        System.IO.File.AppendAllText(t.P(@"docs\a.txt"), new string('+', 500));
        System.IO.File.Move(t.P(@"docs\b.txt"), t.P(@"docs\b-renamed.txt"));
        System.IO.File.Move(t.P("mover.txt"), t.P(@"src\x\mover.txt"));
        System.IO.Directory.Move(t.P(@"src\x\y"), t.P(@"src\x\yy"));
        t.File(@"src\x\yy\after-move.cs", 33);
        System.IO.Directory.Delete(t.P("old"), recursive: true);
        WriteLarge(t.P(@"big\large.bin"), 50L << 20);

        StoreSnapshot.AssertEventuallyMatches(watcher, store, t.Root, Timeout);
        StoreSnapshot.AssertConsistent(store);
        output.WriteLine($"extended={watcher.UsingExtendedNotifications} converged in {sw.Elapsed.TotalSeconds:F1}s; " +
                         $"batches={watcher.Counters.Batches} ops={watcher.Counters.Operations} queries={watcher.Counters.Queries} " +
                         $"rescans={watcher.Counters.Rescans} maxLock={watcher.Counters.MaxLockHold.TotalMilliseconds:F3}ms");

        Assert.Equal(LiveState.Watcher, watcher.State);
        if (extended && store.Volume!.IsNtfs) Assert.True(watcher.UsingExtendedNotifications);
        if (!extended) Assert.False(watcher.UsingExtendedNotifications);
        Assert.Equal(aNode, Resolve(store, @"docs\a.txt"));          // updated in place
        Assert.Equal(bNode, Resolve(store, @"docs\b-renamed.txt"));  // renamed in place
        Assert.Equal(yNode, Resolve(store, @"src\x\yy"));            // directory moved with its subtree
        Assert.Equal(50L << 20, store.Size[Resolve(store, @"big\large.bin")]);
    }

    /// <summary>
    /// The two halves of a rename (RENAMED_OLD_NAME, RENAMED_NEW_NAME) can come in two completions, and the second one can
    /// miss the batch (busy thread pool, the renaming thread preempted between the two reports: seen once as a flaky run
    /// of the end-to-end test above). Simulated deterministically: the renames are made on disk before the watch starts,
    /// then their halves are queued one batch apart. The rename must still be one: the folder and its subtree keep their
    /// NodeIds and nothing is rescanned (applied alone, the OLD half would remove the node and the NEW half add and
    /// rescan it).
    /// </summary>
    [Fact]
    public void A_rename_split_across_batches_keeps_the_node()
    {
        using var t = new TempTree("rdcw-split");
        for (int i = 0; i < 20; i++) t.File($@"p\folder\f{i}.txt", 100 + i);
        t.File(@"p\file.txt", 7);
        var session = ScanRunner.Run(Request(t.Root), [new ReferenceWalker()]);
        var store = session.Store!;
        uint folder = Resolve(store, @"p\folder");
        uint child = Resolve(store, @"p\folder\f3.txt");
        uint file = Resolve(store, @"p\file.txt");
        Assert.NotEqual(NodeStore.None, folder);
        // Not watched yet: these renames reach the watcher only through the halves queued below.
        System.IO.Directory.Move(t.P(@"p\folder"), t.P(@"p\folder-renamed"));
        System.IO.File.Move(t.P(@"p\file.txt"), t.P(@"p\file-renamed.txt"));

        var batchGap = TimeSpan.FromMilliseconds(300);
        using var watcher = new DirectoryChangeWatcher(new LiveOptions { CoalesceWindow = TimeSpan.FromMilliseconds(20) });
        watcher.Start(store, session);
        Thread.Sleep(300);
        long rescans = watcher.Counters.Rescans;
        watcher.TestInject(new DirChangeEvent(FileAction.RenamedOldName, @"p\folder"));
        Thread.Sleep(batchGap); // the apply thread cuts a batch that ends with the OLD half
        watcher.TestInject(new DirChangeEvent(FileAction.RenamedNewName, @"p\folder-renamed"), new DirChangeEvent(FileAction.Modified, "p"));
        watcher.TestInject(new DirChangeEvent(FileAction.RenamedOldName, @"p\file.txt"));
        Thread.Sleep(batchGap);
        watcher.TestInject(new DirChangeEvent(FileAction.RenamedNewName, @"p\file-renamed.txt"));

        StoreSnapshot.AssertEventuallyMatches(watcher, store, t.Root, Timeout);
        StoreSnapshot.AssertConsistent(store);
        output.WriteLine($"batches={watcher.Counters.Batches} events={watcher.Counters.Events} rescans={watcher.Counters.Rescans - rescans}");
        Assert.Equal(folder, Resolve(store, @"p\folder-renamed"));
        Assert.Equal(child, Resolve(store, @"p\folder-renamed\f3.txt"));
        Assert.Equal(file, Resolve(store, @"p\file-renamed.txt"));
        Assert.Equal(rescans, watcher.Counters.Rescans);
        Assert.Equal(LiveState.Watcher, watcher.State);
    }

    /// <summary>An OLD half whose NEW half never comes (events lost) still counts as a removal, once
    /// <see cref="LiveOptions.RenamePairWait"/> has passed.</summary>
    [Fact]
    public void A_rename_half_that_stays_alone_is_a_removal_after_the_wait()
    {
        using var t = new TempTree("rdcw-dangling");
        t.File(@"p\gone\x.txt", 10);
        t.File(@"p\stays.txt", 20);
        var session = ScanRunner.Run(Request(t.Root), [new ReferenceWalker()]);
        var store = session.Store!;
        Assert.NotEqual(NodeStore.None, Resolve(store, @"p\gone"));
        System.IO.Directory.Delete(t.P(@"p\gone"), recursive: true); // not watched yet

        var wait = TimeSpan.FromMilliseconds(800);
        using var watcher = new DirectoryChangeWatcher(new LiveOptions { CoalesceWindow = TimeSpan.FromMilliseconds(20), RenamePairWait = wait });
        watcher.Start(store, session);
        Thread.Sleep(300);
        var sw = Stopwatch.StartNew();
        watcher.TestInject(new DirChangeEvent(FileAction.RenamedOldName, @"p\gone"));
        while (Resolve(store, @"p\gone") != NodeStore.None && sw.Elapsed < Timeout) Thread.Sleep(10);
        var elapsed = sw.Elapsed;
        output.WriteLine($"removed after {elapsed.TotalMilliseconds:F0} ms (wait {wait.TotalMilliseconds:F0} ms), batches={watcher.Counters.Batches}");
        Assert.Equal(NodeStore.None, Resolve(store, @"p\gone"));
        Assert.True(elapsed >= wait - TimeSpan.FromMilliseconds(100), $"applied after {elapsed}, before the pair wait ended");
        StoreSnapshot.AssertEventuallyMatches(watcher, store, t.Root, Timeout);
        StoreSnapshot.AssertConsistent(store);
    }

    [Fact]
    public void Bulk_creates_directory_moves_and_deletes_converge()
    {
        using var t = new TempTree("rdcw-bulk");
        for (int d = 0; d < 5; d++) t.File($@"seed{d}\s.txt", 10);
        using var watcher = new DirectoryChangeWatcher();
        var session = ScanRunner.Run(Request(t.Root), [new ReferenceWalker()], s => watcher.StartEarly(s));
        var store = session.Store!;
        watcher.Attach(store);
        var sw = Stopwatch.StartNew();
        for (int d = 0; d < 12; d++)
            for (int i = 0; i < 250; i++) t.File($@"bulk{d}\f{i}.bin", 100 + i);
        for (int d = 0; d < 12; d += 2) System.IO.Directory.Move(t.P($"bulk{d}"), t.P($@"seed{d % 5}\moved{d}"));
        for (int d = 1; d < 12; d += 4) System.IO.Directory.Delete(t.P($"bulk{d}"), recursive: true);

        StoreSnapshot.AssertEventuallyMatches(watcher, store, t.Root, Timeout);
        StoreSnapshot.AssertConsistent(store);
        var c = watcher.Counters;
        output.WriteLine($"converged in {sw.Elapsed.TotalSeconds:F1}s (incl. 2 s quiet): batches={c.Batches} events={c.Events} ops={c.Operations} " +
                         $"queries={c.Queries} rescans={c.Rescans} overflows={c.Overflows} slices={c.LockSlices} slow>2ms={c.SlowLockSlices} " +
                         $"maxLock={c.MaxLockHold.TotalMilliseconds:F2}ms compactions={c.Compactions}");
        Assert.True(c.LockSlices > 1, "large batches are applied in several write-lock slices");
    }

    [Fact]
    public void Overflow_with_a_tiny_buffer_rescans_the_hot_set()
    {
        using var t = new TempTree("rdcw-overflow");
        t.File(@"burst\seed.txt", 1);
        t.File(@"quiet\untouched.txt", 2);
        using var watcher = new DirectoryChangeWatcher(new LiveOptions { DirectoryBufferSize = 512, MaxOverflows = 1000 })
        {
            TestRearmDelayMs = 30, // the burst outruns the consumer: the 512-byte kernel buffer overflows
        };
        var session = ScanRunner.Run(Request(t.Root), [new ReferenceWalker()], s => watcher.StartEarly(s));
        var store = session.Store!;
        watcher.Attach(store);
        Thread.Sleep(300);

        for (int i = 0; i < 1500; i++) t.File($@"burst\f{i:D4}-with-a-longer-name.txt", i % 50);
        for (int i = 0; i < 1500; i += 3) System.IO.File.Delete(t.P($@"burst\f{i:D4}-with-a-longer-name.txt"));
        for (int i = 1; i < 300; i += 3) System.IO.File.Move(t.P($@"burst\f{i:D4}-with-a-longer-name.txt"), t.P($@"burst\r{i:D4}.txt"));

        StoreSnapshot.AssertEventuallyMatches(watcher, store, t.Root, Timeout);
        StoreSnapshot.AssertConsistent(store);
        output.WriteLine($"overflows={watcher.Counters.Overflows} rescans={watcher.Counters.Rescans} batches={watcher.Counters.Batches}");
        Assert.True(watcher.Counters.Overflows > 0, "a 512-byte buffer must overflow");
        Assert.True(watcher.Counters.Rescans > 0, "an overflow must trigger a hot-set rescan");
        Assert.Equal(LiveState.Watcher, watcher.State);
    }

    [Fact]
    public void Repeated_overflows_mark_the_store_stale()
    {
        using var t = new TempTree("rdcw-stale");
        t.Dir("burst");
        var states = new List<LiveState>();
        using var watcher = new DirectoryChangeWatcher(new LiveOptions { DirectoryBufferSize = 512, MaxOverflows = 0 })
        {
            TestRearmDelayMs = 30,
        };
        watcher.StateChanged += s => { lock (states) states.Add(s); };
        var session = ScanRunner.Run(Request(t.Root), [new ReferenceWalker()], s => watcher.StartEarly(s));
        var store = session.Store!;
        watcher.Attach(store);
        for (int i = 0; i < 800; i++) t.File($@"burst\file-number-{i:D4}.dat", 1);

        var sw = Stopwatch.StartNew();
        while (watcher.State != LiveState.Stale && sw.Elapsed < Timeout) Thread.Sleep(50);
        Assert.Equal(LiveState.Stale, watcher.State);
        Assert.Equal(StorePhase.Stale, store.Phase);
        lock (states) Assert.Contains(LiveState.Stale, states);
        // Still applied best-effort.
        StoreSnapshot.AssertEventuallyMatches(watcher, store, t.Root, Timeout);
    }

    [Fact]
    public void Device_removal_hooks_close_and_reopen_the_watch()
    {
        using var t = new TempTree("rdcw-device");
        t.File(@"d\first.txt", 10);
        using var watcher = new DirectoryChangeWatcher(new LiveOptions { HotSetWindow = TimeSpan.FromMinutes(2) });
        var session = ScanRunner.Run(Request(t.Root), [new ReferenceWalker()], s => watcher.StartEarly(s));
        var store = session.Store!;
        watcher.Attach(store);
        t.File(@"d\second.txt", 20);
        StoreSnapshot.AssertEventuallyMatches(watcher, store, t.Root, Timeout);

        watcher.CloseVolumeHandles(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\"); // another volume: ignored
        Assert.Equal(LiveState.Watcher, watcher.State);

        string volumeId = store.Volume!.VolumeGuidPath ?? store.Volume.RootPath;
        watcher.CloseVolumeHandles(volumeId);
        Assert.Equal(LiveState.Off, watcher.State);
        t.File(@"d\while-closed.txt", 30); // no notification can arrive now

        watcher.Reopen();
        Assert.Equal(LiveState.Watcher, watcher.State);
        StoreSnapshot.AssertEventuallyMatches(watcher, store, t.Root, Timeout); // the hot set (d) was rescanned
        Assert.NotEqual(NodeStore.None, Resolve(store, @"d\while-closed.txt"));
    }

    [Fact]
    public void Service_picks_the_directory_watcher_and_attaches_when_the_scan_completes()
    {
        using var t = new TempTree("service");
        t.File(@"s\one.txt", 1);
        using var service = new LiveUpdateService();
        var states = new List<LiveState>();
        service.StateChanged += s => { lock (states) states.Add(s); };
        var session = ScanRunner.Run(Request(t.Root), [new ReferenceWalker()], s => service.AttachWhenComplete(s));
        var store = session.Store!;

        Assert.Equal(LiveWatcherKind.Directory, service.Kind); // the reference walker builds no FRN map
        var dir = Assert.IsType<DirectoryChangeWatcher>(service.Current);
        Assert.Same(store, dir.Store);
        Assert.Equal(LiveState.Watcher, service.State);

        t.File(@"s\two.txt", 2222);
        System.IO.File.Delete(t.P(@"s\one.txt"));
        StoreSnapshot.AssertEventuallyMatches(service, store, t.Root, Timeout);
        lock (states) Assert.Contains(LiveState.Watcher, states);
    }

    [Fact]
    public void Watching_a_folder_inside_a_whole_volume_store_maps_paths_below_the_scan_root()
    {
        using var t = new TempTree("rdcw-prefix");
        t.File(@"w\a.txt", 100);
        t.File(@"w\sub\b.txt", 200);
        t.File(@"other\o.txt", 300);
        // Like the MFT engine: the store covers more than the requested folder and ScanRoot points at it.
        var whole = ScanRunner.Run(Request(t.Root), [new ReferenceWalker()]);
        var store = whole.Store!;
        uint w = Resolve(store, "w");
        uint other = Resolve(store, @"other\o.txt");
        store.ScanRoot = w;
        using var watcher = new DirectoryChangeWatcher();
        watcher.StartEarly(new ScanSession(Request(t.P("w")), store.Volume!));
        watcher.Attach(store); // used to throw: store root != watched root

        t.File(@"w\new.txt", 55);
        System.IO.File.AppendAllText(t.P(@"w\a.txt"), new string('x', 400));
        System.IO.File.Move(t.P(@"w\sub\b.txt"), t.P(@"w\b-moved.txt"));
        System.IO.Directory.Delete(t.P(@"w\sub"));
        t.File(@"w\d2\c.txt", 7);

        StoreSnapshot.AssertEventuallyMatches(watcher, store, t.P("w"), Timeout, liveStart: w);
        StoreSnapshot.AssertConsistent(store);
        Assert.Equal(other, Resolve(store, @"other\o.txt"));
        Assert.Equal(300, store.Dirs.TotSize[store.DirIdOf[Resolve(store, "other")]]);
        Assert.Equal(LiveState.Watcher, watcher.State);
    }

    [Fact]
    public void Renaming_the_watched_root_marks_the_store_stale_without_deleting_nodes()
    {
        using var t = new TempTree("rdcw-rootmove");
        t.File(@"root\a.txt", 100);
        t.File(@"root\d\b.txt", 200);
        using var watcher = new DirectoryChangeWatcher();
        var session = ScanRunner.Run(Request(t.P("root")), [new ReferenceWalker()], s => watcher.StartEarly(s));
        var store = session.Store!;
        watcher.Attach(store);
        uint a = Resolve(store, "a.txt"), b = Resolve(store, @"d\b.txt");

        System.IO.Directory.Move(t.P("root"), t.P("renamed")); // the watch handle follows the directory
        System.IO.File.AppendAllText(t.P(@"renamed\a.txt"), "more");
        System.IO.File.AppendAllText(t.P(@"renamed\d\b.txt"), "more");

        var sw = Stopwatch.StartNew();
        while (watcher.State != LiveState.Stale && sw.Elapsed < Timeout) Thread.Sleep(50);
        Assert.Equal(LiveState.Stale, watcher.State);
        Assert.Equal(StorePhase.Stale, store.Phase);
        Assert.False(store.GetFlags(a).Has(NodeFlags.Deleted));
        Assert.False(store.GetFlags(b).Has(NodeFlags.Deleted));
        Assert.Equal(300, store.Dirs.TotSize[NodeStore.RootDir]);
    }

    [Fact]
    public void Watch_prefix_rules()
    {
        using var s = new SynthStore();
        uint a = s.Dir("A", 100);
        s.Dir(@"A\B", 101);
        Assert.Equal("", DirectoryChangeWatcher.WatchPrefix(s.S, @"X:\"));
        Assert.Equal(@"a\b", DirectoryChangeWatcher.WatchPrefix(s.S, @"x:\a\b\")); // resolved case-insensitively
        Assert.Null(DirectoryChangeWatcher.WatchPrefix(s.S, @"Y:\A"));
        s.S.ScanRoot = a; // a junction-resolved scan root wins over the text of the watched path
        Assert.Equal("A", DirectoryChangeWatcher.WatchPrefix(s.S, @"X:\Docs"));
        Assert.Null(DirectoryChangeWatcher.WatchPrefix(s.S, @"Y:\A"));
    }

    /// <summary>Publishes a store whose root has nothing to do with the request (forces Attach to fail).</summary>
    private sealed class ForeignRootEngine : IScanEngine
    {
        public string Name => "Foreign";

        public bool CanScan(ScanRequest request, VolumeInfo volume, out string? reason)
        {
            reason = null;
            return true;
        }

        public Task RunAsync(ScanSession session, CancellationToken ct)
        {
            var s = new NodeStore(@"Q:\elsewhere", 1u << 10) { EngineName = Name, Volume = session.Volume };
            s.CreateRoot();
            session.PublishStore(s);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void A_failing_attach_turns_live_updates_off_without_failing_the_scan()
    {
        using var t = new TempTree("service-attach-fail");
        using var service = new LiveUpdateService();
        var session = ScanRunner.Run(Request(t.Root), [new ForeignRootEngine()], s => service.AttachWhenComplete(s));
        using var store = session.Store!;
        Assert.Null(session.Fault);
        Assert.Equal(ScanPhase.Complete, session.Phase);
        Assert.Equal(LiveFallbackReason.AttachFailed, service.FallbackReason);
        Assert.NotNull(service.Notice);
        Assert.Equal(LiveState.Off, service.State);
    }

    [Fact]
    public void Usn_watcher_fails_fast_without_elevation()
    {
        if (Privileges.IsElevated) return; // covered by the admin test
        using var t = new TempTree("usn-denied");
        var session = new ScanSession(Request(t.Root), VolumeInspector.Inspect(t.Root));
        using var usn = new UsnJournalWatcher();
        var sw = Stopwatch.StartNew();
        usn.StartEarly(session);
        Assert.Equal(LiveState.Off, usn.State);
        Assert.Contains("error 5", usn.Counters.LastError, StringComparison.Ordinal); // ERROR_ACCESS_DENIED opening the volume
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2));
        Assert.False(UsnJournalWatcher.TryQueryJournal(session.Volume.DevicePath!, out _, out int err));
        Assert.Equal(5, err);
    }

    [Fact]
    public void Watcher_selection_rules()
    {
        var ntfs = new VolumeInfo { RootPath = @"C:\", FileSystem = "NTFS" };
        var refs = new VolumeInfo { RootPath = @"D:\", FileSystem = "ReFS" };
        var fat = new VolumeInfo { RootPath = @"E:\", FileSystem = "exFAT" };
        Assert.Equal(LiveWatcherKind.Usn, LiveUpdateService.Choose(true, ntfs, true, true));
        Assert.Equal(LiveWatcherKind.Usn, LiveUpdateService.Choose(true, refs, true, true));
        Assert.Equal(LiveWatcherKind.Directory, LiveUpdateService.Choose(false, ntfs, true, true)); // not elevated
        Assert.Equal(LiveWatcherKind.Directory, LiveUpdateService.Choose(true, ntfs, false, true)); // journal not active
        Assert.Equal(LiveWatcherKind.Directory, LiveUpdateService.Choose(true, ntfs, true, false)); // no FRN map
        Assert.Equal(LiveWatcherKind.Directory, LiveUpdateService.Choose(true, fat, true, true));
        Assert.Equal(LiveWatcherKind.Directory, LiveUpdateService.Choose(true, null, true, true));
    }
}

/// <summary>USN journal end-to-end. Needs an elevated process (run with <c>build.ps1 test -Admin</c>).</summary>
[Trait("Requires", "Admin")]
public class UsnJournalWatcherAdminTests(ITestOutputHelper output)
{
    [Fact]
    public void Usn_live_store_tracks_disk_changes()
    {
        if (!Privileges.IsElevated)
        {
            output.WriteLine("Skipped: the process is not elevated.");
            return;
        }
        using var t = new TempTree("usn");
        var vol = VolumeInspector.Inspect(t.Root);
        int err = 0;
        if (!vol.IsNtfs || vol.DevicePath == null || !UsnJournalWatcher.TryQueryJournal(vol.DevicePath, out _, out err))
        {
            output.WriteLine($"Skipped: no active NTFS change journal on {vol.RootPath} (error {err}).");
            return;
        }
        t.File(@"docs\a.txt", 1000);
        t.File(@"docs\b.txt", 2000);
        t.File(@"old\sub\deep.txt", 20);
        t.File("mover.txt", 5);

        var request = new ScanRequest { RootPath = t.Root, Engine = ScanEngineKind.Reference };
        using var watcher = new UsnJournalWatcher();
        var session = ScanRunner.Run(request, [new ReferenceWalker()], s => watcher.StartEarly(s));
        var store = session.Store!;
        Assert.Equal(LiveState.Usn, watcher.State);
        BuildFrnMap(store);

        t.File(@"docs\pre-attach.txt", 77); // replayed from the journal
        watcher.Attach(store);

        t.File(@"new\deeper\n2.txt", 22);
        System.IO.File.AppendAllText(t.P(@"docs\a.txt"), new string('+', 500));
        System.IO.File.Move(t.P(@"docs\b.txt"), t.P(@"docs\b-renamed.txt"));
        System.IO.File.Move(t.P("mover.txt"), t.P(@"new\mover.txt"));
        System.IO.Directory.Delete(t.P("old"), recursive: true);
        using (var fs = new FileStream(t.P("growing.bin"), FileMode.Create))
        {
            fs.Write(new byte[1 << 20]);
            fs.Flush();
            Thread.Sleep(1500); // still open: only the open-hot poll can see the growth
            fs.Write(new byte[1 << 20]);
        }

        StoreSnapshot.AssertEventuallyMatches(watcher, store, t.Root, TimeSpan.FromSeconds(60));
        StoreSnapshot.AssertConsistent(store);
        Assert.Equal(LiveState.Usn, watcher.State);
        output.WriteLine($"batches={watcher.Counters.Batches} events={watcher.Counters.Events} queries={watcher.Counters.Queries}");
    }

    /// <summary>The reference walker records no file ids: build the FRN map the MFT/Dir engines would provide.</summary>
    private static void BuildFrnMap(NodeStore store)
    {
        using var src = new NativeFileMetadataSource(store.RootPath, store.Volume!.ClusterSize, true, wantFileIds: true);
        store.Frn = new FrnMap();
        var stack = new Stack<uint>();
        stack.Push(NodeStore.RootNode);
        while (stack.Count > 0)
        {
            uint n = stack.Pop();
            if (!store.IsLive(n)) continue;
            if (src.TryQuery(PathBuilder.GetFullPath(store, n), out var m) != MetadataStatus.Ok || m.FileId == 0) continue;
            if (store.IsDir(n))
            {
                store.Dirs.Frn[store.DirIdOf[n]] = m.FileId;
                store.Frn.Set(m.FileId, n);
                foreach (uint c in store.GetChildrenOfNode(n)) stack.Push(c);
            }
            else store.Frn.TryClaim(m.FileId, n, out _);
        }
    }
}
