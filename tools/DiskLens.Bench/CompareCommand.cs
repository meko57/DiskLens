using System.Globalization;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Mft;

namespace DiskLens.Bench;

/// <summary>
/// <c>compare &lt;path&gt; [--engines mft,dir|dir,reference|mft,reference] [--limit N]</c>: scans the target with two
/// engines, joins the stores by path (case-insensitive ordinal) below the requested root and classifies every
/// difference (plan M3, design §10 "Correctness cross-checks"). The sum of the per-difference deltas must equal the
/// root deltas (<c>deltaCheck</c>), so no difference can go unreported. Exit 0 when every difference is explained.
/// </summary>
internal static class CompareCommand
{
    private enum Cat
    {
        /// <summary>The MFT engine counts alternate data streams in Allocated; the directory engine cannot see them.</summary>
        Ads,
        /// <summary>Same file, but the counted (primary) link is elsewhere (e.g. its other link is outside the scope).</summary>
        HardLinkPrimary,
        /// <summary>NTFS metafiles and synthetic nodes ([NTFS meta verisi], [Yetim dosyalar]).</summary>
        NtfsMetadata,
        /// <summary>A copy of the size was stale: the directory index entry (open files) or the on-disk MFT record.</summary>
        StaleDirEntry,
        /// <summary>One engine could not read the directory.</summary>
        Inaccessible,
        CloudPlaceholder,
        /// <summary>WOF/dedup/other reparse points, or a reparse directory only one engine descends.</summary>
        Reparse,
        /// <summary>The disk shows the entry was created, written or deleted after the compare started.</summary>
        ChangedDuringScan,
        Other,
    }

    private static readonly string[] CatNames =
        ["ads", "hardLinkPrimary", "ntfsMetadata", "staleDirEntry", "inaccessible", "cloudPlaceholder", "reparse", "changedDuringScan", "other"];

    private const int CatCount = 9;

    private readonly record struct Totals(long Size, long Alloc, long Files, long Dirs);

    private sealed class Ctx
    {
        public required NodeStore A;
        public required NodeStore B;
        public required bool CompareAlloc;
        public required long StartFileTime;
        public required long Cluster;
        public required bool Ntfs;
        public required int Limit;
        public VolumeInfo? Volume;
        public MftFileRecordReader? Reader;
        public bool ReaderFailed;
        public ulong[]? NodeToFrn;
        public readonly long[] Count = new long[CatCount];
        public readonly long[] DSize = new long[CatCount];
        public readonly long[] DAlloc = new long[CatCount];
        public readonly long[] DFiles = new long[CatCount];
        public readonly long[] DDirs = new long[CatCount];
        public readonly List<JsonLine>[] Examples = Enumerable.Range(0, CatCount).Select(_ => new List<JsonLine>()).ToArray();
        public long Total;
        public long DirsWithDiffs;
        public long PairsCompared;
    }

