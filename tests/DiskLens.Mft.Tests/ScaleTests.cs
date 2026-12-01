using System.Diagnostics;
using System.Globalization;
using DiskLens.Core.Model;
using DiskLens.Engines.Mft;
using Xunit.Abstractions;

namespace DiskLens.Mft.Tests;

public class ScaleTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Two_hundred_thousand_records_parse_and_build_in_linear_time()
    {
        const uint Count = 200_000;
        const int RecordSize = 1024;
        var logical = new byte[(long)Count * RecordSize];
        var system = new MftModel(RecordSize);
        system.AddSystemFiles();
        foreach (var (rec, raw) in system.ToImage().Records) raw.CopyTo(logical, rec * RecordSize);

        var rng = new Random(1);
        var dirs = new List<(uint Rec, ushort Seq)> { (5, 5) };
        long expectedSize = 0;
        int files = 0, links = 0;
        var gen = Stopwatch.StartNew();
        for (uint rec = 40; rec < Count; rec++)
        {
            var parent = dirs[rng.Next(dirs.Count)];
            var b = new MftRecordBuilder(rec, (ushort)(rec % 50 + 1), RecordSize).StdInfo(0x01D9_0000_0000_0000 + rec);
            string name = "n" + rec.ToString(CultureInfo.InvariantCulture);
            if (rec % 12 == 0)
            {
                b.Dir().Name(parent.Rec, parent.Seq, name).IndexRoot();
                dirs.Add((rec, (ushort)(rec % 50 + 1)));
            }
            else
            {
                long size = rng.Next(0, 3) == 0 ? rng.Next(0, 500) : rng.Next(1000, 10_000_000);
                b.Name(parent.Rec, parent.Seq, name + ".txt", NtfsConst.NamespaceWin32).Name(parent.Rec, parent.Seq, "N~1.TXT", NtfsConst.NamespaceDos);
                if (size < 500) b.Data((int)size);
                else b.DataNonResident(size, (size + 4095) / 4096 * 4096);
                if (rec % 97 == 0) { b.Name(dirs[rng.Next(dirs.Count)].Rec, 0, "x" + name); links++; } // stale parent → orphan
                expectedSize += size;
                files++;
            }
            b.Build().CopyTo(logical, rec * RecordSize);
        }
        gen.Stop();

        var layout = MftLayout.Create(RecordSize, 4096, 512, logical.Length, [new DataRun(0, 0, logical.Length / 4096)]);
        var settings = new MftScanSettings { NodeCapacity = 1u << 22 };
        var sw = Stopwatch.StartNew();
        var (store, stats) = await MftScanCore.ScanAsync(new MemoryByteSource(logical), layout, @"C:\", settings, null, null, default);
        sw.Stop();
        using (store)
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"generate {gen.ElapsedMilliseconds} ms; scan {sw.ElapsedMilliseconds} ms (read+parse {stats.ReadTime.TotalMilliseconds:F0} ms, build {stats.BuildTime.TotalMilliseconds:F0} ms) for {Count} records, {store.NodeCount} nodes, {Environment.ProcessorCount} CPUs"));
            Assert.Equal(0, stats.BadRecords);
            uint root = NodeStore.RootNode;
            // Root total = user files (system files are hidden) + the orphaned hard links are secondaries.
            Assert.Equal(expectedSize, store.GetTotalSize(root));
            Assert.Equal(files, store.GetFileCount(root));
            Assert.True(stats.Build!.OrphanLinks >= links);
            StoreAssert.AssertStructure(store);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), "scan took " + sw.Elapsed);
        }
    }
}
