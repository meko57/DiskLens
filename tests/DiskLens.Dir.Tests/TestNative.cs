using System.Runtime.InteropServices;
using System.Text;
using DiskLens.Core.Interop;
using Microsoft.Win32.SafeHandles;

namespace DiskLens.Dir.Tests;

/// <summary>Fixture-building helpers: hard links, junctions, NTFS compression, sparse files, file ids.</summary>
internal static unsafe partial class TestNative
{
    public const uint FsctlSetCompression = 0x0009C040;
    public const uint FsctlSetSparse = 0x000900C4;
    public const uint FsctlSetReparsePoint = 0x000900A4;
    public const uint GenericWrite = 0x40000000;
    public const uint GenericRead = 0x80000000;
    private const int FileIdInfoClass = 18; // FILE_INFO_BY_HANDLE_CLASS.FileIdInfo

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateHardLinkNative(string newFileName, string existingFileName, nint securityAttributes);

    public static void CreateHardLink(string newFile, string existing)
    {
        if (CreateHardLinkNative(newFile, existing, 0) == 0)
            throw new IOException($"CreateHardLink failed: {Marshal.GetLastPInvokeError()}");
    }

    public static SafeFileHandle OpenDirectory(string path, uint access, bool openReparsePoint = false)
    {
        var h = Kernel32.CreateFile(Extended(path), access, NtAccess.ShareAll, 0, NtAccess.OpenExisting,
            NtAccess.FlagBackupSemantics | (openReparsePoint ? NtAccess.FlagOpenReparsePoint : 0), 0);
        if (h.IsInvalid) throw new IOException($"open {path} failed: {Marshal.GetLastPInvokeError()}");
        return h;
    }

    /// <summary>128-bit file id (FileIdInfo) of a file or directory.</summary>
    public static (ulong Low, ulong High) GetFileId(string path)
    {
        using var h = OpenDirectory(path, NtAccess.ReadAttributes);
        byte* buf = stackalloc byte[24];
        if (Kernel32.GetFileInformationByHandleEx(h.DangerousGetHandle(), FileIdInfoClass, buf, 24) == 0)
            throw new IOException($"FileIdInfo failed: {Marshal.GetLastPInvokeError()}");
        return (*(ulong*)(buf + 8), *(ulong*)(buf + 16));
    }

    /// <summary>Creates an NTFS junction (IO_REPARSE_TAG_MOUNT_POINT) at <paramref name="link"/> pointing at <paramref name="target"/>. No admin needed.</summary>
    public static void CreateJunction(string link, string target)
    {
        Directory.CreateDirectory(link);
        string sub = @"\??\" + target;
        string print = target;
        int subBytes = sub.Length * 2, printBytes = print.Length * 2;
        int dataLength = 8 + subBytes + 2 + printBytes + 2;
        byte[] buf = new byte[8 + dataLength];
        fixed (byte* p = buf)
        {
            *(uint*)p = ReparseTag.MountPoint;
            *(ushort*)(p + 4) = (ushort)dataLength;
            *(ushort*)(p + 8) = 0;                          // SubstituteNameOffset
            *(ushort*)(p + 10) = (ushort)subBytes;          // SubstituteNameLength
            *(ushort*)(p + 12) = (ushort)(subBytes + 2);    // PrintNameOffset
            *(ushort*)(p + 14) = (ushort)printBytes;        // PrintNameLength
            Encoding.Unicode.GetBytes(sub, new Span<byte>(p + 16, subBytes));
            Encoding.Unicode.GetBytes(print, new Span<byte>(p + 16 + subBytes + 2, printBytes));
            using var h = OpenDirectory(link, GenericWrite, openReparsePoint: true);
            if (Kernel32.DeviceIoControl(h, FsctlSetReparsePoint, p, (uint)buf.Length, null, 0, out _, null) == 0)
                throw new IOException($"FSCTL_SET_REPARSE_POINT failed: {Marshal.GetLastPInvokeError()}");
        }
    }

    /// <summary>Sets LZNT1 compression on an (empty or existing) file.</summary>
    public static bool TrySetCompression(SafeFileHandle file)
    {
        ushort format = 1; // COMPRESSION_FORMAT_DEFAULT
        return Kernel32.DeviceIoControl(file, FsctlSetCompression, &format, 2, null, 0, out _, null) != 0;
    }

    public static bool TrySetSparse(SafeFileHandle file) =>
        Kernel32.DeviceIoControl(file, FsctlSetSparse, null, 0, null, 0, out _, null) != 0;

    /// <summary>GetCompressedFileSizeW: the bytes the file really occupies (compressed / sparse / WOF aware).</summary>
    public static long GetCompressedFileSize(string path)
    {
        uint lo = Kernel32.GetCompressedFileSize(Extended(path), out uint hi);
        if (lo == 0xFFFFFFFF && Marshal.GetLastPInvokeError() != 0) throw new IOException("GetCompressedFileSize failed");
        return ((long)hi << 32) | lo;
    }

    public static string Extended(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : @"\\?\" + path;
}
