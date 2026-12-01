using DiskLens.Core.Model;
using DiskLens.Engines.Mft;

namespace DiskLens.Mft.Tests;

/// <summary>Builds an in-memory "volume" holding a synthetic MFT laid out across fragmented extents.</summary>
internal sealed class MftTestImage
{
    public MftTestImage(int recordSize = 1024, int clusterSize = 4096, int sectorSize = 512)
    {
        RecordSize = recordSize;
        ClusterSize = clusterSize;
        SectorSize = sectorSize;
    }

    public int RecordSize { get; }
    public int ClusterSize { get; }
    public int SectorSize { get; }
    public SortedDictionary<uint, byte[]> Records { get; } = new();
    /// <summary>Explicit record count (0 = highest record + 1).</summary>
    public uint RecordCount { get; set; }

    public void Add(MftRecordBuilder b, bool protect = true) => Records[b.RecordNumber] = b.Build(protect);

    public uint EffectiveRecordCount => RecordCount != 0 ? RecordCount : (Records.Count == 0 ? 0 : Records.Keys.Max() + 1);

    /// <summary>
    /// Lays the MFT stream into <paramref name="extentCount"/> extents of uneven length, placed out of order on the
    /// volume (negative LCN deltas). Returns the image, the extents and the validated layout.
    /// </summary>
    public (byte[] Image, DataRun[] Extents, MftLayout Layout) BuildVolume(int extentCount = 3)
    {
        uint count = EffectiveRecordCount;
        long mftBytes = (long)count * RecordSize;
        long clusters = Math.Max(1, (mftBytes + ClusterSize - 1) / ClusterSize);
        extentCount = (int)Math.Clamp(extentCount, 1, clusters);

        // Uneven split; the first extent has an odd length so records straddle when clusters < records.
        var lengths = new long[extentCount];
        long remaining = clusters;
        for (int i = 0; i < extentCount - 1; i++)
        {
            long l = Math.Max(1, remaining / (extentCount - i) + (i % 2 == 0 ? 1 : -1));
            l = Math.Min(l, remaining - (extentCount - 1 - i));
            if (i == 0 && l % 2 == 0 && l > 1) l--;
            lengths[i] = l;
            remaining -= l;
        }
        lengths[^1] = remaining;

        // Distinct slots on the volume taken alternately from the end and the start (negative and positive deltas).
        long slot = clusters + 8;
        var extents = new DataRun[extentCount];
        long vcn = 0;
        int lo = 0, hi = extentCount - 1;
        for (int i = 0; i < extentCount; i++)
        {
            int slotIndex = 1 + (i % 2 == 0 ? hi-- : lo++);
            extents[i] = new DataRun(vcn, 8 + slotIndex * slot, lengths[i]);
            vcn += lengths[i];
        }

        var logical = new byte[clusters * ClusterSize];
        foreach (var (rec, raw) in Records)
        {
            if (rec >= count) continue;
            raw.CopyTo(logical, (long)rec * RecordSize);
        }
        long volumeClusters = 8 + (extentCount + 2) * slot;
        var image = new byte[volumeClusters * ClusterSize];
        Array.Fill(image, (byte)0xCC); // garbage outside the MFT: a misread shows up as bad signatures
        foreach (var e in extents)
            Array.Copy(logical, e.Vcn * ClusterSize, image, e.Lcn * ClusterSize, e.Length * ClusterSize);
        var layout = MftLayout.Create(RecordSize, ClusterSize, SectorSize, mftBytes, extents);
        return (image, extents, layout);
    }

