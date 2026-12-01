using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Live.Metadata;

namespace DiskLens.Live.Apply;

/// <summary>What the disk says about the path of a node that claims a FileId the disk now reports elsewhere.</summary>
internal enum OwnerLocation
{
    /// <summary>The path still holds that file (another hard link), or the answer is unknown: keep the owner as is.</summary>
    Holds = 0,
    /// <summary>The path no longer exists or is a directory now: the node is a stale location of the moved file.</summary>
    Gone = 1,
    /// <summary>The path holds a different file now (moved away, then a new file took the name): the node belongs to
    /// that file (its own event updates it); only the FileId mapping is out of date.</summary>
    OtherFile = 2,
}

/// <summary>
/// Store edits for live updates on top of <see cref="StoreMutator"/>: keeps the FRN map, the hard-link index,
/// reparse tags and the path resolver in sync, records affected directories and drives the write-lock slicing.
/// Every mutating method requires <see cref="Scope"/> to be held and is a complete, consistent edit.
/// Single-threaded: only the owning watcher thread mutates the store after finalize.
/// </summary>
internal sealed class StoreEditor
{
    private const NodeFlags DirKeepMask = NodeFlags.Reparse | NodeFlags.MountPoint | NodeFlags.Inaccessible |
        NodeFlags.Partial | NodeFlags.CloudPlaceholder | NodeFlags.Offline | NodeFlags.Compressed | NodeFlags.Sparse;

    private const NodeFlags DirDerivedMask = NodeFlags.Reparse | NodeFlags.Compressed | NodeFlags.Sparse |
        NodeFlags.CloudPlaceholder | NodeFlags.Offline;

    public readonly NodeStore S;
    public readonly PathResolver Resolver;
    public readonly WriteScope Scope;
    public readonly HashSet<uint> Affected = new();
    public int Ops;

    /// <summary>
    /// Disk probe (node, fileId) → what the node's path holds now (see <see cref="OwnerLocation"/>). Set by the applier;
    /// used when a FileId is claimed by a second single-link node (a move whose old location has not been reconciled
    /// yet, or whose old name a new file has taken).
    /// </summary>
    public Func<uint, ulong, OwnerLocation>? ProbeOwner;

    public StoreEditor(NodeStore store, WriteScope scope)
    {
        S = store;
        Scope = scope;
        Resolver = new PathResolver(store);
    }

    // ---- lookups (no lock needed on the writer thread) -----------------------------------------

    public uint ParentDirOf(uint node) => S.DirIdOf[S.Parent[node]];

    public uint DirOf(uint node) => S.DirIdOf[node];

    /// <summary>Live node mapped to <paramref name="frn"/>; <paramref name="staleSeq"/> = the record was reused.</summary>
    public uint LookupFrn(ulong frn, out bool staleSeq)
    {
        staleSeq = false;
        var map = S.Frn;
        if (map == null || frn == 0) return NodeStore.None;
        uint n = map.Get(frn);
        if (n == NodeStore.None || n >= S.NodeCount || !S.IsLive(n)) return NodeStore.None;
        ushort seq = map.Seq[FrnMap.RecordOf(frn)];
        ushort want = FrnMap.SeqOf(frn);
        if (seq != 0 && want != 0 && seq != want) staleSeq = true;
        return n;
    }

    /// <summary>Live node mapped to <paramref name="frn"/> with a matching sequence number, or None.</summary>
    public uint LookupFrnExact(ulong frn)
    {
        uint n = LookupFrn(frn, out bool stale);
        return stale ? NodeStore.None : n;
    }

    public uint LookupDirFrn(ulong frn)
    {
        uint n = LookupFrnExact(frn);
        return n != NodeStore.None && S.IsDir(n) ? n : NodeStore.None;
    }

