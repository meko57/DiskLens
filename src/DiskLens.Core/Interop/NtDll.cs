using System.Runtime.InteropServices;

namespace DiskLens.Core.Interop;

[StructLayout(LayoutKind.Sequential)]
public unsafe struct UNICODE_STRING
{
    public ushort Length;        // bytes, without terminator
    public ushort MaximumLength; // bytes
    public char* Buffer;

    public static UNICODE_STRING FromSpan(char* p, int charLength) => new()
    {
        Length = checked((ushort)(charLength * 2)),
        MaximumLength = checked((ushort)(charLength * 2)),
        Buffer = p,
    };
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct OBJECT_ATTRIBUTES
{
    public uint Length;
    public nint RootDirectory;
    public UNICODE_STRING* ObjectName;
    public uint Attributes;
    public void* SecurityDescriptor;
    public void* SecurityQualityOfService;

    public static OBJECT_ATTRIBUTES Create(nint rootDirectory, UNICODE_STRING* name, uint attributes = 0) => new()
    {
        Length = (uint)sizeof(OBJECT_ATTRIBUTES),
        RootDirectory = rootDirectory,
        ObjectName = name,
        Attributes = attributes,
    };
}

[StructLayout(LayoutKind.Sequential)]
public struct IO_STATUS_BLOCK
{
    public nint Status;        // NTSTATUS (union with Pointer)
    public nuint Information;
}

/// <summary>ntdll.dll entry points. All return NTSTATUS.</summary>
public static unsafe partial class NtDll
{
    private const string Lib = "ntdll.dll";

    [LibraryImport(Lib)]
    public static partial int NtOpenFile(
        out nint fileHandle,
        uint desiredAccess,
        OBJECT_ATTRIBUTES* objectAttributes,
        IO_STATUS_BLOCK* ioStatusBlock,
        uint shareAccess,
        uint openOptions);

    [LibraryImport(Lib)]
    public static partial int NtCreateFile(
        out nint fileHandle,
        uint desiredAccess,
        OBJECT_ATTRIBUTES* objectAttributes,
        IO_STATUS_BLOCK* ioStatusBlock,
        long* allocationSize,
        uint fileAttributes,
        uint shareAccess,
        uint createDisposition,
        uint createOptions,
        void* eaBuffer,
        uint eaLength);

    [LibraryImport(Lib)]
    public static partial int NtQueryDirectoryFileEx(
        nint fileHandle,
        nint eventHandle,
        nint apcRoutine,
        nint apcContext,
        IO_STATUS_BLOCK* ioStatusBlock,
        void* fileInformation,
        uint length,
        int fileInformationClass,
        uint queryFlags,
        UNICODE_STRING* fileName);

    [LibraryImport(Lib)]
    public static partial int NtQueryDirectoryFile(
        nint fileHandle,
        nint eventHandle,
        nint apcRoutine,
        nint apcContext,
        IO_STATUS_BLOCK* ioStatusBlock,
        void* fileInformation,
        uint length,
        int fileInformationClass,
        byte returnSingleEntry,
        UNICODE_STRING* fileName,
        byte restartScan);

    [LibraryImport(Lib)]
    public static partial int NtQueryInformationFile(
        nint fileHandle,
        IO_STATUS_BLOCK* ioStatusBlock,
        void* fileInformation,
        uint length,
        int fileInformationClass);

    [LibraryImport(Lib)]
    public static partial int NtClose(nint handle);

    [LibraryImport(Lib)]
    public static partial uint RtlNtStatusToDosError(int status);

    /// <summary>PHCM_* : 0 = disguise placeholders, 1 = expose (per thread), 2 = expose placeholders (process).</summary>
    [LibraryImport(Lib)]
    public static partial sbyte RtlSetProcessPlaceholderCompatibilityMode(sbyte mode);

    public const sbyte PhcmExposePlaceholders = 2;

    /// <summary>Calls RtlSetProcessPlaceholderCompatibilityMode(PHCM_EXPOSE_PLACEHOLDERS); safe on old Windows.</summary>
    public static bool TryExposePlaceholders()
    {
        try { return RtlSetProcessPlaceholderCompatibilityMode(PhcmExposePlaceholders) >= 0; }
        catch (EntryPointNotFoundException) { return false; }
    }
}
