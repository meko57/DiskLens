using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DiskLens.Engines.Mft;

/// <summary>How the multi-sector update-sequence fixups of a record are handled.</summary>
public enum FixupMode : byte
{
    /// <summary>Raw on-disk record: every sector tail must equal the update sequence number; the saved words are restored.</summary>
    Apply = 0,
    /// <summary>The record is already fixed up (in-memory copy); it is not modified.</summary>
    AlreadyApplied = 1,
    /// <summary>
    /// Applies the fixups only when every sector tail equals the update sequence number; otherwise the record is
    /// accepted as already fixed up (never reported torn). Used for <c>FSCTL_GET_NTFS_FILE_RECORD</c> output, whose
    /// fixup state is undocumented: it is the cached copy, and a record modified in memory since its last write has
    /// sector-tail data that no longer matches the (stale) saved words of the update sequence array.
    /// </summary>
    Detect = 2,
}

public enum FixupStatus : byte
{
    Applied = 0,
    AlreadyApplied = 1,
    /// <summary>A sector tail does not match: the record was torn (partially written) or is corrupt.</summary>
    Torn = 2,
    /// <summary>The update sequence array header is inconsistent with the record size.</summary>
    Invalid = 3,
}

public enum MftRecordStatus : byte
{
    /// <summary>In-use FILE record, parsed.</summary>
    Ok = 0,
    /// <summary>FILE record with the in-use flag clear (free / deleted).</summary>
    NotInUse = 1,
    /// <summary>Signature is zero (never initialized).</summary>
    Empty = 2,
    /// <summary>"BAAD" or an unknown signature.</summary>
    BadSignature = 3,
    /// <summary>Update sequence mismatch (torn write).</summary>
    Torn = 4,
    /// <summary>Header fields are out of range.</summary>
    InvalidHeader = 5,
}

/// <summary>A non-DOS <c>$FILE_NAME</c> of a record (one hard link). The name lives inside the record buffer.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct MftNameRef
{
    /// <summary>Parent directory file reference (48-bit record + 16-bit sequence).</summary>
    public ulong ParentRef;
    /// <summary>Byte offset of the UTF-16 name inside the record.</summary>
    public ushort NameOffset;
    /// <summary>Name length in UTF-16 code units.</summary>
    public byte NameLength;
    public byte Namespace;
}

/// <summary>
/// Everything the engine needs from one FILE record. Plain fields (no allocation); reset by every
/// <see cref="MftRecordParser.Parse"/> call. Sizes of streams come only from the <c>LowestVcn == 0</c> instance.
/// </summary>
public struct MftParsedRecord
{
    public MftRecordStatus Status;
    /// <summary>The attribute walk stopped at an attribute whose bounds were inconsistent.</summary>
    public bool AttributesCorrupt;
    /// <summary>More non-DOS names than the caller's name span could hold.</summary>
    public bool NamesTruncated;

    public ushort SequenceNumber;
    /// <summary>Raw header link count (includes DOS names; not used for the link-count column).</summary>
    public ushort HeaderLinkCount;
    public ushort RecordFlags;
    /// <summary>Base record reference; non-zero for extension records.</summary>
    public ulong BaseRecordRef;
    /// <summary>Record number stored in the header (NTFS 3.1+), or <see cref="uint.MaxValue"/> when absent.</summary>
    public uint HeaderRecordNumber;

    // $STANDARD_INFORMATION
    public bool HasStandardInformation;
    public long LastWriteTime;
    public uint FileAttributes;

    // $FILE_NAME (non-DOS names are returned in the caller's span)
    public int NameCount;
    /// <summary>Reparse tag copied in a $FILE_NAME (fallback when $REPARSE_POINT is non-resident).</summary>
    public uint FileNameReparseTag;

