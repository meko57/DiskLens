using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using DiskLens.Core.Interop;
using DiskLens.Core.Memory;
using DiskLens.Core.Model;

namespace DiskLens.Engines.Mft;

/// <summary>Counters of one tree build (diagnostics / tests).</summary>
public sealed record MftBuildStats
{
    public long Links { get; init; }
    public long Nodes { get; init; }
    public long Directories { get; init; }
    public long MultiLinkRecords { get; init; }
    public long OrphanLinks { get; init; }
    public long DroppedLinks { get; init; }
    public long CutCycles { get; init; }
}

/// <summary>
/// Builds the <see cref="NodeStore"/> from a parsed MFT: one node per kept link (prefix-sum node ids), primary
/// hard-link rule = minimum (parent FRN, ordinal name), parent validation (in use + directory + sequence) with an
/// orphans node, metafiles under a metadata node (or dropped), child blocks by counting sort, exact totals.
/// The store must be empty (no nodes) and unpublished; this runs single-owner with internal parallelism.
/// </summary>
internal static class MftTreeBuilder
{
    private const byte StateInvalid = 0;
    private const byte StateCandidate = 1;
    private const byte KeptFlag = 0x10;
    private const byte KeptRoot = 0x10;
    private const byte KeptNode = 0x11;
    private const byte KeptOrphan = 0x12;
    private const byte KeptMeta = 0x13;

    private const byte MarkMulti = 0x1;
    private const byte ClassMask = 0x6;
    private const byte ClassVisiting = 0x2;
    private const byte ClassAttached = 0x4;
    private const byte ClassDropped = 0x6;

    private const int BlockSize = 1 << 16;
    private const uint Root = NtfsConst.RootRecord;

