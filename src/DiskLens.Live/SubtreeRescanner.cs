using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Live.Apply;
using DiskLens.Live.Metadata;

namespace DiskLens.Live;

/// <summary>
/// Re-scans one directory subtree with a scan engine into a temporary store (no lock, I/O only), then grafts the
/// result into the live store under the write lock. The graft is a merge: entries present in both keep their
/// NodeId (values updated), vanished entries are tombstoned, new entries are copied in with
/// <see cref="StoreMutator.AddDirectory"/>/<see cref="StoreMutator.AddFile"/> preserving flags, sizes, link
/// counts, reparse tags and FRNs. Totals stay exact at every step.
/// </summary>
/// <remarks>Used for directories moved in from outside the store, new directories that already have content,
/// and the overflow "hot set". The default engine is Core's <see cref="ReferenceWalker"/>; the integration passes
/// the directory engine so allocated sizes match the main scan.</remarks>
public sealed class SubtreeRescanner
{
    private const NodeFlags DirCompareMask = NodeFlags.Inaccessible | NodeFlags.Partial | NodeFlags.Reparse | NodeFlags.MountPoint;

    private readonly Func<ScanRequest, IScanEngine> _engineFactory;
    private readonly ScanOptions _options;
    private long _scans;

    public SubtreeRescanner(Func<ScanRequest, IScanEngine>? engineFactory = null, ScanOptions? options = null)
    {
        _engineFactory = engineFactory ?? DefaultEngine;
        _options = options ?? new ScanOptions();
    }

    public static IScanEngine DefaultEngine(ScanRequest request) => new ReferenceWalker();

    /// <summary>Number of completed scans.</summary>
    public long ScanCount => Interlocked.Read(ref _scans);

    /// <summary>Scans <paramref name="fullPath"/> into a new temporary store (caller disposes). Null if it cannot be scanned.</summary>
    public NodeStore? Scan(string fullPath, VolumeInfo? volume, CancellationToken ct, out string? error) =>
        Scan(fullPath, volume, 0, ct, out error, out _);

