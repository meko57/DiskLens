using DiskLens.Core.Interop;
using DiskLens.Core.Scanning;

namespace DiskLens.Engines.Dir;

public enum StorageKind
{
    Unknown = 0,
    /// <summary>No seek penalty (SATA/NVMe SSD, RAM disk).</summary>
    Ssd = 1,
    Hdd = 2,
    /// <summary>Rotational disk behind a USB bridge.</summary>
    UsbHdd = 3,
    /// <summary>Network share (DRIVE_REMOTE).</summary>
    Remote = 4,
}

/// <summary>Result of probing the storage behind a volume.</summary>
public readonly record struct StorageInfo(StorageKind Kind, int BusType, bool? IncursSeekPenalty);

/// <summary>
/// Classifies the storage behind a volume with <c>IOCTL_STORAGE_QUERY_PROPERTY</c> on the volume device
/// opened with access 0 (no admin needed), and derives the scan thread count from it.
/// </summary>
public static unsafe class StorageProbe
{
    private const int StorageDeviceProperty = 0;
    private const int StorageAdapterProperty = 1;
    private const int StorageDeviceSeekPenaltyProperty = 7;
    private const int PropertyStandardQuery = 0;

    // STORAGE_BUS_TYPE
    public const int BusTypeUsb = 0x7;
    public const int BusTypeNvme = 0x11;
    public const int BusTypeScm = 0x12;

    /// <summary>Thread count for a storage kind: SSD/NVMe min(2×logical, 32), HDD 2, USB HDD 1, remote 16, unknown = logical.</summary>
    public static int RecommendThreads(StorageKind kind, int logicalProcessors) => kind switch
    {
        StorageKind.Ssd => Math.Clamp(2 * logicalProcessors, 1, 32),
        StorageKind.Hdd => 2,
        StorageKind.UsbHdd => 1,
        StorageKind.Remote => 16,
        _ => Math.Max(1, logicalProcessors),
    };

    public static int RecommendThreads(VolumeInfo volume) => RecommendThreads(Probe(volume).Kind, Environment.ProcessorCount);

    public static StorageInfo Probe(VolumeInfo volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        if (volume.DriveType == VolumeDriveType.Remote) return new StorageInfo(StorageKind.Remote, 0, null);
        if (volume.DriveType == VolumeDriveType.RamDisk) return new StorageInfo(StorageKind.Ssd, 0, false);
        string? device = volume.DevicePath;
        if (device == null) return default;

        nint h = DirInterop.CreateFile(device, 0, NtAccess.ShareAll, NtAccess.OpenExisting, 0);
        if (h == -1 || h == 0) return default;
        try
        {
            bool? seekPenalty = null;
            byte* buf = stackalloc byte[1024];
            if (Query(h, StorageDeviceSeekPenaltyProperty, buf, 64, out uint n) && n >= 9)
                seekPenalty = buf[8] != 0; // DEVICE_SEEK_PENALTY_DESCRIPTOR.IncursSeekPenalty

            int bus = 0;
            if (Query(h, StorageAdapterProperty, buf, 64, out n) && n >= 25)
                bus = buf[24]; // STORAGE_ADAPTER_DESCRIPTOR.BusType (BYTE)
            if (bus == 0 && Query(h, StorageDeviceProperty, buf, 1024, out n) && n >= 32)
                bus = *(int*)(buf + 28); // STORAGE_DEVICE_DESCRIPTOR.BusType

            StorageKind kind;
            if (bus is BusTypeNvme or BusTypeScm) kind = StorageKind.Ssd;
            else if (seekPenalty == false) kind = StorageKind.Ssd;
            else if (seekPenalty == true) kind = bus == BusTypeUsb ? StorageKind.UsbHdd : StorageKind.Hdd;
            else kind = StorageKind.Unknown;
            return new StorageInfo(kind, bus, seekPenalty);
        }
        finally
        {
            Kernel32.CloseHandle(h);
        }
    }

    private static bool Query(nint device, int propertyId, byte* output, uint outputSize, out uint returned)
    {
        // STORAGE_PROPERTY_QUERY { PropertyId, QueryType, AdditionalParameters[1] } = 12 bytes
        int* q = stackalloc int[3];
        q[0] = propertyId;
        q[1] = PropertyStandardQuery;
        q[2] = 0;
        new Span<byte>(output, (int)outputSize).Clear();
        return Kernel32.DeviceIoControlRaw(device, IoCtl.IoctlStorageQueryProperty, q, 12, output, outputSize, out returned, null) != 0;
    }

    internal static string Describe(StorageInfo info) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{info.Kind} (bus {info.BusType}, seekPenalty {info.IncursSeekPenalty?.ToString() ?? "?"})");
}
