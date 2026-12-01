namespace DiskLens.Core.Model;

/// <summary>Per-node flags (16 bits). <see cref="Valid"/> is written last when a node is published.</summary>
[Flags]
public enum NodeFlags : ushort
{
    None = 0,
    IsDir = 0x1,
    /// <summary>Directory could not be opened/enumerated (access denied, sharing violation, ...).</summary>
    Inaccessible = 0x2,
    /// <summary>Has a reparse point (junction, symlink, cloud, WOF, ...). See ReparseTags side table.</summary>
    Reparse = 0x4,
    /// <summary>Volume mount point (not descended).</summary>
    MountPoint = 0x8,
    /// <summary>Additional hard link of a file already counted elsewhere; excluded from totals.</summary>
    HardLinkSecondary = 0x10,
    Compressed = 0x20,
    Sparse = 0x40,
    /// <summary>Cloud Files placeholder (OneDrive etc.). Never opened by scanners.</summary>
    CloudPlaceholder = 0x80,
    Offline = 0x100,
    /// <summary>Has alternate data streams (MFT engine only).</summary>
    HasAds = 0x200,
    /// <summary>WOF / CompactOS compressed.</summary>
    Wof = 0x400,
    /// <summary>Tombstone: removed by a live update. Skip in every traversal.</summary>
    Deleted = 0x800,
    /// <summary>Directory not (fully) scanned: cancelled scan or skipped cloud folder.</summary>
    Partial = 0x1000,
    /// <summary>File data is resident in the MFT record (allocated size 0).</summary>
    Resident = 0x2000,
    /// <summary>Synthetic node created by DiskLens (e.g. [NTFS metadata], [Orphans]).</summary>
    Synthetic = 0x4000,
    /// <summary>Set (with release semantics) after every other field of the node was written.</summary>
    Valid = 0x8000,
}

public static class NodeFlagsExtensions
{
    public static bool Has(this NodeFlags flags, NodeFlags bit) => (flags & bit) != 0;
}