    /// <summary>Live link nodes of the file <paramref name="frn"/> (FRN map entry + hard-link group).</summary>
    public List<uint> AllLinks(ulong frn)
    {
        var list = new List<uint>(2);
        // The hard-link index is keyed by record number only: when the record now belongs to a newer file
        // (sequence number differs, e.g. an over-replayed delete of the previous owner), none of its links are ours.
        if (IsOtherGeneration(frn)) return list;
        uint n = LookupFrnExact(frn);
        if (n != NodeStore.None && !S.IsDir(n)) list.Add(n);
        if (S.HardLinks.Count > 0 && S.HardLinks.TryGetLinks(frn & FrnMap.RecordMask, out uint[] links))
            foreach (uint l in links)
                if (S.IsLive(l) && !S.IsDir(l) && !list.Contains(l)) list.Add(l);
        return list;
    }

    private bool IsOtherGeneration(ulong frn)
    {
        var map = S.Frn;
        if (map == null || frn == 0) return false;
        uint rec = FrnMap.RecordOf(frn);
        if (rec >= map.Seq.CommittedCount || rec >= map.NodePlusOne.CommittedCount) return false;
        if (Volatile.Read(ref map.NodePlusOne[rec]) == 0) return false; // unowned: no newer file claims it
        ushort seq = map.Seq[rec], want = FrnMap.SeqOf(frn);
        return seq != 0 && want != 0 && seq != want;
    }

    public bool IsMultiLink(uint node, ulong frn) =>
        S.LinkCount[node] > 1 || (S.HardLinks.Count > 0 && S.HardLinks.TryGetLinks(frn & FrnMap.RecordMask, out _));

    /// <summary>A file node the store knows as a single link: link count ≤ 1 and no hard-link group.</summary>
    public bool IsSingleLink(uint node) =>
        !S.IsDir(node) && S.LinkCount[node] <= 1 && !InLinkGroup(node);

    /// <summary><paramref name="node"/> is a member of a hard-link group (Core's reverse lookup, O(log links)).</summary>
    private bool InLinkGroup(uint node) => S.HardLinks.Count > 0 && S.HardLinks.IsMember(node);

    /// <summary>
    /// <paramref name="owner"/> claims a FileId that the disk now reports, with a single link, for another location. For
    /// a single-link owner its own path is checked on disk: <see cref="OwnerLocation.Gone"/> = a stale location of a moved
    /// file, <see cref="OwnerLocation.OtherFile"/> = the owner is another file now. Otherwise (a real hard link, unknown)
    /// <see cref="OwnerLocation.Holds"/>.
    /// </summary>
    public OwnerLocation ClassifyOwner(uint owner, ulong fileId, ushort diskLinks) =>
        diskLinks == 1 && owner != NodeStore.RootNode && IsSingleLink(owner) && ProbeOwner != null
            ? ProbeOwner(owner, fileId)
            : OwnerLocation.Holds;

    public uint FindChild(uint dirNode, ReadOnlySpan<char> name) => Resolver.FindChild(dirNode, name);

    /// <summary>Resolves a path relative to the store root ("" = root).</summary>
    public uint ResolveRelative(string relative) =>
        relative.Length == 0 ? NodeStore.RootNode : Resolver.ResolveRelative(NodeStore.RootNode, relative);

    // ---- mutations -----------------------------------------------------------------------------