    public static int Run(string path, BenchOptions o, Action<JsonLine>? onSummary = null)
    {
        var volume = VolumeInspector.Inspect(path);
        EngineChoice[] pair = o.Engines ?? (EngineFactory.MftUsable(volume) ? [EngineChoice.Mft, EngineChoice.Dir] : [EngineChoice.Dir, EngineChoice.Reference]);
        bool wantsMft = pair.Contains(EngineChoice.Mft);
        if (wantsMft && !Privileges.IsElevated)
            return JsonLine.Error("not elevated", 3, "--engines mft,... needs an elevated (administrator) process");
        if (wantsMft && !EngineFactory.MftUsable(volume))
            return JsonLine.Error("mft unavailable", 3, $"volume {volume.RootPath} is {volume.FileSystem}; the MFT engine needs local NTFS");

        bool hasReference = pair.Contains(EngineChoice.Reference);
        // The reference walker counts every link and approximates Allocated (cluster rounding): compare logical size
        // and counts only, with every link counted (ntfs critique #21).
        bool countOnce = !o.NoDedup && !hasReference;
        bool compareAlloc = !hasReference;
        long start = DateTime.UtcNow.ToFileTimeUtc();

        var scans = new TimedScan[2];
        for (int i = 0; i < 2; i++)
        {
            var request = new ScanRequest
            {
                RootPath = path,
                Engine = EngineFactory.Kind(pair[i]),
                Options = o.ScanOptions(countOnce),
            };
            scans[i] = TimedScan.Run(request, volume, EngineFactory.Create(pair[i], volume, o.DirSettings));
        }
        var a = scans[0].Store;
        var b = scans[1].Store;
        if (a == null || b == null || scans[0].Session.Fault != null || scans[1].Session.Fault != null)
        {
            string msg = (scans[0].Session.Fault ?? scans[1].Session.Fault)?.Message ?? "no store";
            a?.Dispose();
            b?.Dispose();
            return JsonLine.Error("scan failed: " + msg, 1);
        }

        try
        {
            RootLine(scans[0], a, volume).Print();
            RootLine(scans[1], b, volume).Print();

            var ctx = new Ctx
            {
                A = a,
                B = b,
                CompareAlloc = compareAlloc,
                StartFileTime = start,
                Cluster = Math.Max(1, volume.ClusterSize),
                Ntfs = volume.IsNtfs,
                Limit = o.Limit,
                Volume = volume,
            };
            var stack = new Stack<(uint A, uint B)>();
            stack.Push((a.ScanRoot, b.ScanRoot));
            try
            {
                while (stack.Count > 0)
                {
                    var (na, nb) = stack.Pop();
                    long before = ctx.Total;
                    CompareDirectory(ctx, na, nb, stack);
                    ctx.PairsCompared++;
                    if (ctx.Total != before) ctx.DirsWithDiffs++;
                }
            }
            finally
            {
                ctx.Reader?.Dispose();
            }

            for (int c = 0; c < CatCount; c++)
                foreach (var e in ctx.Examples[c]) e.Print();
            for (int c = 0; c < CatCount; c++)
            {
                if (ctx.Count[c] == 0) continue;
                var line = new JsonLine().Str("kind", "category").Str("category", CatNames[c]).Num("count", ctx.Count[c])
                    .Num("dSize", ctx.DSize[c]).Num("dFiles", ctx.DFiles[c]).Num("dDirs", ctx.DDirs[c]);
                if (compareAlloc) line.Num("dAlloc", ctx.DAlloc[c]);
                line.Print();
            }

            var ta = TotalsOf(a, a.ScanRoot);
            var tb = TotalsOf(b, b.ScanRoot);
            bool equal = ta.Size == tb.Size && ta.Files == tb.Files && ta.Dirs == tb.Dirs && (!compareAlloc || ta.Alloc == tb.Alloc);
            bool deltaCheck = ctx.DSize.Sum() == ta.Size - tb.Size && ctx.DFiles.Sum() == ta.Files - tb.Files &&
                              ctx.DDirs.Sum() == ta.Dirs - tb.Dirs && (!compareAlloc || ctx.DAlloc.Sum() == ta.Alloc - tb.Alloc);
            var cats = new JsonLine();
            for (int c = 0; c < CatCount; c++) cats.Num(CatNames[c], ctx.Count[c]);
            long unexplained = ctx.Count[(int)Cat.Other];
            bool ok = unexplained == 0 && deltaCheck;
            var summary = new JsonLine()
                .Str("kind", "summary")
                .Str("path", path)
                .Str("engines", scans[0].Session.EngineName + "," + scans[1].Session.EngineName)
                .Bool("compareAlloc", compareAlloc)
                .Bool("countHardLinksOnce", countOnce)
                .Bool("rootTotalsEqual", equal)
                .Num("sizeDelta", ta.Size - tb.Size)
                .Num("allocDelta", ta.Alloc - tb.Alloc)
                .Num("filesDelta", ta.Files - tb.Files)
                .Num("dirsDelta", ta.Dirs - tb.Dirs)
                .Num("directoriesCompared", ctx.PairsCompared)
                .Num("differences", ctx.Total)
                .Num("dirsWithDifferences", ctx.DirsWithDiffs)
                .Obj("categories", cats)
                .Bool("deltaCheck", deltaCheck)
                .Num("unexplained", unexplained)
                .Bool("ok", ok);
            summary.Print();
            onSummary?.Invoke(summary);
            return ok ? 0 : 1;
        }
        finally
        {
            a.Dispose();
            b.Dispose();
        }
    }

    private static JsonLine RootLine(TimedScan scan, NodeStore store, VolumeInfo volume)
    {
        var t = TotalsOf(store, store.ScanRoot);
        var j = new JsonLine()
            .Str("kind", "root")
            .Str("engine", scan.Session.EngineName)
            .Num("ms", scan.Session.Elapsed.ElapsedMilliseconds)
            .Num("nodes", store.NodeCount)
            .Num("size", t.Size)
            .Num("alloc", t.Alloc)
            .Num("files", t.Files)
            .Num("dirs", t.Dirs)
            .Num("errors", scan.Session.ErrorCount)
            .Bool("countHardLinksOnce", store.CountHardLinksOnce);
        string target = PathBuilder.GetFullPath(store, store.ScanRoot);
        if (string.Equals(target.TrimEnd('\\'), volume.RootPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) && volume.UsedBytes > 0)
            j.Num("volumeUsed", volume.UsedBytes).Dbl("allocPctOfUsed", 100.0 * t.Alloc / volume.UsedBytes, "0.00");
        return j;
    }

