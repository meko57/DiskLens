using DiskLens.Core.Model;
using Xunit.Abstractions;

namespace DiskLens.Dir.Tests;

/// <summary>
/// Many hard-link groups spread over many directories: the primary choice must not depend on thread timing,
/// and the end-of-scan flips (with the deferred LatestMTime pass) must leave exactly consistent totals.
/// </summary>
public sealed class HardLinkStressTests
{
    private readonly ITestOutputHelper _out;

    public HardLinkStressTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void ManyGroups_SamePrimariesForEveryThreadCount()
    {
        string root = Path.Combine(Path.GetTempPath(), "DiskLens.Links-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var rng = new Random(1234);
            var dirs = new List<string>();
            for (int i = 0; i < 40; i++)
            {
                string d = Path.Combine(root, "d" + (i % 8).ToString("00", System.Globalization.CultureInfo.InvariantCulture), "s" + i.ToString("00", System.Globalization.CultureInfo.InvariantCulture));
                Directory.CreateDirectory(d);
                dirs.Add(d);
            }
            long uniqueSize = 0;
            var groups = new List<string[]>();
            var baseTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            for (int g = 0; g < 150; g++)
            {
                int size = rng.Next(1, 40_000);
                string first = Path.Combine(dirs[rng.Next(dirs.Count)], $"f{g}.bin");
                File.WriteAllBytes(first, new byte[size]);
                File.SetLastWriteTimeUtc(first, baseTime.AddMinutes(rng.Next(0, 100_000)));
                uniqueSize += size;
                var links = new List<string> { first };
                int extra = 1 + rng.Next(3);
                for (int k = 0; k < extra; k++)
                {
                    string link = Path.Combine(dirs[rng.Next(dirs.Count)], $"l{g}_{k}.bin");
                    TestNative.CreateHardLink(link, first);
                    links.Add(link);
                }
                groups.Add(links.ToArray());
            }
            for (int i = 0; i < 100; i++) // plain files with their own mtimes, so LatestMTime has competition
            {
                string p = Path.Combine(dirs[rng.Next(dirs.Count)], $"plain{i}.txt");
                File.WriteAllBytes(p, new byte[rng.Next(0, 5000)]);
                File.SetLastWriteTimeUtc(p, baseTime.AddMinutes(rng.Next(0, 100_000)));
                uniqueSize += new FileInfo(p).Length;
            }

            // Expected primary per group: min (parent record, ordinal name).
            var expected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var links in groups)
            {
                expected.Add(links
                    .OrderBy(p => TestNative.GetFileId(Path.GetDirectoryName(p)!).Low & FrnMap.RecordMask)
                    .ThenBy(p => Path.GetFileName(p), StringComparer.Ordinal)
                    .First());
            }

            HashSet<string>? previous = null;
            foreach (int threads in new[] { 1, 4, 32, 32 })
            {
                var s = ScanHelpers.ScanDir(root, countOnce: true, threads: threads);
                using var store = s.Store!;
                Assert.Equal(uniqueSize, store.Dirs.TotSize[0]);
                Assert.Equal(groups.Count, store.HardLinks.Count);
                var primaries = new HashSet<string>(StringComparer.Ordinal);
                foreach (var links in groups)
                {
                    foreach (string link in links)
                    {
                        uint node = ScanHelpers.Find(store, link);
                        Assert.NotEqual(NodeStore.None, node);
                        Assert.Equal(links.Length, store.LinkCount[node]);
                        if (!store.GetFlags(node).Has(NodeFlags.HardLinkSecondary)) primaries.Add(link);
                    }
                }
                Assert.Equal(groups.Count, primaries.Count);
                Assert.True(expected.SetEquals(primaries), $"threads {threads}: primaries differ from the rule");
                if (previous != null) Assert.True(previous.SetEquals(primaries));
                previous = primaries;
                ScanHelpers.AssertTotalsConsistent(store); // sizes, counts and LatestMTime after the flips
            }
            _out.WriteLine($"{groups.Count} groups, {groups.Sum(g => g.Length)} links, unique size {uniqueSize}");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
