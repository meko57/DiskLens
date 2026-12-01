using DiskLens.Core.Interop;

namespace DiskLens.Live.Usn;

/// <summary>A rename/move of one link: OLD_NAME record paired with the following NEW_NAME record.</summary>
public readonly record struct UsnRenameStep(ulong OldParentFrn, string OldName, ulong NewParentFrn, string NewName)
{
    /// <summary>True when the OLD_NAME half was not seen (moved in from an unknown place / split batch).</summary>
    public bool HasOld => OldName.Length != 0;
}

/// <summary>A HARD_LINK_CHANGE record: the link (parent, name) was added or removed; the applier checks which.</summary>
public readonly record struct UsnLinkEvent(ulong ParentFrn, string Name);

/// <summary>Everything one batch saw for one file reference number (records are coalesced per FRN).</summary>
public sealed class UsnFileChange
{
    internal UsnFileChange(ulong frn, long usn)
    {
        Frn = frn;
        FirstUsn = usn;
    }

    public ulong Frn { get; }
    public long FirstUsn { get; }
    public long LastUsn { get; internal set; }
    /// <summary>OR of every record's reason in this batch (reasons also accumulate inside NTFS until CLOSE).</summary>
    public uint Reasons { get; internal set; }
    /// <summary>Reason of the latest record.</summary>
    public uint LastReason { get; internal set; }
    /// <summary>Attributes of the latest record.</summary>
    public uint Attributes { get; internal set; }
    /// <summary>Parent of the latest record (for single-link files: the current location).</summary>
    public ulong ParentFrn { get; internal set; }
    /// <summary>Name of the latest record.</summary>
    public string Name { get; internal set; } = "";
    /// <summary>Parent of the first record in this batch (a hard-linked file's records can name different links).</summary>
    public ulong FirstParentFrn { get; internal set; }
    /// <summary>Name of the first record in this batch.</summary>
    public string FirstName { get; internal set; } = "";
    public int RecordCount { get; internal set; }

    /// <summary>Paired renames in order; consecutive steps of the same link are collapsed (A→B, B→C ⇒ A→C).</summary>
    public List<UsnRenameStep>? Renames { get; internal set; }
    /// <summary>Distinct (parent, name) pairs of HARD_LINK_CHANGE records.</summary>
    public List<UsnLinkEvent>? LinkEvents { get; internal set; }

    internal ulong PendingOldParent;
    internal string? PendingOldName;

    public bool IsDeleted => (LastReason & UsnReason.FileDelete) != 0;
    public bool IsClosed => (LastReason & UsnReason.Close) != 0;
    public bool IsDirectory => (Attributes & FileAttr.Directory) != 0;
    public bool WasCreated => (Reasons & UsnReason.FileCreate) != 0;
    public bool WasRenamed => (Reasons & UsnReason.RenameNewName) != 0;
    /// <summary>Born and died inside this batch window (nothing to query; delete is a no-op unless the store has it).</summary>
    public bool CreatedAndDeleted => WasCreated && IsDeleted;
}

/// <summary>
/// Coalesces USN records into one entry per FRN (in first-USN order) for <see cref="LiveUpdateApplier"/>.
/// Not thread-safe. A dangling RENAME_OLD_NAME at <see cref="Clear"/> is carried into the next batch.
/// </summary>
public sealed class UsnChangeBatch
{
    private readonly Dictionary<ulong, UsnFileChange> _byFrn = new();
    private readonly List<UsnFileChange> _order = new();
    private readonly Dictionary<ulong, (ulong Parent, string Name)> _carry = new();

    public IReadOnlyList<UsnFileChange> Changes => _order;
    public int RecordCount { get; private set; }
    /// <summary>Records with a 128-bit id that does not fit the 64-bit FRN map (ReFS); ignored.</summary>
    public int Unmapped { get; private set; }
    public long LastUsn { get; private set; }
    public bool IsEmpty => _order.Count == 0;

    public bool TryGet(ulong frn, out UsnFileChange change) => _byFrn.TryGetValue(frn, out change!);

