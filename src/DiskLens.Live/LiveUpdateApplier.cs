using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Live.Apply;
using DiskLens.Live.Metadata;
using DiskLens.Live.Notify;
using DiskLens.Live.Usn;

namespace DiskLens.Live;

/// <summary>
/// Applies coalesced change batches to a finalized <see cref="NodeStore"/>.
/// </summary>
/// <remarks>
/// <para>Each batch runs in phases: (A) without the lock — decide what is relevant and re-query current values
/// through <see cref="IFileMetadataSource"/> (I/O never happens under the lock in the common case); (B) under
/// <see cref="NodeStore.Lock"/> in write mode, in slices of at most <see cref="LiveOptions.MaxOpsPerLock"/>
/// mutations / <see cref="LiveOptions.LockBudget"/> (each slice bumps <see cref="NodeStore.Version"/> once);
/// (C) subtree rescans into temporary stores without the lock, grafted in under the lock; then an occasional
/// <see cref="StoreMutator.CompactIfNeeded"/> and one <see cref="BatchApplied"/>.</para>
/// <para>Applying is idempotent: a change is reconciled against the current on-disk state, so replaying events
/// that the scan already saw is harmless.</para>
/// <para>Single-threaded: call every method from the same (watcher) thread. That thread is the store's only
/// writer after finalize, so it reads the store without the lock.</para>
/// </remarks>
public sealed partial class LiveUpdateApplier
{
    private readonly NodeStore _s;
    private readonly IFileMetadataSource _meta;
    private readonly SubtreeRescanner _rescanner;
    private readonly LiveOptions _opt;
    private readonly WriteScope _scope;
    private readonly StoreEditor _ed;
    private readonly bool _followReparse;
    /// <summary>The store holds MFT-engine sizes (allocated sizes include ADS and WOF streams; see <see cref="ForeignSizes"/>).</summary>
    private readonly bool _mftSizes;
    private int _batchesSinceCompact;

    public LiveUpdateApplier(NodeStore store, IFileMetadataSource metadata, SubtreeRescanner? rescanner = null,
        LiveOptions? options = null, LiveCounters? counters = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(metadata);
        _s = store;
        _meta = metadata;
        _rescanner = rescanner ?? new SubtreeRescanner();
        _opt = options ?? new LiveOptions();
        Counters = counters ?? new LiveCounters();
        _scope = new WriteScope(store, Counters, _opt);
        _ed = new StoreEditor(store, _scope) { ProbeOwner = ProbeOwnerLocation };
        // The reference walker never descends reparse directories; the real engines descend non-surrogates (cloud roots).
        _followReparse = !string.Equals(store.EngineName, "Reference", StringComparison.Ordinal);
        _mftSizes = string.Equals(store.EngineName, MftEngineName, StringComparison.Ordinal) && store.Frn != null;
    }

    /// <summary><see cref="NodeStore.EngineName"/> of stores built by the MFT engine.</summary>
    private const string MftEngineName = "MFT";

    public NodeStore Store => _s;
    public IFileMetadataSource Metadata => _meta;
    public LiveCounters Counters { get; }


    /// <summary>
    /// Cancels subtree rescans (device removal / dispose): no rescan starts once it is set, a running scan is asked to
    /// stop, and a graft that is in progress stops between two complete edits (the store stays consistent).
    /// </summary>
    public CancellationToken Cancellation { get; set; }

    /// <summary>Store-relative directories whose rescan cancellation skipped or cut short (see <see cref="TakeInterruptedRescans"/>).</summary>
    private readonly List<string> _interrupted = new();

    /// <summary>Full-path answers of the current batch, reused by owner-location probes (null between batches).</summary>
    private Dictionary<string, FileMetadata>? _probe;

    /// <summary>
    /// Returns and forgets the store-relative directories whose rescan <see cref="Cancellation"/> skipped or cut short
    /// (their subtree may be partly merged). The directory watcher rescans them once its handles are open again.
    /// </summary>
    internal List<string> TakeInterruptedRescans()
    {
        var list = new List<string>(_interrupted);
        _interrupted.Clear();
        return list;
    }

    /// <summary>Resolves a store-relative path ("" = root) on the applying thread.</summary>
    internal uint ResolveRelative(string relative) => _ed.ResolveRelative(relative);

    /// <summary>
    /// The store root no longer exists at <see cref="NodeStore.RootPath"/> (it or an ancestor was renamed, moved or
    /// deleted). Every path-based answer would then be "not found" and reconciling would delete live nodes, so no
    /// further batch is applied; the watcher marks the store stale.
    /// </summary>
    public bool RootLost { get; private set; }

    /// <summary>
    /// Set (never cleared) when a subtree rescan stopped early, out of memory or out of temporary-store capacity, also on
    /// the retry with the largest capacity: the store stays consistent but misses what that rescan should have corrected
    /// (a partial result is never merged). The watcher marks the store <see cref="LiveState.Stale"/>.
    /// </summary>
    public string? StaleReason { get; private set; }

    /// <summary>Checked once per batch, only when a path query said "not found".</summary>
    private bool CheckRootLost()
    {
        Counters.AddQuery();
        if (_meta.TryQuery(_s.RootPath, out _) == MetadataStatus.NotFound) RootLost = true;
        return RootLost;
    }

    /// <summary>(store version after the batch, affected DirIds). Raised on the applying thread.</summary>
    public event Action<long, IReadOnlyCollection<uint>>? BatchApplied;

    // =============================================================================================
    // USN
    // =============================================================================================

    private sealed class UsnContext(UsnChangeBatch batch, ISet<ulong>? openHot)
    {
        public readonly UsnChangeBatch Batch = batch;
        public readonly ISet<ulong>? OpenHot = openHot;
        public readonly Dictionary<ulong, FileMetadata> Meta = new();
        public readonly Dictionary<ulong, bool> Relevant = new();
        public readonly HashSet<ulong> Applied = new();
        public readonly List<uint> Rescans = new();
        /// <summary>Path queries (link locations, unmapped old locations), keyed by full path, mostly issued in phase A.</summary>
        public readonly Dictionary<string, FileMetadata> PathMeta = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Applies a USN batch (requires <see cref="NodeStore.Frn"/>). <paramref name="openHot"/> is the watcher's set
    /// of FRNs whose last record lacked CLOSE; it is maintained here and polled by <see cref="PollOpenHot"/>.
    /// Returns false when <see cref="Cancellation"/> interrupted the batch (e.g. subtree rescans were skipped):
    /// the caller must not advance its journal position past it, so the batch is replayed (idempotently) later.
    /// </summary>
    public bool Apply(UsnChangeBatch batch, ISet<ulong>? openHot = null)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (RootLost) return false;
        if (batch.IsEmpty) return true;
        if (_s.Frn == null) throw new InvalidOperationException("USN live updates need a store with an FRN map.");
        Counters.AddEvents(batch.RecordCount);
        var ctx = new UsnContext(batch, openHot);
        _ed.PrepareLinkIndex(); // one-time O(hard-link groups) build, outside the lock
        _probe = ctx.PathMeta;
        try
        {
            return ApplyUsn(ctx);
        }
        finally
        {
            _probe = null;
        }
    }