    /// <summary>
    /// Adds a file; claims the FRN or, if another live link owns it, becomes a hard-link (secondary) link. An owner that
    /// is a stale location of the same single-link file (it moved, <see cref="OwnerLocation.Gone"/>) is removed instead,
    /// and an owner whose path holds another file now (<see cref="OwnerLocation.OtherFile"/>) keeps its node but loses the
    /// FileId: either way the file is counted once, at its new location.
    /// </summary>
    public uint AddFile(uint parentDir, ReadOnlySpan<char> name, in FileMetadata m)
    {
        NodeFlags flags = m.Flags & MetadataFlags.DerivedMask;
        ulong fid = m.FileId;
        var map = S.Frn;
        uint owner = NodeStore.None;
        if (map != null && fid != 0)
        {
            uint existing = LookupFrnExact(fid);
            if (existing != NodeStore.None && !S.IsDir(existing))
            {
                switch (ClassifyOwner(existing, fid, m.LinkCount))
                {
                    case OwnerLocation.Gone:
                        Remove(existing);
                        break;
                    case OwnerLocation.OtherFile:
                        break; // not a link of this file: the new node is the primary (map.Set below)
                    default:
                        owner = existing;
                        break;
                }
            }
        }
        if (owner != NodeStore.None && S.CountHardLinksOnce) flags |= NodeFlags.HardLinkSecondary;
        ushort links = m.LinkCount == 0 ? (ushort)1 : m.LinkCount;
        uint node = StoreMutator.AddFile(S, parentDir, name, m.Attributes, m.Size, m.Alloc, m.MTime, flags, links);
        if (m.ReparseTag != 0) S.ReparseTags[node] = m.ReparseTag;
        if (map != null && fid != 0)
        {
            if (owner != NodeStore.None)
            {
                S.HardLinks.Add(fid & FrnMap.RecordMask, owner, node);
                foreach (uint l in AllLinks(fid)) S.LinkCount[l] = Math.Max(S.LinkCount[l], links);
            }
            else map.Set(fid, node);
        }
        // The new link may come first in the engines' primary order (it is added as a secondary).
        if (owner != NodeStore.None) RepickPrimary(fid & FrnMap.RecordMask);
        Resolver.Invalidate(parentDir);
        Touched(parentDir);
        return node;
    }

    /// <summary>Adds an empty directory (errors propagated for an inaccessible one) and maps its FRN.</summary>
    public uint AddDirectory(uint parentDir, ReadOnlySpan<char> name, uint attr, long mtime, NodeFlags flags, ulong fileId, uint reparseTag = 0)
    {
        flags &= DirKeepMask;
        uint node = StoreMutator.AddDirectory(S, parentDir, name, attr, mtime, flags, fileId);
        if ((flags & NodeFlags.Inaccessible) != 0) Aggregator.PropagateUp(S.Dirs, S.DirIdOf[node], 0, 0, 0, 0, 1);
        if (reparseTag != 0) S.ReparseTags[node] = reparseTag;
        if (fileId != 0 && S.Frn is { } map) map.Set(fileId, node);
        Resolver.Invalidate(parentDir);
        Touched(parentDir);
        return node;
    }

    /// <summary>Removes a node (and subtree); keeps hard-link groups and the FRN map consistent.</summary>
    public void Remove(uint node)
    {
        if (node == NodeStore.RootNode || !S.IsLive(node)) return;
        uint parentDir = ParentDirOf(node);
        HashSet<uint>? linked = S.HardLinks.Count > 0 ? CollectLinkedFiles(node) : null;
        StoreMutator.Remove(S, node);
        if (linked is { Count: > 0 }) FixHardLinksAfterRemoval(linked);
        Resolver.Invalidate(parentDir);
        if (S.IsDir(node) && S.DirIdOf[node] != NodeStore.None) Resolver.Invalidate(S.DirIdOf[node]);
        Touched(parentDir);
    }

    /// <summary>Moves a node to another directory (false if that would create a cycle).</summary>
    public bool Move(uint node, uint newParentDir)
    {
        uint oldDir = ParentDirOf(node);
        if (oldDir == newParentDir) return true;
        if (!StoreMutator.Move(S, node, newParentDir)) return false;
        Resolver.Invalidate(oldDir);
        Resolver.Invalidate(newParentDir);
        Affected.Add(oldDir);
        RepickGroupOf(node); // a link's parent directory is half of the primary order
        Touched(newParentDir);
        return true;
    }

    /// <summary>Renames (no-op when the name is ordinally equal; case-only renames are applied).</summary>
    public void Rename(uint node, ReadOnlySpan<char> name)
    {
        if (name.IsEmpty || S.GetName(node).SequenceEqual(name)) return;
        StoreMutator.Rename(S, node, name);
        uint parentDir = ParentDirOf(node);
        Resolver.Invalidate(parentDir);
        RepickGroupOf(node); // the ordinal name is the other half
        Touched(parentDir);
    }