    /// <summary>Runs the scan core over the image.</summary>
    public (NodeStore Store, MftScanStats Stats) Scan(MftScanSettings? settings = null, int extentCount = 3,
        IMftRecordFetcher? fetcher = null)
    {
        var (image, _, layout) = BuildVolume(extentCount);
        settings ??= TestSettings();
        return MftScanCore.ScanAsync(new MemoryByteSource(image), layout, @"C:\", settings, fetcher, null, CancellationToken.None)
            .GetAwaiter().GetResult();
    }

    public static MftScanSettings TestSettings(bool showMeta = false, bool countOnce = true, bool indexAlloc = false) => new()
    {
        ChunkBytes = 16 * 1024,
        MaxInFlight = 3,
        BufferCount = 5,
        ParserThreads = 3,
        NodeCapacity = 1u << 20,
        ShowNtfsMetadata = showMeta,
        CountHardLinksOnce = countOnce,
        IncludeDirIndexAllocation = indexAlloc,
    };
}

internal readonly record struct ModelName(uint ParentRec, ushort ParentSeq, string Name, byte Ns = NtfsConst.NamespaceWin32AndDos);

/// <summary>One file or directory of a synthetic volume with its expected own sizes.</summary>
internal sealed class ModelEntry
{
    public uint Rec;
    public ushort Seq = 1;
    public bool IsDir;
    public bool InUse = true;
    public List<ModelName> Names = new();
    /// <summary>Expected own logical size (files) and own allocation (files and directories).</summary>
    public long Size;
    public long Alloc;
    public long MTime;
    public uint Attr = 0x20;
    /// <summary>Adds the stream attributes; null = default data from <see cref="Size"/>/<see cref="Alloc"/>.</summary>
    public Action<MftRecordBuilder>? Streams;
    /// <summary>Full custom serialization (base + extension records). Names in <see cref="Names"/> must match.</summary>
    public Func<ModelEntry, int, IEnumerable<MftRecordBuilder>>? Custom;
}

/// <summary>A synthetic volume model plus a brute-force oracle of the tree semantics (independent of the builder).</summary>
internal sealed class MftModel
{
    public const string Root = @"C:\";
    public static string Orphans => Root + MftSyntheticNames.Orphans;
    public static string Meta => Root + MftSyntheticNames.NtfsMetadata;

    public MftModel(int recordSize = 1024) => RecordSize = recordSize;

    public int RecordSize { get; }
    public Dictionary<uint, ModelEntry> Entries { get; } = new();
    /// <summary>Raw records that are not part of the model (free records, stale extensions, BAAD...).</summary>
    public Dictionary<uint, byte[]> ExtraRecords { get; } = new();

    public ModelEntry Add(ModelEntry e)
    {
        if (e.MTime == 0) e.MTime = 0x01D9_0000_0000_0000 + e.Rec * 1000L;
        Entries[e.Rec] = e;
        return e;
    }

    public MftTestImage ToImage(int clusterSize = 4096, int sectorSize = 512)
    {
        var img = new MftTestImage(RecordSize, clusterSize, sectorSize);
        foreach (var e in Entries.Values)
        {
            foreach (var b in e.Custom?.Invoke(e, RecordSize) ?? [DefaultRecord(e, RecordSize)])
                img.Add(b);
        }
        foreach (var (rec, raw) in ExtraRecords) img.Records[rec] = raw;
        return img;
    }

    public static MftRecordBuilder DefaultRecord(ModelEntry e, int recordSize, bool includeNames = true, bool includeStreams = true)
    {
        var b = new MftRecordBuilder(e.Rec, e.Seq, recordSize);
        if (e.IsDir) b.Dir();
        if (!e.InUse) b.Free();
        b.StdInfo(e.MTime, e.Attr);
        if (includeNames)
            foreach (var n in e.Names) b.Name(n.ParentRec, n.ParentSeq, n.Name, n.Ns);
        if (!includeStreams) return b;
        if (e.Streams != null) e.Streams(b);
        else if (e.IsDir) b.IndexRoot();
        else if (e.Alloc == 0) b.Data((int)e.Size);
        else b.DataNonResident(e.Size, e.Alloc);
        return b;
    }

    // ---- brute-force oracle --------------------------------------------------------------------

    public sealed record ExpectedDir(long Size, long Alloc, long Files, long Dirs);
    public sealed record ExpectedFile(long Size, long Alloc, bool Secondary, int LinkCount, bool IsDir);

