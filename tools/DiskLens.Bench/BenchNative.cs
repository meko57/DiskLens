using System.Runtime.InteropServices;
using DiskLens.Core.Interop;
using DiskLens.Core.Scanning;

namespace DiskLens.Bench;

/// <summary>What the file system says about one path right now (used to explain compare differences).</summary>
internal readonly record struct DiskState(bool Exists, bool IsDirectory, uint Attributes, long Size, long CreationTime, long LastWriteTime)
{
    /// <summary>The entry exists (it was not "not found") but neither its attributes nor its directory entry could be read.</summary>
    public bool Unreadable { get; init; }

    /// <summary>
    /// The open-file view could not be read (sharing violation: paging files, exclusively open files), so the values
    /// come from the parent's directory index entry, which may itself be the stale copy.
    /// </summary>
    public bool FromDirectoryEntry { get; init; }
}

/// <summary>Path-based queries the compare command uses to verify a classification against the disk.</summary>
internal static unsafe partial class BenchNative
{
    private const string Kernel = "kernel32.dll";
    private const int GetFileExInfoStandard = 0;
    private const int FindExInfoBasic = 1;
    private const int FindExSearchNameMatch = 0;
    private const int FileStandardInfoClass = 1; // FILE_INFO_BY_HANDLE_CLASS.FileStandardInfo
    private const uint FlagOpenNoRecall = 0x00100000;

    /// <summary>WIN32_FILE_ATTRIBUTE_DATA (FILETIMEs as DWORD pairs: the struct is 4-byte aligned, 36 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeData
    {
        public uint Attributes;
        public uint CreationLow, CreationHigh;
        public uint AccessLow, AccessHigh;
        public uint WriteLow, WriteHigh;
        public uint SizeHigh, SizeLow;
    }

    /// <summary>WIN32_FIND_DATAW (592 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FindData
    {
        public uint Attributes;
        public uint CreationLow, CreationHigh;
        public uint AccessLow, AccessHigh;
        public uint WriteLow, WriteHigh;
        public uint SizeHigh, SizeLow;
        public uint Reserved0, Reserved1;
        public fixed char FileName[260];
        public fixed char AlternateFileName[14];
    }

    /// <summary>FILE_STANDARD_INFO (24 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [LibraryImport(Kernel, EntryPoint = "GetFileAttributesExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetFileAttributesEx(string fileName, int infoLevel, FileAttributeData* data);

