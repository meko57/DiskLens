using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiskLens.Core.Interop;

[StructLayout(LayoutKind.Sequential)]
public struct FILE_ID_DESCRIPTOR
{
    public uint Size;          // sizeof(FILE_ID_DESCRIPTOR) = 24
    public int Type;           // 0 = FileIdType (64-bit), 2 = ExtendedFileIdType (128-bit)
    public ulong IdLow;        // union: FileId (LARGE_INTEGER) / ObjectId / ExtendedFileId (16 bytes)
    public ulong IdHigh;
}

/// <summary>kernel32.dll entry points. BOOL results are returned as int (non-zero = success).</summary>
public static unsafe partial class Kernel32
{
    private const string Lib = "kernel32.dll";

    public static readonly nint InvalidHandle = -1;

    public const uint MemCommit = 0x1000;
    public const uint MemReserve = 0x2000;
    public const uint MemDecommit = 0x4000;
    public const uint MemRelease = 0x8000;
    public const uint PageNoAccess = 0x01;
    public const uint PageReadWrite = 0x04;

    [LibraryImport(Lib, SetLastError = true)]
    public static partial void* VirtualAlloc(void* address, nuint size, uint allocationType, uint protect);

    [LibraryImport(Lib, SetLastError = true)]
    public static partial int VirtualFree(void* address, nuint size, uint freeType);

    [LibraryImport(Lib, EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode, nint securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [LibraryImport(Lib, EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateFileRaw(
        string fileName, uint desiredAccess, uint shareMode, nint securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [LibraryImport(Lib, SetLastError = true)]
    public static partial int CloseHandle(nint handle);

    [LibraryImport(Lib, SetLastError = true)]
    public static partial int DeviceIoControl(
        SafeHandle device, uint ioControlCode, void* inBuffer, uint inBufferSize,
        void* outBuffer, uint outBufferSize, out uint bytesReturned, NativeOverlapped* overlapped);

    [LibraryImport(Lib, EntryPoint = "DeviceIoControl", SetLastError = true)]
    public static partial int DeviceIoControlRaw(
        nint device, uint ioControlCode, void* inBuffer, uint inBufferSize,
        void* outBuffer, uint outBufferSize, out uint bytesReturned, NativeOverlapped* overlapped);

    [LibraryImport(Lib, SetLastError = true)]
    public static partial int GetOverlappedResult(nint file, NativeOverlapped* overlapped, out uint bytesTransferred, int wait);

    [LibraryImport(Lib, EntryPoint = "GetVolumePathNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int GetVolumePathName(string fileName, char* volumePathName, uint bufferLength);

    [LibraryImport(Lib, EntryPoint = "GetVolumeNameForVolumeMountPointW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int GetVolumeNameForVolumeMountPoint(string volumeMountPoint, char* volumeName, uint bufferLength);

    [LibraryImport(Lib, EntryPoint = "GetVolumeInformationW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int GetVolumeInformation(
        string rootPathName, char* volumeNameBuffer, uint volumeNameSize,
        out uint volumeSerialNumber, out uint maximumComponentLength, out uint fileSystemFlags,
        char* fileSystemNameBuffer, uint fileSystemNameSize);

    [LibraryImport(Lib, EntryPoint = "GetDiskFreeSpaceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int GetDiskFreeSpace(
        string rootPathName, out uint sectorsPerCluster, out uint bytesPerSector,
        out uint numberOfFreeClusters, out uint totalNumberOfClusters);

    [LibraryImport(Lib, EntryPoint = "GetDiskFreeSpaceExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int GetDiskFreeSpaceEx(
        string directoryName, out ulong freeBytesAvailableToCaller, out ulong totalNumberOfBytes, out ulong totalNumberOfFreeBytes);

    [LibraryImport(Lib, EntryPoint = "GetDriveTypeW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint GetDriveType(string rootPathName);

    public const uint FileNameNormalized = 0x0;
    public const uint VolumeNameDos = 0x0;
    public const uint VolumeNameGuid = 0x1;

    [LibraryImport(Lib, EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    public static partial uint GetFinalPathNameByHandle(SafeHandle file, char* filePath, uint filePathLength, uint flags);

    [LibraryImport(Lib, EntryPoint = "GetLongPathNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint GetLongPathName(string shortPath, char* longPath, uint bufferLength);

    [LibraryImport(Lib, EntryPoint = "GetCompressedFileSizeW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint GetCompressedFileSize(string fileName, out uint fileSizeHigh);

    [LibraryImport(Lib, SetLastError = true)]
    public static partial nint OpenFileById(
        nint volumeHint, FILE_ID_DESCRIPTOR* fileId, uint desiredAccess, uint shareMode,
        nint securityAttributes, uint flagsAndAttributes);

    [LibraryImport(Lib, SetLastError = true)]
    public static partial int GetFileInformationByHandleEx(nint file, int fileInformationClass, void* buffer, uint bufferSize);

    [LibraryImport(Lib, SetLastError = true)]
    public static partial int CancelIoEx(nint file, NativeOverlapped* overlapped);

    [LibraryImport(Lib, SetLastError = true)]
    public static partial int CancelSynchronousIo(nint thread);

    [LibraryImport(Lib)]
    public static partial nint GetCurrentThread();

    [LibraryImport(Lib)]
    public static partial nint GetCurrentProcess();

    public const uint DuplicateSameAccess = 0x2;

    [LibraryImport(Lib, SetLastError = true)]
    public static partial int DuplicateHandle(
        nint sourceProcess, nint sourceHandle, nint targetProcess, out nint targetHandle,
        uint desiredAccess, int inheritHandle, uint options);

    /// <summary>Returns a real (duplicated) handle for the calling thread; close with CloseHandle.</summary>
    public static nint DuplicateCurrentThreadHandle()
    {
        nint proc = GetCurrentProcess();
        return DuplicateHandle(proc, GetCurrentThread(), proc, out nint h, 0, 0, DuplicateSameAccess) != 0 ? h : 0;
    }
}