    /// <summary>Applies re-queried values to a file node; returns true if anything changed.</summary>
    public bool UpdateFile(uint node, in FileMetadata m)
    {
        if (S.IsDir(node) || !S.IsLive(node)) return false;
        bool changed = false;
        if (S.Size[node] != m.Size || S.Alloc[node] != m.Alloc || S.MTime[node] != m.MTime || S.Attr[node] != m.Attributes)
        {
            StoreMutator.UpdateFile(S, node, m.Size, m.Alloc, m.MTime, m.Attributes);
            changed = true;
        }
        changed |= SyncFlags(node, m.Flags, MetadataFlags.DerivedMask);
        if (m.LinkCount != 0 && S.LinkCount[node] != m.LinkCount)
        {
            S.LinkCount[node] = m.LinkCount;
            changed = true;
        }
        SyncReparseTag(node, m.ReparseTag, m.Attributes);
        if (changed) Touched(ParentDirOf(node));
        return changed;
    }

    /// <summary>
    /// <see cref="UpdateFile"/> for <paramref name="node"/> and, when it is a hard-linked file, for every other live link
    /// of it: a write through one link changes them all, and only one of them (possibly in another folder, the one a
    /// directory notification does not name) is counted in the totals. The links are found by <paramref name="m"/>'s
    /// FileId, or by the node's hard-link group when the FileId is unknown.
    /// </summary>
    public bool UpdateFileAllLinks(uint node, in FileMetadata m)
    {
        if (S.IsDir(node) || !S.IsLive(node)) return false;
        bool multi = m.LinkCount > 1 || S.LinkCount[node] > 1 || InLinkGroup(node);
        bool changed = UpdateFile(node, m);
        if (!multi) return changed;
        foreach (uint link in LinksOf(node, m.FileId))
            if (link != node) changed |= UpdateFile(link, m);
        return changed;
    }

    /// <summary>Live file links of the file at <paramref name="node"/>, other than itself possibly (see <see cref="UpdateFileAllLinks"/>).</summary>
    private List<uint> LinksOf(uint node, ulong fileId)
    {
        if (fileId != 0) return AllLinks(fileId);
        var list = new List<uint>(2);
        if (S.HardLinks.Count > 0 && S.HardLinks.TryGetGroupOf(node, out ulong key) && S.HardLinks.TryGetLinks(key, out uint[] members))
            foreach (uint l in members)
                if (S.IsLive(l) && !S.IsDir(l)) list.Add(l);
        return list;
    }

    /// <summary>Updates a directory's own attributes / last-write time (its totals are maintained by the children).</summary>
    public bool UpdateDirectory(uint node, uint attr, long mtime, NodeFlags derived, uint reparseTag = 0)
    {
        if (!S.IsDir(node) || !S.IsLive(node)) return false;
        bool changed = false;
        attr |= FileAttr.Directory;
        if (S.Attr[node] != attr) { S.Attr[node] = attr; changed = true; }
        if (mtime != 0 && S.MTime[node] != mtime) { S.MTime[node] = mtime; changed = true; }
        changed |= SyncFlags(node, derived, DirDerivedMask);
        if (reparseTag != 0) SyncReparseTag(node, reparseTag, attr);
        if (changed && node != NodeStore.RootNode) Touched(ParentDirOf(node));
        else if (changed) Touched(NodeStore.RootDir);
        return changed;
    }

    /// <summary>A directory that is now readable again: clears Inaccessible/Partial and its error count.</summary>
    public void ClearDirectoryError(uint node)
    {
        NodeFlags f = S.GetFlags(node);
        if ((f & (NodeFlags.Inaccessible | NodeFlags.Partial)) == 0) return;
        if ((f & NodeFlags.Inaccessible) != 0) Aggregator.PropagateUp(S.Dirs, S.DirIdOf[node], 0, 0, 0, 0, -1);
        S.SetFlags(node, NodeFlags.None, NodeFlags.Inaccessible | NodeFlags.Partial);
        Touched(node == NodeStore.RootNode ? NodeStore.RootDir : ParentDirOf(node));
    }

