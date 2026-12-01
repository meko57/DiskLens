using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;

namespace DiskLens.Bench;

/// <summary>
/// <c>selftest</c>: deterministic checks of the Bench's own logic that need no elevation and no large disk scan — the
/// compare classifier rules (the MFT side of <c>compare</c> can only run elevated), the directory-entry and
/// open-file queries it relies on, the "deleted after the start" evidence, the live-check path diff, the JSON writer
/// and the PNG encoder. Uses a temporary folder under %TEMP% (deleted afterwards). Exit 0 when every check passes.
/// </summary>
internal static unsafe class SelfTestCommand
{
    private static int _passed;
    private static readonly List<string> Failures = [];

    public static int Run()
    {
        _passed = 0;
        Failures.Clear();
        Rules();
        Json();
        Png();
        LiveDiff();
        Disk();
        foreach (string f in Failures) new JsonLine().Str("kind", "selftestFailure").Str("check", f).Print();
        new JsonLine().Str("kind", "selftest").Num("passed", _passed).Num("failed", Failures.Count).Bool("ok", Failures.Count == 0).Print();
        return Failures.Count == 0 ? 0 : 1;
    }

    private static void Check(bool condition, string name)
    {
        if (condition) _passed++;
        else Failures.Add(name);
    }

    // ---- compare classifier ------------------------------------------------------------------------

    private static void Rules()
    {
        const long C = 4096;
        // Allocation-only: index entry stale (the open file and the MFT agree, the directory engine read the entry).
        Check(CompareRules.AllocStale(mft: 8 * C, other: 4 * C, current: 8 * C, dirEntry: 4 * C, recentlyWritten: false) == CompareRules.Stale.DirEntry, "alloc: stale dir entry");
        // The open file agrees with the directory engine: the MFT value is wrong unless the record was unflushed.
        Check(CompareRules.AllocStale(8 * C, 4 * C, 4 * C, 4 * C, recentlyWritten: false) == CompareRules.Stale.None, "alloc: old file, MFT odd one out is not explained");
        Check(CompareRules.AllocStale(8 * C, 4 * C, 4 * C, 4 * C, recentlyWritten: true) == CompareRules.Stale.MftRecord, "alloc: recently written, unflushed MFT record");
        // The directory engine did not read the index entry (or it changed): no staleness story.
        Check(CompareRules.AllocStale(8 * C, 4 * C, 8 * C, 6 * C, recentlyWritten: true) == CompareRules.Stale.None, "alloc: other side does not match the index entry");
        Check(CompareRules.AllocStale(8 * C, 4 * C, 8 * C, null, recentlyWritten: true) == CompareRules.Stale.None, "alloc: index entry unknown");
        Check(CompareRules.AllocStale(8 * C, 4 * C, 12 * C, 4 * C, recentlyWritten: true) == CompareRules.Stale.None, "alloc: current matches neither side");
        Check(CompareRules.AllocStale(4 * C, 4 * C, 4 * C, 4 * C, recentlyWritten: true) == CompareRules.Stale.None, "alloc: no difference");

        // Size, file that cannot be opened: the current record decides only together with the index entry.
        Check(CompareRules.RecordSizeStale(mft: 900, other: 500, recordSize: 900, dirEntry: 500, recentlyWritten: false) == CompareRules.Stale.DirEntry, "size: paging file, stale dir entry");
        Check(CompareRules.RecordSizeStale(900, 500, 900, null, false) == CompareRules.Stale.None, "size: paging file without index entry");
        Check(CompareRules.RecordSizeStale(900, 500, 900, 700, false) == CompareRules.Stale.None, "size: index entry matches neither");
        Check(CompareRules.RecordSizeStale(900, 500, 500, 500, recentlyWritten: false) == CompareRules.Stale.None, "size: old record disagreeing with the bulk read is not explained");
        Check(CompareRules.RecordSizeStale(900, 500, 500, 500, recentlyWritten: true) == CompareRules.Stale.MftRecord, "size: recent unflushed record");
        Check(CompareRules.RecordSizeStale(900, 500, 700, 500, true) == CompareRules.Stale.None, "size: record matches neither");

        // ADS: the MFT side is larger by exactly the record's ADS allocation, or within the streams' rounded sizes.
        Check(CompareRules.AdsExplains(mft: 3 * C, other: 2 * C, recordAdsAllocated: C, adsBytes: 100, adsCount: 1, C), "ads: exact record allocation");
        Check(!CompareRules.AdsExplains(3 * C, 2 * C, recordAdsAllocated: 0, adsBytes: 26, adsCount: 1, C), "ads: resident Zone.Identifier explains nothing");
        Check(!CompareRules.AdsExplains(2 * C, 3 * C, null, 10 * C, 1, C), "ads: MFT side smaller");
        Check(CompareRules.AdsExplains(5 * C, 2 * C, null, 2 * C + 5, 1, C), "ads: bound, 3 clusters for 2 clusters + 5 bytes");
        Check(!CompareRules.AdsExplains(6 * C, 2 * C, null, 2 * C + 5, 1, C), "ads: bound exceeded");
        Check(!CompareRules.AdsExplains(3 * C + 7, 2 * C, null, 10 * C, 1, C), "ads: not a whole number of clusters");
        Check(!CompareRules.AdsExplains(3 * C, 2 * C, null, 0, 0, C), "ads: no stream information");

        long start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToFileTimeUtc();
        long window = TimeSpan.FromMinutes(2).Ticks;
        Check(CompareRules.Recent(start - window, start, window), "recent: window edge");
        Check(!CompareRules.Recent(start - window - 1, start, window), "recent: before the window");
        Check(!CompareRules.Recent(0, start, 0), "recent: unknown time");
    }

