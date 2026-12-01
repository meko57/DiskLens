using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using DiskLens.Core.Interop;
using DiskLens.Core.Scanning;
using Microsoft.Win32.SafeHandles;

namespace DiskLens.Engines.Mft;

/// <summary>Fields of <c>NTFS_VOLUME_DATA_BUFFER</c> (FSCTL_GET_NTFS_VOLUME_DATA).</summary>
public readonly record struct NtfsVolumeData(
    long VolumeSerialNumber,
    long NumberSectors,
    long TotalClusters,
    long FreeClusters,
    long TotalReserved,
    int BytesPerSector,
    int BytesPerCluster,
    int BytesPerFileRecordSegment,
    int ClustersPerFileRecordSegment,
    long MftValidDataLength,
    long MftStartLcn,
    long Mft2StartLcn,
    long MftZoneStart,
    long MftZoneEnd)
{
    public long RecordCount => BytesPerFileRecordSegment > 0 ? MftValidDataLength / BytesPerFileRecordSegment : 0;
}

/// <summary>Fields of <c>USN_JOURNAL_DATA</c> (FSCTL_QUERY_USN_JOURNAL).</summary>
public readonly record struct UsnJournalInfo(ulong JournalId, long FirstUsn, long NextUsn, long LowestValidUsn, long MaxUsn, ulong MaximumSize, ulong AllocationDelta);

/// <summary>
/// Opens an NTFS volume for raw MFT reading (requires elevation): a synchronous control handle for FSCTLs and an
/// overlapped, unbuffered data handle for the chunk reads. Also resolves the <c>$MFT</c> extents.
/// </summary>
public sealed unsafe class MftVolumeReader : IDisposable
{
    private MftVolumeReader(VolumeInfo volume, SafeFileHandle control, SafeFileHandle data, NtfsVolumeData vd)
    {
        Volume = volume;
        ControlHandle = control;
        DataHandle = data;
        VolumeData = vd;
    }

    public VolumeInfo Volume { get; }
    /// <summary>Synchronous volume handle (GENERIC_READ) for DeviceIoControl.</summary>
    public SafeFileHandle ControlHandle { get; }
    /// <summary>FILE_FLAG_OVERLAPPED | FILE_FLAG_NO_BUFFERING volume handle for <see cref="RandomAccess"/> reads.</summary>
    public SafeFileHandle DataHandle { get; }
    public NtfsVolumeData VolumeData { get; }

    /// <summary>Opens both handles and queries the NTFS volume data. Throws <see cref="Win32Exception"/> / <see cref="MftValidationException"/>.</summary>
    public static MftVolumeReader Open(VolumeInfo volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        string device = volume.DevicePath ?? throw new MftValidationException("The volume has no device path.");
        SafeFileHandle control = OpenVolumeHandle(device, asyncUnbuffered: false);
        SafeFileHandle? data = null;
        try
        {
            data = OpenVolumeHandle(device, asyncUnbuffered: true);
            NtfsVolumeData vd = QueryVolumeData(control);
            if (vd.BytesPerFileRecordSegment < 256 || vd.BytesPerCluster < 512 || vd.BytesPerSector < 512 || vd.MftValidDataLength <= 0)
                throw new MftValidationException("Unexpected NTFS volume geometry.");
            return new MftVolumeReader(volume, control, data, vd);
        }
        catch
        {
            data?.Dispose();
            control.Dispose();
            throw;
        }
    }

    /// <summary>Opens <c>\\.\X:</c> or <c>\\?\Volume{GUID}</c> with GENERIC_READ and share read/write/delete.</summary>
    public static SafeFileHandle OpenVolumeHandle(string devicePath, bool asyncUnbuffered)
    {
        ArgumentNullException.ThrowIfNull(devicePath);
        uint flags = asyncUnbuffered ? NtAccess.FlagNoBuffering | NtAccess.FlagOverlapped : 0;
        SafeFileHandle h = Kernel32.CreateFile(devicePath, NtAccess.GenericRead, NtAccess.ShareAll, 0, NtAccess.OpenExisting, flags, 0);
        if (h.IsInvalid)
        {
            int err = Marshal.GetLastPInvokeError();
            h.Dispose();
            throw new Win32Exception(err, "Cannot open volume " + devicePath);
        }
        return h;
    }

