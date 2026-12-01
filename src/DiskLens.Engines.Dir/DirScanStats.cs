using System.Collections.Concurrent;
using DiskLens.Core.Scanning;

namespace DiskLens.Engines.Dir;

/// <summary>When the engine opens a file to read its real on-disk size (FileCompressionInformation, class 28).</summary>
public enum CompressedSizeQuery
{
    /// <summary>
    /// Default. Measured on NTFS (Windows 11 build 26200, see <c>Measurement_Class60AllocationSize_vs_CompressedFileSize</c>):
    /// the class-60 <c>AllocationSize</c> of LZNT1-compressed and sparse files already equals <c>CompressedFileSize</c>,
    /// so only WOF/CompactOS files are opened. The WOF filter hides their reparse attribute and tag from directory
    /// listings and the entry reports <c>AllocationSize</c> 0, so on NTFS every file with
    /// <c>AllocationSize &lt; EndOfFile</c> (and no compressed/sparse/reparse attribute) is opened as a WOF suspect.
    /// On NTFS with directory-entry sizes this is the same as <see cref="WofOnly"/>; on other file systems and in the
    /// path-based FindFirstFileExW mode (no AllocationSize there) the full <see cref="Gated"/> rule applies.
    /// </summary>
    Auto = 0,
    /// <summary>The full gate from the design: (COMPRESSED and FILE_FILE_COMPRESSION) or (SPARSE and SUPPORTS_SPARSE) or WOF.</summary>
    Gated = 1,
    /// <summary>Only WOF-tagged files and WOF suspects (AllocationSize &lt; EndOfFile on NTFS).</summary>
    WofOnly = 2,
    /// <summary>Never open files (directory-entry AllocationSize only). For measurements.</summary>
    Never = 3,
}

/// <summary>Engine tuning knobs (defaults are what the app uses; tests/bench override them).</summary>
public sealed record DirEngineSettings
{
    public CompressedSizeQuery CompressedSize { get; init; } = CompressedSizeQuery.Auto;
    /// <summary>Start at this enumeration mode instead of the cached/best one (tests force fallbacks with it).</summary>
    public DirEnumMode? StartMode { get; init; }
    /// <summary>Pass SL_RETURN_ON_DISK_ENTRIES_ONLY (dropped automatically if the file system rejects it).</summary>
    public bool ReturnOnDiskEntriesOnly { get; init; } = true;
    /// <summary>Remember the working enumeration mode per volume (GUID path or UNC root) across scans.</summary>
    public bool UseVolumeModeCache { get; init; } = true;
    /// <summary>Re-query hard-link groups whose directory entries disagree on size (stale entries) at the end of the scan.</summary>
    public bool RequeryStaleHardLinks { get; init; } = true;
}

/// <summary>Diagnostics of one directory-engine run (bench / tests / status details).</summary>
public sealed record DirScanStats
{
    public int Threads { get; init; }
    public StorageInfo Storage { get; init; }
    public DirEnumMode Mode { get; init; }
    public bool OnDiskEntriesOnly { get; init; }
    public bool HardLinkIds { get; init; }
    public long Directories { get; init; }
    public long Entries { get; init; }
    public long OpenFailures { get; init; }
    public long CompressedQueries { get; init; }
    public long MountPointReads { get; init; }
    public long HandlesOpened { get; init; }
    public int PeakOpenHandles { get; init; }

    /// <summary>Most parent-handle slots in use at once (parents with children left to open).</summary>
    public long PeakHandleTickets { get; init; }
    /// <summary>Handles still registered after the workers stopped (closed by the safety sweep; expected 0).</summary>
    public int HandlesLeaked { get; init; }
    public int HardLinkGroups { get; init; }
    public int StaleLinkRequeries { get; init; }
    /// <summary>Links whose counted/secondary state changed when the deterministic primary rule was applied.</summary>
    public int HardLinkFlips { get; init; }
    /// <summary>Time the hard-link pass held the store's write lock.</summary>
    public double HardLinkLockMs { get; init; }
    public double EnumerateMs { get; init; }
    public double HardLinkFixMs { get; init; }
    public bool Cancelled { get; init; }
    public bool OutOfMemory { get; init; }
}

/// <summary>Working enumeration mode per volume (keyed by volume GUID path or UNC root).</summary>
internal static class VolumeModeCache
{
    private static readonly ConcurrentDictionary<string, (DirEnumMode Mode, bool NoOnDiskFlag)> s_modes = new(StringComparer.OrdinalIgnoreCase);

    public static string KeyOf(VolumeInfo volume) => volume.VolumeGuidPath ?? volume.RootPath;

    public static bool TryGet(VolumeInfo volume, out DirEnumMode mode, out bool noOnDiskFlag)
    {
        if (s_modes.TryGetValue(KeyOf(volume), out var v))
        {
            mode = v.Mode;
            noOnDiskFlag = v.NoOnDiskFlag;
            return true;
        }
        mode = DirEnumMode.IdExtd;
        noOnDiskFlag = false;
        return false;
    }

    public static void Set(VolumeInfo volume, DirEnumMode mode, bool noOnDiskFlag) => s_modes[KeyOf(volume)] = (mode, noOnDiskFlag);

    public static void Clear() => s_modes.Clear();
}
