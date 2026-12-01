using DiskLens.Core.Interop;

namespace DiskLens.Core.Scanning;

public enum VolumeDriveType : uint
{
    Unknown = 0,
    NoRootDir = 1,
    Removable = 2,
    Fixed = 3,
    Remote = 4,
    CdRom = 5,
    RamDisk = 6,
}

/// <summary>Static facts about the volume that contains a scan target.</summary>
public sealed record VolumeInfo
{
    /// <summary>Volume root as a DOS path, e.g. <c>C:\</c> or <c>D:\Mount\Data\</c> or <c>\\server\share\</c>.</summary>
    public required string RootPath { get; init; }
    /// <summary><c>\\?\Volume{GUID}\</c> when available (local volumes).</summary>
    public string? VolumeGuidPath { get; init; }
    public string Label { get; init; } = "";
    public required string FileSystem { get; init; }
    public uint SerialNumber { get; init; }
    public uint FileSystemFlags { get; init; }
    public uint MaxComponentLength { get; init; }
    public uint ClusterSize { get; init; }
    public uint SectorSize { get; init; }
    public long TotalBytes { get; init; }
    public long FreeBytes { get; init; }
    public VolumeDriveType DriveType { get; init; }

    public bool IsNtfs => string.Equals(FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase);
    public bool IsReFs => string.Equals(FileSystem, "ReFS", StringComparison.OrdinalIgnoreCase);
    public bool IsLocal => DriveType is VolumeDriveType.Fixed or VolumeDriveType.Removable or VolumeDriveType.RamDisk;
    public bool SupportsHardLinks => (FileSystemFlags & FsFlags.SupportsHardLinks) != 0;
    public bool SupportsCompression => (FileSystemFlags & FsFlags.FileCompression) != 0;
    public bool SupportsSparse => (FileSystemFlags & FsFlags.SupportsSparseFiles) != 0;
    public bool SupportsUsnJournal => (FileSystemFlags & FsFlags.SupportsUsnJournal) != 0;
    public bool SupportsBlockRefcounting => (FileSystemFlags & FsFlags.SupportsBlockRefcounting) != 0;

    /// <summary>Path usable with CreateFile to open the volume device (<c>\\.\C:</c> or <c>\\?\Volume{GUID}</c>), or null.</summary>
    public string? DevicePath
    {
        get
        {
            if (RootPath.Length == 3 && RootPath[1] == ':' && RootPath[2] == '\\')
                return @"\\.\" + RootPath[..2];
            return VolumeGuidPath?.TrimEnd('\\');
        }
    }

    /// <summary>Used bytes according to the volume (Total − Free).</summary>
    public long UsedBytes => TotalBytes - FreeBytes;
}

/// <summary>Queries <see cref="VolumeInfo"/> for any path.</summary>
public static unsafe class VolumeInspector
{
    public static VolumeInfo Inspect(string path)
    {
        string root = GetVolumeRoot(path);
        string? guid = null;
        char* buf = stackalloc char[1024];
        if (Kernel32.GetVolumeNameForVolumeMountPoint(root, buf, 1024) != 0)
            guid = new string(buf);

        char* label = stackalloc char[261];
        char* fs = stackalloc char[261];
        uint serial = 0, maxComp = 0, flags = 0;
        string fsName = "";
        string labelText = "";
        if (Kernel32.GetVolumeInformation(root, label, 261, out serial, out maxComp, out flags, fs, 261) != 0)
        {
            fsName = new string(fs);
            labelText = new string(label);
        }

        uint cluster = 0, sector = 0;
        if (Kernel32.GetDiskFreeSpace(root, out uint spc, out uint bps, out _, out _) != 0)
        {
            cluster = spc * bps;
            sector = bps;
        }

        long total = 0, free = 0;
        if (Kernel32.GetDiskFreeSpaceEx(root, out _, out ulong t, out ulong f) != 0)
        {
            total = (long)t;
            free = (long)f;
        }

        return new VolumeInfo
        {
            RootPath = root,
            VolumeGuidPath = guid,
            Label = labelText,
            FileSystem = fsName,
            SerialNumber = serial,
            FileSystemFlags = flags,
            MaxComponentLength = maxComp,
            ClusterSize = cluster == 0 ? 4096 : cluster,
            SectorSize = sector == 0 ? 512 : sector,
            TotalBytes = total,
            FreeBytes = free,
            DriveType = (VolumeDriveType)Kernel32.GetDriveType(root),
        };
    }

    /// <summary>Returns the volume mount root for <paramref name="path"/>, always with a trailing backslash.</summary>
    public static string GetVolumeRoot(string path)
    {
        char* buf = stackalloc char[32768];
        if (Kernel32.GetVolumePathName(path, buf, 32768) != 0)
        {
            string r = new(buf);
            return r.EndsWith('\\') ? r : r + "\\";
        }
        string? p = Path.GetPathRoot(path);
        return string.IsNullOrEmpty(p) ? path : (p.EndsWith('\\') ? p : p + "\\");
    }
}