    /// <summary>FSCTL_GET_NTFS_VOLUME_DATA.</summary>
    public static NtfsVolumeData QueryVolumeData(SafeHandle volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        // NTFS_VOLUME_DATA_BUFFER (96) + NTFS_EXTENDED_VOLUME_DATA (32 today, may grow): only the first 96 bytes are used.
        const int Size = 256;
        byte* buf = stackalloc byte[Size];
        if (Kernel32.DeviceIoControl(volume, IoCtl.FsctlGetNtfsVolumeData, null, 0, buf, Size, out uint ret, null) == 0)
        {
            int err = Marshal.GetLastPInvokeError();
            if (err != Win32Error.MoreData || ret < 96)
                throw new Win32Exception(err, "FSCTL_GET_NTFS_VOLUME_DATA failed");
        }
        if (ret < 96) throw new MftValidationException("Short NTFS_VOLUME_DATA_BUFFER.");
        var s = new ReadOnlySpan<byte>(buf, (int)ret);
        return new NtfsVolumeData(
            BinaryPrimitives.ReadInt64LittleEndian(s),
            BinaryPrimitives.ReadInt64LittleEndian(s[8..]),
            BinaryPrimitives.ReadInt64LittleEndian(s[16..]),
            BinaryPrimitives.ReadInt64LittleEndian(s[24..]),
            BinaryPrimitives.ReadInt64LittleEndian(s[32..]),
            BinaryPrimitives.ReadInt32LittleEndian(s[40..]),
            BinaryPrimitives.ReadInt32LittleEndian(s[44..]),
            BinaryPrimitives.ReadInt32LittleEndian(s[48..]),
            BinaryPrimitives.ReadInt32LittleEndian(s[52..]),
            BinaryPrimitives.ReadInt64LittleEndian(s[56..]),
            BinaryPrimitives.ReadInt64LittleEndian(s[64..]),
            BinaryPrimitives.ReadInt64LittleEndian(s[72..]),
            BinaryPrimitives.ReadInt64LittleEndian(s[80..]),
            BinaryPrimitives.ReadInt64LittleEndian(s[88..]));
    }

    /// <summary>FSCTL_QUERY_USN_JOURNAL. Returns false with the Win32 error (e.g. 1179 = journal not active).</summary>
    public static bool TryQueryUsnJournal(SafeHandle volume, out UsnJournalInfo info, out int error)
    {
        ArgumentNullException.ThrowIfNull(volume);
        info = default;
        byte* buf = stackalloc byte[80];
        if (Kernel32.DeviceIoControl(volume, IoCtl.FsctlQueryUsnJournal, null, 0, buf, 80, out uint ret, null) == 0)
        {
            error = Marshal.GetLastPInvokeError();
            return false;
        }
        if (ret < 56)
        {
            error = Win32Error.InsufficientBuffer;
            return false;
        }
        var s = new ReadOnlySpan<byte>(buf, (int)ret);
        info = new UsnJournalInfo(
            BinaryPrimitives.ReadUInt64LittleEndian(s),
            BinaryPrimitives.ReadInt64LittleEndian(s[8..]),
            BinaryPrimitives.ReadInt64LittleEndian(s[16..]),
            BinaryPrimitives.ReadInt64LittleEndian(s[24..]),
            BinaryPrimitives.ReadInt64LittleEndian(s[32..]),
            BinaryPrimitives.ReadUInt64LittleEndian(s[40..]),
            BinaryPrimitives.ReadUInt64LittleEndian(s[48..]));
        error = 0;
        return true;
    }

    /// <summary>
    /// FSCTL_GET_RETRIEVAL_POINTERS on a file (here <c>X:\$MFT</c>, opened with FILE_READ_ATTRIBUTES and backup
    /// semantics). Loops on ERROR_MORE_DATA. Returns null with the Win32 error on failure.
    /// </summary>
    /// <remarks>Windows 11 denies this FSCTL to non-elevated callers (ERROR_ACCESS_DENIED) whatever the handle access.</remarks>
    public static List<DataRun>? TryGetRetrievalPointers(string filePath, out int error) =>
        TryGetRetrievalPointers(filePath, out error, 64 * 1024, NtAccess.ReadAttributes);