    // ---- JSON ------------------------------------------------------------------------------------------

    private static void Json()
    {
        string name = "C:\\x\\çğıöşü İI \"q\"\t日本😀.txt";
        string line = new JsonLine().Str("path", name).Num("n", -5).Dbl("d", 1234.5678, "0.00").Dbl("nan", double.NaN).Bool("b", true).ToString();
        Check(line.All(c => c is >= ' ' and <= '~'), "json: ASCII only");
        // An unpaired surrogate (legal in an NTFS name) stays visible as an escape instead of becoming '?'.
        Check(JsonLine.Quote("a\uD800b").Contains("\\ud800", StringComparison.Ordinal), "json: lone surrogate escaped");
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            Check(string.Equals(root.GetProperty("path").GetString(), name, StringComparison.Ordinal), "json: round trip of non-ASCII names");
            Check(root.GetProperty("n").GetInt64() == -5 && root.GetProperty("b").GetBoolean(), "json: numbers and booleans");
            Check(string.Equals(root.GetProperty("d").GetRawText(), "1234.57", StringComparison.Ordinal), "json: invariant double");
            Check(root.GetProperty("nan").ValueKind == JsonValueKind.Null, "json: NaN is null");
        }
        catch (JsonException ex)
        {
            Failures.Add("json: parse failed: " + ex.Message);
        }
    }

    // ---- PNG -------------------------------------------------------------------------------------------

    private static void Png()
    {
        const int w = 13, h = 7, stride = 16;
        var pixels = new uint[stride * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                pixels[y * stride + x] = 0xFF000000u | (uint)((x * 37 + y * 11) & 0xFF) << 16 | (uint)((x * 5) & 0xFF) << 8 | (uint)((y * 91 + x) & 0xFF);
        string file = Path.Combine(Path.GetTempPath(), "DiskLens.Bench-selftest-" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            fixed (uint* p = pixels) PngWriter.Write(file, p, w, h, stride);
            byte[] png = File.ReadAllBytes(file);
            Check(png.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }), "png: signature");
            int pos = 8;
            var idat = new MemoryStream();
            bool crcOk = true, ihdrOk = false, end = false;
            while (pos + 12 <= png.Length && !end)
            {
                int len = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos));
                string type = System.Text.Encoding.ASCII.GetString(png, pos + 4, 4);
                var data = png.AsSpan(pos + 8, len);
                uint crc = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos + 8 + len));
                crcOk &= crc == Crc32(png.AsSpan(pos + 4, 4 + len));
                if (type == "IHDR")
                    ihdrOk = BinaryPrimitives.ReadUInt32BigEndian(data) == w && BinaryPrimitives.ReadUInt32BigEndian(data[4..]) == h && data[8] == 8 && data[9] == 2;
                else if (type == "IDAT") idat.Write(data);
                else if (type == "IEND") end = true;
                pos += 12 + len;
            }
            Check(crcOk, "png: chunk CRCs");
            Check(ihdrOk, "png: IHDR");
            Check(end && pos == png.Length, "png: IEND last");
            idat.Position = 0;
            using var z = new ZLibStream(idat, CompressionMode.Decompress);
            var raw = new byte[h * (1 + w * 3)];
            int read = 0;
            while (read < raw.Length)
            {
                int n = z.Read(raw, read, raw.Length - read);
                if (n == 0) break;
                read += n;
            }
            bool same = read == raw.Length;
            for (int y = 0; y < h && same; y++)
            {
                int row = y * (1 + w * 3);
                same &= raw[row] == 1; // Sub
                byte pr = 0, pg = 0, pb = 0;
                for (int x = 0; x < w && same; x++)
                {
                    byte r = (byte)(raw[row + 1 + x * 3] + pr), g = (byte)(raw[row + 2 + x * 3] + pg), b = (byte)(raw[row + 3 + x * 3] + pb);
                    uint c = pixels[y * stride + x];
                    same &= r == (byte)(c >> 16) && g == (byte)(c >> 8) && b == (byte)c;
                    (pr, pg, pb) = (r, g, b);
                }
            }
            Check(same, "png: pixels round trip");
        }
        finally
        {
            try { File.Delete(file); } catch (IOException) { }
        }
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return crc ^ 0xFFFFFFFFu;
    }

    // ---- live-check diff -------------------------------------------------------------------------------

    private static void LiveDiff()
    {
        static Dictionary<string, LiveCheckCommand.Entry> Map(params (string Path, LiveCheckCommand.Entry E)[] items)
        {
            var d = new Dictionary<string, LiveCheckCommand.Entry>(StringComparer.OrdinalIgnoreCase);
            foreach (var (p, e) in items) d[p] = e;
            return d;
        }
        var root = new LiveCheckCommand.Entry(true, 10, 8192, 1, 0, "");
        var file = new LiveCheckCommand.Entry(false, 10, 8192, 1, 0, "a.txt");
        var fresh = Map(("", root), ("a.txt", file));
        Check(LiveCheckCommand.Diff(fresh, Map(("", root), ("a.txt", file)), 4096, out _, out _).Count == 0, "live diff: equal");
        Check(LiveCheckCommand.Diff(fresh, Map(("", root), ("A.txt", file with { Spelling = "A.txt" })), 4096, out _, out _).Count == 1, "live diff: case-only spelling");
        Check(LiveCheckCommand.Diff(fresh, Map(("", root)), 4096, out _, out _).Count == 1, "live diff: missing");
        Check(LiveCheckCommand.Diff(fresh, Map(("", root), ("a.txt", file), ("b.txt", file with { Spelling = "b.txt" })), 4096, out _, out _).Count == 1, "live diff: extra");
        Check(LiveCheckCommand.Diff(fresh, Map(("", root), ("a.txt", file with { Size = 11 })), 4096, out _, out _).Count == 1, "live diff: size");
        Check(LiveCheckCommand.Diff(fresh, Map(("", root), ("a.txt", file with { Files = 0 })), 4096, out _, out _).Count == 1, "live diff: counted");
        Check(LiveCheckCommand.Diff(fresh, Map(("", root), ("a.txt", file with { Alloc = 4096 })), 4096, out _, out _).Count == 1, "live diff: alloc one cluster off");
        Check(LiveCheckCommand.Diff(fresh, Map(("", root), ("a.txt", file with { Alloc = 8000 })), 4096, out long rounding, out _).Count == 0 && rounding == 1,
            "live diff: sub-cluster rounding tolerated");
        Check(LiveCheckCommand.Diff(fresh, Map(("", root with { Dirs = 1 }), ("a.txt", file)), 4096, out _, out _).Count == 1, "live diff: directory counts");

        // Two live nodes for one path (the second an uncounted link): the totals match, the snapshot must still flag it.
        using var store = new NodeStore(@"X:\fixture", 4096);
        store.CreateRoot();
        var batch = new DirectoryBatch();
        ref StagedEntry e1 = ref batch.Add("a.txt");
        e1.Size = 10;
        e1.Alloc = 4096;
        ref StagedEntry e2 = ref batch.Add("A.TXT");
        e2.Size = 10;
        e2.Alloc = 4096;
        e2.Flags = NodeFlags.HardLinkSecondary;
        DirectoryPublisher.Publish(store, NodeStore.RootDir, batch, new NameStore.Writer(store.Names), dedupHardLinks: false);
        StoreFinalizer.Finalize(store);
        var duplicates = new List<string>();
        var snap = LiveCheckCommand.Snapshot(store, duplicates);
        Check(duplicates.Count == 1 && snap.Count == 2 && snap[""].Files == 1, "live snapshot: duplicate path reported");
    }

    // ---- disk queries ----------------------------------------------------------------------------------

    private static void Disk()
    {
        string dir = Path.Combine(Path.GetTempPath(), "DiskLens.Bench-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            string closed = Path.Combine(dir, "closed çğİ.bin");
            File.WriteAllBytes(closed, new byte[70_000]);
            var q = BenchNative.Query(closed);
            Check(q.Exists && !q.FromDirectoryEntry && !q.Unreadable && q.Size == 70_000, "query: open-file view");
            Check(BenchNative.TryGetDirectoryEntrySize(closed, out long findSize) && findSize == 70_000, "query: FindFirstFile entry size");
            bool haveEntry = BenchNative.TryGetDirectoryEntry(closed, out long entrySize, out long entryAlloc);
            bool haveAlloc = BenchNative.TryGetAllocation(closed, out long alloc);
            Check(haveEntry && entrySize == 70_000, "query: index entry size");
            Check(haveAlloc && alloc >= 70_000 && haveEntry && entryAlloc == alloc, "query: index entry allocation equals the open file's");
            Check(!BenchNative.TryGetDirectoryEntry(Path.Combine(dir, "nope.bin"), out _, out _), "query: index entry of a missing file");
            Check(!BenchNative.Query(Path.Combine(dir, "nope.bin")).Exists, "query: missing file");
            Check(!BenchNative.Query(Path.Combine(dir, "gone", "deeper", "x.bin")).Exists, "query: missing path");

            // A file held open and extended: the open-file view is current; the entry query must still succeed.
            string open = Path.Combine(dir, "open.bin");
            using (var fs = new FileStream(open, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                fs.Write(new byte[1000]);
                fs.Flush();
                fs.SetLength(1_000_000);
                fs.Flush();
                Check(BenchNative.Query(open).Size == 1_000_000, "query: open file size is current");
                Check(BenchNative.TryGetDirectoryEntry(open, out long es, out _) && es is 0 or 1000 or 1_000_000, "query: index entry of an open file");
            }

            // "Deleted after the start" needs the parent directory to have changed since shortly before the start.
            string sub = Path.Combine(dir, "sub");
            Directory.CreateDirectory(sub);
            File.WriteAllBytes(Path.Combine(sub, "victim.bin"), [1, 2, 3]);
            var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Directory.SetLastWriteTimeUtc(sub, old);
            long startNow = DateTime.UtcNow.ToFileTimeUtc();
            Check(!CompareCommand.AncestorChangedRecently(Path.Combine(sub, "phantom.bin"), startNow), "evidence: an entry that never existed is not 'deleted'");
            Check(!CompareCommand.AncestorChangedRecently(Path.Combine(sub, "a", "b", "phantom.bin"), startNow), "evidence: missing parents walk up to an old directory");
            File.Delete(Path.Combine(sub, "victim.bin"));
            Check(CompareCommand.AncestorChangedRecently(Path.Combine(sub, "victim.bin"), startNow), "evidence: a deleted entry is");

            // A hard link whose other link was written keeps a stale index entry. The directory engine re-queries the
            // group, the reference walker reads the entry: compare must explain it as staleDirEntry, which needs the
            // entry to be read before anything opens the file (closing a handle refreshes that link's entry).
            string links = Path.Combine(dir, "links");
            Directory.CreateDirectory(links);
            string la = Path.Combine(links, "a.bin"), lb = Path.Combine(links, "b.bin");
            File.WriteAllBytes(la, new byte[1000]);
            if (BenchNative.CreateHardLink(lb, la))
            {
                using (var fs = new FileStream(la, FileMode.Append, FileAccess.Write)) fs.Write(new byte[5000]);
                Thread.Sleep(50); // the write is strictly older than the compare start
                bool stale = BenchNative.TryGetDirectoryEntry(lb, out long bEntry, out _) && bEntry == 1000;
                JsonLine? summary = null;
                int exit;
                var stdout = Console.Out;
                Console.SetOut(TextWriter.Null);
                try
                {
                    exit = CompareCommand.Run(links, new BenchOptions { Engines = [EngineChoice.Dir, EngineChoice.Reference], Limit = 5 }, j => summary = j);
                }
                finally
                {
                    Console.SetOut(stdout);
                }
                Check(exit == 0 && summary != null && summary.GetBool("deltaCheck"), "compare: stale hard-link entry is explained (exit " + exit + ")");
                if (stale && summary != null && summary.TryGet("categories", out string cats))
                    Check(cats.Contains("\"staleDirEntry\":1", StringComparison.Ordinal), "compare: stale hard-link entry is staleDirEntry " + cats);
            }
            else
            {
                Failures.Add("fixture: CreateHardLink failed");
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
