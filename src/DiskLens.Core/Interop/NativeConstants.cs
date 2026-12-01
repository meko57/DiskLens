namespace DiskLens.Core.Interop;

/// <summary>NTSTATUS values used by the scanners. Compare as <c>int</c>.</summary>
public static class NtStatus
{
    public const int Success = 0;
    public const int Pending = 0x00000103;
    public const int BufferOverflow = unchecked((int)0x80000005);
    public const int NoMoreFiles = unchecked((int)0x80000006);
    public const int NotImplemented = unchecked((int)0xC0000002);
    public const int InvalidInfoClass = unchecked((int)0xC0000003);
    public const int InvalidParameter = unchecked((int)0xC000000D);
    public const int NoSuchFile = unchecked((int)0xC000000F);
    public const int InvalidDeviceRequest = unchecked((int)0xC0000010);
    public const int AccessDenied = unchecked((int)0xC0000022);
    public const int BufferTooSmall = unchecked((int)0xC0000023);
    public const int ObjectNameInvalid = unchecked((int)0xC0000033);
    public const int ObjectNameNotFound = unchecked((int)0xC0000034);
    public const int ObjectPathNotFound = unchecked((int)0xC000003A);
    public const int SharingViolation = unchecked((int)0xC0000043);
    public const int DeletePending = unchecked((int)0xC0000056);
    public const int NotSupported = unchecked((int)0xC00000BB);
    public const int NotADirectory = unchecked((int)0xC0000103);
    public const int Cancelled = unchecked((int)0xC0000120);
    public const int IoReparseTagNotHandled = unchecked((int)0xC0000279);

    public static bool IsError(int status) => status < 0 && (uint)status >= 0xC0000000u;
}

/// <summary>Win32 file-attribute bits (FILE_ATTRIBUTE_*).</summary>
public static class FileAttr
{
    public const uint ReadOnly = 0x1;
    public const uint Hidden = 0x2;
    public const uint System = 0x4;
    public const uint Directory = 0x10;
    public const uint Archive = 0x20;
    public const uint Device = 0x40;
    public const uint Normal = 0x80;
    public const uint Temporary = 0x100;
    public const uint SparseFile = 0x200;
    public const uint ReparsePoint = 0x400;
    public const uint Compressed = 0x800;
    public const uint Offline = 0x1000;
    public const uint NotContentIndexed = 0x2000;
    public const uint Encrypted = 0x4000;
    public const uint IntegrityStream = 0x8000;
    public const uint Virtual = 0x10000;
    public const uint NoScrubData = 0x20000;
    public const uint RecallOnOpen = 0x40000;
    public const uint Pinned = 0x80000;
    public const uint Unpinned = 0x100000;
    public const uint RecallOnDataAccess = 0x400000;
}

/// <summary>IO_REPARSE_TAG_* values and helpers.</summary>
public static class ReparseTag
{
    public const uint MountPoint = 0xA0000003;
    public const uint Symlink = 0xA000000C;
    public const uint Dedup = 0x80000013;
    public const uint Wof = 0x80000017;
    public const uint AppExecLink = 0x8000001B;
    public const uint ProjFs = 0x9000001C;
    public const uint LxSymlink = 0xA000001D;
    public const uint Cloud = 0x9000001A;

    /// <summary>True for name-surrogate tags (junctions, symlinks, ...) that must not be followed.</summary>
    public static bool IsNameSurrogate(uint tag) => (tag & 0x20000000u) != 0;

    /// <summary>Cloud Files tags (IO_REPARSE_TAG_CLOUD, CLOUD_1..F). Excludes ProjFS/WCI.</summary>
    public static bool IsCloud(uint tag) => (tag & 0xFFFF0FFFu) == Cloud;
}

/// <summary>Volume file-system flags (FILE_* from GetVolumeInformation).</summary>
public static class FsFlags
{
    public const uint CaseSensitiveSearch = 0x1;
    public const uint FileCompression = 0x10;
    public const uint SupportsSparseFiles = 0x40;
    public const uint SupportsReparsePoints = 0x80;
    public const uint SupportsHardLinks = 0x400000;
    public const uint SupportsOpenByFileId = 0x1000000;
    public const uint SupportsUsnJournal = 0x2000000;
    public const uint SupportsBlockRefcounting = 0x8000000;
}

