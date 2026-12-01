namespace DiskLens.Live.Notify;

/// <summary>A path that must be reconciled with the disk after the batch (key = relative path, case-insensitive).</summary>
public sealed class PathEntry
{
    internal PathEntry(string path) => Path = path;

    /// <summary>Relative path (as of the end of the batch: later renames of ancestors are already applied).</summary>
    public string Path { get; internal set; }
    /// <summary>The first event for this path in the batch was <see cref="FileAction.Added"/> (it did not exist before).</summary>
    public bool Born { get; internal set; }
    /// <summary>The last event says the path no longer exists.</summary>
    public bool LastRemoved { get; internal set; }
    /// <summary>Latest FileId seen (extended notifications), 0 if unknown.</summary>
    public ulong FileId { get; internal set; }
    public uint Attributes { get; internal set; }

    /// <summary>
    /// Born and removed inside this batch (coalesced away). Usually nothing to do, but the store can be ahead of the
    /// events — a subtree rescan of an earlier batch, or the scan itself for replayed events, may have added the path —
    /// so <see cref="LiveUpdateApplier"/> still validates it against the disk whenever the store has a node there.
    /// </summary>
    public bool Cancelled => Born && LastRemoved;

    /// <summary>Number of path components.</summary>
    public int Depth
    {
        get
        {
            int d = 1;
            foreach (char ch in Path) if (ch == '\\') d++;
            return d;
        }
    }
}

/// <summary>A rename/move inside the watched tree (RENAMED_OLD_NAME + RENAMED_NEW_NAME), paths as of event time.</summary>
public readonly record struct PathRename(string OldPath, string NewPath, ulong FileId);

/// <summary>
/// Coalesces directory notifications into (1) the ordered list of renames, applied to the store first so moved
/// nodes keep their NodeId and subtree, and (2) a set of dirty paths, each reconciled once against the disk.
/// Dirty paths below a renamed directory are forwarded to the new location. Not thread-safe.
/// </summary>
/// <remarks>Coalescing rules: Added+…+Removed of a path born in the batch cancels out (<see cref="PathEntry.Cancelled"/>;
/// the applier validates it only if the store has a node there); any number of Modified events is one reconcile; a
/// RENAMED_OLD_NAME without its NEW half counts as Removed (moved out); a NEW half without OLD counts as Added (moved
/// in). A move between two watched directories arrives as Removed + Added; the applier pairs the halves by FileId.</remarks>
public sealed class PathChangeBatch
{
    private readonly Dictionary<string, PathEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PathRename> _renames = new();
    private string? _pendingOld;
    private ulong _pendingOldId;

    public int EventCount { get; private set; }
    public IReadOnlyList<PathRename> Renames => _renames;
    public IReadOnlyCollection<PathEntry> Entries => _entries.Values;
    public bool IsEmpty => _entries.Count == 0 && _renames.Count == 0 && _pendingOld == null;

    public bool TryGet(string path, out PathEntry entry) => _entries.TryGetValue(path, out entry!);

    public void Add(in DirChangeEvent e) => Add(e.Action, e.RelativePath, e.FileId, e.Attributes);

    public void Add(FileAction action, string relativePath, ulong fileId = 0, uint attributes = 0)
    {
        EventCount++;
        string path = Normalize(relativePath);
        if (path.Length == 0) return;
        if (action != FileAction.RenamedNewName && _pendingOld != null) FlushPendingOld();
        switch (action)
        {
            case FileAction.Added:
            {
                var e = Touch(path, out bool created, fileId, attributes);
                if (created) e.Born = true;
                e.LastRemoved = false;
                break;
            }
            case FileAction.Removed:
                Touch(path, out _, fileId, attributes).LastRemoved = true;
                break;
            case FileAction.Modified:
                Touch(path, out _, fileId, attributes).LastRemoved = false;
                break;
            case FileAction.RenamedOldName:
                _pendingOld = path;
                _pendingOldId = fileId;
                break;
            case FileAction.RenamedNewName:
                if (_pendingOld == null)
                {
                    // Moved in from outside the watched tree. Not "born": it may have replaced an existing file.
                    Touch(path, out _, fileId, attributes).LastRemoved = false;
                }
                else
                {
                    string old = _pendingOld;
                    _pendingOld = null;
                    Rename(old, path, fileId != 0 ? fileId : _pendingOldId, attributes);
                }
                break;
        }
    }

