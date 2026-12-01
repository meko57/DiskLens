using System.Runtime.InteropServices;

namespace DiskLens.Live.Interop;

// Blittable layouts of the Win32 structures used by the live watchers. Offsets are asserted in tests.

[StructLayout(LayoutKind.Sequential)]
internal struct FILE_BASIC_INFO
{
    public long CreationTime;
    public long LastAccessTime;
    public long LastWriteTime;
    public long ChangeTime;
    public uint FileAttributes;
    private uint _pad;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FILE_STANDARD_INFO
{
    public long AllocationSize;
    public long EndOfFile;
    public uint NumberOfLinks;
    public byte DeletePending;
    public byte Directory;
    private ushort _pad;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FILE_COMPRESSION_INFO
{
    public long CompressedFileSize;
    public ushort CompressionFormat;
    public byte CompressionUnitShift;
    public byte ChunkShift;
    public byte ClusterShift;
    private byte _r0, _r1, _r2;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FILE_ATTRIBUTE_TAG_INFO
{
    public uint FileAttributes;
    public uint ReparseTag;
}

/// <summary>WIN32_FILE_ATTRIBUTE_DATA (FILETIMEs are two DWORDs, so the struct is 4-byte aligned, 36 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct WIN32_FILE_ATTRIBUTE_DATA
{
    public uint FileAttributes;
    public uint CreationLow, CreationHigh;
    public uint AccessLow, AccessHigh;
    public uint WriteLow, WriteHigh;
    public uint SizeHigh, SizeLow;

    public readonly long LastWriteTime => (long)(((ulong)WriteHigh << 32) | WriteLow);
    public readonly long FileSize => (long)(((ulong)SizeHigh << 32) | SizeLow);
}

/// <summary>USN_JOURNAL_DATA_V2 (V0 is the first 56 bytes, V1 the first 60).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct USN_JOURNAL_DATA_V2
{
    public ulong UsnJournalID;
    public long FirstUsn;
    public long NextUsn;
    public long LowestValidUsn;
    public long MaxUsn;
    public ulong MaximumSize;
    public ulong AllocationDelta;
    public ushort MinSupportedMajorVersion;
    public ushort MaxSupportedMajorVersion;
    public uint Flags;
    public ulong RangeTrackChunkSize;
    public long RangeTrackFileSizeThreshold;
}

/// <summary>READ_USN_JOURNAL_DATA_V1 (44 bytes of fields, sizeof = 48 with tail padding, as in C).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct READ_USN_JOURNAL_DATA_V1
{
    public long StartUsn;
    public uint ReasonMask;
    public uint ReturnOnlyOnClose;
    public ulong Timeout;
    public ulong BytesToWaitFor;
    public ulong UsnJournalID;
    public ushort MinMajorVersion;
    public ushort MaxMajorVersion;
}

/// <summary>FILE_INFO_BY_HANDLE_CLASS values for GetFileInformationByHandleEx.</summary>
internal static class FileInfoByHandleClass
{
    public const int Basic = 0;
    public const int Standard = 1;
    public const int Compression = 8;
    public const int AttributeTag = 9;
}

internal static unsafe partial class LiveNative
{
    private const string Kernel = "kernel32.dll";

    public const uint FlagOpenNoRecall = 0x00100000;
    public const uint FileListDirectory = 0x1;
    public const uint WaitObject0 = 0;
    public const uint WaitTimeout = 258;
    public const uint Infinite = 0xFFFFFFFF;
    public const int ReadDirectoryNotifyInformation = 1;
    public const int ReadDirectoryNotifyExtendedInformation = 2;

    [LibraryImport(Kernel, SetLastError = true)]
    public static partial int ReadDirectoryChangesW(
        SafeHandle directory, void* buffer, uint bufferLength, int watchSubtree, uint notifyFilter,
        uint* bytesReturned, NativeOverlapped* overlapped, nint completionRoutine);

    [LibraryImport(Kernel, SetLastError = true)]
    public static partial int ReadDirectoryChangesExW(
        SafeHandle directory, void* buffer, uint bufferLength, int watchSubtree, uint notifyFilter,
        uint* bytesReturned, NativeOverlapped* overlapped, nint completionRoutine, int notifyInformationClass);

    [LibraryImport(Kernel, EntryPoint = "GetFileAttributesExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int GetFileAttributesEx(string fileName, int infoLevelId, WIN32_FILE_ATTRIBUTE_DATA* data);

    [LibraryImport(Kernel, EntryPoint = "CreateEventW", SetLastError = true)]
    public static partial nint CreateEvent(nint attributes, int manualReset, int initialState, nint name);

    [LibraryImport(Kernel, SetLastError = true)]
    public static partial int ResetEvent(nint handle);

    [LibraryImport(Kernel, SetLastError = true)]
    public static partial uint WaitForSingleObject(nint handle, uint milliseconds);
}
