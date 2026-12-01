using DiskLens.Core.Interop;
using DiskLens.Core.Model;

namespace DiskLens.Engines.Mft;

/// <summary>Size semantics shared by the bulk scan and single-record re-queries (plan §7).</summary>
internal static class MftSizing
{
    /// <summary>
    /// Contribution of one parsed record (base or extension) to its file's own Size/Alloc/flags.
    /// </summary>
    /// <param name="takeData">False when the base already took its unnamed $DATA sizes (extension merges).</param>
    /// <param name="tookData">True when the unnamed $DATA (LowestVcn 0) sizes were taken from this record.</param>
    public static void Contribution(in MftParsedRecord p, bool isDir, bool includeIndexAllocation, bool takeData,
        out bool tookData, out long size, out long alloc, out NodeFlags flags)
    {
        size = 0;
        alloc = 0;
        flags = NodeFlags.None;
        tookData = false;
        if (takeData && p.HasUnnamedData)
        {
            tookData = true;
            if (!isDir)
            {
                size = p.DataSize;
                if (p.DataResident) flags |= NodeFlags.Resident;
                else alloc = p.DataAllocated;
                if ((p.DataFlags & NtfsConst.AttrFlagCompressionMask) != 0) flags |= NodeFlags.Compressed;
                if ((p.DataFlags & NtfsConst.AttrFlagSparse) != 0) flags |= NodeFlags.Sparse;
            }
        }
        // ADS (and the WOF backing stream) count toward the allocation, never toward the logical size.
        alloc += p.AdsAllocated + p.WofAllocated;
        if (p.AdsCount > 0) flags |= NodeFlags.HasAds;
        if (p.HasWofData) flags |= NodeFlags.Wof;
        if (p.HasReparsePoint)
        {
            flags |= NodeFlags.Reparse;
            uint tag = p.ReparseTag;
            if (ReparseTag.IsCloud(tag)) flags |= NodeFlags.CloudPlaceholder;
            if (tag == ReparseTag.Wof) flags |= NodeFlags.Wof;
            if (tag == ReparseTag.MountPoint && p.IsVolumeMountPoint) flags |= NodeFlags.MountPoint;
        }
        if (isDir && includeIndexAllocation && p.HasIndexAllocation) alloc += p.IndexAllocated;
        if (alloc < 0) alloc = 0;
        if (size < 0) size = 0;
    }

    /// <summary>Node flags implied by the FILE_ATTRIBUTE_* bits of $STANDARD_INFORMATION.</summary>
    public static NodeFlags FromAttributes(uint attr)
    {
        NodeFlags f = NodeFlags.None;
        if ((attr & FileAttr.Compressed) != 0) f |= NodeFlags.Compressed;
        if ((attr & FileAttr.SparseFile) != 0) f |= NodeFlags.Sparse;
        if ((attr & FileAttr.Offline) != 0) f |= NodeFlags.Offline;
        if ((attr & FileAttr.ReparsePoint) != 0) f |= NodeFlags.Reparse;
        return f;
    }

    /// <summary>Converts a <c>\??\Volume{GUID}\</c> substitute name to <c>\\?\Volume{GUID}\</c>.</summary>
    public static string NormalizeMountTarget(ReadOnlySpan<char> target)
    {
        if (target.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            string rest = new(target[4..]);
            return @"\\?\" + (rest.EndsWith('\\') ? rest : rest + "\\");
        }
        return new string(target);
    }
}

/// <summary>
/// Forwards to the shared Core rule <see cref="DiskLens.Core.Model.HardLinkOrder"/> (parent's 48-bit record number,
/// then ordinal name) so the MFT and directory engines always choose the same primary link.
/// </summary>
public static class HardLinkOrder
{
    public static int Compare(ulong parentFrnA, ReadOnlySpan<char> nameA, ulong parentFrnB, ReadOnlySpan<char> nameB) =>
        DiskLens.Core.Model.HardLinkOrder.Compare(parentFrnA, nameA, parentFrnB, nameB);
}

/// <summary>Raised when MFT data fails validation (bad-record rate, run list); the runner falls back to another engine.</summary>
public sealed class MftValidationException : IOException
{
    public MftValidationException() { }
    public MftValidationException(string message) : base(message) { }
    public MftValidationException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Display names of the synthetic nodes the MFT engine creates. Turkish defaults; the App may replace them from its
/// localization table before a scan starts (the name is stored in the node store when the tree is built).
/// </summary>
public static class MftSyntheticNames
{
    private static string _orphans = "[Yetim dosyalar]";
    private static string _metadata = "[NTFS meta verisi]";

    /// <summary>Parent of records whose parent directory is missing, reused or not a directory.</summary>
    public static string Orphans { get => Volatile.Read(ref _orphans); set => Volatile.Write(ref _orphans, value ?? throw new ArgumentNullException(nameof(value))); }

    /// <summary>Parent of NTFS metafiles ($MFT, $LogFile, $Extend, ...) when <c>ShowNtfsMetadata</c> is on.</summary>
    public static string NtfsMetadata { get => Volatile.Read(ref _metadata); set => Volatile.Write(ref _metadata, value ?? throw new ArgumentNullException(nameof(value))); }
}