    private bool ApplyUsn(UsnContext ctx)
    {
        var batch = ctx.Batch;

        // Phase A: relevance + re-queries, no lock.
        foreach (var c in batch.Changes)
        {
            if (c.IsDeleted)
            {
                // A node without an FRN mapping (content grafted by a reference rescan, path-based scan entries)
                // can only be found by (parent, name); the disk confirms that the name is gone.
                if (!HasMappedNode(c)) PrequeryLocation(ctx, c.ParentFrn, c.Name, requireChild: true);
                continue;
            }
            if (!IsRelevant(ctx, c)) continue;
            uint node = _ed.LookupFrn(c.Frn, out bool stale);
            bool exists = node != NodeStore.None && !stale;
            bool hasMeta = false;
            FileMetadata m = default;
            if (!exists || (c.Reasons & UsnReason.ValueMask) != 0 || c.LinkEvents != null)
            {
                m = QueryFrn(c.Frn, c.Attributes, exists ? node : NodeStore.None, c.ParentFrn, c.Name);
                ctx.Meta[c.Frn] = m;
                hasMeta = true;
            }
            if (IsMultiLinkChange(c, exists ? node : NodeStore.None, hasMeta, m))
            {
                foreach (var (p, n) in LinkLocations(c))
                    if (!IsRenameEndpoint(c, p, n)) PrequeryLocation(ctx, p, n, requireChild: false);
            }
            else if (!exists && c.Renames != null)
            {
                foreach (var st in c.Renames)
                    if (st.HasOld) PrequeryLocation(ctx, st.OldParentFrn, st.OldName, requireChild: true);
            }
        }

        // Path answers are only trustworthy while the root is where the store says (FRN answers always are).
        ulong rootFrn = _s.Dirs.Frn[NodeStore.RootDir];
        bool rootMoved = rootFrn != 0 && batch.TryGet(rootFrn, out var rc) && (rc.WasRenamed || rc.IsDeleted);
        if ((rootMoved || AnyNotFound(ctx.PathMeta.Values)) && CheckRootLost()) return false;

        // Phase B: mutations in sliced write locks.
        _scope.Enter();
        try
        {
            foreach (var c in batch.Changes)
            {
                ApplyChange(ctx, c, 0);
                _scope.Tick();
            }
        }
        finally
        {
            _scope.Exit();
        }

        bool complete = RunRescans(ctx.Rescans);
        Finish();
        return complete && !Cancellation.IsCancellationRequested;
    }

    /// <summary>Re-queries the open-hot files (no CLOSE yet, so NTFS emits no further records while they grow).</summary>
    public void PollOpenHot(ISet<ulong> openHot)
    {
        ArgumentNullException.ThrowIfNull(openHot);
        if (openHot.Count == 0) return;
        var updates = new List<(ulong Frn, FileMetadata Meta)>();
        foreach (ulong frn in openHot.ToArray())
        {
            uint node = _ed.LookupFrnExact(frn);
            if (node == NodeStore.None || _s.IsDir(node))
            {
                openHot.Remove(frn);
                continue;
            }
            var m = QueryFrn(frn, _s.Attr[node], node, 0, "");
            if (m.Status == MetadataStatus.NotFound) openHot.Remove(frn);
            else if (m.Status == MetadataStatus.Ok) updates.Add((frn, m));
        }
        if (updates.Count == 0) return;
        _scope.Enter();
        try
        {
            foreach (var (frn, m) in updates)
                foreach (uint link in _ed.AllLinks(frn)) _ed.UpdateFile(link, m);
        }
        finally
        {
            _scope.Exit();
        }
        Finish();
    }

    /// <summary>
    /// Makes sure every directory's FRN (DirTable.Frn) resolves through the FRN map and that the root has one.
    /// Call once at attach time, before the first USN batch.
    /// </summary>
    public void RegisterDirectoryFrns()
    {
        var map = _s.Frn;
        if (map == null) return;
        uint n = _s.Dirs.ReadableCount;
        for (uint d = 0; d < n; d++)
        {
            ulong frn = _s.Dirs.Frn[d];
            if (frn == 0) continue;
            uint node = _s.Dirs.Node[d];
            if (!_s.IsLive(node)) continue;
            if (map.Get(frn) != node) map.Set(frn, node);
        }
        if (_s.Dirs.Frn[NodeStore.RootDir] == 0 &&
            _meta.TryQuery(_s.RootPath, out var m) == MetadataStatus.Ok && m.FileId != 0)
        {
            _s.Dirs.Frn[NodeStore.RootDir] = m.FileId;
            map.Set(m.FileId, NodeStore.RootNode);
        }
    }

    private bool IsRelevant(UsnContext ctx, UsnFileChange c)
    {
        if (ctx.Relevant.TryGetValue(c.Frn, out bool r)) return r;
        r = ComputeRelevant(ctx, c);
        ctx.Relevant[c.Frn] = r;
        return r;
    }

    private bool ComputeRelevant(UsnContext ctx, UsnFileChange c)
    {
        if (_ed.LookupFrn(c.Frn, out _) != NodeStore.None) return true;
        if (ParentChainInStore(ctx, c.ParentFrn, c)) return true;
        if (c.LinkEvents != null)
            foreach (var ev in c.LinkEvents)
                if (_ed.LookupDirFrn(ev.ParentFrn) != NodeStore.None) return true;
        if (c.Renames != null)
            foreach (var st in c.Renames)
                if (st.HasOld && _ed.LookupDirFrn(st.OldParentFrn) != NodeStore.None) return true;
        return false;
    }

    /// <summary>True if <paramref name="parentFrn"/> is a store directory, or one created/moved in by this batch.</summary>
    private bool ParentChainInStore(UsnContext ctx, ulong parentFrn, UsnFileChange self)
    {
        ulong p = parentFrn;
        for (int i = 0; i < 256; i++)
        {
            if (_ed.LookupDirFrn(p) != NodeStore.None) return true;
            if (!ctx.Batch.TryGet(p, out var pc) || pc.IsDeleted || ReferenceEquals(pc, self)) return false;
            if (ctx.Relevant.TryGetValue(p, out bool known)) return known;
            p = pc.ParentFrn;
        }
        return false;
    }

