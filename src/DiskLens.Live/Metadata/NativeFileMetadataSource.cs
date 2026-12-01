using System.Runtime.InteropServices;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Live.Interop;

namespace DiskLens.Live.Metadata;

/// <summary>
/// Default <see cref="IFileMetadataSource"/>: GetFileAttributesExW first (metadata only, never hydrates), then —
/// only for files that are not dehydrated placeholders — a FILE_READ_ATTRIBUTES open with
/// BACKUP_SEMANTICS | OPEN_REPARSE_POINT | OPEN_NO_RECALL (by path via CreateFileW, by id via OpenFileById with a
/// FILE_ID_DESCRIPTOR of Type 0) and GetFileInformationByHandleEx(FileBasicInfo / FileStandardInfo /
/// FileAttributeTagInfo / FileCompressionInfo).
/// </summary>
public sealed unsafe class NativeFileMetadataSource : IFileMetadataSource, IVolumeHandleOwner, IDisposable
{
    private const uint OpenFlags = NtAccess.FlagBackupSemantics | NtAccess.FlagOpenReparsePoint | LiveNative.FlagOpenNoRecall;

    private string _volumeHintPath;
    private readonly long _cluster;
    private readonly bool _isNtfs;
    private readonly Lock _hintLock = new();
    private nint _hint;
    private volatile bool _suspended;
    private bool _disposed;
    private int _lastError;

    /// <param name="volumeHintPath">The volume root (e.g. <c>C:\</c>), opened lazily as the OpenFileById hint. Open-by-id
    /// relative to other directories fails with ERROR_NOT_SUPPORTED on some systems; if that happens the source
    /// switches to the volume root of this path once.</param>
    /// <param name="clusterSize">Volume cluster size (allocation rounding).</param>
    /// <param name="isNtfs">Enables the resident-file rule of <see cref="AllocationPolicy.Reported"/>.</param>
    /// <param name="wantFileIds">Also return <see cref="FileMetadata.FileId"/> for path queries (needed when the store has an FRN map).</param>
    public NativeFileMetadataSource(string volumeHintPath, uint clusterSize, bool isNtfs,
        AllocationPolicy policy = AllocationPolicy.Reported, bool wantFileIds = false)
    {
        _volumeHintPath = volumeHintPath;
        _cluster = Math.Max(1, clusterSize);
        _isNtfs = isNtfs;
        Policy = policy;
        WantFileIds = wantFileIds;
    }

    /// <summary>Creates a source whose semantics match how <paramref name="store"/> was built.</summary>
    public static NativeFileMetadataSource ForStore(NodeStore store, AllocationPolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        var vol = store.Volume;
        var p = policy ?? (string.Equals(store.EngineName, "Reference", StringComparison.Ordinal)
            ? AllocationPolicy.ClusterRounded : AllocationPolicy.Reported);
        string hint = vol?.RootPath ?? VolumeInspector.GetVolumeRoot(store.RootPath);
        return new NativeFileMetadataSource(hint, vol?.ClusterSize ?? 4096, vol?.IsNtfs ?? false, p, store.Frn != null);
    }

    public AllocationPolicy Policy { get; }

    /// <summary>Win32 error of the last failed call (diagnostics).</summary>
    public int LastError => Volatile.Read(ref _lastError);
    public bool WantFileIds { get; }

    // ---- IFileMetadataSource -------------------------------------------------------------------

    public MetadataStatus TryQuery(ulong fileId, uint attributesHint, out FileMetadata meta)
    {
        meta = default;
        meta.LinkCount = 1;
        if (_suspended || _disposed) return meta.Status = MetadataStatus.Error;
        if (attributesHint != 0 && MetadataFlags.IsDehydrated(attributesHint)) return meta.Status = MetadataStatus.Skipped;

        var desc = new FILE_ID_DESCRIPTOR { Size = (uint)sizeof(FILE_ID_DESCRIPTOR), Type = 0, IdLow = fileId, IdHigh = 0 };
        nint h;
        int err;
        // The hint handle is used under the lock so ReleaseHandles (device removal, UI thread) cannot close it mid-call.
        lock (_hintLock)
        {
            nint hint = EnsureHintLocked();
            if (hint == 0) return meta.Status = MetadataStatus.Error;
            h = Kernel32.OpenFileById(hint, &desc, NtAccess.ReadAttributes, NtAccess.ShareAll, 0, OpenFlags);
            err = Marshal.GetLastPInvokeError();
            if ((h == Kernel32.InvalidHandle || h == 0) && err == Win32Error.NotSupported && SwitchHintToVolumeRootLocked())
            {
                hint = EnsureHintLocked();
                if (hint == 0) return meta.Status = MetadataStatus.Error;
                h = Kernel32.OpenFileById(hint, &desc, NtAccess.ReadAttributes, NtAccess.ShareAll, 0, OpenFlags);
                err = Marshal.GetLastPInvokeError();
            }
            if (h == Kernel32.InvalidHandle || h == 0) _lastError = err;
        }
        if (h == Kernel32.InvalidHandle || h == 0)
        {
            // A deleted id (or one whose sequence number no longer matches) fails with ERROR_INVALID_PARAMETER.
            return meta.Status = err switch
            {
                Win32Error.FileNotFound or Win32Error.PathNotFound or Win32Error.InvalidParameter => MetadataStatus.NotFound,
                Win32Error.AccessDenied => MetadataStatus.AccessDenied,
                _ => MetadataStatus.Error,
            };
        }
        try
        {
            meta.FileId = fileId;
            return meta.Status = FillFromHandle(h, ref meta, haveBasic: false);
        }
        finally
        {
            Kernel32.CloseHandle(h);
        }
    }

