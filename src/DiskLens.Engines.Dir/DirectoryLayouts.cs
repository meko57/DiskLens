using DiskLens.Core.Interop;

namespace DiskLens.Engines.Dir;

/// <summary>How directories are enumerated on a volume. Ordered from preferred to last resort.</summary>
public enum DirEnumMode
{
    /// <summary>NtQueryDirectoryFileEx class 60 FileIdExtdDirectoryInformation (128-bit id + reparse tag).</summary>
    IdExtd = 0,
    /// <summary>Class 37 FileIdBothDirectoryInformation (64-bit id; reparse tag in EaSize).</summary>
    IdBoth = 1,
    /// <summary>Class 2 FileFullDirectoryInformation (no id, so no hard-link de-duplication).</summary>
    Full = 2,
    /// <summary>Path-based FindFirstFileExW(FindExInfoBasic, FIND_FIRST_EX_LARGE_FETCH).</summary>
    FindFirst = 3,
}

/// <summary>
/// Field offsets of the directory information classes, verified against the SDK headers (ntifs.h) and by
/// <c>LayoutTests</c> against FILE_ID_INFORMATION / File APIs on a live NTFS volume.
/// </summary>
internal static class DirLayout
{
    // Shared prefix of FILE_FULL_DIR / FILE_ID_BOTH_DIR / FILE_ID_EXTD_DIR information.
    public const int NextEntryOffset = 0x00;
    public const int FileIndex = 0x04;
    public const int CreationTime = 0x08;
    public const int LastAccessTime = 0x10;
    public const int LastWriteTime = 0x18;
    public const int ChangeTime = 0x20;
    public const int EndOfFile = 0x28;
    public const int AllocationSize = 0x30;
    public const int FileAttributes = 0x38;
    public const int FileNameLength = 0x3C; // bytes
    public const int EaSize = 0x40;         // reparse tag for reparse points (classes 2 and 37)

    // FILE_ID_EXTD_DIR_INFORMATION (class 60)
    public const int ExtdReparsePointTag = 0x44;
    public const int ExtdFileId = 0x48;     // FILE_ID_128 (low 64 bits first)
    public const int ExtdFileName = 0x58;

    // FILE_ID_BOTH_DIR_INFORMATION (class 37): ShortNameLength@0x44, ShortName[12]@0x46, FileId@0x60
    public const int BothFileId = 0x60;
    public const int BothFileName = 0x68;

    // FILE_FULL_DIR_INFORMATION (class 2)
    public const int FullFileName = 0x44;

    public static int InfoClass(DirEnumMode mode) => mode switch
    {
        DirEnumMode.IdExtd => FileInfoClass.IdExtdDirectory,
        DirEnumMode.IdBoth => FileInfoClass.IdBothDirectory,
        _ => FileInfoClass.FullDirectory,
    };

    /// <summary>Statuses that mean "this information class / flag is not supported here": switch to the next mode.</summary>
    public static bool IsFallbackTrigger(int status) =>
        status is NtStatus.InvalidInfoClass or NtStatus.InvalidParameter or NtStatus.NotSupported
            or NtStatus.NotImplemented or NtStatus.InvalidDeviceRequest;
}