    public (Dictionary<string, ExpectedDir> Dirs, Dictionary<string, ExpectedFile> Nodes) Expected(bool showMeta, bool countOnce)
    {
        var dirPathMemo = new Dictionary<uint, string?>();
        ModelEntry root = Entries[NtfsConst.RootRecord];

        List<ModelName> Links(ModelEntry e) =>
            e.InUse && e.Rec != NtfsConst.RootRecord ? e.Names.Where(n => n.Ns != NtfsConst.NamespaceDos).ToList() : [];

        ModelName? Primary(ModelEntry e)
        {
            var l = Links(e);
            if (l.Count == 0) return null;
            return l.OrderBy(n => (ulong)n.ParentRec).ThenBy(n => n.Name, StringComparer.Ordinal).First(); // Core HardLinkOrder: record number, then ordinal name
        }

        bool IsMeta(ModelEntry e)
        {
            var p = Primary(e);
            return e.Rec < 16 && e.Rec != NtfsConst.RootRecord && p != null && p.Value.ParentRec == NtfsConst.RootRecord && p.Value.Name.StartsWith('$');
        }

        bool ValidParent(uint p, ushort seq) =>
            Entries.TryGetValue(p, out var d) && d.InUse && d.IsDir && d.Seq == seq && Primary(d) != null;

        string? PathOf(ModelEntry e, ModelName l, bool isPrimary)
        {
            if (isPrimary && IsMeta(e)) return showMeta ? Join(Meta, l.Name) : null;
            if (l.ParentRec == NtfsConst.RootRecord)
                return root.Seq == l.ParentSeq ? Join(Root, l.Name) : Join(Orphans, l.Name);
            if (ValidParent(l.ParentRec, l.ParentSeq))
            {
                string? pp = DirPath(l.ParentRec);
                return pp == null ? null : Join(pp, l.Name);
            }
            return Join(Orphans, l.Name);
        }

        string? DirPath(uint rec)
        {
            if (rec == NtfsConst.RootRecord) return Root;
            if (dirPathMemo.TryGetValue(rec, out var memo)) return memo;
            var d = Entries[rec];
            string? p = PathOf(d, Primary(d)!.Value, true);
            dirPathMemo[rec] = p;
            return p;
        }

        var dirs = new Dictionary<string, (long Size, long Alloc, long Files, long Dirs)>(StringComparer.OrdinalIgnoreCase)
        {
            [Root] = (0, root.Alloc, 0, 0),
        };
        var nodes = new Dictionary<string, ExpectedFile>(StringComparer.OrdinalIgnoreCase);

        // Directories first (paths and own allocation).
        foreach (var e in Entries.Values.Where(e => e.IsDir && e.Rec != NtfsConst.RootRecord))
        {
            var p = Primary(e);
            if (p == null) continue;
            string? path = PathOf(e, p.Value, true);
            if (path == null) continue;
            nodes[path] = new ExpectedFile(0, e.Alloc, false, 1, true);
            EnsureDir(dirs, Parent(path));
            dirs[path] = dirs.TryGetValue(path, out var cur) ? cur with { Alloc = cur.Alloc + e.Alloc } : (0, e.Alloc, 0, 0);
            // own allocation climbs to every ancestor
            for (string? a = Parent(path); a != null; a = Parent(a)) Add(dirs, a, 0, e.Alloc, 0, 0);
            for (string? a = Parent(path); a != null; a = Parent(a)) Add(dirs, a, 0, 0, 0, 1);
        }
        foreach (var e in Entries.Values.Where(e => !e.IsDir))
        {
            var links = Links(e);
            var p = Primary(e);
            // Visible links (a link under the hidden metadata tree is dropped); the primary is the minimum visible link.
            var visible = links.Select(l => (L: l, Path: PathOf(e, l, l == p))).Where(x => x.Path != null).ToList();
            ModelName? vp = visible.Count == 0 ? null
                : visible.OrderBy(x => (ulong)x.L.ParentRec).ThenBy(x => x.L.Name, StringComparer.Ordinal).First().L;
            foreach (var (l, visiblePath) in visible)
            {
                string path = visiblePath!;
                bool isPrimary = l == vp;
                bool counted = !countOnce || isPrimary;
                nodes[path] = new ExpectedFile(e.Size, e.Alloc, !counted, links.Count, false);
                string parent = Parent(path)!;
                EnsureDir(dirs, parent);
                if (!counted) continue;
                for (string? a = parent; a != null; a = Parent(a)) Add(dirs, a, e.Size, e.Alloc, 1, 0);
            }
        }
        // Synthetic directories count as sub-directories of the root.
        foreach (string syn in new[] { Orphans, Meta })
            if (dirs.ContainsKey(syn)) Add(dirs, Root, 0, 0, 0, 1);

        return (dirs.ToDictionary(kv => kv.Key, kv => new ExpectedDir(kv.Value.Size, kv.Value.Alloc, kv.Value.Files, kv.Value.Dirs),
            StringComparer.OrdinalIgnoreCase), nodes);
    }