    public static MftBuildStats Build(MftParseState s, NodeStore store, MftScanSettings opt, CancellationToken ct)
    {
        uint recCount = s.RecordCount;
        uint n = (uint)s.LinkCount;
        var links = s.Links;
        var po = new ParallelOptions { CancellationToken = ct };

        ApplyExtensions(s, opt);
        if (recCount <= Root || (s.Flags[Root] & (MftParseState.InUse | MftParseState.Directory)) != (MftParseState.InUse | MftParseState.Directory))
            throw new MftValidationException("The MFT root directory record (5) is missing or is not a directory.");

        using var primary = new VirtualArray<uint>(Math.Max(1u, recCount));
        using var linkCount = new VirtualArray<ushort>(Math.Max(1u, recCount));
        using var mark = new VirtualArray<byte>(Math.Max(1u, recCount));
        primary.EnsureCommitted(recCount);
        linkCount.EnsureCommitted(recCount);
        mark.EnsureCommitted(recCount);
        int blocks = (int)((n + BlockSize - 1) / BlockSize);

        // 1) Validate owners and claim a provisional primary link per record.
        var multiPairs = new ConcurrentBag<List<ulong>>();
        Parallel.For(0, blocks, po, b =>
        {
            var local = ClaimBlock(s, primary, mark, (uint)b * BlockSize, Math.Min(n, (uint)b * BlockSize + BlockSize));
            if (local != null) multiPairs.Add(local);
        });

        // 2) Records with several links: primary = minimum (parent FRN, ordinal name); directory duplicates dropped.
        long multiRecords = ResolveMultiLinks(s, store.Names, primary, linkCount, multiPairs, out ulong[] pairs);
        ct.ThrowIfCancellationRequested();

        // 3) NTFS metafiles: system records (< 16) named "$..." directly under the root ($Extend carries its subtree).
        for (uint r = 0; r < Math.Min(NtfsConst.FirstUserRecord, recCount); r++)
        {
            if (r == Root || (s.Flags[r] & MftParseState.InUse) == 0 || primary[r] == 0) continue;
            ref MftLink l = ref links[primary[r] - 1];
            if (l.ParentRec == Root && l.NameLen > 0 && store.Names.Get(l.NameOff, 1)[0] == '$')
                s.Flags[r] |= MftParseState.Meta;
        }

        // 4) Classify directories: attached / dropped (under a dropped metafile); break parent cycles.
        long cuts = ClassifyDirectories(s, primary, mark, opt.ShowNtfsMetadata);
        ct.ThrowIfCancellationRequested();

        // 5) Resolve every link's parent kind; count kept nodes and directories per block.
        var keptPerBlock = new uint[blocks];
        var dirsPerBlock = new uint[blocks];
        var orphansPerBlock = new uint[blocks];
        int anyMeta = 0;
        Parallel.For(0, blocks, po, b =>
        {
            ResolveBlock(s, primary, mark, opt.ShowNtfsMetadata, (uint)b * BlockSize, Math.Min(n, (uint)b * BlockSize + BlockSize),
                out keptPerBlock[b], out dirsPerBlock[b], out orphansPerBlock[b], out bool meta);
            if (meta) Volatile.Write(ref anyMeta, 1);
        });

        // 5b) A hard-linked file whose minimum link was dropped (hidden metadata tree) takes its primary among the
        //     kept links, so it is still counted once and FrnMap / HardLinks can find it.
        RepickDroppedPrimaries(s, store.Names, primary, pairs);

        // 6) Prefix sums → node ids (node 0 = root) and dir ids (dir 0 = root); synthetic nodes after the links.
        var nodeBase = new uint[blocks];
        var dirBase = new uint[blocks];
        ulong kept = 0, dirsKept = 0, orphanLinks = 0;
        for (int b = 0; b < blocks; b++)
        {
            nodeBase[b] = (uint)(1 + kept);
            dirBase[b] = (uint)(1 + dirsKept);
            kept += keptPerBlock[b];
            dirsKept += dirsPerBlock[b];
            orphanLinks += orphansPerBlock[b];
        }
        bool hasOrphans = orphanLinks > 0;
        bool hasMeta = anyMeta != 0;
        int synth = (hasOrphans ? 1 : 0) + (hasMeta ? 1 : 0);
        if (kept + (ulong)synth + 1 >= int.MaxValue) throw new InsufficientMemoryException("Too many MFT links for one store.");

        ushort rootSeq = s.Seq[Root];
        uint rootAttr = s.Attr[Root] | FileAttr.Directory;
        NodeFlags rootFlags = ((NodeFlags)s.NodeFlagBits[Root] | MftSizing.FromAttributes(rootAttr)) & ~(NodeFlags.Reparse | NodeFlags.MountPoint);
        store.CreateRoot(rootAttr, s.MTime[Root], rootFlags, NtfsConst.MakeReference(Root, rootSeq));
        store.Alloc[NodeStore.RootNode] = s.Alloc[Root];

        uint firstNode = synth + (int)kept > 0 ? store.ReserveNodes((int)kept + synth) : 1;
        uint firstDir = synth + (int)dirsKept > 0 ? store.Dirs.Reserve((int)dirsKept + synth) : 1;
        if (firstNode != 1 || firstDir != 1) throw new InvalidOperationException("The node store must be empty before the MFT build.");
        uint orphanNode = hasOrphans ? (uint)(1 + kept) : NodeStore.None;
        uint metaNode = hasMeta ? (uint)(1 + kept + (hasOrphans ? 1UL : 0UL)) : NodeStore.None;
        uint orphanDir = hasOrphans ? (uint)(1 + dirsKept) : NodeStore.None;
        uint metaDir = hasMeta ? (uint)(1 + dirsKept + (hasOrphans ? 1UL : 0UL)) : NodeStore.None;

        var frn = new FrnMap();
        try
        {
            frn.EnsureRecords(recCount); // also raises RecordEnd, so the end-of-scan trim keeps these records
            s.Seq.AsSpan(0, (int)recCount).CopyTo(frn.Seq.AsSpan(0, (int)recCount));
            frn.NodePlusOne[Root] = NodeStore.RootNode + 1;

            // Synthetic directories first (their DirIdOf is needed while children resolve parents).
            if (hasOrphans) WriteSynthetic(store, orphanNode, orphanDir, MftSyntheticNames.Orphans);
            if (hasMeta) WriteSynthetic(store, metaNode, metaDir, MftSyntheticNames.NtfsMetadata);

            // 7) Assign node / dir ids, fill FrnMap with primary nodes.
            using var nodeOf = new VirtualArray<uint>(Math.Max(1u, n));
            nodeOf.EnsureCommitted(n);
            Parallel.For(0, blocks, po, b => AssignBlock(s, store, primary, frn, nodeOf, (uint)b * BlockSize,
                Math.Min(n, (uint)b * BlockSize + BlockSize), nodeBase[b], dirBase[b]));

            // 8) Parents, node fields, side tables; count children per directory.
            uint dirTotal = (uint)(1 + dirsKept + (ulong)synth);
            var childCounts = new int[dirTotal];
            childCounts[NodeStore.RootDir] += synth;
            var tags = new Dictionary<uint, uint>(s.ReparseTags.Count);
            foreach (var (rec, tag) in s.ReparseTags) tags[rec] = tag;
            var ads = new Dictionary<uint, (long Bytes, int Count)>(s.Ads.Count);
            foreach (var (rec, bytes, count) in s.Ads)
                ads[rec] = ads.TryGetValue(rec, out var cur) ? (cur.Bytes + bytes, cur.Count + count) : (bytes, count);
            var mounts = new Dictionary<uint, string>(s.MountTargets.Count);
            foreach (var (rec, target) in s.MountTargets) mounts[rec] = target;
            var ctx = new WriteContext(s, store, primary, linkCount, frn, nodeOf, childCounts, tags, ads, mounts,
                orphanNode, metaNode, opt.CountHardLinksOnce, (uint)(1 + kept + (ulong)synth));
            Parallel.For(0, blocks, po, b => WriteBlock(ctx, (uint)b * BlockSize, Math.Min(n, (uint)b * BlockSize + BlockSize)));

            // 9) Child blocks: exclusive prefix over the counts, one pool reservation, parallel scatter.
            BuildChildBlocks(store, childCounts, (uint)(1 + kept + (ulong)synth), po);

            // 10) Exact recursive totals.
            ct.ThrowIfCancellationRequested();
            Aggregator.RecomputeAll(store);
            store.Frn = frn;
        }
        catch
        {
            frn.Dispose();
            throw;
        }

        return new MftBuildStats
        {
            Links = n,
            Nodes = (long)kept + synth + 1,
            Directories = (long)dirsKept + synth + 1,
            MultiLinkRecords = multiRecords,
            OrphanLinks = (long)orphanLinks,
            DroppedLinks = n - (long)kept,
            CutCycles = cuts,
        };
    }