    /// <summary>Ends the batch: a dangling RENAMED_OLD_NAME (moved out of the tree) becomes a removal.</summary>
    public void Complete()
    {
        if (_pendingOld != null) FlushPendingOld();
    }

    /// <summary>
    /// Entries to reconcile, parents before children. Cancelled entries are skipped unless <paramref name="replay"/>
    /// (<see cref="LiveUpdateApplier"/> always asks for all of them and validates the cancelled ones lazily).
    /// </summary>
    public List<PathEntry> GetReconcileOrder(bool replay)
    {
        var list = new List<PathEntry>(_entries.Count);
        foreach (var e in _entries.Values)
            if (replay || !e.Cancelled) list.Add(e);
        list.Sort(static (a, b) =>
        {
            int c = a.Depth.CompareTo(b.Depth);
            return c != 0 ? c : string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
        });
        return list;
    }

    public void Clear()
    {
        _entries.Clear();
        _renames.Clear();
        _pendingOld = null;
        _pendingOldId = 0;
        EventCount = 0;
    }

    private void FlushPendingOld()
    {
        string old = _pendingOld!;
        _pendingOld = null;
        Touch(old, out _, _pendingOldId, 0).LastRemoved = true;
    }

    private PathEntry Touch(string path, out bool created, ulong fileId, uint attributes)
    {
        if (!_entries.TryGetValue(path, out var e))
        {
            e = new PathEntry(path);
            _entries.Add(path, e);
            created = true;
        }
        else
        {
            created = false;
            // Keys are case-insensitive: the latest event's spelling is the current name (a case-only rename
            // "a.txt" → "A.txt" touches one entry; reconciling with the old spelling would undo the rename).
            if (!string.Equals(e.Path, path, StringComparison.Ordinal)) e.Path = path;
        }
        if (fileId != 0) e.FileId = fileId;
        if (attributes != 0) e.Attributes = attributes;
        return e;
    }

    private void Rename(string oldPath, string newPath, ulong fileId, uint attributes)
    {
        _renames.Add(new PathRename(oldPath, newPath, fileId));

        // Forward dirty entries at or below the old path to the new location.
        bool movedBorn = false;
        List<PathEntry>? moved = null;
        foreach (var e in _entries.Values)
        {
            if (IsAtOrBelow(e.Path, oldPath)) (moved ??= new()).Add(e);
        }
        if (moved != null)
        {
            foreach (var e in moved)
            {
                _entries.Remove(e.Path);
                if (e.Path.Length == oldPath.Length) movedBorn = e.Born;
                string target = string.Concat(newPath, e.Path.AsSpan(oldPath.Length));
                if (_entries.TryGetValue(target, out var existing))
                {
                    existing.Born = false;
                    existing.LastRemoved = e.LastRemoved;
                    if (e.FileId != 0) existing.FileId = e.FileId;
                }
                else
                {
                    e.Path = target;
                    e.Born = false; // a rename target may have replaced an existing item
                    _entries.Add(target, e);
                }
            }
        }

        // The old path no longer exists; the new one does.
        var oldEntry = Touch(oldPath, out bool oldCreated, fileId, 0);
        if (oldCreated) oldEntry.Born = movedBorn;
        oldEntry.LastRemoved = true;
        var newEntry = Touch(newPath, out _, fileId, attributes);
        newEntry.Born = false;
        newEntry.LastRemoved = false;
    }

    private static bool IsAtOrBelow(string path, string ancestor) =>
        path.Length >= ancestor.Length &&
        path.StartsWith(ancestor, StringComparison.OrdinalIgnoreCase) &&
        (path.Length == ancestor.Length || path[ancestor.Length] == '\\');

    private static string Normalize(string p)
    {
        if (p.Length == 0) return p;
        if (p.Contains('/', StringComparison.Ordinal)) p = p.Replace('/', '\\');
        return p.Trim('\\');
    }
}