/// <summary>Access masks, share modes, create flags and NtOpenFile options.</summary>
public static class NtAccess
{
    public const uint ListDirectory = 0x1;
    public const uint ReadData = 0x1;
    public const uint ReadEa = 0x8;
    public const uint ReadAttributes = 0x80;
    public const uint Synchronize = 0x100000;
    public const uint GenericRead = 0x80000000;

    public const uint ShareRead = 0x1;
    public const uint ShareWrite = 0x2;
    public const uint ShareDelete = 0x4;
    public const uint ShareAll = ShareRead | ShareWrite | ShareDelete;

    public const uint OpenExisting = 3;

    public const uint FlagBackupSemantics = 0x02000000;
    public const uint FlagOpenReparsePoint = 0x00200000;
    public const uint FlagOverlapped = 0x40000000;
    public const uint FlagNoBuffering = 0x20000000;

    // NtOpenFile / NtCreateFile CreateOptions
    public const uint OptDirectoryFile = 0x1;
    public const uint OptSynchronousIoNonAlert = 0x20;
    public const uint OptNonDirectoryFile = 0x40;
    public const uint OptOpenByFileId = 0x2000;
    public const uint OptOpenForBackupIntent = 0x4000;
    public const uint OptOpenReparsePoint = 0x200000;
    public const uint OptOpenNoRecall = 0x400000;

    public const uint ObjCaseInsensitive = 0x40;
}

/// <summary>NtQueryDirectoryFileEx QueryFlags.</summary>
public static class QueryFlags
{
    public const uint RestartScan = 0x1;
    public const uint ReturnSingleEntry = 0x2;
    public const uint IndexSpecified = 0x4;
    public const uint ReturnOnDiskEntriesOnly = 0x8;
    public const uint NoCursorUpdate = 0x10;
}

/// <summary>FILE_INFORMATION_CLASS values.</summary>
public static class FileInfoClass
{
    public const int Directory = 1;
    public const int FullDirectory = 2;
    public const int BothDirectory = 3;
    public const int Basic = 4;
    public const int Standard = 5;
    public const int Internal = 6;
    public const int Compression = 28;
    public const int IdBothDirectory = 37;
    public const int IdFullDirectory = 38;
    public const int IdExtdDirectory = 60;
    public const int IdExtdBothDirectory = 63;
}

/// <summary>DeviceIoControl codes.</summary>
public static class IoCtl
{
    public const uint FsctlGetNtfsVolumeData = 0x00090064;
    public const uint FsctlGetNtfsFileRecord = 0x00090068;
    public const uint FsctlGetRetrievalPointers = 0x00090073;
    public const uint FsctlGetReparsePoint = 0x000900A8;
    public const uint FsctlEnumUsnData = 0x000900B3;
    public const uint FsctlReadUsnJournal = 0x000900BB;
    public const uint FsctlQueryUsnJournal = 0x000900F4;
    public const uint IoctlStorageQueryProperty = 0x002D1400;
}

/// <summary>Win32 error codes.</summary>
public static class Win32Error
{
    public const int Success = 0;
    public const int FileNotFound = 2;
    public const int PathNotFound = 3;
    public const int AccessDenied = 5;
    public const int InvalidHandle = 6;
    public const int InvalidFunction = 1;
    public const int SharingViolation = 32;
    public const int NotSupported = 50;
    public const int InvalidParameter = 87;
    public const int InsufficientBuffer = 122;
    public const int MoreData = 234;
    public const int OperationAborted = 995;
    public const int IoPending = 997;
    public const int NotifyEnumDir = 1022;
    public const int Cancelled = 1223;
    public const int JournalDeleteInProgress = 1178;
    public const int JournalNotActive = 1179;
    public const int JournalEntryDeleted = 1181;
    public const int HandleEof = 38;
}