    /// <summary>
    /// Maps <paramref name="frn"/> to <paramref name="node"/> unless another live link already owns it. With
    /// <paramref name="diskLinks"/> = 1 (the disk's link count for the file at <paramref name="node"/>), an owner that is
    /// a stale location of the same file is removed and the id re-mapped (a move, not another hard link); an owner whose
    /// path holds another file now only loses the id.
    /// </summary>
    public void EnsureFrnMapped(ulong frn, uint node, ushort diskLinks = 0)
    {
        if (frn == 0 || S.Frn is not { } map) return;
        uint cur = LookupFrnExact(frn);
        if (cur == node) return;
        if (cur != NodeStore.None && !S.IsDir(cur) && !S.IsDir(node))
        {
            var where = ClassifyOwner(cur, frn, diskLinks);
            if (where == OwnerLocation.Holds) return; // another link of the same file
            if (where == OwnerLocation.Gone) Remove(cur);
        }
        map.Set(frn, node);
    }

    // ---- helpers -------------------------------------------------------------------------------

    private bool SyncFlags(uint node, NodeFlags want, NodeFlags mask)
    {
        NodeFlags cur = S.GetFlags(node) & mask;
        want &= mask;
        if (cur == want) return false;
        S.SetFlags(node, want & ~cur, cur & ~want);
        return true;
    }

    private void SyncReparseTag(uint node, uint tag, uint attr)
    {
        if (tag != 0) S.ReparseTags[node] = tag;
        else if ((attr & FileAttr.ReparsePoint) == 0) S.ReparseTags.TryRemove(node, out _);
    }

    /// <summary>Files at or below <paramref name="node"/> that belong to a hard-link group. Group membership counts, not only
    /// LinkCount: a link added live to a single-link file whose original is then unlinked has LinkCount 1 on both.
    /// Call only when <see cref="NodeStore.HardLinks"/> has groups.</summary>
    private HashSet<uint>? CollectLinkedFiles(uint node)
    {
        var links = S.HardLinks;
        HashSet<uint>? set = null;
        if (!S.IsDir(node))
        {
            if (S.LinkCount[node] > 1 || links.IsMember(node)) (set = new()).Add(node);
            return set;
        }
        var stack = new Stack<uint>();
        stack.Push(node);
        while (stack.Count > 0)
        {
            uint n = stack.Pop();
            if (!S.IsLive(n)) continue;
            if (!S.IsDir(n))
            {
                if (S.LinkCount[n] > 1 || links.IsMember(n)) (set ??= new()).Add(n);
                continue;
            }
            foreach (uint c in S.GetChildrenOfNode(n)) stack.Push(c);
        }
        return set;
    }

    /// <summary>
    /// Builds Core's node → hard-link group lookup (<see cref="HardLinkIndex.PrepareNodeLookup"/>: one sorted array over
    /// the frozen groups plus a one-bit-per-node filter, ~2 MB on a system volume) now, outside the write lock; later
    /// calls are free. The lookup follows every change of the index by itself, so the editor keeps no copy of it.
    /// </summary>
    public void PrepareLinkIndex()
    {
        if (S.HardLinks.Count > 0) S.HardLinks.PrepareNodeLookup();
    }

    /// <summary>After removing link nodes: drop them from their groups, promote a surviving link to primary, re-point the FRN map.</summary>
    private void FixHardLinksAfterRemoval(HashSet<uint> removed)
    {
        var map = S.Frn;
        var keys = new HashSet<ulong>();
        // The lookup reports one group per node: a node in two groups (a link whose file id changed) leaves the second one
        // in the next pass. Every pass drops at least one membership of a removed node; the bound is only a safety net.
        for (int pass = 0; pass < 8; pass++)
        {
            keys.Clear();
            foreach (uint n in removed)
                if (S.HardLinks.TryGetGroupOf(n, out ulong k)) keys.Add(k);
            if (keys.Count == 0) return;
            foreach (ulong key in keys) FixGroupAfterRemoval(key, removed, map);
        }
    }