    // ---- 0) extension records ---------------------------------------------------------------------

    private static void ApplyExtensions(MftParseState s, MftScanSettings opt)
    {
        foreach (var c in s.Extensions)
        {
            uint b = c.BaseRec;
            if (b >= s.RecordCount || (s.Flags[b] & MftParseState.InUse) == 0 || s.Seq[b] != c.BaseSeq) continue; // stale
            bool isDir = (s.Flags[b] & MftParseState.Directory) != 0;
            bool hasData = (s.Flags[b] & MftParseState.HasData) != 0;
            MftSizing.Contribution(in c.Parsed, isDir, opt.IncludeDirIndexAllocation, takeData: !hasData,
                out bool took, out long size, out long alloc, out NodeFlags nf);
            if (took)
            {
                if (!isDir) s.Size[b] = size;
                s.Flags[b] |= MftParseState.HasData;
            }
            s.Alloc[b] += alloc;
            s.NodeFlagBits[b] |= (ushort)nf;
            if (c.Parsed.AdsCount > 0) s.Ads.Add((b, c.Parsed.AdsSize, c.Parsed.AdsCount));
            if (c.Parsed.HasReparsePoint) s.ReparseTags.Add((b, c.Parsed.ReparseTag));
            if (c.MountTarget != null) s.MountTargets.Add((b, c.MountTarget));
        }
    }

    // ---- 1) owner validation + provisional primary --------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static List<ulong>? ClaimBlock(MftParseState s, VirtualArray<uint> primary, VirtualArray<byte> mark, uint start, uint end)
    {
        List<ulong>? multi = null;
        uint recCount = s.RecordCount;
        var links = s.Links;
        for (uint g = start; g < end; g++)
        {
            ref MftLink l = ref links[g];
            uint r = l.Rec;
            if (r >= recCount || r == Root || (s.Flags[r] & MftParseState.InUse) == 0 || s.Seq[r] != l.OwnerSeq)
            {
                l.State = StateInvalid;
                continue;
            }
            l.State = StateCandidate;
            uint prev = Interlocked.CompareExchange(ref primary[r], g + 1, 0);
            if (prev != 0)
            {
                mark[r] = MarkMulti;
                multi ??= new List<ulong>();
                multi.Add(((ulong)r << 32) | g);
                multi.Add(((ulong)r << 32) | (prev - 1));
            }
        }
        return multi;
    }