    public void Add(in UsnRecord r, ReadOnlySpan<char> name)
    {
        RecordCount++;
        if (r.Usn > LastUsn) LastUsn = r.Usn;
        if (r.FrnHigh != 0 || r.ParentFrnHigh != 0)
        {
            Unmapped++;
            return;
        }
        if (!_byFrn.TryGetValue(r.Frn, out var c))
        {
            c = new UsnFileChange(r.Frn, r.Usn);
            _byFrn.Add(r.Frn, c);
            _order.Add(c);
            if (_carry.Remove(r.Frn, out var carried))
            {
                c.PendingOldParent = carried.Parent;
                c.PendingOldName = carried.Name;
            }
        }
        c.RecordCount++;
        c.LastUsn = r.Usn;
        c.Reasons |= r.Reason;
        c.LastReason = r.Reason;
        c.Attributes = r.FileAttributes;
        c.ParentFrn = r.ParentFrn;
        if (!name.SequenceEqual(c.Name)) c.Name = new string(name);
        if (c.RecordCount == 1)
        {
            c.FirstParentFrn = r.ParentFrn;
            c.FirstName = c.Name;
        }

        uint reason = r.Reason;
        if ((reason & UsnReason.RenameOldName) != 0 && (reason & UsnReason.RenameNewName) == 0)
        {
            c.PendingOldParent = r.ParentFrn;
            c.PendingOldName = c.Name;
        }
        else if ((reason & UsnReason.RenameNewName) != 0)
        {
            // The NEW_NAME half (a record carrying both bits is treated as NEW_NAME). Later records repeat the
            // accumulated RENAME_NEW_NAME bit (e.g. "Rename new name | Close"): they only add a step when the
            // location differs from the last step's end.
            if (c.PendingOldName != null)
                AddStep(c, c.PendingOldParent, c.PendingOldName, r.ParentFrn, c.Name);
            else if (!HasStepEndingAt(c, r.ParentFrn, c.Name))
                AddStep(c, 0, "", r.ParentFrn, c.Name);
            c.PendingOldName = null;
            c.PendingOldParent = 0;
        }

        if ((reason & UsnReason.HardLinkChange) != 0)
        {
            c.LinkEvents ??= new List<UsnLinkEvent>(2);
            var ev = new UsnLinkEvent(r.ParentFrn, c.Name);
            if (!ContainsLink(c.LinkEvents, ev)) c.LinkEvents.Add(ev);
        }
    }

    private static bool ContainsLink(List<UsnLinkEvent> list, UsnLinkEvent ev)
    {
        foreach (var e in list)
            if (e.ParentFrn == ev.ParentFrn && string.Equals(e.Name, ev.Name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool HasStepEndingAt(UsnFileChange c, ulong parent, string name)
    {
        if (c.Renames is not { Count: > 0 } steps) return false;
        var last = steps[^1];
        return last.NewParentFrn == parent && string.Equals(last.NewName, name, StringComparison.Ordinal);
    }

    private static void AddStep(UsnFileChange c, ulong oldParent, string oldName, ulong newParent, string newName)
    {
        c.Renames ??= new List<UsnRenameStep>(1);
        var steps = c.Renames;
        // Collapse a chain of the same link: (A,x → B,y) + (B,y → C,z) = (A,x → C,z).
        for (int i = steps.Count - 1; i >= 0; i--)
        {
            var s = steps[i];
            if (oldName.Length != 0 && s.NewParentFrn == oldParent && string.Equals(s.NewName, oldName, StringComparison.Ordinal))
            {
                steps[i] = s with { NewParentFrn = newParent, NewName = newName };
                return;
            }
        }
        steps.Add(new UsnRenameStep(oldParent, oldName, newParent, newName));
    }

    /// <summary>Resets the batch, carrying RENAME_OLD_NAME halves whose NEW_NAME has not arrived yet.</summary>
    public void Clear()
    {
        foreach (var c in _order)
            if (c.PendingOldName != null && !c.IsDeleted) _carry[c.Frn] = (c.PendingOldParent, c.PendingOldName);
        _byFrn.Clear();
        _order.Clear();
        RecordCount = 0;
        Unmapped = 0;
    }
}
