using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DiskLens.Core.Interop;

namespace DiskLens.Engines.Dir;

/// <summary>
/// Native declarations the directory engine needs beyond Core's interop (blittable signatures only;
/// this assembly disables runtime marshalling).
/// </summary>
internal static unsafe partial class DirInterop
{
    private const string Kernel32Lib = "kernel32.dll";

    // ---- FindFirstFileExW (path-based last-resort enumeration) ---------------------------------------
    public const int FindExInfoBasic = 1;
    public const int FindExSearchNameMatch = 0;
    public const uint FindFirstExLargeFetch = 0x2;
    public const int ErrorNoMoreFiles = 18;

    /// <summary>Size of WIN32_FIND_DATAW.</summary>
    public const int Win32FindDataSize = 592;

    // WIN32_FIND_DATAW offsets (FILETIMEs are only 4-byte aligned).
    public const int FdAttributes = 0;
    public const int FdLastWriteTime = 20;
    public const int FdSizeHigh = 28;
    public const int FdSizeLow = 32;
    public const int FdReserved0 = 36; // reparse tag when FILE_ATTRIBUTE_REPARSE_POINT is set
    public const int FdFileName = 44;  // WCHAR[260]

    [LibraryImport(Kernel32Lib, EntryPoint = "FindFirstFileExW", SetLastError = true)]
    public static partial nint FindFirstFileEx(char* fileName, int infoLevel, void* findData, int searchOp, void* searchFilter, uint additionalFlags);

    [LibraryImport(Kernel32Lib, EntryPoint = "FindNextFileW", SetLastError = true)]
    public static partial int FindNextFile(nint findFile, void* findData);

    [LibraryImport(Kernel32Lib)]
    public static partial int FindClose(nint findFile);