    private static long ResolveMultiLinks(MftParseState s, NameStore names, VirtualArray<uint> primary, VirtualArray<ushort> linkCount,
        ConcurrentBag<List<ulong>> parts, out ulong[] pairs)
    {
        int total = 0;
        foreach (var p in parts) total += p.Count;
        pairs = [];
        if (total == 0) return 0;
        pairs = new ulong[total];
        int k = 0;
        foreach (var p in parts) { p.CopyTo(pairs, k); k += p.Count; }
        Array.Sort(pairs);

        var links = s.Links;
        long records = 0;
        int i = 0;
        while (i < pairs.Length)
        {
            uint r = (uint)(pairs[i] >> 32);
            int j = i;
            uint best = uint.MaxValue;
            int count = 0;
            ulong last = ulong.MaxValue;
            while (j < pairs.Length && (uint)(pairs[j] >> 32) == r)
            {
                if (pairs[j] != last)
                {
                    last = pairs[j];
                    uint g = (uint)pairs[j];
                    count++;
                    if (best == uint.MaxValue || CompareLinks(names, links[g], links[best]) < 0) best = g;
                }
                j++;
            }
            primary[r] = best + 1;
            linkCount[r] = (ushort)Math.Min(count, ushort.MaxValue);
            records++;
            if ((s.Flags[r] & MftParseState.Directory) != 0)
            {
                // Directories cannot be hard-linked; extra names would duplicate the subtree.
                last = ulong.MaxValue;
                for (int x = i; x < j; x++)
                {
                    uint g = (uint)pairs[x];
                    if (g != best) links[g].State = StateInvalid;
                }
                linkCount[r] = 1;
            }
            i = j;
        }
        return records;
    }

    /// <param name="pairs">Sorted (record &lt;&lt; 32 | link) pairs of every multi-link record (duplicates allowed).</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void RepickDroppedPrimaries(MftParseState s, NameStore names, VirtualArray<uint> primary, ulong[] pairs)
    {
        var links = s.Links;
        int i = 0;
        while (i < pairs.Length)
        {
            uint r = (uint)(pairs[i] >> 32);
            int j = i;
            while (j < pairs.Length && (uint)(pairs[j] >> 32) == r) j++;
            uint p = primary[r];
            // Directories keep a single link and metafiles are classified by their primary: leave them alone.
            if (p != 0 && (links[p - 1].State & KeptFlag) == 0 &&
                (s.Flags[r] & (MftParseState.Directory | MftParseState.Meta)) == 0)
            {
                uint best = uint.MaxValue;
                for (int x = i; x < j; x++)
                {
                    uint g = (uint)pairs[x];
                    if ((links[g].State & KeptFlag) == 0) continue;
                    if (best == uint.MaxValue || CompareLinks(names, links[g], links[best]) < 0) best = g;
                }
                if (best != uint.MaxValue) primary[r] = best + 1;
            }
            i = j;
        }
    }

    internal static int CompareLinks(NameStore names, in MftLink a, in MftLink b) =>
        HardLinkOrder.Compare(NtfsConst.MakeReference(a.ParentRec, a.ParentSeq), names.Get(a.NameOff, a.NameLen),
            NtfsConst.MakeReference(b.ParentRec, b.ParentSeq), names.Get(b.NameOff, b.NameLen));

    // ---- 4) directory classification ------------------------------------------------------------

    private static bool IsValidParent(MftParseState s, VirtualArray<uint> primary, uint p, ushort parentSeq) =>
        p < s.RecordCount &&
        (s.Flags[p] & (MftParseState.InUse | MftParseState.Directory)) == (MftParseState.InUse | MftParseState.Directory) &&
        s.Seq[p] == parentSeq &&
        primary[p] != 0;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static long ClassifyDirectories(MftParseState s, VirtualArray<uint> primary, VirtualArray<byte> mark, bool showMeta)
    {
        var stack = new List<uint>(64);
        var links = s.Links;
        long cuts = 0;
        uint recCount = s.RecordCount;
        for (uint r = 0; r < recCount; r++)
        {
            if (r == Root || primary[r] == 0 || (mark[r] & ClassMask) != 0) continue;
            if ((s.Flags[r] & (MftParseState.InUse | MftParseState.Directory)) != (MftParseState.InUse | MftParseState.Directory)) continue;

            stack.Clear();
            uint cur = r;
            byte terminal;
            while (true)
            {
                byte c = (byte)(mark[cur] & ClassMask);
                if (c == ClassAttached || c == ClassDropped) { terminal = c; break; }
                if (c == ClassVisiting)
                {
                    // Cycle (corrupt or torn snapshot): detach the last directory from its parent → orphans.
                    s.Flags[stack[^1]] |= MftParseState.CutParent;
                    cuts++;
                    terminal = ClassAttached;
                    break;
                }
                mark[cur] = (byte)((mark[cur] & ~ClassMask) | ClassVisiting);
                stack.Add(cur);
                if ((s.Flags[cur] & MftParseState.Meta) != 0) { terminal = showMeta ? ClassAttached : ClassDropped; break; }
                ref MftLink l = ref links[primary[cur] - 1];
                uint p = l.ParentRec;
                if (p == Root || !IsValidParent(s, primary, p, l.ParentSeq)) { terminal = ClassAttached; break; }
                cur = p;
            }
            foreach (uint x in stack) mark[x] = (byte)((mark[x] & ~ClassMask) | terminal);
        }
        return cuts;
    }