    /// <param name="bufferSize">Output buffer size (tests use a tiny one to exercise the ERROR_MORE_DATA loop).</param>
    internal static List<DataRun>? TryGetRetrievalPointers(string filePath, out int error, int bufferSize, uint desiredAccess)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        using SafeFileHandle h = Kernel32.CreateFile(filePath, desiredAccess, NtAccess.ShareAll, 0, NtAccess.OpenExisting,
            NtAccess.FlagBackupSemantics, 0);
        if (h.IsInvalid)
        {
            error = Marshal.GetLastPInvokeError();
            return null;
        }
        int size = Math.Max(32, bufferSize);
        byte* buf = (byte*)NativeMemory.Alloc((nuint)size);
        try
        {
            var runs = new List<DataRun>();
            long startVcn = 0;
            while (true)
            {
                int ok = Kernel32.DeviceIoControl(h, IoCtl.FsctlGetRetrievalPointers, &startVcn, sizeof(long), buf, (uint)size, out uint ret, null);
                int err = ok != 0 ? 0 : Marshal.GetLastPInvokeError();
                if (ok == 0 && err != Win32Error.MoreData)
                {
                    if (err == Win32Error.HandleEof && runs.Count > 0) break;
                    error = err;
                    return null;
                }
                if (ret < 16)
                {
                    error = Win32Error.InsufficientBuffer;
                    return null;
                }
                uint count = *(uint*)buf;
                long vcn = *(long*)(buf + 8);
                if (16 + (ulong)count * 16 > ret)
                {
                    error = Win32Error.InsufficientBuffer;
                    return null;
                }
                for (uint i = 0; i < count; i++)
                {
                    long next = *(long*)(buf + 16 + 16 * i);
                    long lcn = *(long*)(buf + 24 + 16 * i);
                    if (next <= vcn)
                    {
                        error = Win32Error.InvalidParameter;
                        return null;
                    }
                    runs.Add(new DataRun(vcn, lcn, next - vcn));
                    vcn = next;
                }
                if (ok != 0 || count == 0) break;
                startVcn = vcn;
            }
            error = 0;
            return runs;
        }
        finally
        {
            NativeMemory.Free(buf);
        }
    }

    /// <summary>Path of the <c>$MFT</c> metafile on this volume (GUID path preferred).</summary>
    public string MftFilePath
    {
        get
        {
            string root = Volume.VolumeGuidPath ?? PathNormalizer.ToExtended(Volume.RootPath);
            return (root.EndsWith('\\') ? root : root + "\\") + "$MFT";
        }
    }

    /// <summary>
    /// Extents of <c>$MFT:$DATA</c>: FSCTL_GET_RETRIEVAL_POINTERS on <c>X:\$MFT</c> (primary), cross-checked with
    /// the record-0 run list (read through FSCTL_GET_NTFS_FILE_RECORD, raw read fallback).
    /// </summary>
    public IReadOnlyList<DataRun> ResolveMftExtents(out string? note)
    {
        var vd = VolumeData;
        List<DataRun>? rp = TryGetRetrievalPointers(MftFilePath, out int rpError);

        List<DataRun>? r0 = null;
        using (var fr = new MftFileRecordReader(ControlHandle, vd.BytesPerFileRecordSegment))
        {
            byte[] rec = new byte[vd.BytesPerFileRecordSegment];
            FixupMode mode = FixupMode.Detect;
            if (fr.TryReadRaw(0, rec, out _) != MftFetchResult.Ok)
            {
                if (!TryReadRecord0Raw(rec)) rec = [];
                mode = FixupMode.Apply;
            }
            if (rec.Length > 0)
            {
                r0 = MftExtentResolver.TryFromRecord0(rec, mode, seg =>
                {
                    byte[] b = new byte[vd.BytesPerFileRecordSegment];
                    return fr.TryReadRaw(seg, b, out _) == MftFetchResult.Ok ? b : null;
                }, out _, out _);
            }
        }

        long needed = (vd.MftValidDataLength + vd.BytesPerCluster - 1) / vd.BytesPerCluster;
        var chosen = MftExtentResolver.Choose(rp, r0, needed, out note);
        if (rp == null)
            note = string.Create(CultureInfo.InvariantCulture, $"{note} (retrieval pointers error {rpError})");
        return chosen;
    }

    /// <summary>Reads record 0 directly from <c>MftStartLcn</c> (unbuffered, aligned).</summary>
    private bool TryReadRecord0Raw(byte[] destination)
    {
        var vd = VolumeData;
        int len = (destination.Length + vd.BytesPerSector - 1) / vd.BytesPerSector * vd.BytesPerSector;
        using var buf = new NativeBuffer(len);
        try
        {
            int n = RandomAccess.Read(DataHandle, buf.GetSpan(), vd.MftStartLcn * vd.BytesPerCluster);
            if (n < destination.Length) return false;
            buf.GetSpan()[..destination.Length].CopyTo(destination);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        DataHandle.Dispose();
        ControlHandle.Dispose();
    }
}