    private void FixGroupAfterRemoval(ulong key, HashSet<uint> removed, FrnMap? map)
    {
        if (!S.HardLinks.TryGetLinks(key, out uint[] members)) return;
        uint survivor = NodeStore.None;
        int removedCount = 0;
        foreach (uint n in members)
        {
            if (removed.Contains(n)) { S.HardLinks.Remove(key, n); removedCount++; continue; }
            if (survivor == NodeStore.None && S.IsLive(n) && !S.IsDir(n)) survivor = n;
        }
        if (survivor == NodeStore.None) return;
        // The members array still lists the removed links (tombstoned: never picked). A group of one is dissolved by
        // now, so the primary is chosen over the array, not the index.
        if (S.CountHardLinksOnce) survivor = ApplyPrimaryRule(members);
        foreach (uint n in members)
            if (S.IsLive(n) && S.LinkCount[n] > 1) S.LinkCount[n] = (ushort)Math.Max(1, S.LinkCount[n] - removedCount);
        if (map != null)
        {
            uint rec = (uint)key;
            if (rec < map.NodePlusOne.CommittedCount)
            {
                uint cur = Volatile.Read(ref map.NodePlusOne[rec]);
                if (cur != 0 && removed.Contains(cur - 1)) Volatile.Write(ref map.NodePlusOne[rec], survivor + 1); // keeps Seq
            }
        }
    }

    /// <summary>
    /// Re-applies the engines' primary-link rule to the hard-link group <paramref name="key"/> (record number) after its
    /// set of links or a link's location changed (see <see cref="ApplyPrimaryRule"/>). No-op unless
    /// <see cref="NodeStore.CountHardLinksOnce"/>.
    /// </summary>
    public void RepickPrimary(ulong key)
    {
        if (!S.CountHardLinksOnce || S.HardLinks.Count == 0 || !S.HardLinks.TryGetLinks(key, out uint[] members)) return;
        ApplyPrimaryRule(members);
    }

    /// <summary>A file <paramref name="node"/> in a hard-link group was moved or renamed: its group's primary may change.</summary>
    private void RepickGroupOf(uint node)
    {
        if (!S.CountHardLinksOnce || S.HardLinks.Count == 0 || S.IsDir(node)) return;
        if (S.HardLinks.TryGetGroupOf(node, out ulong key)) RepickPrimary(key);
    }

    /// <summary>
    /// Makes the first live link of <paramref name="members"/> in Core's <see cref="HardLinkOrder"/> (smallest parent
    /// record number, then ordinal name; then NodeId, as the directory engine breaks ties) the counted primary and every
    /// other live link a <see cref="NodeFlags.HardLinkSecondary"/>, so the file is attributed to the folder a fresh scan
    /// of the same disk would attribute it to. Totals and LatestMTime stay exact. Part of the caller's edit: it never
    /// ends a write-lock slice (readers never see the file counted twice or not at all). Returns the primary (None if no
    /// link is live).
    /// </summary>
    private uint ApplyPrimaryRule(uint[] members)
    {
        uint best = NodeStore.None;
        foreach (uint n in members)
            if (S.IsLive(n) && !S.IsDir(n) && (best == NodeStore.None || ComparePrimary(n, best) < 0)) best = n;
        if (best == NodeStore.None) return best;
        foreach (uint n in members)
        {
            if (n == best || !S.IsLive(n) || S.IsDir(n) || S.GetFlags(n).Has(NodeFlags.HardLinkSecondary)) continue;
            StoreMutator.SetHardLinkSecondary(S, n, true);
            Affected.Add(ParentDirOf(n));
        }
        if (S.GetFlags(best).Has(NodeFlags.HardLinkSecondary))
        {
            StoreMutator.SetHardLinkSecondary(S, best, false);
            Affected.Add(ParentDirOf(best));
        }
        return best;
    }

    private int ComparePrimary(uint a, uint b)
    {
        int c = HardLinkOrder.Compare(ParentRecord(a), S.GetName(a), ParentRecord(b), S.GetName(b));
        return c != 0 ? c : a.CompareTo(b);
    }

    /// <summary>Record number of the link's parent directory (0 when unknown, like the directory engine).</summary>
    private ulong ParentRecord(uint node)
    {
        uint pd = ParentDirOf(node);
        return pd == NodeStore.None ? ulong.MaxValue : S.Dirs.Frn[pd] & FrnMap.RecordMask;
    }

    private void Touched(uint dir)
    {
        Affected.Add(dir);
        Ops++;
        Scope.Mutated();
    }
}