    // unnamed $DATA, LowestVcn == 0 instance
    public bool HasUnnamedData;
    public bool DataResident;
    public ushort DataFlags;
    public long DataSize;
    /// <summary>On-disk allocation: AllocatedSize, or TotalAllocated for compressed/sparse streams; 0 when resident.</summary>
    public long DataAllocated;
    /// <summary>An unnamed $DATA segment with LowestVcn &gt; 0 is present (extension of a fragmented stream).</summary>
    public bool HasDataContinuation;

    // first non-resident unnamed $DATA instance in this record (run list)
    public ushort DataRunsOffset;
    public ushort DataRunsLength;
    public long DataRunsLowestVcn;
    public long DataRunsHighestVcn;

    // named $DATA (alternate data streams), LowestVcn == 0 instances
    public int AdsCount;
    public long AdsSize;
    public long AdsAllocated;
    public bool HasWofData;
    public long WofSize;
    public long WofAllocated;

    // $REPARSE_POINT
    public bool HasReparsePoint;
    public uint ReparseTag;
    /// <summary>Mount-point reparse data whose substitute name starts with <c>\??\Volume{</c>.</summary>
    public bool IsVolumeMountPoint;
    public ushort MountTargetOffset;
    /// <summary>Length of the substitute name in UTF-16 code units.</summary>
    public ushort MountTargetLength;

    // $INDEX_ALLOCATION:$I30
    public bool HasIndexAllocation;
    public long IndexAllocated;

    // $ATTRIBUTE_LIST
    public bool HasAttributeList;
    public bool AttributeListNonResident;
    public ushort AttributeListOffset;
    public ushort AttributeListLength;

    public readonly bool InUse => (RecordFlags & NtfsConst.RecordInUse) != 0;
    public readonly bool IsDirectory => (RecordFlags & NtfsConst.RecordIsDirectory) != 0;
    /// <summary>True for extension records (their attributes belong to <see cref="BaseRecordRef"/>).</summary>
    public readonly bool IsExtension => BaseRecordRef != 0;

    /// <summary>True when the record carries anything that must be merged into its base record.</summary>
    public readonly bool HasExtensionContribution =>
        HasUnnamedData || AdsCount > 0 || HasWofData || HasReparsePoint || HasIndexAllocation;
}

/// <summary>One entry of an <c>$ATTRIBUTE_LIST</c>.</summary>
public struct MftAttributeListEntry
{
    public uint Type;
    public long LowestVcn;
    public ulong SegmentRef;
    public ushort Instance;
    /// <summary>Byte offset of the attribute name inside the list value.</summary>
    public int NameOffset;
    public int NameLength;
}

/// <summary>
/// Pure span parser for NTFS FILE records. Every offset read is bounds-checked against the record and against
/// <c>BytesInUse</c>; malformed input yields a status, never an exception.
/// </summary>
public static class MftRecordParser
{
    /// <summary>Name capacity that is always enough for one record (a $FILE_NAME takes at least 96 bytes).</summary>
    public static int MaxNamesPerRecord(int recordSize) => recordSize / 96 + 1;

