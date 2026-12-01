using System.Diagnostics;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Dir;
using Xunit.Abstractions;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace DiskLens.Dir.Tests;

/// <summary>Real-folder comparisons, concurrency, cancellation and handle hygiene (C:\Program Files\dotnet).</summary>
public sealed class RealFolderTests
{
    private static readonly string DotnetRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
    private readonly ITestOutputHelper _out;

    public RealFolderTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void Dotnet_MatchesReferenceWalker()
    {
        var reference = ScanHelpers.Scan(new ReferenceWalker(), DotnetRoot, countOnce: false);
        var engine = new DirScanEngine();
        var dir = ScanHelpers.Scan(engine, DotnetRoot, countOnce: false);
        using var a = reference.Store!;
        using var b = dir.Store!;
        _out.WriteLine($"reference {reference.Elapsed.ElapsedMilliseconds} ms, dir {dir.Elapsed.ElapsedMilliseconds} ms, {b.NodeCount} nodes, {engine.LastStats}");
        Assert.Equal(a.Dirs.TotSize[0], b.Dirs.TotSize[0]);
        Assert.Equal(a.Dirs.Files[0], b.Dirs.Files[0]);
        Assert.Equal(a.Dirs.Dirs[0], b.Dirs.Dirs[0]);
        ScanHelpers.AssertSameLogicalTree(a, b, _out);
        ScanHelpers.AssertTotalsConsistent(b);
    }

    [Fact]
    public void ThreadCounts_GiveIdenticalTrees()
    {
        using var baseline = ScanHelpers.ScanDir(DotnetRoot, threads: 1).Store!;
        foreach (int threads in new[] { 2, 7, 32 })
        {
            using var other = ScanHelpers.ScanDir(DotnetRoot, threads: threads).Store!;
            Assert.Equal(baseline.NodeCount, other.NodeCount);
            ScanHelpers.AssertSameLogicalTree(baseline, other, _out);
            ScanHelpers.AssertTotalsConsistent(other);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task Cancellation_MarksPartialAndReleasesEverything(int threads)
    {
        var engine = new DirScanEngine();
        var request = new ScanRequest
        {
            RootPath = PathNormalizer.Normalize(DotnetRoot),
            Options = new ScanOptions { ThreadCount = threads },
        };
        var session = ScanRunner.Start(request, [engine]);
        var sw = Stopwatch.StartNew();
        // Cancel mid-scan (~10% of the ~15k entries), while workers are inside open/query calls.
        while (session.ItemsProcessed < 1500 && session.Phase < ScanPhase.Finalizing && sw.ElapsedMilliseconds < 10_000) Thread.SpinWait(50);
        session.Cancellation.Cancel();
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(10)); // throws TimeoutException if the scan does not stop
        _out.WriteLine($"stopped {sw.ElapsedMilliseconds} ms after start; {engine.LastStats}");

        using var store = session.Store!;
        var stats = engine.LastStats!;
        if (session.Phase == ScanPhase.Complete)
        {
            _out.WriteLine("scan finished before the cancel landed; nothing to verify");
            return;
        }
        Assert.Equal(ScanPhase.Cancelled, session.Phase);
        Assert.True(stats.Cancelled);
        Assert.Equal(0, stats.HandlesLeaked);
        Assert.Equal(0, store.Dirs.Pending[0]); // every directory completed exactly once (published or skipped)

        int partial = 0;
        for (uint d = 0; d < store.Dirs.ReadableCount; d++)
            if (store.GetFlags(store.Dirs.Node[d]).Has(NodeFlags.Partial)) partial++;
        _out.WriteLine($"{partial} partial directories, {store.NodeCount} nodes");
        Assert.True(partial > 0);
        ScanHelpers.AssertTotalsConsistent(store);
    }

    [Fact]
    public void HandleCount_ReturnsToBaseline()
    {
        var proc = Process.GetCurrentProcess();
        for (int i = 0; i < 2; i++) ScanHelpers.ScanDir(DotnetRoot).Store!.Dispose(); // warm up (DLLs, thread pool)
        Collect();
        proc.Refresh();
        int before = proc.HandleCount;

        int peak = 0;
        for (int i = 0; i < 5; i++)
        {
            var engine = new DirScanEngine();
            var s = ScanHelpers.Scan(engine, DotnetRoot, threads: i == 0 ? 1 : 24);
            s.Store!.Dispose();
            Assert.Equal(0, engine.LastStats!.HandlesLeaked);
            peak = Math.Max(peak, engine.LastStats.PeakOpenHandles);
        }
        Collect();
        proc.Refresh();
        int after = proc.HandleCount;
        _out.WriteLine($"handles before {before}, after {after}, peak open directory handles {peak}");
        Assert.InRange(after, 0, before + 16);
    }

    [Fact]
    public void StorageProbe_Rules()
    {
        Assert.Equal(24, StorageProbe.RecommendThreads(StorageKind.Ssd, 12));
        Assert.Equal(32, StorageProbe.RecommendThreads(StorageKind.Ssd, 64));
        Assert.Equal(2, StorageProbe.RecommendThreads(StorageKind.Hdd, 12));
        Assert.Equal(1, StorageProbe.RecommendThreads(StorageKind.UsbHdd, 12));
        Assert.Equal(16, StorageProbe.RecommendThreads(StorageKind.Remote, 12));
        Assert.Equal(12, StorageProbe.RecommendThreads(StorageKind.Unknown, 12));

        var info = StorageProbe.Probe(VolumeInspector.Inspect(DotnetRoot));
        _out.WriteLine($"system volume storage: {info}");
        Assert.NotEqual(StorageKind.Remote, info.Kind);
    }

    private static void Collect()
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }
}