    [LibraryImport(Kernel, EntryPoint = "FindFirstFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindFirstFileEx(string fileName, int infoLevel, FindData* data, int searchOp, nint filter, uint flags);

    [LibraryImport(Kernel)]
    private static partial int FindClose(nint handle);

    [LibraryImport(Kernel, EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateHardLinkNative(string fileName, string existingFileName, nint securityAttributes);

    /// <summary>Creates a hard link (selftest fixture).</summary>
    public static bool CreateHardLink(string link, string existing) =>
        CreateHardLinkNative(PathNormalizer.ToExtended(link), PathNormalizer.ToExtended(existing), 0) != 0;

    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;

    /// <summary>
    /// Current attributes, size and times of <paramref name="fullPath"/> (the open-file view, not the directory entry).
    /// When the attributes cannot be read for another reason than "not found" (access denied), the directory entry
    /// is used instead, so an unreadable entry is never mistaken for a deleted one.
    /// </summary>
    public static DiskState Query(string fullPath)
    {
        string ext = PathNormalizer.ToExtended(fullPath);
        FileAttributeData d;
        if (GetFileAttributesEx(ext, GetFileExInfoStandard, &d) != 0)
        {
            return new DiskState(true, (d.Attributes & FileAttr.Directory) != 0, d.Attributes,
                ((long)d.SizeHigh << 32) | d.SizeLow,
                ((long)d.CreationHigh << 32) | d.CreationLow,
                ((long)d.WriteHigh << 32) | d.WriteLow);
        }
        int error = Marshal.GetLastPInvokeError();
        if (error is ErrorFileNotFound or ErrorPathNotFound) return default;
        FindData f;
        nint h = FindFirstFileEx(ext, FindExInfoBasic, &f, FindExSearchNameMatch, 0, 0);
        if (h == -1 || h == 0) return new DiskState(true, false, 0, -1, 0, 0) { Unreadable = true, FromDirectoryEntry = true };
        FindClose(h);
        return new DiskState(true, (f.Attributes & FileAttr.Directory) != 0, f.Attributes,
            ((long)f.SizeHigh << 32) | f.SizeLow,
            ((long)f.CreationHigh << 32) | f.CreationLow,
            ((long)f.WriteHigh << 32) | f.WriteLow) { FromDirectoryEntry = true };
    }

    private const int FileDirectoryInformationClass = 1; // FILE_DIRECTORY_INFORMATION

    /// <summary>
    /// EndOfFile and AllocationSize recorded in the parent directory's index entry for <paramref name="fullPath"/>
    /// (NtQueryDirectoryFile with the leaf name as the filter, the same source the directory engine reads; FindFirstFile
    /// reports no allocation). May be stale for open files.
    /// </summary>
    public static bool TryGetDirectoryEntry(string fullPath, out long size, out long allocation)
    {
        size = 0;
        allocation = 0;
        string trimmed = fullPath.TrimEnd('\\');
        int slash = trimmed.LastIndexOf('\\');
        if (slash < 0 || slash == trimmed.Length - 1) return false;
        string parent = trimmed[..(slash + 1)];
        string leaf = trimmed[(slash + 1)..];
        if (leaf.Length == 0 || leaf.Length > 255) return false;
        nint h = Kernel32.CreateFileRaw(PathNormalizer.ToExtended(parent), NtAccess.ListDirectory | NtAccess.Synchronize, NtAccess.ShareAll, 0,
            NtAccess.OpenExisting, NtAccess.FlagBackupSemantics, 0);
        if (h == Kernel32.InvalidHandle || h == 0) return false;
        try
        {
            const int BufferLongs = (64 + 2 * 256) / 8 + 2; // 8-byte aligned FILE_DIRECTORY_INFORMATION + a 255-char name
            long* buf = stackalloc long[BufferLongs];
            fixed (char* p = leaf)
            {
                var name = UNICODE_STRING.FromSpan(p, leaf.Length);
                IO_STATUS_BLOCK iosb;
                // Synchronous handle (no FILE_FLAG_OVERLAPPED): the call completes before it returns.
                int st = NtDll.NtQueryDirectoryFile(h, 0, 0, 0, &iosb, buf, BufferLongs * 8, FileDirectoryInformationClass, 1, &name, 1);
                if (st < 0) return false;
            }
            byte* b = (byte*)buf;
            uint nameBytes = *(uint*)(b + 60);
            if (nameBytes > 2 * 256) return false;
            var found = new ReadOnlySpan<char>(b + 64, (int)(nameBytes / 2));
            if (!found.Equals(leaf, StringComparison.OrdinalIgnoreCase)) return false;
            size = *(long*)(b + 40);
            allocation = *(long*)(b + 48);
            return true;
        }
        finally
        {
            Kernel32.CloseHandle(h);
        }
    }

    /// <summary>Size recorded in the parent directory's index entry for <paramref name="fullPath"/> (may be stale for open files).</summary>
    public static bool TryGetDirectoryEntrySize(string fullPath, out long size)
    {
        FindData d;
        nint h = FindFirstFileEx(PathNormalizer.ToExtended(fullPath), FindExInfoBasic, &d, FindExSearchNameMatch, 0, 0);
        if (h == -1 || h == 0)
        {
            size = 0;
            return false;
        }
        FindClose(h);
        size = ((long)d.SizeHigh << 32) | d.SizeLow;
        return true;
    }

    /// <summary>
    /// Allocation size reported by the open file (FileStandardInfo). Opens with FILE_READ_ATTRIBUTES, OPEN_REPARSE_POINT
    /// and OPEN_NO_RECALL, so no data is read and nothing is hydrated. Callers skip cloud and offline files anyway.
    /// </summary>
    public static bool TryGetAllocation(string fullPath, out long allocation)
    {
        allocation = 0;
        nint h = Kernel32.CreateFileRaw(PathNormalizer.ToExtended(fullPath), NtAccess.ReadAttributes, NtAccess.ShareAll, 0,
            NtAccess.OpenExisting, NtAccess.FlagBackupSemantics | NtAccess.FlagOpenReparsePoint | FlagOpenNoRecall, 0);
        if (h == Kernel32.InvalidHandle || h == 0) return false;
        try
        {
            FileStandardInfo info;
            if (Kernel32.GetFileInformationByHandleEx(h, FileStandardInfoClass, &info, (uint)sizeof(FileStandardInfo)) == 0) return false;
            allocation = info.AllocationSize;
            return true;
        }
        finally
        {
            Kernel32.CloseHandle(h);
        }
    }
}
