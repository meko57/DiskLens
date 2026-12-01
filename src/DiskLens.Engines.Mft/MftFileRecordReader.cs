using System.Buffers.Binary;
using System.Runtime.InteropServices;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using Microsoft.Win32.SafeHandles;

namespace DiskLens.Engines.Mft;

/// <summary>One hard link of a record: parent directory reference and name (non-DOS namespace).</summary>
public readonly record struct MftLinkName(ulong ParentFrn, string Name, byte Namespace);

/// <summary>
/// Decoded single MFT record (base record merged with the extension records of a resident <c>$ATTRIBUTE_LIST</c>),
/// with the same size semantics as the bulk scan. Used by live updates to re-query a changed FRN.
/// </summary>
public readonly struct MftRecordInfo
{
    public MftRecordStatus Status { get; init; }
    /// <summary>Record number | sequence &lt;&lt; 48 as found in the record.</summary>
    public ulong Frn { get; init; }
    public uint RecordNumber => NtfsConst.RecordOf(Frn);
    public ushort SequenceNumber { get; init; }
    public bool InUse { get; init; }
    public bool IsDirectory { get; init; }
    /// <summary>The record is an extension record (its attributes belong to <see cref="BaseRecordRef"/>).</summary>
    public bool IsExtension { get; init; }
    public ulong BaseRecordRef { get; init; }
    /// <summary>Logical size of the unnamed stream (0 for directories).</summary>
    public long Size { get; init; }
    /// <summary>Allocated size: stream allocation (0 if resident) + ADS + WOF backing stream (+ $I30 if requested).</summary>
    public long Allocated { get; init; }
    public long LastWriteTime { get; init; }
    /// <summary>FILE_ATTRIBUTE_* (Directory bit added for directories).</summary>
    public uint Attributes { get; init; }
    /// <summary>Node flags implied by the record (IsDir, Compressed, Sparse, Resident, Reparse, CloudPlaceholder, Wof, MountPoint, HasAds, Offline).</summary>
    public NodeFlags Flags { get; init; }
    public uint ReparseTag { get; init; }
    /// <summary><c>\\?\Volume{GUID}\</c> for volume mount points, else null.</summary>
    public string? MountTarget { get; init; }
    /// <summary>Kept (non-DOS) names; the link-count column equals their number.</summary>
    public MftLinkName[] Links { get; init; }
    public int LinkCount => Links?.Length ?? 0;
    public long AdsSize { get; init; }
    public int AdsCount { get; init; }
    public long AdsAllocated { get; init; }
    public long IndexAllocated { get; init; }
    /// <summary>False when a non-resident attribute list or a missing extension record prevented a full merge.</summary>
    public bool IsComplete { get; init; }
}

/// <summary>
/// Reads single records through FSCTL_GET_NTFS_FILE_RECORD (served from the NTFS cache, so it is coherent with
/// recent changes) and decodes them with <see cref="FixupMode.Detect"/>. Thread-safe (calls are serialized).
/// </summary>
public sealed unsafe class MftFileRecordReader : IDisposable, IMftRecordFetcher
{
    private readonly SafeFileHandle _volume;
    private readonly bool _ownsHandle;
    private readonly byte[] _out;
    private readonly Lock _lock = new();

    /// <param name="volumeHandle">A <b>synchronous</b> volume handle (GENERIC_READ). Overlapped handles are not supported.</param>
    /// <param name="recordSize">BytesPerFileRecordSegment of the volume.</param>
    public MftFileRecordReader(SafeFileHandle volumeHandle, int recordSize, bool ownsHandle = false)
    {
        ArgumentNullException.ThrowIfNull(volumeHandle);
        if (recordSize < 256 || recordSize > 65536) throw new ArgumentOutOfRangeException(nameof(recordSize));
        _volume = volumeHandle;
        _ownsHandle = ownsHandle;
        RecordSize = recordSize;
        // NTFS_FILE_RECORD_OUTPUT_BUFFER: FileReferenceNumber (8) + FileRecordLength (4) + record. Some callers size it
        // as sizeof(struct) (16, padded) - 1 + record; keep that slack so NTFS never rejects the buffer as too small.
        _out = new byte[16 + recordSize];
    }

