using System.Runtime.CompilerServices;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;

namespace DiskLens.Live.Metadata;

public enum MetadataStatus : byte
{
    Ok = 0,
    /// <summary>The file does not exist (deleted, renamed away, record reused).</summary>
    NotFound = 1,
    AccessDenied = 2,
    /// <summary>Not queried on purpose: the hint attributes say it is a dehydrated cloud/offline placeholder
    /// that must not be opened. Query it by path instead (metadata only, no hydration).</summary>
    Skipped = 3,
    /// <summary>Any other failure (sharing violation on metadata, handles closed for device removal, ...).</summary>
    Error = 4,
}

/// <summary>Current on-disk values of one file or directory, in the store's size semantics.</summary>
public struct FileMetadata
{
    public MetadataStatus Status;
    public bool IsDirectory;
    /// <summary>FILE_ATTRIBUTE_*.</summary>
    public uint Attributes;
    /// <summary>Reparse tag (0 if none or unknown).</summary>
    public uint ReparseTag;
    /// <summary>Logical size (EOF); 0 for directories.</summary>
    public long Size;
    /// <summary>Allocated size according to the source's <see cref="AllocationPolicy"/>; 0 for directories.</summary>
    public long Alloc;
    /// <summary>Last-write FILETIME (UTC).</summary>
    public long MTime;
    /// <summary>Hard-link count (1 if unknown).</summary>
    public ushort LinkCount;
    /// <summary>64-bit file reference number including the sequence number (0 if not queried/unknown).</summary>
    public ulong FileId;
    /// <summary>Attribute-derived node flags (see <see cref="MetadataFlags.DerivedMask"/>) plus IsDir.</summary>
    public NodeFlags Flags;
}

/// <summary>
/// Re-queries the current values of a changed file. Live watchers never trust sizes carried by notifications.
/// </summary>
/// <remarks>
/// Implementations must never hydrate cloud files: check attributes before opening anything and open (if at all)
/// with FILE_READ_ATTRIBUTES + FILE_OPEN_NO_RECALL semantics. The default is <see cref="NativeFileMetadataSource"/>
/// (OpenFileById + GetFileInformationByHandleEx). The MFT component can supply a better source via an adapter
/// over FSCTL_GET_NTFS_FILE_RECORD (no file open at all, exact TotalAllocated and ADS) — it only has to
/// implement these two methods. Implementations are called from one watcher thread at a time but should be
/// thread-safe. If the implementation also implements <see cref="IVolumeHandleOwner"/>, watchers forward
/// device-removal hooks to it.
/// </remarks>
public interface IFileMetadataSource
{
    /// <summary>
    /// Queries by file reference number (NTFS FRN including the sequence number).
    /// <paramref name="attributesHint"/> are the attributes the change event carried (0 = unknown); when they mark
    /// a dehydrated placeholder the source returns <see cref="MetadataStatus.Skipped"/> without opening it.
    /// </summary>
    MetadataStatus TryQuery(ulong fileId, uint attributesHint, out FileMetadata meta);

    /// <summary>Queries by full DOS path (no <c>\\?\</c> prefix required). Never hydrates placeholders.</summary>
    MetadataStatus TryQuery(string fullPath, out FileMetadata meta);
}

/// <summary>Implemented by components that keep handles on a volume open (device-removal support).</summary>
public interface IVolumeHandleOwner
{
    /// <summary>Closes every handle on the volume; until <see cref="ReacquireHandles"/> queries fail with <see cref="MetadataStatus.Error"/>.</summary>
    void ReleaseHandles();

    void ReacquireHandles();
}

/// <summary>Attribute → <see cref="NodeFlags"/> rules shared by the metadata sources and the applier.</summary>
public static class MetadataFlags
{
    /// <summary>Flags a live re-query is allowed to set or clear on an existing node.</summary>
    public const NodeFlags DerivedMask = NodeFlags.Reparse | NodeFlags.Compressed | NodeFlags.Sparse |
        NodeFlags.CloudPlaceholder | NodeFlags.Offline | NodeFlags.Wof | NodeFlags.Resident;

    /// <summary>Dehydrated placeholder / offline file: never opened, allocated size 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsDehydrated(uint attributes) =>
        (attributes & (FileAttr.RecallOnDataAccess | FileAttr.RecallOnOpen | FileAttr.Offline)) != 0;

    public static NodeFlags FromAttributes(uint attributes, uint reparseTag, bool isDirectory)
    {
        NodeFlags f = isDirectory ? NodeFlags.IsDir : NodeFlags.None;
        if ((attributes & FileAttr.ReparsePoint) != 0) f |= NodeFlags.Reparse;
        if ((attributes & FileAttr.Compressed) != 0) f |= NodeFlags.Compressed;
        if ((attributes & FileAttr.SparseFile) != 0) f |= NodeFlags.Sparse;
        if ((attributes & FileAttr.Offline) != 0) f |= NodeFlags.Offline;
        if (IsDehydrated(attributes) || (reparseTag != 0 && ReparseTag.IsCloud(reparseTag))) f |= NodeFlags.CloudPlaceholder;
        if (reparseTag == ReparseTag.Wof) f |= NodeFlags.Wof;
        return f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long RoundUp(long value, long cluster) =>
        value <= 0 ? 0 : (value + cluster - 1) / cluster * cluster;
}