    public MetadataStatus TryQuery(string fullPath, out FileMetadata meta)
    {
        meta = default;
        meta.LinkCount = 1;
        if (_suspended || _disposed) return meta.Status = MetadataStatus.Error;
        string ext = PathNormalizer.ToExtended(fullPath);
        WIN32_FILE_ATTRIBUTE_DATA data;
        if (LiveNative.GetFileAttributesEx(ext, 0, &data) == 0)
        {
            int err = Marshal.GetLastPInvokeError();
            return meta.Status = err switch
            {
                Win32Error.FileNotFound or Win32Error.PathNotFound or 123 /* ERROR_INVALID_NAME */ or 161 /* BAD_PATHNAME */ => MetadataStatus.NotFound,
                Win32Error.AccessDenied => MetadataStatus.AccessDenied,
                _ => MetadataStatus.Error,
            };
        }

        uint attr = data.FileAttributes;
        bool isDir = (attr & FileAttr.Directory) != 0;
        meta.Attributes = attr;
        meta.IsDirectory = isDir;
        meta.MTime = data.LastWriteTime;
        meta.Size = isDir ? 0 : data.FileSize;

        if (MetadataFlags.IsDehydrated(attr))
        {
            // Placeholder: never opened. Size is the cloud EOF, nothing is allocated locally.
            meta.Alloc = 0;
            meta.Flags = MetadataFlags.FromAttributes(attr, 0, isDir);
            return meta.Status = MetadataStatus.Ok;
        }

        if (isDir && !WantFileIds)
        {
            meta.Flags = MetadataFlags.FromAttributes(attr, 0, true);
            return meta.Status = MetadataStatus.Ok;
        }

        nint h = Kernel32.CreateFileRaw(ext, NtAccess.ReadAttributes, NtAccess.ShareAll, 0, NtAccess.OpenExisting, OpenFlags, 0);
        if (h == Kernel32.InvalidHandle || h == 0)
        {
            int err = Marshal.GetLastPInvokeError();
            if (err is Win32Error.FileNotFound or Win32Error.PathNotFound) return meta.Status = MetadataStatus.NotFound;
            // Could not open (rare for READ_ATTRIBUTES): fall back to the attribute data.
            meta.Alloc = isDir ? 0 : ComputeAlloc(meta.Size, meta.Size, attr, 0, meta.Size);
            meta.Flags = MetadataFlags.FromAttributes(attr, 0, isDir);
            return meta.Status = MetadataStatus.Ok;
        }
        try
        {
            return meta.Status = FillFromHandle(h, ref meta, haveBasic: true);
        }
        finally
        {
            Kernel32.CloseHandle(h);
        }
    }

    // ---- handle queries ------------------------------------------------------------------------