    /// <summary>Opens a synchronous handle on the volume (requires elevation) and reads the record size.</summary>
    public static MftFileRecordReader Open(VolumeInfo volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        string device = volume.DevicePath ?? throw new MftValidationException("The volume has no device path.");
        SafeFileHandle h = MftVolumeReader.OpenVolumeHandle(device, asyncUnbuffered: false);
        try
        {
            var vd = MftVolumeReader.QueryVolumeData(h);
            return new MftFileRecordReader(h, vd.BytesPerFileRecordSegment, ownsHandle: true);
        }
        catch
        {
            h.Dispose();
            throw;
        }
    }

    public int RecordSize { get; }

    /// <summary>
    /// Copies the raw bytes of exactly record <paramref name="frn"/> (sequence bits ignored) into
    /// <paramref name="destination"/>. NTFS returns the nearest in-use record at or below the requested one; a
    /// different record number is reported as <see cref="MftFetchResult.NotInUse"/>.
    /// </summary>
    public MftFetchResult TryReadRaw(ulong frn, Span<byte> destination, out int length)
    {
        length = 0;
        ulong rec = frn & NtfsConst.RecordMask;
        lock (_lock)
        {
            fixed (byte* o = _out)
            {
                long input = (long)rec;
                if (Kernel32.DeviceIoControl(_volume, IoCtl.FsctlGetNtfsFileRecord, &input, sizeof(long), o, (uint)_out.Length, out uint ret, null) == 0)
                    return MftFetchResult.Error;
                if (ret < 12) return MftFetchResult.Error;
                ulong got = BinaryPrimitives.ReadUInt64LittleEndian(_out);
                uint len = BinaryPrimitives.ReadUInt32LittleEndian(_out.AsSpan(8));
                if ((got & NtfsConst.RecordMask) != rec) return MftFetchResult.NotInUse;
                if (len == 0 || len > ret - 12 || len > (uint)destination.Length) return MftFetchResult.Error;
                _out.AsSpan(12, (int)len).CopyTo(destination);
                length = (int)len;
                return MftFetchResult.Ok;
            }
        }
    }

    MftFetchResult IMftRecordFetcher.TryFetch(uint record, Span<byte> destination)
    {
        var r = TryReadRaw(record, destination, out int len);
        return r == MftFetchResult.Ok && len != RecordSize ? MftFetchResult.Error : r;
    }

    /// <summary>Reads and decodes record <paramref name="frn"/>; returns false if it cannot be read or is not in use.</summary>
    public bool TryRead(ulong frn, out MftRecordInfo info, bool includeDirIndexAllocation = false)
    {
        byte[] buf = new byte[RecordSize];
        if (TryReadRaw(frn, buf, out int len) != MftFetchResult.Ok)
        {
            info = default;
            return false;
        }
        info = Decode(buf.AsSpan(0, len), NtfsConst.RecordOf(frn), seg =>
        {
            byte[] b = new byte[RecordSize];
            return TryReadRaw(seg, b, out int l) == MftFetchResult.Ok ? b.AsSpan(0, l).ToArray() : null;
        }, includeDirIndexAllocation);
        return info.Status == MftRecordStatus.Ok && info.InUse;
    }