    // ---- 5) parent kinds ----------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ResolveBlock(MftParseState s, VirtualArray<uint> primary, VirtualArray<byte> mark, bool showMeta,
        uint start, uint end, out uint kept, out uint dirs, out uint orphans, out bool meta)
    {
        kept = dirs = orphans = 0;
        meta = false;
        var links = s.Links;
        ushort rootSeq = s.Seq[Root];
        for (uint g = start; g < end; g++)
        {
            ref MftLink l = ref links[g];
            if (l.State != StateCandidate) continue;
            uint r = l.Rec;
            bool isPrimary = primary[r] == g + 1;
            bool isDir = (s.Flags[r] & MftParseState.Directory) != 0;
            byte kind;
            if (isDir && !isPrimary) kind = StateInvalid;
            else if (isPrimary && (s.Flags[r] & MftParseState.Meta) != 0) kind = showMeta ? KeptMeta : StateInvalid;
            else if (isDir && (mark[r] & ClassMask) == ClassDropped) kind = StateInvalid;
            else
            {
                uint p = l.ParentRec;
                if (p == Root) kind = rootSeq == l.ParentSeq ? KeptRoot : KeptOrphan;
                else if (IsValidParent(s, primary, p, l.ParentSeq))
                {
                    if ((mark[p] & ClassMask) == ClassDropped) kind = StateInvalid;
                    else if (isDir && (s.Flags[r] & MftParseState.CutParent) != 0) kind = KeptOrphan;
                    else kind = KeptNode;
                }
                else kind = KeptOrphan;
            }
            l.State = kind;
            if ((kind & KeptFlag) == 0) continue;
            kept++;
            if (isDir) dirs++;
            if (kind == KeptOrphan) orphans++;
            else if (kind == KeptMeta) meta = true;
        }
    }

    // ---- 7) ids ---------------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AssignBlock(MftParseState s, NodeStore store, VirtualArray<uint> primary, FrnMap frn, VirtualArray<uint> nodeOf,
        uint start, uint end, uint node, uint dir)
    {
        var links = s.Links;
        for (uint g = start; g < end; g++)
        {
            ref MftLink l = ref links[g];
            if ((l.State & KeptFlag) == 0)
            {
                nodeOf[g] = NodeStore.None;
                continue;
            }
            uint r = l.Rec;
            nodeOf[g] = node;
            if (primary[r] == g + 1) frn.NodePlusOne[r] = node + 1;
            if ((s.Flags[r] & MftParseState.Directory) != 0)
            {
                store.DirIdOf[node] = dir;
                store.Dirs.Node[dir] = node;
                store.Dirs.Frn[dir] = NtfsConst.MakeReference(r, s.Seq[r]);
                dir++;
            }
            else
            {
                store.DirIdOf[node] = NodeStore.None;
            }
            node++;
        }
    }

    // ---- 8) node fields -------------------------------------------------------------------------------

    private sealed record WriteContext(
        MftParseState S, NodeStore Store, VirtualArray<uint> Primary, VirtualArray<ushort> LinkCount, FrnMap Frn,
        VirtualArray<uint> NodeOf, int[] ChildCounts, Dictionary<uint, uint> Tags,
        Dictionary<uint, (long Bytes, int Count)> Ads, Dictionary<uint, string> Mounts,
        uint OrphanNode, uint MetaNode, bool CountHardLinksOnce, uint NodeEnd);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void WriteBlock(WriteContext c, uint start, uint end)
    {
        var s = c.S;
        var store = c.Store;
        var links = s.Links;
        var names = store.Names;
        for (uint g = start; g < end; g++)
        {
            ref MftLink l = ref links[g];
            byte kind = l.State;
            if ((kind & KeptFlag) == 0) continue;
            uint node = c.NodeOf[g];
            uint r = l.Rec;
            uint parentNode = kind switch
            {
                KeptRoot => NodeStore.RootNode,
                KeptOrphan => c.OrphanNode,
                KeptMeta => c.MetaNode,
                _ => c.Frn.NodePlusOne[l.ParentRec] - 1,
            };
            // Invariant (valid parent ⇒ kept primary node); never index native memory with None.
            if (parentNode >= c.NodeEnd || store.DirIdOf[parentNode] == NodeStore.None)
                throw new InvalidOperationException("MFT tree build: unresolved parent node.");
            uint parentDir = store.DirIdOf[parentNode];
            Interlocked.Increment(ref c.ChildCounts[parentDir]);

            bool isPrimary = c.Primary[r] == g + 1;
            bool isDir = (s.Flags[r] & MftParseState.Directory) != 0;
            uint dirId = NodeStore.None;
            if (isDir)
            {
                dirId = store.DirIdOf[node];
                store.Dirs.ParentDir[dirId] = parentDir;
            }
            uint attr = s.Attr[r] | (isDir ? FileAttr.Directory : 0);
            NodeFlags flags = (NodeFlags)s.NodeFlagBits[r] | MftSizing.FromAttributes(attr);
            if (isDir) flags |= NodeFlags.IsDir;
            if (!isPrimary && c.CountHardLinksOnce) flags |= NodeFlags.HardLinkSecondary;
            ReadOnlySpan<char> name = names.Get(l.NameOff, l.NameLen);
            ushort ext = isDir ? ExtensionTable.NoExtension : store.Extensions.GetOrAddForFileName(name);
            long size = isDir ? 0 : s.Size[r];
            ushort lc = c.LinkCount[r];
            store.WriteNode(node, parentNode, l.NameOff, l.NameLen, ext, attr, flags, dirId, size, s.Alloc[r], s.MTime[r],
                lc == 0 ? (ushort)1 : lc);

            if ((flags & NodeFlags.Reparse) != 0 && c.Tags.TryGetValue(r, out uint tag)) store.ReparseTags[node] = tag;
            if (isPrimary)
            {
                if (c.Ads.TryGetValue(r, out var a)) store.AdsInfo[node] = a;
                if (c.Mounts.TryGetValue(r, out string? target)) store.MountTargets[node] = target;
            }
            else
            {
                uint p1 = c.Frn.NodePlusOne[r];
                if (p1 != 0) store.HardLinks.Add(r, p1 - 1, node);
            }
        }
    }

    private static void WriteSynthetic(NodeStore store, uint node, uint dir, string name)
    {
        uint off = store.Names.Append(name);
        store.Dirs.Node[dir] = node;
        store.Dirs.ParentDir[dir] = NodeStore.RootDir;
        store.Dirs.Frn[dir] = 0;
        store.WriteNode(node, NodeStore.RootNode, off, Math.Min(name.Length, NameStore.MaxNameLength), ExtensionTable.NoExtension,
            FileAttr.Directory, NodeFlags.IsDir | NodeFlags.Synthetic, dir, 0, 0, 0);
    }

    // ---- 9) child blocks ------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BuildChildBlocks(NodeStore store, int[] childCounts, uint nodeEnd, ParallelOptions po)
    {
        var dirs = store.Dirs;
        long total = 0;
        foreach (int c in childCounts) total += c;
        uint poolStart = total > 0 ? store.Children.Reserve((int)total) : 0;
        uint acc = poolStart;
        for (uint d = 0; d < (uint)childCounts.Length; d++)
        {
            dirs.ChildStart[d] = acc;
            dirs.ChildCap[d] = (uint)childCounts[d];
            dirs.ChildCount[d] = 0;
            acc += (uint)childCounts[d];
        }
        var slots = store.Children.Slots;
        int ranges = (int)((nodeEnd + BlockSize - 1) / BlockSize);
        Parallel.For(0, ranges, po, b =>
        {
            uint start = Math.Max(1u, (uint)b * BlockSize), end = Math.Min(nodeEnd, (uint)b * BlockSize + BlockSize);
            ScatterRange(store, slots, start, end);
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ScatterRange(NodeStore store, VirtualArray<uint> slots, uint start, uint end)
    {
        var dirs = store.Dirs;
        for (uint node = start; node < end; node++)
        {
            uint pd = store.DirIdOf[store.Parent[node]];
            uint slot = dirs.ChildStart[pd] + Interlocked.Increment(ref dirs.ChildCount[pd]) - 1;
            slots[slot] = node;
        }
    }
}
