using DiskLens.Core.Interop;

namespace DiskLens.Engines.Dir;

/// <summary>Reads IO_REPARSE_TAG_MOUNT_POINT targets (junctions and volume mount points) with FSCTL_GET_REPARSE_POINT.</summary>
internal static unsafe class ReparseReader
{
    public const int MaxReparseBuffer = 16 * 1024; // MAXIMUM_REPARSE_DATA_BUFFER_SIZE

    /// <summary>Opens <paramref name="name"/> relative to <paramref name="parent"/> (the reparse point itself) and reads its target.</summary>
    public static string? ReadMountTargetRelative(nint parent, ReadOnlySpan<char> name, byte* buffer, out bool isVolume)
    {
        isVolume = false;
        nint h;
        fixed (char* p = name)
        {
            var us = UNICODE_STRING.FromSpan(p, name.Length);
            var oa = OBJECT_ATTRIBUTES.Create(parent, &us);
            IO_STATUS_BLOCK iosb;
            int st = NtDll.NtOpenFile(out h, NtAccess.ReadAttributes | NtAccess.Synchronize, &oa, &iosb, NtAccess.ShareAll,
                NtAccess.OptOpenReparsePoint | NtAccess.OptSynchronousIoNonAlert | NtAccess.OptOpenForBackupIntent);
            if (st < 0) return null;
        }
        try { return Read(h, buffer, out isVolume); }
        finally { NtDll.NtClose(h); }
    }

    /// <summary>Path-based variant (used when the parent was enumerated without a handle).</summary>
    public static string? ReadMountTargetByPath(string extendedPath, byte* buffer, out bool isVolume)
    {
        isVolume = false;
        nint h = DirInterop.CreateFile(extendedPath, NtAccess.ReadAttributes, NtAccess.ShareAll, NtAccess.OpenExisting,
            NtAccess.FlagBackupSemantics | NtAccess.FlagOpenReparsePoint);
        if (h == -1 || h == 0) return null;
        try { return Read(h, buffer, out isVolume); }
        finally { Kernel32.CloseHandle(h); }
    }

    private static string? Read(nint h, byte* buffer, out bool isVolume)
    {
        isVolume = false;
        if (Kernel32.DeviceIoControlRaw(h, IoCtl.FsctlGetReparsePoint, null, 0, buffer, MaxReparseBuffer, out uint n, null) == 0)
            return null;
        return Parse(buffer, (int)n, out isVolume);
    }

    /// <summary>Parses a REPARSE_DATA_BUFFER with a MountPointReparseBuffer into a user-facing target path.</summary>
    internal static string? Parse(byte* buf, int length, out bool isVolume)
    {
        isVolume = false;
        if (length < 16 || *(uint*)buf != ReparseTag.MountPoint) return null;
        int subOff = *(ushort*)(buf + 8);
        int subLen = *(ushort*)(buf + 10);
        int printOff = *(ushort*)(buf + 12);
        int printLen = *(ushort*)(buf + 14);
        if (16 + subOff + subLen > length) return null;
        var sub = new ReadOnlySpan<char>(buf + 16 + subOff, subLen / 2);
        if (sub.StartsWith(@"\??\Volume{", StringComparison.OrdinalIgnoreCase))
        {
            isVolume = true;
            string s = string.Concat(@"\\?\", sub[4..]);
            return s.EndsWith('\\') ? s : s + "\\";
        }
        if (sub.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase)) return string.Concat(@"\\", sub[8..]);
        if (sub.StartsWith(@"\??\", StringComparison.Ordinal)) return sub[4..].ToString();
        if (printLen > 0 && 16 + printOff + printLen <= length) return new string(new ReadOnlySpan<char>(buf + 16 + printOff, printLen / 2));
        return sub.ToString();
    }
}