    private static void EnsureDir(Dictionary<string, (long, long, long, long)> dirs, string? path)
    {
        if (path != null && !dirs.ContainsKey(path)) dirs[path] = (0, 0, 0, 0);
    }

    private static void Add(Dictionary<string, (long Size, long Alloc, long Files, long Dirs)> dirs, string path, long size, long alloc, long files, long subdirs)
    {
        var c = dirs.TryGetValue(path, out var v) ? v : (0, 0, 0, 0);
        dirs[path] = (c.Size + size, c.Alloc + alloc, c.Files + files, c.Dirs + subdirs);
    }

    public static string Join(string parent, string name) => parent.EndsWith('\\') ? parent + name : parent + "\\" + name;

    public static string? Parent(string path)
    {
        if (string.Equals(path, Root, StringComparison.OrdinalIgnoreCase)) return null;
        int i = path.LastIndexOf('\\');
        return i <= 2 ? Root : path[..i];
    }

    // ---- standard content ------------------------------------------------------------------------

    /// <summary>Root (record 5, seq 5) plus the NTFS system files and an $Extend subtree.</summary>
    public void AddSystemFiles()
    {
        ModelName Under(uint parent, ushort seq, string name) => new(parent, seq, name);
        Add(new ModelEntry { Rec = 5, Seq = 5, IsDir = true, Names = { Under(5, 5, ".") }, Attr = 0x16 });
        string[] meta = ["$MFT", "$MFTMirr", "$LogFile", "$Volume", "$AttrDef", ".", "$Bitmap", "$Boot", "$BadClus", "$Secure", "$UpCase", "$Extend"];
        for (uint r = 0; r < meta.Length; r++)
        {
            if (r == 5) continue;
            var e = new ModelEntry { Rec = r, Seq = (ushort)(r == 0 ? 1 : r), Names = { Under(5, 5, meta[r]) }, Attr = 0x06 };
            switch (r)
            {
                case 0: e.Size = 64 * 1024 * 1024; e.Alloc = 64 * 1024 * 1024; break;
                case 1: e.Size = 4096; e.Alloc = 4096; break;
                case 2: e.Size = 32 * 1024 * 1024; e.Alloc = 32 * 1024 * 1024; break;
                case 3: e.Size = 0; e.Alloc = 0; break;
                case 8:
                    // $BadClus: empty unnamed $DATA plus the huge sparse $Bad stream that must be ignored.
                    e.Size = 0;
                    e.Alloc = 0;
                    e.Streams = b => b.Data(0).DataNonResident(500L << 30, 500L << 30, name: "$Bad", flags: NtfsConst.AttrFlagSparse, totalAllocated: 0);
                    break;
                case 11: e.IsDir = true; e.Attr = 0x06; break;
                default: e.Size = 8192 + r; e.Alloc = 12288; break;
            }
            Add(e);
        }
        for (uint r = 12; r < 16; r++) ExtraRecords[r] = MftRecordBuilder.FreeRecord(r, RecordSize);
        // $Extend children: files, a sparse journal stream and a nested directory.
        Add(new ModelEntry { Rec = 24, Seq = 1, Names = { Under(11, 11, "$Quota") }, Size = 0, Alloc = 0, Streams = b => b.IndexRoot() });
        Add(new ModelEntry
        {
            Rec = 25, Seq = 1, Names = { Under(11, 11, "$UsnJrnl") }, Size = 0, Alloc = 65536 + 0,
            Streams = b => b.DataNonResident(1L << 30, 1L << 30, name: "$J", flags: NtfsConst.AttrFlagSparse, totalAllocated: 65536)
                            .Data(32, name: "$Max"),
        });
        Add(new ModelEntry { Rec = 26, Seq = 2, IsDir = true, Names = { Under(11, 11, "$RmMetadata") } });
        Add(new ModelEntry { Rec = 27, Seq = 1, IsDir = true, Names = { Under(26, 2, "$Txf") } });
        Add(new ModelEntry { Rec = 28, Seq = 1, Names = { Under(27, 1, "$Tops") }, Size = 500, Alloc = 4096 });
    }