    /// <summary>
    /// Scans <paramref name="fullPath"/> into a new temporary store (caller disposes). Null if it cannot be scanned, and
    /// null when the scan stopped early (<paramref name="incomplete"/>): a partial result is never returned, because a
    /// merge would remove everything the scan did not reach.
    /// </summary>
    /// <param name="nodeCapacity">Node capacity of the temporary store (<see cref="ScanRequest.NodeCapacityHint"/>; 0 = the
    /// engine's default). A scan that runs out of it or out of memory is retried once with
    /// <see cref="NodeStore.DefaultNodeCapacity"/>.</param>
    /// <param name="incomplete">The scan stopped early (out of memory or capacity) also on the retry, and was not
    /// cancelled: the subtree could not be rescanned at all.</param>
    public NodeStore? Scan(string fullPath, VolumeInfo? volume, uint nodeCapacity, CancellationToken ct, out string? error, out bool incomplete)
    {
        error = null;
        incomplete = false;
        VolumeInfo vol;
        try { vol = volume ?? VolumeInspector.Inspect(fullPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = ex.Message;
            return null;
        }
        NodeStore? temp = ScanOnce(fullPath, vol, nodeCapacity, ct, out error, out bool stoppedEarly);
        if (stoppedEarly && !ct.IsCancellationRequested && nodeCapacity != NodeStore.DefaultNodeCapacity)
            temp = ScanOnce(fullPath, vol, NodeStore.DefaultNodeCapacity, ct, out error, out stoppedEarly);
        incomplete = stoppedEarly && !ct.IsCancellationRequested;
        return temp;
    }

    private NodeStore? ScanOnce(string fullPath, VolumeInfo vol, uint nodeCapacity, CancellationToken ct, out string? error, out bool stoppedEarly)
    {
        error = null;
        stoppedEarly = false;
        var request = new ScanRequest { RootPath = fullPath, Options = _options, Engine = ScanEngineKind.Auto, NodeCapacityHint = nodeCapacity };
        IScanEngine engine = _engineFactory(request);
        if (!engine.CanScan(request, vol, out string? reason))
        {
            error = reason ?? "cannot scan";
            return null;
        }
        var session = new ScanSession(request, vol);
        try
        {
            engine.RunAsync(session, ct).GetAwaiter().GetResult();
        }
        catch (OutOfMemoryException ex)
        {
            // InsufficientMemoryException too: the temporary store's capacity was exceeded or a commit failed. Disposing
            // the store releases what it committed; the rescan thread carries on.
            session.Store?.Dispose();
            error = "Out of memory: " + ex.Message;
            stoppedEarly = true;
            return null;
        }
        catch (Exception ex)
        {
            session.Store?.Dispose();
            error = ex.Message;
            return null;
        }
        if (!string.IsNullOrEmpty(session.Notice))
        {
            // An engine that returns normally reports a scan that stopped early only through the notice (the directory
            // engine: "Out of memory: the scan stopped early (partial results)."; the unscanned folders are empty).
            session.Store?.Dispose();
            error = session.Notice;
            stoppedEarly = true;
            return null;
        }
        Interlocked.Increment(ref _scans);
        return session.Store;
    }

    /// <summary>
    /// Merges <paramref name="temp"/> (scanned at the path of <paramref name="targetNode"/>) into the live store.
    /// <paramref name="ct"/> is observed between complete edits (each directory, every child, every copied node): a
    /// cancelled merge stops there and returns false, leaving a consistent store whose subtree is only partly merged.
    /// Synthetic nodes of the live store (the MFT engine's [NTFS metadata] / [Orphans] folders, which no scan of the disk
    /// lists) are never matched, removed or descended into.
    /// </summary>
    /// <param name="requery">Non-null when <paramref name="temp"/> was built with other size rules than the live store (a
    /// directory-engine rescan of an MFT store, whose allocated sizes include ADS and WOF streams): a file whose size,
    /// last-write time and attributes are unchanged keeps its live values, and every changed or copied file with a FileId
    /// is added to the list, for the caller to re-query by FileId through its metadata source.</param>
    internal static bool Merge(StoreEditor ed, uint targetNode, NodeStore temp, CancellationToken ct = default,
        List<(uint Node, ulong FileId)>? requery = null)
    {
        var s = ed.S;
        if (!s.IsLive(targetNode) || !s.IsDir(targetNode) || temp.NodeCount == 0) return true;
        if (ct.IsCancellationRequested) return false;
        Dictionary<uint, ulong>? tempFrn = s.Frn != null && temp.Frn != null ? BuildReverseFrn(temp) : null;

        ed.ClearDirectoryError(targetNode);
        var stack = new Stack<(uint Temp, uint Live)>();
        stack.Push((NodeStore.RootNode, targetNode));
        while (stack.Count > 0)
        {
            if (ct.IsCancellationRequested) return false;
            var (tn, gn) = stack.Pop();
            if (!s.IsLive(gn)) continue;
            uint tTag = temp.ReparseTags.TryGetValue(tn, out uint tt) ? tt : 0;
            ed.UpdateDirectory(gn, temp.Attr[tn], temp.MTime[tn], temp.GetFlags(tn), tTag);
            if (tempFrn != null && tn == NodeStore.RootNode && temp.Dirs.Frn[0] != 0) ed.EnsureFrnMapped(temp.Dirs.Frn[0], gn);

            // Snapshot the live children (the merge mutates the child block).
            var live = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            foreach (uint c in s.GetChildrenOfNode(gn))
                if (s.IsLive(c) && !s.GetFlags(c).Has(NodeFlags.Synthetic)) live.TryAdd(s.GetNameString(c), c);

            uint gDir = s.DirIdOf[gn];
            var lookup = live.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (uint tc in temp.GetChildrenOfNode(tn))
            {
                if (ct.IsCancellationRequested) return false;
                ed.Scope.Tick(); // unchanged entries do not mutate: keep the slice short anyway
                if (!temp.IsLive(tc)) continue;
                ReadOnlySpan<char> name = temp.GetName(tc);
                if (lookup.Remove(name, out _, out uint ec))
                {
                    bool tDir = temp.IsDir(tc), lDir = s.IsDir(ec);
                    if (tDir && lDir && (temp.GetFlags(tc) & DirCompareMask) == (s.GetFlags(ec) & DirCompareMask))
                    {
                        ed.Rename(ec, name);
                        ulong dfrn = temp.Dirs.Frn[temp.DirIdOf[tc]];
                        if (tempFrn != null && dfrn != 0) ed.EnsureFrnMapped(dfrn, ec);
                        stack.Push((tc, ec));
                        continue;
                    }
                    if (!tDir && !lDir)
                    {
                        ed.Rename(ec, name);
                        var m = MetaOf(temp, tc, tempFrn);
                        if (requery == null || s.Size[ec] != m.Size || s.MTime[ec] != m.MTime || s.Attr[ec] != m.Attributes)
                        {
                            ed.UpdateFileAllLinks(ec, m); // the rescanned link may not be the counted one
                            if (requery != null && m.FileId != 0) requery.Add((ec, m.FileId));
                        }
                        if (m.FileId != 0) ed.EnsureFrnMapped(m.FileId, ec, m.LinkCount);
                        continue;
                    }
                    ed.Remove(ec);
                }
                if (!CopySubtree(ed, temp, tc, gDir, tempFrn, ct, requery)) return false;
            }
            foreach (uint gone in live.Values)
            {
                if (ct.IsCancellationRequested) return false;
                ed.Remove(gone);
            }
        }
        return true;
    }

    private static bool CopySubtree(StoreEditor ed, NodeStore temp, uint tempNode, uint liveParentDir, Dictionary<uint, ulong>? tempFrn,
        CancellationToken ct, List<(uint Node, ulong FileId)>? requery)
    {
        var s = ed.S;
        var stack = new Stack<(uint Temp, uint LiveDir)>();
        stack.Push((tempNode, liveParentDir));
        while (stack.Count > 0)
        {
            if (ct.IsCancellationRequested) return false;
            var (t, pd) = stack.Pop();
            if (!temp.IsLive(t) || !s.IsLive(s.Dirs.Node[pd])) continue;
            ReadOnlySpan<char> name = temp.GetName(t);
            if (!temp.IsDir(t))
            {
                var m = MetaOf(temp, t, tempFrn);
                uint added = ed.AddFile(pd, name, m);
                if (requery != null && m.FileId != 0) requery.Add((added, m.FileId));
                continue;
            }
            uint td = temp.DirIdOf[t];
            ulong frn = td == NodeStore.None ? 0 : temp.Dirs.Frn[td];
            uint tag = temp.ReparseTags.TryGetValue(t, out uint tg) ? tg : 0;
            uint nd = ed.AddDirectory(pd, name, temp.Attr[t], temp.MTime[t], temp.GetFlags(t), frn, tag);
            if (temp.MountTargets.TryGetValue(t, out string? target)) s.MountTargets[nd] = target;
            uint nDir = s.DirIdOf[nd];
            foreach (uint c in temp.GetChildrenOfNode(t)) stack.Push((c, nDir));
        }
        return true;
    }

    private static FileMetadata MetaOf(NodeStore temp, uint t, Dictionary<uint, ulong>? tempFrn)
    {
        NodeFlags f = temp.GetFlags(t);
        return new FileMetadata
        {
            Status = MetadataStatus.Ok,
            IsDirectory = false,
            Attributes = temp.Attr[t],
            ReparseTag = temp.ReparseTags.TryGetValue(t, out uint tag) ? tag : 0,
            Size = temp.Size[t],
            Alloc = temp.Alloc[t],
            MTime = temp.MTime[t],
            LinkCount = temp.LinkCount[t] == 0 ? (ushort)1 : temp.LinkCount[t],
            FileId = tempFrn != null && tempFrn.TryGetValue(t, out ulong id) ? id : 0,
            Flags = f & MetadataFlags.DerivedMask,
        };
    }

    /// <summary>Temp node → FRN (record | seq &lt;&lt; 48) from the temporary store's FRN map (files and directories).</summary>
    private static Dictionary<uint, ulong> BuildReverseFrn(NodeStore temp)
    {
        var map = temp.Frn!;
        var result = new Dictionary<uint, ulong>();
        uint n = Math.Min(map.NodePlusOne.CommittedCount, map.Seq.CommittedCount);
        for (uint rec = 0; rec < n; rec++)
        {
            uint v = map.NodePlusOne[rec];
            if (v == 0) continue;
            result.TryAdd(v - 1, rec | ((ulong)map.Seq[rec] << 48));
        }
        // Hard-link secondaries share the owner's FRN.
        foreach (var group in temp.HardLinks.Snapshot())
        {
            uint rec = (uint)group.Key;
            if (rec >= n) continue;
            ulong frn = rec | ((ulong)map.Seq[rec] << 48);
            foreach (uint node in group.Value) result.TryAdd(node, frn);
        }
        return result;
    }
}