    private static Totals TotalsOf(NodeStore s, uint node)
    {
        var c = Aggregator.ContributionOf(s, node);
        // ContributionOf counts a directory as one dir for its parent; the totals of the node itself exclude it.
        return s.IsDir(node) ? new Totals(c.Size, c.Alloc, c.Files, c.Dirs - 1) : new Totals(c.Size, c.Alloc, c.Files, 0);
    }

    /// <summary>Contribution of <paramref name="node"/> to its parent's totals (dirs count themselves).</summary>
    private static Totals ContributionOf(NodeStore s, uint node)
    {
        var c = Aggregator.ContributionOf(s, node);
        return new Totals(c.Size, c.Alloc, c.Files, c.Dirs);
    }

    // ---- per directory ---------------------------------------------------------------------------

    private static void CompareDirectory(Ctx x, uint na, uint nb, Stack<(uint, uint)> stack)
    {
        NodeStore a = x.A, b = x.B;
        var fa = a.GetFlags(na);
        var fb = b.GetFlags(nb);

        // 1) Directories one engine did not (fully) read: compare their totals, do not descend.
        Cat? blocked = null;
        string what = "";
        if (fa.Has(NodeFlags.Inaccessible) || fb.Has(NodeFlags.Inaccessible))
        {
            blocked = Cat.Inaccessible;
            what = "inaccessible:" + (fa.Has(NodeFlags.Inaccessible) ? "a" : "") + (fb.Has(NodeFlags.Inaccessible) ? "b" : "");
        }
        else if (fa.Has(NodeFlags.Partial) || fb.Has(NodeFlags.Partial))
        {
            blocked = IsCloud(a, na) || IsCloud(b, nb) ? Cat.CloudPlaceholder : Cat.Other;
            what = "partial:" + (fa.Has(NodeFlags.Partial) ? "a" : "") + (fb.Has(NodeFlags.Partial) ? "b" : "");
        }
        else if ((fa.Has(NodeFlags.Reparse) || fb.Has(NodeFlags.Reparse)) &&
                 (a.GetChildrenOfNode(na).IsEmpty != b.GetChildrenOfNode(nb).IsEmpty))
        {
            // A reparse directory that only one engine descended (the reference walker skips every reparse folder, the
            // directory engine descends populated cloud and ProjFS folders). Junctions, symlinks and mount points must
            // never be followed (plan §7), so a one-sided descent there is an engine defect, not a semantic difference.
            uint tagA = a.ReparseTags.TryGetValue(na, out uint t1) ? t1 : 0, tagB = b.ReparseTags.TryGetValue(nb, out uint t2) ? t2 : 0;
            bool surrogate = ReparseTag.IsNameSurrogate(tagA) || ReparseTag.IsNameSurrogate(tagB) ||
                             fa.Has(NodeFlags.MountPoint) || fb.Has(NodeFlags.MountPoint);
            blocked = IsCloud(a, na) || IsCloud(b, nb) ? Cat.CloudPlaceholder : surrogate ? Cat.Other : Cat.Reparse;
            what = "reparseDescent" + (surrogate ? $":tag=0x{(tagA != 0 ? tagA : tagB):X8}" : "");
        }
        if (blocked is { } cat)
        {
            var ta = TotalsOf(a, na);
            var tb = TotalsOf(b, nb);
            bool flagDiffers = fa.Has(NodeFlags.Inaccessible) != fb.Has(NodeFlags.Inaccessible);
            if (SameTotals(x, ta, tb) && !flagDiffers) return;
            Record(x, cat, PathBuilder.GetFullPath(a, na), what, Describe(ta, x), Describe(tb, x),
                ta.Size - tb.Size, ta.Alloc - tb.Alloc, ta.Files - tb.Files, ta.Dirs - tb.Dirs, null);
            return;
        }

        // 2) The directory's own size/alloc (MFT: non-resident ADS on a directory).
        long osa = a.Size[na], osb = b.Size[nb], oaa = a.Alloc[na], oab = b.Alloc[nb];
        if (osa != osb || (x.CompareAlloc && oaa != oab))
        {
            // Directories have no logical size; only the allocation of their named streams can differ.
            string? adsDetail = null;
            Cat c = osa == osb && (fa.Has(NodeFlags.HasAds) || fb.Has(NodeFlags.HasAds)) && AdsExplains(x, na, nb, oaa, oab, out adsDetail)
                ? Cat.Ads
                : Cat.Other;
            Record(x, c, PathBuilder.GetFullPath(a, na), "ownSize", $"{osa}/{oaa}", $"{osb}/{oab}", osa - osb, oaa - oab, 0, 0, adsDetail);
        }

        // 3) Children joined by name, case-insensitive ordinal. Exact spellings pair first, so the entries of a
        //    case-sensitive directory (names differing only in case) still pair one to one.
        var exactB = new Dictionary<string, uint>(StringComparer.Ordinal);
        var restB = new List<uint>();
        foreach (uint c in b.GetChildrenOfNode(nb))
        {
            if (!b.IsLive(c)) continue;
            if (!exactB.TryAdd(b.GetNameString(c), c)) restB.Add(c); // same spelling twice: unpaired, reported below
        }
        var restA = new List<(uint Node, string Name)>();
        foreach (uint c in a.GetChildrenOfNode(na))
        {
            if (!a.IsLive(c)) continue;
            string name = a.GetNameString(c);
            if (exactB.Remove(name, out uint m)) ComparePair(x, c, m, stack);
            else restA.Add((c, name));
        }
        if (restA.Count == 0 && exactB.Count == 0 && restB.Count == 0) return;

        var foldB = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, c) in exactB)
            if (!foldB.TryAdd(name, c)) restB.Add(c);
        foreach (var (c, name) in restA)
        {
            if (foldB.Remove(name, out uint m)) ComparePair(x, c, m, stack);
            else Missing(x, a, c, sideA: true, "missingInB");
        }
        foreach (var (_, c) in foldB) Missing(x, b, c, sideA: false, "missingInA");
        foreach (uint c in restB) Missing(x, b, c, sideA: false, "duplicateName");
    }

    private static bool SameTotals(Ctx x, Totals a, Totals b) =>
        a.Size == b.Size && a.Files == b.Files && a.Dirs == b.Dirs && (!x.CompareAlloc || a.Alloc == b.Alloc);

    private static string Describe(Totals t, Ctx x) =>
        x.CompareAlloc ? $"{t.Size} B/{t.Alloc} B alloc/{t.Files} files/{t.Dirs} dirs" : $"{t.Size} B/{t.Files} files/{t.Dirs} dirs";

    private static bool IsCloud(NodeStore s, uint node) =>
        s.GetFlags(node).Has(NodeFlags.CloudPlaceholder) ||
        (s.Attr[node] & (FileAttr.RecallOnOpen | FileAttr.RecallOnDataAccess)) != 0 ||
        (s.ReparseTags.TryGetValue(node, out uint tag) && ReparseTag.IsCloud(tag));

    private static void ComparePair(Ctx x, uint ca, uint cb, Stack<(uint, uint)> stack)
    {
        NodeStore a = x.A, b = x.B;
        bool da = a.IsDir(ca), db = b.IsDir(cb);
        if (da && db)
        {
            stack.Push((ca, cb));
            return;
        }
        string path = PathBuilder.GetFullPath(a, ca);
        if (da != db)
        {
            var ta = ContributionOf(a, ca);
            var tb = ContributionOf(b, cb);
            Cat c = ChangedOnDisk(x, path) ? Cat.ChangedDuringScan : Cat.Other;
            Record(x, c, path, "typeMismatch", da ? "dir" : "file", db ? "dir" : "file",
                ta.Size - tb.Size, ta.Alloc - tb.Alloc, ta.Files - tb.Files, ta.Dirs - tb.Dirs, null);
            return;
        }

        var fa = a.GetFlags(ca);
        var fb = b.GetFlags(cb);
        bool cntA = a.IsCounted(ca), cntB = b.IsCounted(cb);
        long sa = a.Size[ca], sb = b.Size[cb], aa = a.Alloc[ca], ab = b.Alloc[cb];
        bool sizeDiff = sa != sb;
        bool allocDiff = x.CompareAlloc && aa != ab;
        bool countDiff = cntA != cntB;
        if (!sizeDiff && !allocDiff && !countDiff) return;

        long dSize = (cntA ? sa : 0) - (cntB ? sb : 0);
        long dAlloc = (cntA ? aa : 0) - (cntB ? ab : 0);
        long dFiles = (cntA ? 1 : 0) - (cntB ? 1 : 0);
        string what = (countDiff ? "counted " : "") + (sizeDiff ? "size " : "") + (allocDiff ? "alloc " : "");
        string va = $"{sa}/{aa}{(cntA ? "" : " secondary")} links={a.LinkCount[ca]}";
        string vb = $"{sb}/{ab}{(cntB ? "" : " secondary")} links={b.LinkCount[cb]}";
        string? detail = null;
        Cat cat;
        var any = fa | fb;
        bool cloud = any.Has(NodeFlags.CloudPlaceholder) || any.Has(NodeFlags.Offline) || IsCloud(a, ca) || IsCloud(b, cb);
        // The directory index entry is read before anything opens the file: closing a handle opened through a link
        // writes the file's current size back into that link's entry (NTFS duplicated information), which would erase
        // the evidence of a stale entry (seen on hard links whose other link was written).
        DirEntry? entry = !countDiff && !cloud && BenchNative.TryGetDirectoryEntry(path, out long es, out long ea) ? new DirEntry(es, ea) : null;
        if (countDiff)
        {
            // Evidence is a second link (the MFT engine records the real link count); the secondary flag alone is the
            // symptom, so a file wrongly marked secondary is not explained by it.
            cat = a.LinkCount[ca] > 1 || b.LinkCount[cb] > 1 ? Cat.HardLinkPrimary : Cat.Other;
        }
        else if (cloud)
        {
            cat = Cat.CloudPlaceholder;
        }
        else if (ChangedOnDisk(x, path))
        {
            cat = Cat.ChangedDuringScan;
        }
        else if (sizeDiff)
        {
            cat = ClassifySize(x, path, ca, cb, sa, sb, any, entry, out detail);
        }
        else if (any.Has(NodeFlags.HasAds) && AdsExplains(x, ca, cb, aa, ab, out detail))
        {
            cat = Cat.Ads;
        }
        else if (any.Has(NodeFlags.Wof) || any.Has(NodeFlags.Reparse))
        {
            cat = Cat.Reparse;
            uint tag = a.ReparseTags.TryGetValue(ca, out uint t1) ? t1 : b.ReparseTags.TryGetValue(cb, out uint t2) ? t2 : 0;
            detail = any.Has(NodeFlags.Wof) ? "wof" : $"tag=0x{tag:X8}";
        }
        else
        {
            cat = ClassifyAlloc(x, path, ca, cb, aa, ab, entry, out detail);
        }
        Record(x, cat, path, what.TrimEnd(), va, vb, dSize, dAlloc, dFiles, 0, detail);
    }

    /// <summary>EndOfFile and AllocationSize of a file's directory index entry.</summary>
    private readonly record struct DirEntry(long Size, long Alloc);

    /// <summary>
    /// A logical-size difference. Explained as stale only with evidence that does not come from either engine's own
    /// parser: the open-file view and the directory index entry, or (for files that cannot be opened) the index entry
    /// plus the current MFT record.
    /// </summary>
    private static Cat ClassifySize(Ctx x, string path, uint ca, uint cb, long sa, long sb, NodeFlags any, DirEntry? dirEntry, out string detail)
    {
        bool haveEntry = dirEntry.HasValue;
        long entry = dirEntry?.Size ?? -1;
        var disk = BenchNative.Query(path);
        string entryText = haveEntry ? entry.ToString(CultureInfo.InvariantCulture) : "-1";
        if (disk.Exists && !disk.FromDirectoryEntry && haveEntry && ((disk.Size == sa && entry == sb) || (disk.Size == sb && entry == sa)))
        {
            // One engine read the (stale) directory index entry, the other the current size.
            detail = $"actual={disk.Size} dirEntry={entry} stale={(disk.Size == sa ? "b" : "a")}";
            return Cat.StaleDirEntry;
        }
        if (disk.Exists && !disk.FromDirectoryEntry && haveEntry && StaleMftRecord(x, disk, entry, sa, sb, out string side))
        {
            // The MFT engine reads the volume unbuffered, so a record still dirty in the cache is old on disk
            // (plan 2a.8); index entry and open-file view agree with the other engine.
            detail = $"actual={disk.Size} dirEntry={entry} stale={side} (unflushed MFT record)";
            return Cat.StaleDirEntry;
        }
        if (disk.Exists && disk.FromDirectoryEntry && TryCurrentRecord(x, ca, cb, out var rec, out bool mftIsA))
        {
            // Paging files and other entries that cannot be opened: the live MFT record (read through the cache)
            // decides, but only together with the index entry (the record comes from the MFT engine's own parser).
            long sm = mftIsA ? sa : sb, so = mftIsA ? sb : sa;
            var stale = CompareRules.RecordSizeStale(sm, so, rec.Size, haveEntry ? entry : null, Recent(x, rec.LastWriteTime));
            if (stale != CompareRules.Stale.None)
            {
                detail = $"record={rec.Size} dirEntry={entryText} stale={(stale == CompareRules.Stale.DirEntry ? "dir entry" : "MFT record")} (file cannot be opened)";
                return Cat.StaleDirEntry;
            }
        }
        detail = $"actual={(disk.Unreadable ? "unreadable" : disk.Exists ? disk.Size.ToString(CultureInfo.InvariantCulture) : "missing")} dirEntry={entryText}";
        return any.Has(NodeFlags.Reparse) || any.Has(NodeFlags.Wof) ? Cat.Reparse : Cat.Other;
    }

    /// <summary>
    /// ADS: the MFT engine adds the named streams' allocation to the file's own; the directory engine cannot see it.
    /// The MFT side must be larger by exactly the record's ADS allocation (or, without a record, by at most the
    /// streams' sizes rounded up to whole clusters), so an unrelated allocation error on a file that merely has a
    /// stream (every downloaded file has Zone.Identifier) is not hidden.
    /// </summary>
    private static bool AdsExplains(Ctx x, uint ca, uint cb, long aa, long ab, out string detail)
    {
        detail = "";
        int side = MftSide(x);
        if (side < 0 || !x.CompareAlloc) return false;
        long am = side == 0 ? aa : ab, ao = side == 0 ? ab : aa;
        long? recordAds = TryCurrentRecord(x, ca, cb, out var rec, out _) ? rec.AdsAllocated : null;
        long adsBytes = 0;
        int adsCount = 0;
        if (PrimaryOf(x, side == 0 ? ca : cb) is uint primary && (side == 0 ? x.A : x.B).AdsInfo.TryGetValue(primary, out var ads))
            (adsBytes, adsCount) = ads;
        if (!CompareRules.AdsExplains(am, ao, recordAds, adsBytes, adsCount, x.Cluster)) return false;
        detail = recordAds is long r ? $"adsAlloc={r} (record)" : $"adsBytes={adsBytes} streams={adsCount}";
        return true;
    }

    /// <summary>
    /// An allocation-only difference (no ADS, WOF or reparse explanation). Stale only when the open-file view and the
    /// directory index entry show which copy was old: the index entry (read by the directory engine) differs from the
    /// current allocation that the MFT record has, or the MFT record (read unbuffered) is the odd one out and the file
    /// was written just before the scan.
    /// </summary>
    private static Cat ClassifyAlloc(Ctx x, string path, uint ca, uint cb, long aa, long ab, DirEntry? dirEntry, out string detail)
    {
        int side = MftSide(x);
        long am = side == 0 ? aa : ab, ao = side == 0 ? ab : aa;
        long? entry = dirEntry is { } de ? Resident(x, de.Alloc) : null;
        string entryText = entry?.ToString(CultureInfo.InvariantCulture) ?? "-1";
        if (side < 0)
        {
            detail = $"dirEntryAlloc={entryText}";
            return Cat.Other;
        }
        string sideName = side == 0 ? "b" : "a"; // the non-MFT side
        string mftName = side == 0 ? "a" : "b";
        if (BenchNative.TryGetAllocation(path, out long cur))
        {
            cur = Resident(x, cur); // resident data: the open file reports the 8-byte aligned length, both engines 0
            var disk = BenchNative.Query(path);
            var stale = CompareRules.AllocStale(am, ao, cur, entry, disk.Exists && Recent(x, disk.LastWriteTime));
            detail = $"actualAlloc={cur} dirEntryAlloc={entryText}";
            if (stale == CompareRules.Stale.None) return Cat.Other;
            detail += stale == CompareRules.Stale.DirEntry ? $" stale={sideName} (dir entry)" : $" stale={mftName} (unflushed MFT record)";
            return Cat.StaleDirEntry;
        }
        // Cannot be opened (paging files): the current record against the index entry.
        if (TryCurrentRecord(x, ca, cb, out var rec, out _) &&
            CompareRules.AllocStale(am, ao, rec.Allocated, entry, recentlyWritten: false) == CompareRules.Stale.DirEntry)
        {
            detail = $"recordAlloc={rec.Allocated} dirEntryAlloc={entryText} stale={sideName} (dir entry, file cannot be opened)";
            return Cat.StaleDirEntry;
        }
        detail = $"allocation query failed, dirEntryAlloc={entryText}";
        return Cat.Other;
    }

    private static bool Recent(Ctx x, long fileTime) => CompareRules.Recent(fileTime, x.StartFileTime, StaleRecordWindow);

    /// <summary>0 when store A was built by the MFT engine, 1 for B, -1 for neither.</summary>
    private static int MftSide(Ctx x) => IsMft(x.A) ? 0 : IsMft(x.B) ? 1 : -1;

    private static long Resident(Ctx x, long alloc) => x.Ntfs && alloc > 0 && alloc < x.Cluster ? 0 : alloc;

    /// <summary>
    /// The current MFT record of a file (elevated compares with one MFT side only): FSCTL_GET_NTFS_FILE_RECORD reads
    /// through the cache, so it shows the latest size even for paging files whose attributes cannot be queried.
    /// </summary>
    private static bool TryCurrentRecord(Ctx x, uint ca, uint cb, out MftRecordInfo info, out bool mftIsA)
    {
        info = default;
        mftIsA = IsMft(x.A);
        NodeStore? mft = mftIsA ? x.A : IsMft(x.B) ? x.B : null;
        if (mft?.Frn == null || x.ReaderFailed || x.Volume == null) return false;
        try
        {
            x.Reader ??= MftFileRecordReader.Open(x.Volume);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            x.ReaderFailed = true;
            return false;
        }
        uint node = mftIsA ? ca : cb;
        ulong frn = FrnOf(x, mft, node);
        return frn != 0 && x.Reader.TryRead(frn, out info) && info.InUse;
    }

    /// <summary>File reference of an MFT-store node (primary or secondary link); 0 if unknown.</summary>
    private static ulong FrnOf(Ctx x, NodeStore mft, uint node)
    {
        if (mft.Frn == null) return 0;
        if (x.NodeToFrn == null)
        {
            // Reverse of the record -> primary node map plus the secondary links, built once on first use.
            var map = mft.Frn;
            var arr = new ulong[mft.NodeCount];
            uint records = Math.Min(map.NodePlusOne.CommittedCount, map.Seq.CommittedCount);
            for (uint r = 0; r < records; r++)
            {
                uint v = map.NodePlusOne[r];
                if (v != 0 && v - 1 < (uint)arr.Length) arr[v - 1] = ((ulong)map.Seq[r] << 48) | r;
            }
            foreach (var (key, nodes) in mft.HardLinks.Snapshot())
            {
                uint r = (uint)(key & FrnMap.RecordMask);
                if (r >= records) continue;
                ulong f = ((ulong)map.Seq[r] << 48) | r;
                foreach (uint n in nodes)
                    if (n < (uint)arr.Length && arr[n] == 0) arr[n] = f;
            }
            x.NodeToFrn = arr;
        }
        return node < (uint)x.NodeToFrn.Length ? x.NodeToFrn[node] : 0;
    }

    /// <summary>The primary-link node of an MFT-store node's record (the node that carries AdsInfo); null if unknown.</summary>
    private static uint? PrimaryOf(Ctx x, uint node)
    {
        int side = MftSide(x);
        if (side < 0) return null;
        NodeStore mft = side == 0 ? x.A : x.B;
        ulong frn = FrnOf(x, mft, node);
        if (frn == 0) return mft.IsCounted(node) ? node : null;
        uint p1 = mft.Frn!.NodePlusOne[(uint)(frn & FrnMap.RecordMask)];
        return p1 == 0 ? null : p1 - 1;
    }

    /// <summary>Window before the compare start in which an unflushed MFT record is plausible (lazy writer).</summary>
    private static readonly long StaleRecordWindow = TimeSpan.FromMinutes(2).Ticks;

    /// <summary>
    /// True when the MFT side's size is the odd one out: the disk (open-file view) and the directory index entry both
    /// agree with the other engine, and the file was written shortly before the compare started.
    /// </summary>
    private static bool StaleMftRecord(Ctx x, DiskState disk, long entry, long sa, long sb, out string side)
    {
        side = "";
        bool aMft = IsMft(x.A), bMft = IsMft(x.B);
        if (aMft && disk.Size == sb && entry == sb) side = "a";
        else if (bMft && disk.Size == sa && entry == sa) side = "b";
        else return false;
        return disk.LastWriteTime >= x.StartFileTime - StaleRecordWindow;
    }

    private static bool IsMft(NodeStore s) => string.Equals(s.EngineName, "MFT", StringComparison.Ordinal);

    /// <summary>An entry present in only one store (<paramref name="sideA"/>: in A, missing in B).</summary>
    private static void Missing(Ctx x, NodeStore s, uint node, bool sideA, string what)
    {
        string path = PathBuilder.GetFullPath(s, node);
        var flags = s.GetFlags(node);
        var t = ContributionOf(s, node);
        int sign = sideA ? 1 : -1;
        Cat cat;
        if (string.Equals(what, "duplicateName", StringComparison.Ordinal)) cat = Cat.Other;
        else if (flags.Has(NodeFlags.Synthetic)) cat = Cat.NtfsMetadata;
        else if (IsCloud(s, node)) cat = Cat.CloudPlaceholder;
        else if (ChangedOnDisk(x, path)) cat = Cat.ChangedDuringScan;
        else cat = Cat.Other;
        string desc = s.IsDir(node) ? "dir " + Describe(new Totals(t.Size, t.Alloc, t.Files, t.Dirs - 1), x) : $"file {s.Size[node]}/{s.Alloc[node]}";
        Record(x, cat, path, what, sideA ? desc : "-", sideA ? "-" : desc,
            sign * t.Size, sign * t.Alloc, sign * t.Files, sign * t.Dirs, null);
    }

    /// <summary>
    /// True when the disk shows <paramref name="path"/> was created, written or deleted after the compare started. A
    /// path that no longer exists counts only when its first existing ancestor directory was modified since shortly
    /// before the start (NTFS updates a directory's last-write time when an entry is added, removed or renamed in it),
    /// so an entry that one engine invented, or placed under the wrong parent, is not explained away as "deleted".
    /// </summary>
    private static bool ChangedOnDisk(Ctx x, string path)
    {
        var d = BenchNative.Query(path);
        if (!d.Exists) return AncestorChangedRecently(path, x.StartFileTime);
        if (d.Unreadable) return false;
        return d.CreationTime >= x.StartFileTime || (!d.IsDirectory && d.LastWriteTime >= x.StartFileTime);
    }

    /// <summary>The first existing ancestor of <paramref name="path"/> is a directory modified at most the stale window before <paramref name="startFileTime"/>.</summary>
    internal static bool AncestorChangedRecently(string path, long startFileTime)
    {
        for (string? p = Path.GetDirectoryName(path); !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
        {
            var d = BenchNative.Query(p);
            if (!d.Exists) continue;
            return !d.Unreadable && d.IsDirectory && CompareRules.Recent(d.LastWriteTime, startFileTime, StaleRecordWindow);
        }
        return false;
    }

    private static void Record(Ctx x, Cat cat, string path, string what, string aValue, string bValue,
        long dSize, long dAlloc, long dFiles, long dDirs, string? detail)
    {
        int c = (int)cat;
        x.Total++;
        x.Count[c]++;
        x.DSize[c] += dSize;
        x.DAlloc[c] += dAlloc;
        x.DFiles[c] += dFiles;
        x.DDirs[c] += dDirs;
        if (x.Examples[c].Count >= x.Limit) return;
        var j = new JsonLine()
            .Str("kind", "diff")
            .Str("category", CatNames[c])
            .Str("path", path)
            .Str("what", what)
            .Str("a", aValue)
            .Str("b", bValue)
            .Num("dSize", dSize)
            .Num("dFiles", dFiles);
        if (x.CompareAlloc) j.Num("dAlloc", dAlloc);
        if (dDirs != 0) j.Num("dDirs", dDirs);
        if (detail != null) j.Str("detail", detail);
        x.Examples[c].Add(j);
    }
}

