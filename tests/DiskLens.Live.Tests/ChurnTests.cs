using System.Diagnostics;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Dir;
using Xunit.Abstractions;

namespace DiskLens.Live.Tests;

/// <summary>
/// End-to-end regression for the live-check defect (files deleted or moved during heavy churn stayed in the store):
/// a %TEMP% fixture scanned and rescanned with the directory engine (FRN map and FileIds, as in the App and the Bench),
/// watched by the directory watcher, compared per path with a fresh directory-engine scan.
/// </summary>
public class ChurnTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    private static ScanRequest Request(string root) => new() { RootPath = root, Engine = ScanEngineKind.Dir };

    private static uint Resolve(NodeStore s, string rel)
    {
        s.Lock.EnterReadLock();
        try { return new PathResolver(s).ResolveRelative(NodeStore.RootNode, rel); }
        finally { s.Lock.ExitReadLock(); }
    }

    private void Report(ILiveWatcher w, Stopwatch sw)
    {
        var c = w.Counters;
        output.WriteLine($"converged in {sw.Elapsed.TotalSeconds:F1}s: events={c.Events} batches={c.Batches} ops={c.Operations} " +
                         $"queries={c.Queries} rescans={c.Rescans} overflows={c.Overflows} maxLock={c.MaxLockHold.TotalMilliseconds:F2}ms " +
                         $"lastError={c.LastError}");
    }

    /// <summary>
    /// The race, made deterministic: a new folder's rescan reads the disk after files were created in it (their events
    /// wait for the next batch); right after the scan they are deleted or moved away (reported as Removed + Added).
    /// The next batch then holds Added…Removed for paths the graft already added: before the fix they were skipped as
    /// "cancelled" and stayed (deleted files counted, moved files counted twice with an uncounted second link).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Files_grafted_by_a_rescan_and_then_deleted_or_moved_leave_no_trace(bool extended)
    {
        using var t = new TempTree(extended ? "churn-race-ex" : "churn-race");
        t.File(@"keep\k.txt", 10);
        t.Dir("dst");
        var engine = new GatedEngine(new DirScanEngine());
        var watcher = new DirectoryChangeWatcher(new LiveOptions { UseExtendedNotifications = extended },
            new SubtreeRescanner(_ => engine));
        var session = ScanRunner.Run(Request(t.Root), [new DirScanEngine()], s => watcher.StartEarly(s));
        var store = session.Store!;
        try
        {
            Assert.NotNull(store.Frn);
            watcher.Attach(store);
            var sw = Stopwatch.StartNew();
            StoreSnapshot.WaitForQuiescence(watcher, TimeSpan.FromMilliseconds(500), Timeout);

            engine.Entered.Reset();
            engine.Gate.Reset();
            engine.AfterScan = root =>
            {
                if (!root.EndsWith(@"\n", StringComparison.OrdinalIgnoreCase)) return;
                engine.AfterScan = null;
                for (int i = 0; i < 20; i++) System.IO.File.Delete(t.P($@"n\c{i}.bin"));
                for (int i = 20; i < 40; i++) System.IO.File.Move(t.P($@"n\c{i}.bin"), t.P($@"dst\c{i}.bin"));
                for (int i = 40; i < 50; i++) System.IO.File.Move(t.P($@"n\c{i}.bin"), t.P($@"n\r{i}.bin"));
            };
            t.File(@"n\seed.txt", 1); // a new folder: the watcher rescans it
            Assert.True(engine.Entered.Wait(Timeout), "the rescan of the new folder did not start");
            for (int i = 0; i < 50; i++) t.File($@"n\c{i}.bin", 1000 + i);
            Thread.Sleep(200); // let their notifications queue up behind the running batch
            engine.Gate.Set();

            StoreSnapshot.AssertEventuallyMatches(watcher, store, t.Root, Timeout, freshScan: StoreSnapshot.FreshDirScan);
            StoreSnapshot.AssertConsistent(store);
            Report(watcher, sw);
            Assert.True(engine.Runs >= 1);
            Assert.Equal(NodeStore.None, Resolve(store, @"n\c0.bin"));
            uint moved = Resolve(store, @"dst\c20.bin");
            Assert.NotEqual(NodeStore.None, moved);
            Assert.True(store.IsCounted(moved));
            Assert.False(store.GetFlags(moved).Has(NodeFlags.HardLinkSecondary));
            Assert.Equal(LiveState.Watcher, watcher.State);
        }
        finally
        {
            engine.Gate.Set();
            watcher.Dispose();
            store.Dispose();
        }
    }

    /// <summary>
    /// Log rotation across directories: each file moves to another folder (Removed + Added) and a new file takes its old
    /// name, in one burst. The old path sorts before the new one, so it is reconciled first (its node now describes the
    /// new file) while the moved file's FileId still maps to that node: the FileId rule must not move it away.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Files_moved_to_another_folder_and_replaced_at_their_old_name_are_both_counted(bool extended)
    {
        using var t = new TempTree(extended ? "churn-rotate-ex" : "churn-rotate");
        const int N = 40;
        for (int i = 0; i < N; i++) t.File($@"rot\a\log{i}.txt", 1000 + i);
        t.Dir(@"rot\b");
        var watcher = new DirectoryChangeWatcher(new LiveOptions { UseExtendedNotifications = extended },
            new SubtreeRescanner(_ => new DirScanEngine()));
        var session = ScanRunner.Run(Request(t.Root), [new DirScanEngine()], s => watcher.StartEarly(s));
        var store = session.Store!;
        try
        {
            Assert.NotNull(store.Frn);
            watcher.Attach(store);
            var sw = Stopwatch.StartNew();
            StoreSnapshot.WaitForQuiescence(watcher, TimeSpan.FromMilliseconds(500), Timeout);
            for (int i = 0; i < N; i++)
            {
                System.IO.File.Move(t.P($@"rot\a\log{i}.txt"), t.P($@"rot\b\log{i}.txt"));
                t.File($@"rot\a\log{i}.txt", 7 + i); // the new, small file at the old name
            }
            StoreSnapshot.AssertEventuallyMatches(watcher, store, t.Root, Timeout, freshScan: StoreSnapshot.FreshDirScan);
            StoreSnapshot.AssertConsistent(store);
            Report(watcher, sw);
            for (int i = 0; i < N; i += 13)
            {
                uint a = Resolve(store, $@"rot\a\log{i}.txt"), b = Resolve(store, $@"rot\b\log{i}.txt");
                Assert.NotEqual(NodeStore.None, a);
                Assert.NotEqual(NodeStore.None, b);
                Assert.Equal(7 + i, store.Size[a]);
                Assert.Equal(1000 + i, store.Size[b]);
                Assert.True(store.IsCounted(a) && store.IsCounted(b));
            }
            Assert.Equal(LiveState.Watcher, watcher.State);
        }
        finally
        {
            watcher.Dispose();
            store.Dispose();
        }
    }

    /// <summary>A smaller version of the Bench live-check churn (creates, appends, renames, moves, deletes, a big file).</summary>
    [Fact]
    public void Heavy_churn_with_directory_engine_rescans_converges_to_a_fresh_scan()
    {
        using var t = new TempTree("churn-heavy");
        for (int i = 0; i < 100; i++) t.File($@"seed\s{i % 5}\f{i}.txt", 100 + i);
        for (int i = 0; i < 30; i++) t.File($@"doomed\x{i % 3}\f{i}.bin", 50 + i);
        for (int i = 0; i < 10; i++) t.File($@"movesrc\m{i}.dat", 1000 + i);
        var watcher = new DirectoryChangeWatcher(rescanner: new SubtreeRescanner(_ => new DirScanEngine()));
        var session = ScanRunner.Run(Request(t.Root), [new DirScanEngine()], s => watcher.StartEarly(s));
        var store = session.Store!;
        try
        {
            t.File(@"preattach\p.txt", 33);
            watcher.Attach(store);
            var sw = Stopwatch.StartNew();
            const int Files = 1500;
            static string Name(int i) => $@"churn\c{i % 10}\d{(i / 10) % 5}\f{i}.dat";
            var data = new byte[8192];
            for (int i = 0; i < Files; i++)
            {
                string full = t.P(Name(i));
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                using var fs = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.Read, 1);
                fs.Write(data, 0, (i * 131) % data.Length);
            }
            for (int i = 3; i < Files; i += 10) System.IO.File.AppendAllText(t.P(Name(i)), new string('+', 100 + i % 300));
            for (int i = 7; i < Files; i += 20) System.IO.File.Move(t.P(Name(i)), t.P(Path.ChangeExtension(Name(i), ".renamed")));
            for (int i = 11; i < Files; i += 25)
            {
                string dst = t.P($@"churn\c{(i + 1) % 10}\moved\f{i}.dat");
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                System.IO.File.Move(t.P(Name(i)), dst);
            }
            for (int i = 0; i < 10; i++) System.IO.File.Move(t.P($@"movesrc\m{i}.dat"), t.P($@"seed\s1\m{i}.dat"));
            System.IO.Directory.Delete(t.P("doomed"), recursive: true);
            for (int i = 13; i < Files; i += 50) System.IO.File.Delete(t.P(Name(i)));
            System.IO.Directory.CreateDirectory(t.P("big"));
            using (var big = new FileStream(t.P(@"big\big.bin"), FileMode.Create, FileAccess.Write, FileShare.Read, 1))
            {
                var chunk = new byte[1 << 20];
                for (int i = 0; i < 32; i++)
                {
                    big.Write(chunk);
                    big.Flush();
                }
            }

            StoreSnapshot.AssertEventuallyMatches(watcher, store, t.Root, Timeout, freshScan: StoreSnapshot.FreshDirScan);
            StoreSnapshot.AssertConsistent(store);
            Report(watcher, sw);
            Assert.Equal(LiveState.Watcher, watcher.State);
        }
        finally
        {
            watcher.Dispose();
            store.Dispose();
        }
    }
}