    [LibraryImport(Kernel32Lib, EntryPoint = "CreateFileW", SetLastError = true)]
    public static partial nint CreateFile(char* fileName, uint desiredAccess, uint shareMode, nint securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [LibraryImport(Kernel32Lib, EntryPoint = "GetCompressedFileSizeW", SetLastError = true)]
    public static partial uint GetCompressedFileSize(char* fileName, uint* fileSizeHigh);

    /// <summary>CreateFileW on a managed string (null-terminated copy on the stack or heap).</summary>
    public static nint CreateFile(string path, uint access, uint share, uint disposition, uint flags)
    {
        fixed (char* p = path) // string literals/instances are null-terminated
            return CreateFile(p, access, share, 0, disposition, flags, 0);
    }

    public static long GetCompressedFileSize(string path, long fallback)
    {
        uint hi;
        uint lo;
        fixed (char* p = path) lo = GetCompressedFileSize(p, &hi);
        if (lo == 0xFFFFFFFF && Marshal.GetLastPInvokeError() != 0) return fallback;
        return ((long)hi << 32) | lo;
    }

    // ---- ntdll availability ------------------------------------------------------------------------
    private static int s_hasQueryEx = -1;

    /// <summary>True when ntdll exports NtQueryDirectoryFileEx (Windows 10 1709+).</summary>
    public static bool HasQueryDirectoryFileEx
    {
        get
        {
            int v = Volatile.Read(ref s_hasQueryEx);
            if (v < 0)
            {
                v = NativeLibrary.TryLoad("ntdll.dll", out nint lib) && NativeLibrary.TryGetExport(lib, "NtQueryDirectoryFileEx", out _) ? 1 : 0;
                Volatile.Write(ref s_hasQueryEx, v);
            }
            return v == 1;
        }
    }

    /// <summary>Maps the Win32 errors seen by the path-based fallback to NTSTATUS values for <c>ScanError</c>.</summary>
    public static int Win32ToNtStatus(int error) => error switch
    {
        Win32Error.AccessDenied => NtStatus.AccessDenied,
        Win32Error.FileNotFound => NtStatus.ObjectNameNotFound,
        Win32Error.PathNotFound => NtStatus.ObjectPathNotFound,
        Win32Error.SharingViolation => NtStatus.SharingViolation,
        Win32Error.InvalidParameter => NtStatus.InvalidParameter,
        Win32Error.NotSupported => NtStatus.NotSupported,
        Win32Error.InvalidFunction => NtStatus.InvalidDeviceRequest,
        Win32Error.OperationAborted => NtStatus.Cancelled,
        267 /* ERROR_DIRECTORY */ => NtStatus.NotADirectory,
        303 /* ERROR_DELETE_PENDING */ => NtStatus.DeletePending,
        _ => unchecked((int)0xC0000001), // STATUS_UNSUCCESSFUL
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsDotOrDotDot(char* name, int length) =>
        (length == 1 && name[0] == '.') || (length == 2 && name[0] == '.' && name[1] == '.');
}

/// <summary>NtQueryInformationFile results used by the engine.</summary>
internal static unsafe class FileQueries
{
    /// <summary>FILE_ID_INFORMATION (class 59): VolumeSerialNumber u64 @0, FileId (128-bit) @8.</summary>
    public const int FileIdInformationClass = 59;

    /// <summary>FILE_BASIC_INFORMATION: CreationTime@0, LastAccessTime@8, LastWriteTime@0x10, ChangeTime@0x18, FileAttributes@0x20.</summary>
    public static bool TryGetBasic(nint handle, out long lastWriteTime, out uint attributes)
    {
        byte* buf = stackalloc byte[48];
        IO_STATUS_BLOCK iosb;
        int st = NtDll.NtQueryInformationFile(handle, &iosb, buf, 40, FileInfoClass.Basic);
        if (st < 0)
        {
            lastWriteTime = 0;
            attributes = 0;
            return false;
        }
        lastWriteTime = *(long*)(buf + 0x10);
        attributes = *(uint*)(buf + 0x20);
        return true;
    }

    /// <summary>128-bit file id (class 59), falling back to the 64-bit FileInternalInformation (class 6).</summary>
    public static bool TryGetFileId(nint handle, out ulong low, out ulong high)
    {
        byte* buf = stackalloc byte[32];
        IO_STATUS_BLOCK iosb;
        if (NtDll.NtQueryInformationFile(handle, &iosb, buf, 24, FileIdInformationClass) >= 0)
        {
            low = *(ulong*)(buf + 8);
            high = *(ulong*)(buf + 16);
            return true;
        }
        if (NtDll.NtQueryInformationFile(handle, &iosb, buf, 8, FileInfoClass.Internal) >= 0)
        {
            low = *(ulong*)buf;
            high = 0;
            return true;
        }
        low = high = 0;
        return false;
    }

    /// <summary>FILE_STANDARD_INFORMATION: AllocationSize@0, EndOfFile@8, NumberOfLinks@0x10, DeletePending@0x14, Directory@0x15.</summary>
    public static bool TryGetStandard(nint handle, out long allocation, out long endOfFile, out uint links)
    {
        byte* buf = stackalloc byte[32];
        IO_STATUS_BLOCK iosb;
        if (NtDll.NtQueryInformationFile(handle, &iosb, buf, 24, FileInfoClass.Standard) < 0)
        {
            allocation = endOfFile = 0;
            links = 0;
            return false;
        }
        allocation = *(long*)buf;
        endOfFile = *(long*)(buf + 8);
        links = *(uint*)(buf + 0x10);
        return true;
    }

    /// <summary>FILE_COMPRESSION_INFORMATION (class 28): CompressedFileSize i64 @0 (16-byte struct).</summary>
    public static bool TryGetCompressedSize(nint handle, out long compressedSize)
    {
        byte* buf = stackalloc byte[16];
        IO_STATUS_BLOCK iosb;
        if (NtDll.NtQueryInformationFile(handle, &iosb, buf, 16, FileInfoClass.Compression) < 0)
        {
            compressedSize = 0;
            return false;
        }
        compressedSize = *(long*)buf;
        return true;
    }
}