/// <summary>
/// The pure decision rules of the compare classifier (checked by <c>selftest</c>). "MFT" is the side read from the
/// MFT; "other" is the engine that reads the directory index entries.
/// </summary>
internal static class CompareRules
{
    public enum Stale
    {
        None,
        /// <summary>The directory index entry (read by the other engine) was the old copy.</summary>
        DirEntry,
        /// <summary>The on-disk MFT record (read unbuffered by the MFT engine) was the old copy.</summary>
        MftRecord,
    }

    /// <summary>
    /// Allocation-only difference. <paramref name="current"/> is the open-file view (or, for files that cannot be
    /// opened, the current MFT record), <paramref name="dirEntry"/> the index entry's allocation (null if unknown).
    /// The index entry is stale when the other engine's value equals it and the current value equals the MFT side; the
    /// MFT record is stale when the current value and the index entry equal the other side and the file was written
    /// just before the scan.
    /// </summary>
    public static Stale AllocStale(long mft, long other, long current, long? dirEntry, bool recentlyWritten)
    {
        if (mft == other || dirEntry != other) return Stale.None;
        if (current == mft) return Stale.DirEntry;
        if (current == other && recentlyWritten) return Stale.MftRecord;
        return Stale.None;
    }

    /// <summary>
    /// Size difference on a file whose open-file view cannot be read, decided by the current MFT record together with
    /// the index entry (null if unknown): the record alone comes from the MFT engine's own parser.
    /// </summary>
    public static Stale RecordSizeStale(long mft, long other, long recordSize, long? dirEntry, bool recentlyWritten)
    {
        if (mft == other) return Stale.None;
        if (recordSize == mft && dirEntry == other) return Stale.DirEntry;
        if (recordSize == other && dirEntry == other && recentlyWritten) return Stale.MftRecord;
        return Stale.None;
    }

    /// <summary>
    /// The MFT side's allocation exceeds the other's by the named streams' allocation: exactly the record's ADS
    /// allocation when it is known, else a whole number of clusters no larger than the streams' sizes rounded up.
    /// </summary>
    public static bool AdsExplains(long mft, long other, long? recordAdsAllocated, long adsBytes, int adsCount, long cluster)
    {
        long delta = mft - other;
        if (delta <= 0) return false;
        if (recordAdsAllocated is long r) return r == delta;
        if (adsCount <= 0 || cluster <= 0) return false;
        return delta % cluster == 0 && delta <= adsBytes + adsCount * cluster;
    }

    /// <summary>True when <paramref name="fileTime"/> is at most <paramref name="window"/> before <paramref name="start"/> (or later).</summary>
    public static bool Recent(long fileTime, long start, long window) => fileTime > 0 && fileTime >= start - window;
}