    private void ApplyChange(UsnContext ctx, UsnFileChange c, int depth)
    {
        if (!ctx.Applied.Add(c.Frn)) return;
        if (c.IsDeleted)
        {
            DeleteFrn(ctx, c, depth);
            ctx.OpenHot?.Remove(c.Frn);
            return;
        }
        if (!IsRelevant(ctx, c)) return;

        uint node = _ed.LookupFrn(c.Frn, out bool stale);
        if (stale)
        {
            _ed.Remove(node); // the MFT record was reused: the old file is gone
            node = NodeStore.None;
        }
        bool hasMeta = ctx.Meta.TryGetValue(c.Frn, out var m);
        if (!hasMeta && node == NodeStore.None)
        {
            m = QueryFrn(c.Frn, c.Attributes, NodeStore.None, c.ParentFrn, c.Name); // rare: I/O under the lock
            ctx.Meta[c.Frn] = m;
            hasMeta = true;
        }

        if (IsMultiLinkChange(c, node, hasMeta, m))
        {
            // Not re-queried (no value changed, e.g. a pure rename): "unknown", never default (whose Status is Ok and
            // whose values are all zero).
            ApplyMultiLink(ctx, c, hasMeta ? m : new FileMetadata { Status = MetadataStatus.Error }, depth);
            var links = _ed.AllLinks(c.Frn);
            UpdateHot(ctx, c, links.Count > 0 ? links[0] : NodeStore.None, false);
            return;
        }

        // A renamed node without an FRN mapping is still at its old location: adopt it (keeps the NodeId and,
        // for a directory, its subtree) instead of adding a duplicate at the new location.
        if (node == NodeStore.None && c.Renames != null) node = AdoptUnmapped(ctx, c, hasMeta ? m : default, depth);

        uint parent = ResolveDirFrn(ctx, c.ParentFrn, depth);
        if (node != NodeStore.None)
        {
            if (c.WasRenamed)
            {
                if (parent == NodeStore.None)
                {
                    _ed.Remove(node); // moved out of the store's root
                    ctx.OpenHot?.Remove(c.Frn);
                    return;
                }
                MoveAndRename(node, parent, c.Name);
            }
            if (hasMeta && m.Status == MetadataStatus.Ok && _s.IsLive(node))
            {
                if (_s.IsDir(node))
                {
                    if (m.IsDirectory) _ed.UpdateDirectory(node, m.Attributes, m.MTime, m.Flags, m.ReparseTag);
                }
                else if (!m.IsDirectory) _ed.UpdateFile(node, m);
            }
            UpdateHot(ctx, c, node, false);
            return;
        }

        // Not in the store: created, moved in from outside, or missed by the scan.
        if (parent == NodeStore.None || !hasMeta || m.Status == MetadataStatus.NotFound) return;
        bool retry = false;
        if (m.Status != MetadataStatus.Ok)
        {
            m = FallbackMeta(c);
            retry = true;
        }
        uint added = UpsertChild(parent, c.Name, m, c.Frn, out bool existed);
        if (added == NodeStore.None) return;
        // A new directory starts empty (its children have their own records); one that appeared without
        // FILE_CREATE was moved in from outside the root (or missed) and needs its content scanned.
        if (m.IsDirectory && !existed && !c.WasCreated && ShouldDescend(m)) ctx.Rescans.Add(added);
        UpdateHot(ctx, c, added, retry);
    }

    private void ApplyMultiLink(UsnContext ctx, UsnFileChange c, FileMetadata m, int depth)
    {
        bool ok = m.Status == MetadataStatus.Ok;
        if (c.Renames != null)
        {
            foreach (var step in c.Renames)
            {
                uint np = ResolveDirFrn(ctx, step.NewParentFrn, depth);
                uint link = step.HasOld ? FindLink(step.OldParentFrn, step.OldName) : NodeStore.None;
                if (link == NodeStore.None && !step.HasOld)
                {
                    var all = _ed.AllLinks(c.Frn);
                    if (all.Count == 1) link = all[0];
                }
                if (link == NodeStore.None)
                {
                    if (np != NodeStore.None && ok) UpsertChild(np, step.NewName, m, c.Frn, out _);
                    continue;
                }
                if (np == NodeStore.None) _ed.Remove(link);
                else MoveAndRename(link, np, step.NewName);
            }
        }

        // Every location this FRN's records named in the batch (HARD_LINK_CHANGE links, first and latest record):
        // the disk says whether that link exists now. Covers links added or removed, a "move" by link + unlink
        // (no RENAME records) and a file created and linked within one batch. Paths were queried in phase A.
        bool latestGone = false;
        foreach (var (parentFrn, name) in LinkLocations(c))
        {
            if (IsRenameEndpoint(c, parentFrn, name)) continue; // the rename steps above already placed that link
            uint pn = ResolveDirFrn(ctx, parentFrn, depth);
            if (pn == NodeStore.None) continue;
            var lm = QueryPath(ctx, pn, name, depth);
            if (!_s.IsLive(pn)) continue;
            uint link = FindChildFile(pn, name);
            bool exists = lm.Status == MetadataStatus.Ok && !lm.IsDirectory &&
                          (lm.FileId == 0 || (lm.FileId & FrnMap.RecordMask) == (c.Frn & FrnMap.RecordMask));
            if (exists && link == NodeStore.None && ok) UpsertChild(pn, name, m, c.Frn, out _);
            else if (lm.Status == MetadataStatus.NotFound && link != NodeStore.None) _ed.Remove(link);
            if (lm.Status == MetadataStatus.NotFound && parentFrn == c.ParentFrn &&
                string.Equals(name, c.Name, StringComparison.OrdinalIgnoreCase)) latestGone = true;
        }

        if (ok && !latestGone && _ed.AllLinks(c.Frn).Count == 0)
        {
            uint p = ResolveDirFrn(ctx, c.ParentFrn, depth);
            if (p != NodeStore.None) UpsertChild(p, c.Name, m, c.Frn, out _);
        }
        if (ok)
            foreach (uint link in _ed.AllLinks(c.Frn)) _ed.UpdateFile(link, m);
    }

    /// <summary>Hard-linked file (or a link change): resolved per link location instead of the single-node path.</summary>
    private bool IsMultiLinkChange(UsnFileChange c, uint node, bool hasMeta, in FileMetadata m)
    {
        if (node != NodeStore.None && _s.IsDir(node)) return false;
        bool metaOk = hasMeta && m.Status == MetadataStatus.Ok;
        if (metaOk ? m.IsDirectory : (node == NodeStore.None && c.IsDirectory)) return false;
        return c.LinkEvents != null ||
               (node != NodeStore.None && _ed.IsMultiLink(node, c.Frn)) ||
               (metaOk && m.LinkCount > 1);
    }