    /// <summary>
    /// Validates and (depending on <paramref name="mode"/>) applies the update-sequence fixups in place.
    /// Stride = <c>RecordSize / (UsaCount - 1)</c>. A torn record is left unmodified.
    /// </summary>
    public static FixupStatus ApplyFixups(Span<byte> record, FixupMode mode)
    {
        if (record.Length < 0x30) return FixupStatus.Invalid;
        int usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]);
        int usaCount = BinaryPrimitives.ReadUInt16LittleEndian(record[6..]);
        if (usaCount < 2) return FixupStatus.Invalid;
        int sectors = usaCount - 1;
        if (record.Length % sectors != 0) return FixupStatus.Invalid;
        int stride = record.Length / sectors;
        if (stride < 256 || (stride & 1) != 0) return FixupStatus.Invalid;
        if ((usaOffset & 1) != 0 || usaOffset < 0x28 || usaOffset + usaCount * 2 > stride - 2) return FixupStatus.Invalid;
        if (mode == FixupMode.AlreadyApplied) return FixupStatus.AlreadyApplied;

        ushort usn = BinaryPrimitives.ReadUInt16LittleEndian(record[usaOffset..]);
        bool allRaw = true;
        for (int i = 1; i <= sectors; i++)
        {
            if (BinaryPrimitives.ReadUInt16LittleEndian(record[(i * stride - 2)..]) != usn) { allRaw = false; break; }
        }
        if (allRaw)
        {
            for (int i = 1; i <= sectors; i++)
            {
                ushort saved = BinaryPrimitives.ReadUInt16LittleEndian(record[(usaOffset + 2 * i)..]);
                BinaryPrimitives.WriteUInt16LittleEndian(record[(i * stride - 2)..], saved);
            }
            return FixupStatus.Applied;
        }
        // A cached copy (FSCTL_GET_NTFS_FILE_RECORD) is never torn. Its saved words are only refreshed when NTFS
        // writes the record, so after an in-memory change the tails legitimately differ from them: accept as is.
        if (mode == FixupMode.Detect) return FixupStatus.AlreadyApplied;
        return FixupStatus.Torn;
    }

    /// <summary>
    /// Parses one FILE record. <paramref name="record"/> is modified in place when fixups are applied.
    /// Non-DOS names are written to <paramref name="names"/> (see <see cref="MaxNamesPerRecord"/>).
    /// </summary>
    /// <param name="recordNumber">Record number of this slot (used for the <c>$BadClus:$Bad</c> rule).</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static MftRecordStatus Parse(Span<byte> record, uint recordNumber, FixupMode mode, ref MftParsedRecord r, Span<MftNameRef> names)
    {
        r = default;
        r.HeaderRecordNumber = uint.MaxValue;
        if (record.Length < 0x30) return r.Status = MftRecordStatus.InvalidHeader;
        uint sig = BinaryPrimitives.ReadUInt32LittleEndian(record);
        if (sig != NtfsConst.FileSignature)
            return r.Status = sig == 0 ? MftRecordStatus.Empty : MftRecordStatus.BadSignature;

        // Header fields live in the first sector, before any sector tail, so they are valid without fixups.
        r.SequenceNumber = BinaryPrimitives.ReadUInt16LittleEndian(record[0x10..]);
        r.HeaderLinkCount = BinaryPrimitives.ReadUInt16LittleEndian(record[0x12..]);
        r.RecordFlags = BinaryPrimitives.ReadUInt16LittleEndian(record[0x16..]);
        r.BaseRecordRef = BinaryPrimitives.ReadUInt64LittleEndian(record[0x20..]);
        if ((r.RecordFlags & NtfsConst.RecordInUse) == 0) return r.Status = MftRecordStatus.NotInUse;

        FixupStatus fx = ApplyFixups(record, mode);
        if (fx == FixupStatus.Torn) return r.Status = MftRecordStatus.Torn;
        if (fx == FixupStatus.Invalid) return r.Status = MftRecordStatus.InvalidHeader;

        int usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]);
        int usaCount = BinaryPrimitives.ReadUInt16LittleEndian(record[6..]);
        int firstAttr = BinaryPrimitives.ReadUInt16LittleEndian(record[0x14..]);
        uint bytesInUse = BinaryPrimitives.ReadUInt32LittleEndian(record[0x18..]);
        if (usaOffset >= 0x30) r.HeaderRecordNumber = BinaryPrimitives.ReadUInt32LittleEndian(record[0x2C..]);
        if (bytesInUse > (uint)record.Length || firstAttr < usaOffset + usaCount * 2 || firstAttr + 4 > (int)bytesInUse)
            return r.Status = MftRecordStatus.InvalidHeader;

        WalkAttributes(record[..(int)bytesInUse], firstAttr, recordNumber, ref r, names);
        if (r.HasReparsePoint && r.ReparseTag == 0) r.ReparseTag = r.FileNameReparseTag;
        return r.Status = MftRecordStatus.Ok;
    }

    /// <summary>Returns the UTF-16 name of a <see cref="MftNameRef"/> produced from <paramref name="record"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<char> GetName(ReadOnlySpan<byte> record, in MftNameRef name) =>
        MemoryMarshal.Cast<byte, char>(record.Slice(name.NameOffset, name.NameLength * 2));

    /// <summary>Returns the mount-point substitute name (<c>\??\Volume{...}\</c>) or an empty span.</summary>
    public static ReadOnlySpan<char> GetMountTarget(ReadOnlySpan<byte> record, in MftParsedRecord r) =>
        r.MountTargetLength == 0 ? default
            : MemoryMarshal.Cast<byte, char>(record.Slice(r.MountTargetOffset, r.MountTargetLength * 2));

    /// <summary>The resident $ATTRIBUTE_LIST value (empty if absent or non-resident).</summary>
    public static ReadOnlySpan<byte> GetAttributeList(ReadOnlySpan<byte> record, in MftParsedRecord r) =>
        r.AttributeListLength == 0 ? default : record.Slice(r.AttributeListOffset, r.AttributeListLength);

    /// <summary>The mapping pairs of the first non-resident unnamed $DATA instance (empty if none).</summary>
    public static ReadOnlySpan<byte> GetDataRuns(ReadOnlySpan<byte> record, in MftParsedRecord r) =>
        r.DataRunsOffset == 0 ? default : record.Slice(r.DataRunsOffset, r.DataRunsLength);

    /// <summary>Reads the next entry of an attribute list value. Returns false at the end or on malformed data.</summary>
    public static bool TryReadAttributeListEntry(ReadOnlySpan<byte> list, ref int offset, out MftAttributeListEntry entry)
    {
        entry = default;
        if (offset < 0 || offset > list.Length - 0x1A) return false;
        ReadOnlySpan<byte> s = list[offset..];
        int recLen = BinaryPrimitives.ReadUInt16LittleEndian(s[4..]);
        int nameLen = s[6];
        int nameOff = s[7];
        if (recLen < 0x1A || recLen > s.Length || nameOff + nameLen * 2 > recLen) return false;
        entry.Type = BinaryPrimitives.ReadUInt32LittleEndian(s);
        entry.LowestVcn = BinaryPrimitives.ReadInt64LittleEndian(s[8..]);
        entry.SegmentRef = BinaryPrimitives.ReadUInt64LittleEndian(s[0x10..]);
        entry.Instance = BinaryPrimitives.ReadUInt16LittleEndian(s[0x18..]);
        entry.NameOffset = offset + nameOff;
        entry.NameLength = nameLen;
        offset += recLen;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void WalkAttributes(Span<byte> rec, int off, uint recordNumber, ref MftParsedRecord r, Span<MftNameRef> names)
    {
        int limit = rec.Length;
        while (true)
        {
            if (off > limit - 4) { r.AttributesCorrupt = true; return; } // no end marker
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(rec[off..]);
            if (type == NtfsConst.EndMarker) return;
            if (off > limit - 0x18) { r.AttributesCorrupt = true; return; }
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(rec[(off + 4)..]);
            if (len < 0x18 || len > (uint)(limit - off) || (len & 7) != 0) { r.AttributesCorrupt = true; return; }
            int alen = (int)len;
            ReadOnlySpan<byte> a = rec.Slice(off, alen);
            byte nonResident = a[8];
            int nameLen = a[9];
            int nameOff = BinaryPrimitives.ReadUInt16LittleEndian(a[0xA..]);
            ushort aflags = BinaryPrimitives.ReadUInt16LittleEndian(a[0xC..]);
            ReadOnlySpan<char> attrName = default;
            if (nameLen != 0)
            {
                if (nameOff + nameLen * 2 > alen) { r.AttributesCorrupt = true; return; }
                attrName = MemoryMarshal.Cast<byte, char>(a.Slice(nameOff, nameLen * 2));
            }

            if (nonResident == 0)
            {
                uint valueLen = BinaryPrimitives.ReadUInt32LittleEndian(a[0x10..]);
                int valueOff = BinaryPrimitives.ReadUInt16LittleEndian(a[0x14..]);
                if (valueOff > alen || valueLen > (uint)(alen - valueOff)) { r.AttributesCorrupt = true; return; }
                Resident(rec, off + valueOff, (int)valueLen, type, attrName, aflags, recordNumber, ref r, names);
            }
            else
            {
                if (alen < 0x40) { r.AttributesCorrupt = true; return; }
                long lowestVcn = BinaryPrimitives.ReadInt64LittleEndian(a[0x10..]);
                long highestVcn = BinaryPrimitives.ReadInt64LittleEndian(a[0x18..]);
                int mpo = BinaryPrimitives.ReadUInt16LittleEndian(a[0x20..]);
                long allocated = BinaryPrimitives.ReadInt64LittleEndian(a[0x28..]);
                long dataSize = BinaryPrimitives.ReadInt64LittleEndian(a[0x30..]);
                long total = allocated;
                // TotalAllocated (+0x40) exists only in the compressed/sparse header form.
                if ((aflags & (NtfsConst.AttrFlagCompressionMask | NtfsConst.AttrFlagSparse)) != 0 && mpo >= 0x48 && alen >= 0x48)
                    total = BinaryPrimitives.ReadInt64LittleEndian(a[0x40..]);
                if (lowestVcn < 0 || allocated < 0 || dataSize < 0 || total < 0 || mpo > alen || mpo < 0x40)
                {
                    r.AttributesCorrupt = true; // skip just this attribute
                }
                else
                {
                    NonResident(off, alen, mpo, type, attrName, aflags, lowestVcn, highestVcn, allocated, dataSize, total, recordNumber, ref r);
                }
            }
            off += alen;
        }
    }

    private static void Resident(Span<byte> rec, int v, int valueLen, uint type, ReadOnlySpan<char> attrName, ushort aflags,
        uint recordNumber, ref MftParsedRecord r, Span<MftNameRef> names)
    {
        switch (type)
        {
            case NtfsConst.AttrStandardInformation:
                if (!r.HasStandardInformation && valueLen >= 0x24)
                {
                    r.HasStandardInformation = true;
                    r.LastWriteTime = BinaryPrimitives.ReadInt64LittleEndian(rec[(v + 8)..]);
                    r.FileAttributes = BinaryPrimitives.ReadUInt32LittleEndian(rec[(v + 0x20)..]);
                }
                break;

            case NtfsConst.AttrAttributeList:
                r.HasAttributeList = true;
                r.AttributeListOffset = (ushort)v;
                r.AttributeListLength = (ushort)valueLen;
                break;

            case NtfsConst.AttrFileName:
            {
                if (valueLen < 0x42) { r.AttributesCorrupt = true; break; }
                int nlen = rec[v + 0x40];
                byte ns = rec[v + 0x41];
                if (0x42 + nlen * 2 > valueLen) { r.AttributesCorrupt = true; break; }
                uint fnAttr = BinaryPrimitives.ReadUInt32LittleEndian(rec[(v + 0x38)..]);
                if ((fnAttr & 0x400) != 0 && r.FileNameReparseTag == 0)
                    r.FileNameReparseTag = BinaryPrimitives.ReadUInt32LittleEndian(rec[(v + 0x3C)..]);
                if (ns == NtfsConst.NamespaceDos || nlen == 0) break;
                if (r.NameCount >= names.Length) { r.NamesTruncated = true; break; }
                ref MftNameRef n = ref names[r.NameCount++];
                n.ParentRef = BinaryPrimitives.ReadUInt64LittleEndian(rec[v..]);
                n.NameOffset = (ushort)(v + 0x42);
                n.NameLength = (byte)nlen;
                n.Namespace = ns;
                break;
            }

            case NtfsConst.AttrData:
                if (attrName.IsEmpty)
                {
                    if (!r.HasUnnamedData)
                    {
                        r.HasUnnamedData = true;
                        r.DataResident = true;
                        r.DataFlags = aflags;
                        r.DataSize = valueLen;
                        r.DataAllocated = 0;
                    }
                }
                else
                {
                    NamedStream(attrName, valueLen, 0, recordNumber, ref r);
                }
                break;

            case NtfsConst.AttrReparsePoint:
                r.HasReparsePoint = true;
                if (valueLen >= 4)
                {
                    uint tag = BinaryPrimitives.ReadUInt32LittleEndian(rec[v..]);
                    r.ReparseTag = tag;
                    if (tag == 0xA0000003u && valueLen >= 16)
                    {
                        int subOff = BinaryPrimitives.ReadUInt16LittleEndian(rec[(v + 8)..]);
                        int subLen = BinaryPrimitives.ReadUInt16LittleEndian(rec[(v + 10)..]);
                        int start = 16 + subOff;
                        if ((subLen & 1) == 0 && subLen > 0 && start + subLen <= valueLen && start + v + subLen <= rec.Length)
                        {
                            ReadOnlySpan<char> target = MemoryMarshal.Cast<byte, char>(rec.Slice(v + start, subLen));
                            if (target.StartsWith(@"\??\Volume{", StringComparison.OrdinalIgnoreCase))
                            {
                                r.IsVolumeMountPoint = true;
                                r.MountTargetOffset = (ushort)(v + start);
                                r.MountTargetLength = (ushort)(subLen / 2);
                            }
                        }
                    }
                }
                break;
        }
    }

    private static void NonResident(int off, int alen, int mpo, uint type, ReadOnlySpan<char> attrName, ushort aflags,
        long lowestVcn, long highestVcn, long allocated, long dataSize, long total, uint recordNumber, ref MftParsedRecord r)
    {
        switch (type)
        {
            case NtfsConst.AttrData:
                if (attrName.IsEmpty)
                {
                    if (lowestVcn == 0)
                    {
                        if (!r.HasUnnamedData)
                        {
                            r.HasUnnamedData = true;
                            r.DataResident = false;
                            r.DataFlags = aflags;
                            r.DataSize = dataSize;
                            r.DataAllocated = total;
                        }
                    }
                    else
                    {
                        r.HasDataContinuation = true;
                    }
                    if (r.DataRunsOffset == 0 && mpo < alen)
                    {
                        r.DataRunsOffset = (ushort)(off + mpo);
                        r.DataRunsLength = (ushort)(alen - mpo);
                        r.DataRunsLowestVcn = lowestVcn;
                        r.DataRunsHighestVcn = highestVcn;
                    }
                }
                else if (lowestVcn == 0)
                {
                    NamedStream(attrName, dataSize, total, recordNumber, ref r);
                }
                break;

            case NtfsConst.AttrIndexAllocation:
                if (lowestVcn == 0 && attrName.SequenceEqual(NtfsConst.DirectoryIndexName))
                {
                    r.HasIndexAllocation = true;
                    r.IndexAllocated += allocated;
                }
                break;

            case NtfsConst.AttrAttributeList:
                r.HasAttributeList = true;
                r.AttributeListNonResident = true;
                break;

            case NtfsConst.AttrReparsePoint:
                r.HasReparsePoint = true; // tag comes from the $FILE_NAME copy
                break;
        }
    }

    private static void NamedStream(ReadOnlySpan<char> name, long size, long allocated, uint recordNumber, ref MftParsedRecord r)
    {
        if (recordNumber == NtfsConst.BadClusRecord && name.SequenceEqual(NtfsConst.BadClusStreamName)) return;
        if (name.SequenceEqual(NtfsConst.WofStreamName))
        {
            r.HasWofData = true;
            r.WofSize += size;
            r.WofAllocated += allocated;
            return;
        }
        r.AdsCount++;
        r.AdsSize += size;
        r.AdsAllocated += allocated;
    }
}