    /// <summary>
    /// Decodes a record (fixups detected) and merges the extension records listed in a resident attribute list
    /// (fetched through <paramref name="fetchSegment"/>; null = do not follow).
    /// </summary>
    internal static MftRecordInfo Decode(Span<byte> record, uint recordNumber, Func<uint, byte[]?>? fetchSegment, bool includeDirIndexAllocation)
    {
        var names = new MftNameRef[MftRecordParser.MaxNamesPerRecord(record.Length) + 8];
        var p = new MftParsedRecord();
        var st = MftRecordParser.Parse(record, recordNumber, FixupMode.Detect, ref p, names);
        if (st != MftRecordStatus.Ok)
        {
            return new MftRecordInfo
            {
                Status = st,
                SequenceNumber = p.SequenceNumber,
                Frn = NtfsConst.MakeReference(recordNumber, p.SequenceNumber),
                Links = [],
            };
        }

        bool isDir = p.IsDirectory;
        var links = new List<MftLinkName>(p.NameCount);
        AddNames(record, names, p.NameCount, links);
        MftSizing.Contribution(in p, isDir, includeDirIndexAllocation, takeData: true, out bool took, out long size, out long alloc, out NodeFlags nf);
        long adsSize = p.AdsSize, adsAlloc = p.AdsAllocated, indexAlloc = p.IndexAllocated;
        int adsCount = p.AdsCount;
        uint tag = p.HasReparsePoint ? p.ReparseTag : 0;
        string? mount = p.IsVolumeMountPoint ? MftSizing.NormalizeMountTarget(MftRecordParser.GetMountTarget(record, p)) : null;
        bool complete = !p.AttributeListNonResident;
        ulong selfRef = NtfsConst.MakeReference(recordNumber, p.SequenceNumber);

        if (!p.IsExtension && p.HasAttributeList && !p.AttributeListNonResident && fetchSegment != null)
        {
            // Copy the list: the parse below reuses the name scratch, not the record, but keep it independent anyway.
            byte[] list = MftRecordParser.GetAttributeList(record, p).ToArray();
            var seen = new HashSet<uint> { recordNumber };
            int off = 0;
            while (MftRecordParser.TryReadAttributeListEntry(list, ref off, out var e))
            {
                uint seg = NtfsConst.RecordOf(e.SegmentRef);
                if (!seen.Add(seg)) continue;
                byte[]? raw = fetchSegment(seg);
                if (raw == null) { complete = false; continue; }
                var sp = new MftParsedRecord();
                if (MftRecordParser.Parse(raw, seg, FixupMode.Detect, ref sp, names) != MftRecordStatus.Ok || sp.BaseRecordRef != selfRef)
                {
                    complete = false;
                    continue;
                }
                AddNames(raw, names, sp.NameCount, links);
                MftSizing.Contribution(in sp, isDir, includeDirIndexAllocation, takeData: !took, out bool took2, out long s2, out long a2, out NodeFlags f2);
                if (took2)
                {
                    took = true;
                    if (!isDir) size = s2;
                }
                alloc += a2;
                nf |= f2;
                adsSize += sp.AdsSize;
                adsAlloc += sp.AdsAllocated;
                adsCount += sp.AdsCount;
                indexAlloc += sp.IndexAllocated;
                if (sp.HasReparsePoint && tag == 0) tag = sp.ReparseTag;
                if (sp.IsVolumeMountPoint && mount == null) mount = MftSizing.NormalizeMountTarget(MftRecordParser.GetMountTarget(raw, sp));
            }
        }

        uint attr = p.FileAttributes | (isDir ? FileAttr.Directory : 0);
        nf |= MftSizing.FromAttributes(attr);
        if (isDir) nf |= NodeFlags.IsDir;
        return new MftRecordInfo
        {
            Status = st,
            Frn = selfRef,
            SequenceNumber = p.SequenceNumber,
            InUse = p.InUse,
            IsDirectory = isDir,
            IsExtension = p.IsExtension,
            BaseRecordRef = p.BaseRecordRef,
            Size = isDir ? 0 : size,
            Allocated = alloc,
            LastWriteTime = p.LastWriteTime,
            Attributes = attr,
            Flags = nf,
            ReparseTag = tag,
            MountTarget = mount,
            Links = links.ToArray(),
            AdsSize = adsSize,
            AdsCount = adsCount,
            AdsAllocated = adsAlloc,
            IndexAllocated = indexAlloc,
            IsComplete = complete,
        };
    }

    private static void AddNames(ReadOnlySpan<byte> record, MftNameRef[] names, int count, List<MftLinkName> links)
    {
        for (int i = 0; i < count; i++)
            links.Add(new MftLinkName(names[i].ParentRef, new string(MftRecordParser.GetName(record, names[i])), names[i].Namespace));
    }

    public void Dispose()
    {
        if (_ownsHandle) _volume.Dispose();
    }
}