    /// <summary>
    /// Distinct (parent, name) locations to verify on disk: link events, then the first and latest record. Empty
    /// without link events — a data change to a hard-linked file does not change its set of links.
    /// </summary>
    private static List<(ulong Parent, string Name)> LinkLocations(UsnFileChange c)
    {
        var list = new List<(ulong Parent, string Name)>(4);
        if (c.LinkEvents == null) return list;
        foreach (var ev in c.LinkEvents) AddLocation(list, ev.ParentFrn, ev.Name);
        AddLocation(list, c.FirstParentFrn, c.FirstName);
        AddLocation(list, c.ParentFrn, c.Name);
        return list;
    }

    private static bool IsRenameEndpoint(UsnFileChange c, ulong parent, string name)
    {
        if (c.Renames == null) return false;
        foreach (var st in c.Renames)
        {
            if (st.NewParentFrn == parent && string.Equals(st.NewName, name, StringComparison.OrdinalIgnoreCase)) return true;
            if (st.HasOld && st.OldParentFrn == parent && string.Equals(st.OldName, name, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static void AddLocation(List<(ulong Parent, string Name)> list, ulong parent, string name)
    {
        if (name.Length == 0) return;
        foreach (var e in list)
            if (e.Parent == parent && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)) return;
        list.Add((parent, name));
    }

    private void DeleteFrn(UsnContext ctx, UsnFileChange c, int depth)
    {
        uint n = _ed.LookupFrnExact(c.Frn);
        if (n != NodeStore.None && _s.IsDir(n))
        {
            _ed.Remove(n);
            ClearFrnIfDead(c.Frn);
            return;
        }
        var links = _ed.AllLinks(c.Frn);
        if (links.Count > 0)
        {
            foreach (uint link in links) _ed.Remove(link);
            ClearFrnIfDead(c.Frn);
            return;
        }
        // Not mapped (grafted by a reference rescan, or a path-based scan entry without a file id): remove the node
        // at (parent, name) only when the disk confirms the name is gone — a different file may have taken it.
        uint pn = _ed.LookupDirFrn(c.ParentFrn);
        if (pn == NodeStore.None || c.Name.Length == 0 || _ed.FindChild(pn, c.Name) == NodeStore.None) return;
        if (QueryPath(ctx, pn, c.Name, depth).Status != MetadataStatus.NotFound || !_s.IsLive(pn)) return;
        uint cand = _ed.FindChild(pn, c.Name);
        if (cand != NodeStore.None && !IsMappedDir(cand)) _ed.Remove(cand);
    }

    /// <summary>A renamed FRN with no mapping: the unmapped node at a rename's old location, if the disk confirms it left.</summary>
    private uint AdoptUnmapped(UsnContext ctx, UsnFileChange c, in FileMetadata m, int depth)
    {
        bool isDir = m.Status == MetadataStatus.Ok ? m.IsDirectory : c.IsDirectory;
        foreach (var st in c.Renames!)
        {
            if (!st.HasOld) continue;
            uint pn = ResolveDirFrn(ctx, st.OldParentFrn, depth);
            if (pn == NodeStore.None || _ed.FindChild(pn, st.OldName) == NodeStore.None) continue;
            if (QueryPath(ctx, pn, st.OldName, depth).Status != MetadataStatus.NotFound || !_s.IsLive(pn)) continue;
            uint cand = _ed.FindChild(pn, st.OldName);
            if (cand == NodeStore.None || cand == NodeStore.RootNode || _s.IsDir(cand) != isDir || IsMappedDir(cand)) continue;
            if (isDir) _s.Dirs.Frn[_s.DirIdOf[cand]] = c.Frn;
            _ed.EnsureFrnMapped(c.Frn, cand);
            return cand;
        }
        return NodeStore.None;
    }

    /// <summary>A directory whose own FRN resolves to it (it belongs to that FRN, not to an unmapped change).</summary>
    private bool IsMappedDir(uint node)
    {
        if (!_s.IsDir(node)) return false;
        uint d = _s.DirIdOf[node];
        if (d == NodeStore.None) return false;
        ulong frn = _s.Dirs.Frn[d];
        return frn != 0 && _ed.LookupFrnExact(frn) == node;
    }

    /// <summary>Phase A: queries the disk for (parent, name) so phase B decides without I/O under the lock.</summary>
    private void PrequeryLocation(UsnContext ctx, ulong parentFrn, string name, bool requireChild)
    {
        if (name.Length == 0) return;
        uint pn = _ed.LookupDirFrn(parentFrn);
        if (pn == NodeStore.None) return;
        if (requireChild && _ed.FindChild(pn, name) == NodeStore.None) return;
        // A directory on the path that this batch renames or deletes has another path after phase B: phase B asks then.
        for (uint d = _s.DirIdOf[pn]; d != NodeStore.None; d = _s.Dirs.ParentDir[d])
        {
            ulong f = _s.Dirs.Frn[d];
            if (f != 0 && ctx.Batch.TryGet(f, out var pc) && (pc.WasRenamed || pc.IsDeleted)) return;
        }
        string path = Join(PathBuilder.GetFullPath(_s, pn), name);
        if (ctx.PathMeta.ContainsKey(path)) return;
        Counters.AddQuery();
        _meta.TryQuery(path, out var lm);
        ctx.PathMeta[path] = lm;
    }

    /// <summary>
    /// Disk state of <paramref name="name"/> in <paramref name="dirNode"/> as of now. Pending changes of this batch to
    /// the directory and its ancestors are applied first (a rename there changes the path).
    /// </summary>
    private FileMetadata QueryPath(UsnContext ctx, uint dirNode, string name, int depth)
    {
        SettleAncestors(ctx, dirNode, depth);
        if (!_s.IsLive(dirNode)) return new FileMetadata { Status = MetadataStatus.NotFound };
        string path = Join(PathBuilder.GetFullPath(_s, dirNode), name);
        if (!ctx.PathMeta.TryGetValue(path, out var lm))
        {
            Counters.AddQuery();
            _meta.TryQuery(path, out lm); // rare: I/O under the lock (path unknown in phase A)
            ctx.PathMeta[path] = lm;
        }
        return lm;
    }

    private void SettleAncestors(UsnContext ctx, uint dirNode, int depth)
    {
        if (depth >= 256) return;
        for (int guard = 0; guard < 256 && _s.IsLive(dirNode); guard++)
        {
            UsnFileChange? pending = null;
            for (uint d = _s.DirIdOf[dirNode]; d != NodeStore.None; d = _s.Dirs.ParentDir[d])
            {
                ulong f = _s.Dirs.Frn[d];
                if (f != 0 && !ctx.Applied.Contains(f) && ctx.Batch.TryGet(f, out var pc)) { pending = pc; break; }
            }
            if (pending == null) return;
            ApplyChange(ctx, pending, depth + 1);
        }
    }

    /// <summary>The record no longer names a live node: empty the FRN slot (other readers of the map never see a tombstone).</summary>
    private void ClearFrnIfDead(ulong frn)
    {
        var map = _s.Frn;
        if (map == null) return;
        uint cur = map.Get(frn);
        if (cur != NodeStore.None && (cur >= _s.NodeCount || !_s.IsLive(cur))) map.Clear(frn);
    }

    private static bool AnyNotFound(IEnumerable<FileMetadata> values)
    {
        foreach (var v in values)
            if (v.Status == MetadataStatus.NotFound) return true;
        return false;
    }

    private bool HasMappedNode(UsnFileChange c) =>
        _ed.LookupFrnExact(c.Frn) != NodeStore.None || _ed.AllLinks(c.Frn).Count > 0;

    private uint ResolveDirFrn(UsnContext ctx, ulong frn, int depth)
    {
        uint n = _ed.LookupDirFrn(frn);
        if (n != NodeStore.None) return n;
        if (depth < 256 && ctx.Batch.TryGet(frn, out var pc) && !ctx.Applied.Contains(frn))
        {
            ApplyChange(ctx, pc, depth + 1); // a parent created/moved in by this batch: apply it first
            n = _ed.LookupDirFrn(frn);
        }
        return n;
    }

    private uint FindLink(ulong parentFrn, string name)
    {
        uint pn = _ed.LookupDirFrn(parentFrn);
        return pn == NodeStore.None ? NodeStore.None : FindChildFile(pn, name);
    }

    private uint FindChildFile(uint dirNode, string name)
    {
        uint c = _ed.FindChild(dirNode, name);
        return c != NodeStore.None && !_s.IsDir(c) ? c : NodeStore.None;
    }

    private void UpdateHot(UsnContext ctx, UsnFileChange c, uint node, bool retry)
    {
        var hot = ctx.OpenHot;
        if (hot == null) return;
        if (node == NodeStore.None || !_s.IsLive(node) || _s.IsDir(node))
        {
            hot.Remove(c.Frn);
            return;
        }
        if (retry || (!c.IsClosed && (c.Reasons & UsnReason.DataMask) != 0))
        {
            if (hot.Count < _opt.MaxOpenHot) hot.Add(c.Frn);
        }
        else if (c.IsClosed) hot.Remove(c.Frn);
    }

    private FileMetadata QueryFrn(ulong frn, uint attributesHint, uint existingNode, ulong parentFrn, string name)
    {
        Counters.AddQuery();
        var st = _meta.TryQuery(frn, attributesHint, out var m);
        if (st == MetadataStatus.Skipped)
        {
            // Dehydrated placeholder: never opened; ask by path (metadata only).
            string? path = existingNode != NodeStore.None ? PathBuilder.GetFullPath(_s, existingNode) : ChildPath(parentFrn, name);
            if (path != null)
            {
                Counters.AddQuery();
                _meta.TryQuery(path, out m);
            }
            else m = new FileMetadata { Status = MetadataStatus.Error };
        }
        if (m.Status == MetadataStatus.Ok) m.FileId = frn;
        return m;
    }

    private string? ChildPath(ulong parentFrn, string name)
    {
        uint pn = _ed.LookupDirFrn(parentFrn);
        return pn == NodeStore.None ? null : Join(PathBuilder.GetFullPath(_s, pn), name);
    }

    private static FileMetadata FallbackMeta(UsnFileChange c) => new()
    {
        Status = MetadataStatus.Ok,
        IsDirectory = c.IsDirectory,
        Attributes = c.Attributes,
        LinkCount = 1,
        FileId = c.Frn,
        Flags = MetadataFlags.FromAttributes(c.Attributes, 0, c.IsDirectory),
    };

    // =============================================================================================
    // Directory notifications (path based)
    // =============================================================================================

    private sealed class PathContext
    {
        /// <summary>Disk answers keyed by store-relative path.</summary>
        public readonly Dictionary<string, FileMetadata> Meta = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>The same answers keyed by full path (owner-location probes).</summary>
        public readonly Dictionary<string, FileMetadata> Full = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<uint> Rescans = new();
        public readonly List<string> RescanParents = new();
    }

    /// <summary>
    /// Applies a directory-notification batch: renames first (in event order, so moved nodes keep their NodeId and
    /// subtree), then every path the batch touched is validated against the disk (exists? same kind? which FileId?),
    /// parents before children, and the store is corrected. New directories are rescanned (their content may predate
    /// the notification, e.g. moved in from outside the watched tree).
    /// </summary>
    /// <remarks>
    /// <para>Coalesced entries (<see cref="PathEntry.Cancelled"/>: born and removed within the batch, the old half of
    /// a rename chain) are validated too whenever the store has a node at that path: the store can be ahead of the
    /// events, because a subtree rescan started by an earlier batch reads the disk after that batch's events (it can
    /// graft a file whose creation and deletion both arrive in the next batch), and for replayed events the scan itself
    /// may have seen the file. Entries the store has no node for cost no I/O.</para>
    /// <para>A file whose FileId is owned by another live node at a different path while the disk reports a single
    /// link is a move (directory notifications report a move between directories as Removed + Added): when the disk
    /// confirms the old location is gone, that node is moved (it keeps its NodeId) instead of adding a second, uncounted
    /// link; when a new file has taken the old name, that node stays (it is the new file's) and the moved file gets a
    /// counted node of its own.</para>
    /// <para><paramref name="replay"/> = events captured before attach. Kept for compatibility: every entry is
    /// validated either way.</para>
    /// </remarks>
    /// <returns>False when <see cref="Cancellation"/> skipped or cut short a subtree rescan of this batch.</returns>
    public bool Apply(PathChangeBatch batch, bool replay = false)
    {
        ArgumentNullException.ThrowIfNull(batch);
        Counters.AddEvents(batch.EventCount);
        if (RootLost) return false;
        var renames = batch.Renames;
        var entries = batch.GetReconcileOrder(replay: true);
        if (renames.Count == 0 && entries.Count == 0) return true;
        var ctx = new PathContext();
        _ed.PrepareLinkIndex();
        _probe = ctx.Full;
        try
        {
            // Phase A: 8.3 expansion and metadata, no lock.
            var work = new List<(PathEntry Entry, string Path)>(entries.Count);
            foreach (var e in entries)
            {
                string path = ExpandShortName(e.Path);
                work.Add((e, path));
                // Nothing to correct for a coalesced entry the store has no node for (phase B asks again, under the
                // lock, if one of this batch's renames moves a node onto it).
                if (e.Cancelled && !InStore(e, path)) continue;
                if (!ctx.Meta.ContainsKey(path)) ctx.Meta[path] = QueryRelative(ctx, path);
                if (e.Cancelled) continue; // its parents are only needed to add it, and it is gone
                for (string p = ParentOf(path); p.Length > 0 && !ctx.Meta.ContainsKey(p) && _ed.ResolveRelative(p) == NodeStore.None; p = ParentOf(p))
                    ctx.Meta[p] = QueryRelative(ctx, p);
            }
            // The watch handle follows a renamed/moved root, but the store's paths do not: "not found" would then
            // remove every touched node. Stop instead (the watcher marks the store stale).
            if (AnyNotFound(ctx.Meta.Values) && CheckRootLost()) return false;
            // Only coalesced entries without a node and no rename: the store cannot change.
            if (renames.Count == 0 && ctx.Meta.Count == 0) return true;

            // Phase B.
            _scope.Enter();
            try
            {
                foreach (var r in renames)
                {
                    ApplyRename(r);
                    _scope.Tick();
                }
                foreach (var (e, path) in work)
                {
                    Reconcile(ctx, e, path);
                    _scope.Tick();
                }
            }
            finally
            {
                _scope.Exit();
            }

            foreach (string p in ctx.RescanParents)
            {
                uint n = _ed.ResolveRelative(p);
                if (n != NodeStore.None && _s.IsDir(n)) ctx.Rescans.Add(n);
            }
            bool complete = RunRescans(ctx.Rescans);
            Finish();
            return complete;
        }
        finally
        {
            _probe = null;
        }
    }

    /// <summary>The store has a node for the entry's path (or, for an 8.3 name, for its FileId).</summary>
    private bool InStore(PathEntry e, string path)
    {
        if (_ed.ResolveRelative(path) != NodeStore.None) return true;
        return e.FileId != 0 && LeafOf(path).Contains('~', StringComparison.Ordinal) && _ed.LookupFrnExact(e.FileId) != NodeStore.None;
    }

    /// <summary>
    /// Rescans directories given relative to the root (overflow hot set). Missing ones fall back to their nearest existing ancestor.
    /// Returns false when <see cref="Cancellation"/> skipped or cut short a rescan (see <see cref="TakeInterruptedRescans"/>).
    /// </summary>
    public bool RescanDirectories(IEnumerable<string> relativeDirs)
    {
        ArgumentNullException.ThrowIfNull(relativeDirs);
        if (RootLost) return false;
        _ed.PrepareLinkIndex();
        var nodes = new List<uint>();
        foreach (string rel in relativeDirs)
        {
            string r = rel.Trim('\\');
            while (true)
            {
                uint n = _ed.ResolveRelative(r);
                if (n != NodeStore.None && _s.IsDir(n) && System.IO.Directory.Exists(PathNormalizer.ToExtended(JoinRoot(r))))
                {
                    nodes.Add(n);
                    break;
                }
                if (r.Length == 0) break;
                r = ParentOf(r);
            }
        }
        var probe = new Dictionary<string, FileMetadata>(StringComparer.OrdinalIgnoreCase);
        _probe = probe;
        try
        {
            bool complete = RunRescans(nodes);
            Finish();
            return complete;
        }
        finally
        {
            _probe = null;
        }
    }

    private void ApplyRename(PathRename r)
    {
        uint n = _ed.ResolveRelative(r.OldPath);
        if (n == NodeStore.None || n == NodeStore.RootNode) return;
        uint pn = _ed.ResolveRelative(ParentOf(r.NewPath));
        if (pn == NodeStore.None || !_s.IsDir(pn)) return; // the reconcile pass removes/adds (or moves by FileId) instead
        if (PathBuilder.IsUnder(_s, pn, n)) return;
        MoveAndRename(n, pn, LeafOf(r.NewPath));
    }

    private void Reconcile(PathContext ctx, PathEntry e, string path)
    {
        string leaf = LeafOf(path);
        uint node = _ed.ResolveRelative(path);
        bool shortName = leaf.Contains('~', StringComparison.Ordinal);
        if (node == NodeStore.None && shortName && e.FileId != 0) node = _ed.LookupFrnExact(e.FileId);
        if (!ctx.Meta.TryGetValue(path, out var m))
        {
            // A coalesced entry skipped in phase A because the store had no node there. A rename of this batch may
            // have moved one onto it since: validate that one (rare: I/O under the lock).
            if (node == NodeStore.None || node == NodeStore.RootNode) return;
            m = QueryRelative(ctx, path);
            ctx.Meta[path] = m;
        }

        if (m.Status == MetadataStatus.NotFound)
        {
            if (node != NodeStore.None && node != NodeStore.RootNode) _ed.Remove(node);
            else if (node == NodeStore.None && shortName) ctx.RescanParents.Add(ParentOf(path)); // cannot map a removed 8.3 name
            return;
        }
        if (m.Status != MetadataStatus.Ok) return;

        if (node != NodeStore.None)
        {
            if (node == NodeStore.RootNode)
            {
                _ed.UpdateDirectory(node, m.Attributes, m.MTime, m.Flags, m.ReparseTag);
                return;
            }
            if (_s.IsDir(node) != m.IsDirectory)
            {
                _ed.Remove(node);
            }
            else
            {
                if (_s.GetName(node).Equals(leaf, StringComparison.OrdinalIgnoreCase)) _ed.Rename(node, leaf); // case-only rename
                if (m.IsDirectory) _ed.UpdateDirectory(node, m.Attributes, m.MTime, m.Flags, m.ReparseTag);
                else _ed.UpdateFileAllLinks(node, m); // the link written through may not be the counted one
                // A stale location of the same single-link file elsewhere is removed here (see AddFile / EnsureFrnMapped).
                if (m.FileId != 0) _ed.EnsureFrnMapped(m.FileId, node, m.IsDirectory ? (ushort)0 : m.LinkCount);
                return;
            }
        }

        uint pn = EnsureDirectory(ctx, ParentOf(path), 0);
        if (pn == NodeStore.None) return;
        if (!m.IsDirectory)
        {
            uint moved = FindStaleOwner(m);
            if (moved != NodeStore.None)
            {
                // The file moved here (a move between directories arrives as Removed + Added, possibly in either order
                // or with the old half coalesced away): keep its node and NodeId instead of adding a second link.
                MoveAndRename(moved, pn, leaf);
                _ed.UpdateFile(moved, m);
                return;
            }
        }
        uint added = UpsertChild(pn, leaf, m, m.FileId, out bool existed);
        if (added != NodeStore.None && m.IsDirectory && !existed && ShouldDescend(m)) ctx.Rescans.Add(added);
    }

    /// <summary>
    /// The live node the FRN map gives for <paramref name="m"/>'s FileId when that node is a stale location of the
    /// file: the disk reports a single link, the node is a single-link file too, and its own path no longer exists (or
    /// is a directory now), verified on disk. None otherwise: no FileId, a real hard link, the old location still has
    /// the file, or it holds another file now (moved away, then a new file took the name: that node is the new file's,
    /// and the moved file gets a node of its own).
    /// </summary>
    private uint FindStaleOwner(in FileMetadata m)
    {
        if (m.FileId == 0 || m.IsDirectory || _s.Frn == null) return NodeStore.None;
        uint owner = _ed.LookupFrnExact(m.FileId);
        if (owner == NodeStore.None || _s.IsDir(owner)) return NodeStore.None;
        return _ed.ClassifyOwner(owner, m.FileId, m.LinkCount) == OwnerLocation.Gone ? owner : NodeStore.None;
    }

    /// <summary>
    /// What the path of <paramref name="node"/> holds now compared with the file <paramref name="fileId"/>: nothing or a
    /// directory (<see cref="OwnerLocation.Gone"/>), a different file (<see cref="OwnerLocation.OtherFile"/>), or that
    /// file / unknown (access denied, errors, no FileId: <see cref="OwnerLocation.Holds"/>).
    /// </summary>
    private OwnerLocation ProbeOwnerLocation(uint node, ulong fileId)
    {
        if (!_s.IsLive(node)) return OwnerLocation.Holds;
        string full = PathBuilder.GetFullPath(_s, node);
        var cache = _probe;
        if (cache == null || !cache.TryGetValue(full, out var om))
        {
            Counters.AddQuery();
            _meta.TryQuery(full, out om); // rare: only for a FileId that two single-link nodes claim
            cache?.TryAdd(full, om);
        }
        if (om.Status == MetadataStatus.NotFound) return OwnerLocation.Gone;
        if (om.Status != MetadataStatus.Ok) return OwnerLocation.Holds;
        if (om.IsDirectory) return OwnerLocation.Gone;
        return om.FileId != 0 && (om.FileId & FrnMap.RecordMask) != (fileId & FrnMap.RecordMask)
            ? OwnerLocation.OtherFile
            : OwnerLocation.Holds;
    }

    private uint EnsureDirectory(PathContext ctx, string rel, int depth)
    {
        if (rel.Length == 0) return NodeStore.RootNode;
        uint n = _ed.ResolveRelative(rel);
        if (n != NodeStore.None) return _s.IsDir(n) ? n : NodeStore.None;
        if (depth > 256) return NodeStore.None;
        if (!ctx.Meta.TryGetValue(rel, out var m))
        {
            m = QueryRelative(ctx, rel); // rare: I/O under the lock
            ctx.Meta[rel] = m;
        }
        if (m.Status != MetadataStatus.Ok || !m.IsDirectory) return NodeStore.None;
        uint p = EnsureDirectory(ctx, ParentOf(rel), depth + 1);
        if (p == NodeStore.None) return NodeStore.None;
        uint added = UpsertChild(p, LeafOf(rel), m, m.FileId, out bool existed);
        if (added != NodeStore.None && !existed && ShouldDescend(m)) ctx.Rescans.Add(added);
        return added;
    }

    private FileMetadata QueryRelative(PathContext ctx, string rel)
    {
        Counters.AddQuery();
        string full = JoinRoot(rel);
        _meta.TryQuery(full, out var m);
        if (_mftSizes && m.Status == MetadataStatus.Ok && !m.IsDirectory && m.FileId != 0) m = RequeryByFileId(m);
        ctx.Full[full] = m;
        return m;
    }

    /// <summary>
    /// An MFT store watched by the directory watcher: the path answer has directory-engine sizes, so the file is re-read by
    /// its FileId (the metadata source of an MFT store decodes its record with the MFT engine's size rules, ADS and WOF
    /// streams included, as for the change journal). The path answer stays when that read fails.
    /// </summary>
    private FileMetadata RequeryByFileId(in FileMetadata byPath)
    {
        Counters.AddQuery();
        if (_meta.TryQuery(byPath.FileId, byPath.Attributes, out var byId) != MetadataStatus.Ok || byId.IsDirectory) return byPath;
        byId.FileId = byPath.FileId;
        return byId;
    }

    private unsafe string ExpandShortName(string rel)
    {
        if (!rel.Contains('~', StringComparison.Ordinal)) return rel;
        string full = PathNormalizer.ToExtended(JoinRoot(rel));
        char* buf = stackalloc char[1024];
        uint n = Kernel32.GetLongPathName(full, buf, 1024);
        if (n == 0 || n >= 1024) return rel;
        string longFull = PathNormalizer.StripExtendedPrefix(new string(buf, 0, (int)n));
        string root = _s.RootPath.TrimEnd('\\');
        if (!longFull.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return rel;
        return longFull[root.Length..].Trim('\\');
    }

    // =============================================================================================
    // shared
    // =============================================================================================

    /// <summary>Adds a child or, if one with the same name and kind exists, updates it in place (idempotent add).</summary>
    private uint UpsertChild(uint parentNode, string name, FileMetadata m, ulong frn, out bool existed)
    {
        existed = false;
        if (!_s.IsLive(parentNode) || !_s.IsDir(parentNode)) return NodeStore.None;
        uint pd = _s.DirIdOf[parentNode];
        if (frn != 0) m.FileId = frn;
        uint ex = _ed.FindChild(parentNode, name);
        if (ex != NodeStore.None)
        {
            if (_s.IsDir(ex) == m.IsDirectory)
            {
                existed = true;
                _ed.Rename(ex, name);
                if (m.IsDirectory) _ed.UpdateDirectory(ex, m.Attributes, m.MTime, m.Flags, m.ReparseTag);
                else _ed.UpdateFileAllLinks(ex, m);
                if (m.FileId != 0) _ed.EnsureFrnMapped(m.FileId, ex, m.IsDirectory ? (ushort)0 : m.LinkCount);
                return ex;
            }
            _ed.Remove(ex);
        }
        if (!m.IsDirectory) return _ed.AddFile(pd, name, m);
        NodeFlags flags = m.Flags & ~NodeFlags.IsDir;
        if (MetadataFlags.IsDehydrated(m.Attributes)) flags |= NodeFlags.Partial; // cloud folder listing not local: not descended
        return _ed.AddDirectory(pd, name, m.Attributes, m.MTime, flags, m.FileId, m.ReparseTag);
    }

    private void MoveAndRename(uint node, uint parentNode, string name)
    {
        uint pd = _s.DirIdOf[parentNode];
        uint clash = _ed.FindChild(parentNode, name);
        if (clash != NodeStore.None && clash != node) _ed.Remove(clash); // the target name was replaced
        if (_ed.ParentDirOf(node) != pd && !_ed.Move(node, pd)) return;
        _ed.Rename(node, name);
    }

    private bool ShouldDescend(in FileMetadata m)
    {
        if (MetadataFlags.IsDehydrated(m.Attributes)) return false;
        if ((m.Attributes & FileAttr.ReparsePoint) != 0)
        {
            if (!_followReparse) return false;
            if (m.ReparseTag == 0 || ReparseTag.IsNameSurrogate(m.ReparseTag)) return false;
        }
        return true;
    }

    /// <summary>Rescans the top-most of <paramref name="nodes"/>; false if cancellation skipped any.</summary>
    private bool RunRescans(List<uint> nodes)
    {
        if (nodes.Count == 0) return true;
        // Only the top-most directories: a rescan covers everything below it.
        var set = new HashSet<uint>(nodes);
        var top = new List<uint>(set.Count);
        foreach (uint n in set)
            if (_s.IsLive(n) && _s.IsDir(n) && !HasAncestorIn(n, set)) top.Add(n);
        // One token for the whole run: Reopen may install a new one while a scan cut short by the old one returns.
        var ct = Cancellation;
        bool complete = true;
        foreach (uint n in top)
        {
            if (!_s.IsLive(n)) continue;
            if (ct.IsCancellationRequested)
            {
                Interrupted(n);
                complete = false;
                continue;
            }
            string full = PathBuilder.GetFullPath(_s, n);
            NodeStore? temp = _rescanner.Scan(full, _s.Volume, RescanCapacity(_s, n), ct, out string? error, out bool incomplete);
            if (temp == null)
            {
                if (ct.IsCancellationRequested)
                {
                    Interrupted(n);
                    complete = false;
                }
                else if (incomplete)
                {
                    StaleReason ??= string.Concat("The rescan of ", full, " stopped early (", error, "); the store misses its changes.");
                    Counters.AddError(StaleReason);
                }
                else if (error != null) Counters.AddError(error);
                continue;
            }
            List<(uint Node, ulong FileId)>? requery = ForeignSizes(temp) ? new() : null;
            try
            {
                // A scan that finished (or ignored the request) after cancellation is never grafted: the caller may be
                // about to release the store.
                if (ct.IsCancellationRequested)
                {
                    Interrupted(n);
                    complete = false;
                    continue;
                }
                Counters.AddRescan();
                bool merged;
                _scope.Enter();
                try { merged = SubtreeRescanner.Merge(_ed, n, temp, ct, requery); }
                finally { _scope.Exit(); }
                if (!merged)
                {
                    Interrupted(n);
                    complete = false;
                }
            }
            finally
            {
                temp.Dispose();
            }
            if (requery is { Count: > 0 }) RequeryMerged(requery, ct);
        }
        return complete;
    }

    /// <summary>
    /// Node capacity of the temporary store for rescanning <paramref name="node"/>: its live subtree (and four nodes per
    /// directory: the directory table holds a quarter of the node capacity) plus 25 % and 64 K of headroom, rounded up to a
    /// power of two. A subtree that grew past it is rescanned again with the largest capacity (see
    /// <see cref="SubtreeRescanner.Scan(string, VolumeInfo?, uint, CancellationToken, out string?, out bool)"/>).
    /// </summary>
    internal static uint RescanCapacity(NodeStore s, uint node)
    {
        long dirs = s.GetDirCount(node) + 1;
        long want = Math.Max(s.GetFileCount(node) + dirs, dirs * 4);
        want += want / 4 + (1L << 16);
        return want >= NodeStore.DefaultNodeCapacity
            ? NodeStore.DefaultNodeCapacity
            : System.Numerics.BitOperations.RoundUpToPowerOf2((uint)want);
    }

    /// <summary>The rescan store's sizes follow other rules than the live store's: a directory-engine scan of an MFT store.</summary>
    private bool ForeignSizes(NodeStore temp) => _mftSizes && !string.Equals(temp.EngineName, MftEngineName, StringComparison.Ordinal);

    /// <summary>
    /// After a directory-engine rescan merged into an MFT store: the files it changed or copied are re-read by FileId (no
    /// lock held; the MFT store's metadata source applies the MFT engine's size rules), then updated.
    /// </summary>
    private void RequeryMerged(List<(uint Node, ulong FileId)> files, CancellationToken ct)
    {
        var answers = new List<(uint Node, FileMetadata Meta)>(files.Count);
        foreach (var (node, fileId) in files)
        {
            if (ct.IsCancellationRequested) return;
            if (!_s.IsLive(node) || _s.IsDir(node)) continue;
            var m = QueryFrn(fileId, _s.Attr[node], node, 0, "");
            if (m.Status == MetadataStatus.Ok && !m.IsDirectory) answers.Add((node, m));
        }
        if (answers.Count == 0) return;
        _scope.Enter();
        try
        {
            foreach (var (node, m) in answers)
            {
                if (ct.IsCancellationRequested) return;
                _ed.UpdateFileAllLinks(node, m);
                _scope.Tick();
            }
        }
        finally
        {
            _scope.Exit();
        }
    }

    private void Interrupted(uint node)
    {
        if (_s.IsLive(node)) _interrupted.Add(PathBuilder.GetRelativePath(_s, NodeStore.RootNode, node));
    }

    private bool HasAncestorIn(uint node, HashSet<uint> set)
    {
        for (uint p = _s.Parent[node]; p != NodeStore.None; p = p == NodeStore.RootNode ? NodeStore.None : _s.Parent[p])
            if (set.Contains(p)) return true;
        return false;
    }

    private void Finish()
    {
        // The resolver's per-directory name maps are keyed by the store version, so they are dead after any slice;
        // keeping them would retain a dictionary of every large directory ever touched for the life of the session.
        _ed.Resolver.InvalidateAll();
        if (_ed.Affected.Count == 0 && _ed.Ops == 0) return;
        if (++_batchesSinceCompact >= 16)
        {
            _batchesSinceCompact = 0;
            var pool = _s.Children;
            if (pool.Used > 0 && pool.Wasted >= pool.Used / 4)
            {
                // O(directories) under one write lock: done at most every 16 batches, only past 25% waste.
                bool compacted = false;
                _scope.Enter();
                try
                {
                    compacted = StoreMutator.CompactIfNeeded(_s);
                    if (compacted) _scope.MarkDirty();
                }
                finally
                {
                    _scope.Exit(compaction: compacted);
                }
            }
        }
        uint[] dirs = [.. _ed.Affected];
        _ed.Affected.Clear();
        Counters.AddOperations(_ed.Ops);
        _ed.Ops = 0;
        Counters.BatchDone();
        BatchApplied?.Invoke(_s.Version, dirs);
    }

    // ---- path text helpers ---------------------------------------------------------------------

    internal static string ParentOf(string rel)
    {
        int i = rel.LastIndexOf('\\');
        return i < 0 ? "" : rel[..i];
    }

    internal static string LeafOf(string rel)
    {
        int i = rel.LastIndexOf('\\');
        return i < 0 ? rel : rel[(i + 1)..];
    }

    internal static string Join(string dir, string name) =>
        dir.EndsWith('\\') ? dir + name : string.Concat(dir, "\\", name);

    private string JoinRoot(string rel) => rel.Length == 0 ? _s.RootPath : Join(_s.RootPath, rel);
}