    /// <summary>Random but valid volume: directories, files, hard links, DOS pairs, ADS, orphans, extension records.</summary>
    public static MftModel Random(int seed, int dirCount, int fileCount, int recordSize = 1024)
    {
        var rng = new Random(seed);
        var m = new MftModel(recordSize);
        m.AddSystemFiles();
        var dirs = new List<ModelEntry> { m.Entries[5] };
        uint next = 40;
        var freeRecords = new List<uint>();

        ModelName NameIn(ModelEntry dir, string name, byte ns = NtfsConst.NamespaceWin32AndDos) => new(dir.Rec, dir.Seq, name, ns);

        for (int i = 0; i < dirCount; i++)
        {
            var parent = dirs[rng.Next(dirs.Count)];
            var d = new ModelEntry { Rec = next++, Seq = (ushort)rng.Next(1, 40), IsDir = true, Attr = 0x10 };
            string name = "d" + d.Rec.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (rng.Next(5) == 0)
            {
                d.Names.Add(NameIn(parent, name + " long name", NtfsConst.NamespaceWin32));
                d.Names.Add(NameIn(parent, "D" + d.Rec.ToString(System.Globalization.CultureInfo.InvariantCulture) + "~1", NtfsConst.NamespaceDos));
            }
            else d.Names.Add(NameIn(parent, name));
            m.Add(d);
            dirs.Add(d);
        }

        for (int i = 0; i < fileCount; i++)
        {
            if (rng.Next(12) == 0)
            {
                uint free = next++;
                freeRecords.Add(free);
                m.ExtraRecords[free] = MftRecordBuilder.FreeRecord(free, recordSize);
            }
            var parent = dirs[rng.Next(dirs.Count)];
            var f = new ModelEntry { Rec = next++, Seq = (ushort)rng.Next(1, 60) };
            string rs = f.Rec.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string name = "f" + rs + (rng.Next(3) switch { 0 => ".txt", 1 => ".BIN", _ => ".dat" });
            int nsPick = rng.Next(10);
            if (nsPick < 2)
            {
                f.Names.Add(NameIn(parent, "long file " + name, NtfsConst.NamespaceWin32));
                f.Names.Add(NameIn(parent, "F" + rs + "~1.DAT", NtfsConst.NamespaceDos));
            }
            else f.Names.Add(NameIn(parent, name, nsPick == 2 ? NtfsConst.NamespacePosix : NtfsConst.NamespaceWin32AndDos));

            int kind = rng.Next(10);
            if (kind < 3)
            {
                f.Size = rng.Next(0, 300);
                f.Alloc = 0;
            }
            else if (kind < 9)
            {
                f.Size = rng.NextInt64(1, 50_000_000);
                f.Alloc = (f.Size + 4095) / 4096 * 4096;
            }
            else
            {
                f.Size = rng.NextInt64(100_000, 5_000_000);
                long total = (f.Size / 3 + 4095) / 4096 * 4096;
                long alloc = (f.Size + 65535) / 65536 * 65536;
                f.Alloc = total;
                f.Attr |= 0x800;
                f.Streams = b => b.DataNonResident(f.Size, alloc, flags: 0x0001, totalAllocated: total);
            }
            if (rng.Next(8) == 0)
            {
                var inner = f.Streams;
                long size = f.Size, alloc = f.Alloc;
                bool nonRes = rng.Next(3) == 0;
                if (nonRes) f.Alloc += 8192;
                f.Streams = b =>
                {
                    if (inner != null) inner(b);
                    else if (alloc == 0) b.Data((int)size);
                    else b.DataNonResident(size, alloc);
                    if (nonRes) b.DataNonResident(6000, 8192, name: "big");
                    else b.Data(26, name: "Zone.Identifier");
                };
            }

            int link = rng.Next(40);
            if (link < 3)
            {
                var other = dirs[rng.Next(dirs.Count)];
                f.Names.Add(NameIn(other, "hl" + rs + "_a.lnk", link == 0 ? NtfsConst.NamespacePosix : NtfsConst.NamespaceWin32AndDos));
                if (link == 1) f.Names.Add(NameIn(dirs[rng.Next(dirs.Count)], "hl" + rs + "_b.lnk"));
            }
            else if (link == 3)
            {
                // orphan: parent sequence mismatch
                f.Names[0] = f.Names[0] with { ParentSeq = (ushort)(parent.Seq + 1) };
                for (int k = 1; k < f.Names.Count; k++) f.Names[k] = f.Names[k] with { ParentSeq = (ushort)(parent.Seq + 1) };
            }
            else if (link == 4 && freeRecords.Count > 0)
            {
                // orphan: parent record not in use
                uint fr = freeRecords[rng.Next(freeRecords.Count)];
                for (int k = 0; k < f.Names.Count; k++) f.Names[k] = f.Names[k] with { ParentRec = fr, ParentSeq = 3 };
            }

            int ext = rng.Next(30);
            if (ext == 0)
            {
                // Names live in an extension record; the base carries an attribute list.
                uint er = next++;
                f.Custom = (e, size) =>
                {
                    var b = DefaultRecord(e, size, includeNames: false)
                        .AttributeList((NtfsConst.AttrStandardInformation, 0, NtfsConst.MakeReference(e.Rec, e.Seq), null),
                                       (NtfsConst.AttrFileName, 0, NtfsConst.MakeReference(er, 1), null));
                    var x = new MftRecordBuilder(er, 1, size).ExtensionOf(e.Rec, e.Seq);
                    foreach (var n in e.Names) x.Name(n.ParentRec, n.ParentSeq, n.Name, n.Ns);
                    return [b, x];
                };
            }
            else if (ext == 1 && f.Alloc > 0 && f.Streams == null)
            {
                // The LowestVcn 0 $DATA instance lives in an extension record, a continuation segment in another.
                uint er = next++, er2 = next++;
                f.Custom = (e, size) =>
                {
                    var b = DefaultRecord(e, size, includeStreams: false)
                        .AttributeList((NtfsConst.AttrData, 0, NtfsConst.MakeReference(er, 4), null),
                                       (NtfsConst.AttrData, 7, NtfsConst.MakeReference(er2, 2), null));
                    var x = new MftRecordBuilder(er, 4, size).ExtensionOf(e.Rec, e.Seq).DataNonResident(e.Size, e.Alloc, highestVcn: 6);
                    var y = new MftRecordBuilder(er2, 2, size).ExtensionOf(e.Rec, e.Seq)
                        .DataNonResident(1, 1, lowestVcn: 7, runs: RunListEncoder.Encode((5000L, 3L)));
                    return [b, x, y];
                };
            }
            else if (ext == 2)
            {
                // A stale extension record (base sequence mismatch): its name must be ignored.
                uint er = next++;
                ushort stale = (ushort)(f.Seq + 1);
                var sx = new MftRecordBuilder(er, 1, recordSize).ExtensionOf(f.Rec, stale).Name(parent.Rec, parent.Seq, "stale" + rs + ".x");
                m.ExtraRecords[er] = sx.Build();
            }
            m.Add(f);

            if (rng.Next(25) == 0)
            {
                // A deleted file record that still carries names.
                var del = new ModelEntry { Rec = next++, InUse = false, Names = { NameIn(parent, "deleted" + rs) }, Size = 10 };
                m.Add(del);
            }
        }
        return m;
    }
}