    private MetadataStatus FillFromHandle(nint h, ref FileMetadata meta, bool haveBasic)
    {
        if (!haveBasic)
        {
            FILE_BASIC_INFO basic;
            if (Kernel32.GetFileInformationByHandleEx(h, FileInfoByHandleClass.Basic, &basic, (uint)sizeof(FILE_BASIC_INFO)) == 0)
            {
                _lastError = Marshal.GetLastPInvokeError();
                return MetadataStatus.Error;
            }
            meta.Attributes = basic.FileAttributes;
            meta.MTime = basic.LastWriteTime;
        }

        uint attr = meta.Attributes;
        FILE_STANDARD_INFO std;
        if (Kernel32.GetFileInformationByHandleEx(h, FileInfoByHandleClass.Standard, &std, (uint)sizeof(FILE_STANDARD_INFO)) == 0)
        {
            _lastError = Marshal.GetLastPInvokeError();
            return MetadataStatus.Error;
        }
        if (std.DeletePending != 0) return MetadataStatus.NotFound;
        bool isDir = std.Directory != 0 || (attr & FileAttr.Directory) != 0;
        meta.IsDirectory = isDir;
        meta.LinkCount = (ushort)Math.Clamp(std.NumberOfLinks, 1u, ushort.MaxValue);

        uint tag = 0;
        if ((attr & FileAttr.ReparsePoint) != 0)
        {
            FILE_ATTRIBUTE_TAG_INFO tagInfo;
            if (Kernel32.GetFileInformationByHandleEx(h, FileInfoByHandleClass.AttributeTag, &tagInfo, (uint)sizeof(FILE_ATTRIBUTE_TAG_INFO)) != 0)
                tag = tagInfo.ReparseTag;
        }
        meta.ReparseTag = tag;

        if (WantFileIds && meta.FileId == 0)
        {
            IO_STATUS_BLOCK iosb;
            ulong id;
            if (NtDll.NtQueryInformationFile(h, &iosb, &id, sizeof(ulong), FileInfoClass.Internal) == NtStatus.Success)
                meta.FileId = id;
        }

        if (isDir)
        {
            meta.Size = 0;
            meta.Alloc = 0;
            meta.Flags = MetadataFlags.FromAttributes(attr, tag, true);
            return MetadataStatus.Ok;
        }

        meta.Size = std.EndOfFile;
        long compressed = -1;
        bool needCompressed = (attr & (FileAttr.Compressed | FileAttr.SparseFile)) != 0 ||
                              (Policy == AllocationPolicy.Reported && tag == ReparseTag.Wof);
        if (needCompressed && !MetadataFlags.IsDehydrated(attr))
        {
            FILE_COMPRESSION_INFO ci;
            if (Kernel32.GetFileInformationByHandleEx(h, FileInfoByHandleClass.Compression, &ci, (uint)sizeof(FILE_COMPRESSION_INFO)) != 0)
                compressed = ci.CompressedFileSize;
        }

        // WOF (CompactOS) hides its reparse attribute and tag from this open too, but answers with the compressed size.
        // On NTFS a plain file never has AllocationSize < EndOfFile, so such a file is WOF-compressed: the directory
        // engine's rule (DirScan.FixAllocation), which flags it Wof (confirmed, as there, by a compressed size < EOF).
        bool hiddenWof = false;
        if (Policy == AllocationPolicy.Reported && _isNtfs && tag == 0 && std.EndOfFile > 0 && std.AllocationSize < std.EndOfFile &&
            (attr & (FileAttr.Compressed | FileAttr.SparseFile | FileAttr.ReparsePoint)) == 0 && !MetadataFlags.IsDehydrated(attr))
        {
            long size = std.AllocationSize;
            FILE_COMPRESSION_INFO ci;
            if (Kernel32.GetFileInformationByHandleEx(h, FileInfoByHandleClass.Compression, &ci, (uint)sizeof(FILE_COMPRESSION_INFO)) != 0)
                size = ci.CompressedFileSize;
            if (size < std.EndOfFile)
            {
                hiddenWof = true;
                compressed = size;
            }
        }

        NodeFlags flags = MetadataFlags.FromAttributes(attr, tag, false);
        if (hiddenWof) flags |= NodeFlags.Wof;
        long alloc = ComputeAlloc(std.EndOfFile, std.AllocationSize, attr, hiddenWof ? ReparseTag.Wof : tag, compressed);
        if (Policy == AllocationPolicy.Reported && _isNtfs && std.AllocationSize > 0 && std.AllocationSize < _cluster && compressed < 0)
            flags |= NodeFlags.Resident;
        meta.Alloc = alloc;
        meta.Flags = flags;
        return MetadataStatus.Ok;
    }

    private long ComputeAlloc(long eof, long reported, uint attr, uint tag, long compressed)
    {
        if (MetadataFlags.IsDehydrated(attr)) return 0;
        bool compressedOrSparse = (attr & (FileAttr.Compressed | FileAttr.SparseFile)) != 0;
        if (Policy == AllocationPolicy.ClusterRounded)
            return MetadataFlags.RoundUp(compressedOrSparse && compressed >= 0 ? compressed : eof, _cluster);

        if (compressed >= 0 && (compressedOrSparse || tag == ReparseTag.Wof))
            return MetadataFlags.RoundUp(compressed, _cluster);
        if (_isNtfs && reported > 0 && reported < _cluster) return 0; // resident in the MFT record
        return reported;
    }

    // ---- volume hint handle --------------------------------------------------------------------

    /// <summary>Re-targets the hint at the volume root (once). Returns false if it already is the root.</summary>
    private bool SwitchHintToVolumeRootLocked()
    {
        string root = VolumeInspector.GetVolumeRoot(_volumeHintPath);
        if (string.Equals(root.TrimEnd('\\'), _volumeHintPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return false;
        _volumeHintPath = root;
        CloseHint();
        return true;
    }

    private nint EnsureHintLocked()
    {
        if (_hint != 0 || _suspended || _disposed) return _hint;
        nint h = Kernel32.CreateFileRaw(PathNormalizer.ToExtended(_volumeHintPath), NtAccess.ReadAttributes, NtAccess.ShareAll, 0,
            NtAccess.OpenExisting, NtAccess.FlagBackupSemantics, 0);
        if (h == Kernel32.InvalidHandle) return 0;
        _hint = h;
        return h;
    }

    public void ReleaseHandles()
    {
        lock (_hintLock)
        {
            _suspended = true;
            CloseHint();
        }
    }

    public void ReacquireHandles()
    {
        lock (_hintLock) _suspended = false;
    }

    private void CloseHint()
    {
        nint h = Interlocked.Exchange(ref _hint, 0);
        if (h != 0) Kernel32.CloseHandle(h);
    }

    public void Dispose()
    {
        lock (_hintLock)
        {
            _disposed = true;
            CloseHint();
        }
    }
}
