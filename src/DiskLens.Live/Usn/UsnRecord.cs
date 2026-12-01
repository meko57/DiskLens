using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace DiskLens.Live.Usn;

/// <summary>USN_REASON_* bits.</summary>
public static class UsnReason
{
    public const uint DataOverwrite = 0x00000001;
    public const uint DataExtend = 0x00000002;
    public const uint DataTruncation = 0x00000004;
    public const uint NamedDataOverwrite = 0x00000010;
    public const uint NamedDataExtend = 0x00000020;
    public const uint NamedDataTruncation = 0x00000040;
    public const uint FileCreate = 0x00000100;
    public const uint FileDelete = 0x00000200;
    public const uint EaChange = 0x00000400;
    public const uint SecurityChange = 0x00000800;
    public const uint RenameOldName = 0x00001000;
    public const uint RenameNewName = 0x00002000;
    public const uint IndexableChange = 0x00004000;
    public const uint BasicInfoChange = 0x00008000;
    public const uint HardLinkChange = 0x00010000;
    public const uint CompressionChange = 0x00020000;
    public const uint EncryptionChange = 0x00040000;
    public const uint ObjectIdChange = 0x00080000;
    public const uint ReparsePointChange = 0x00100000;
    public const uint StreamChange = 0x00200000;
    public const uint Close = 0x80000000;

    /// <summary>Reasons that change sizes/allocation (re-query needed).</summary>
    public const uint DataMask = DataOverwrite | DataExtend | DataTruncation |
        NamedDataOverwrite | NamedDataExtend | NamedDataTruncation |
        CompressionChange | ReparsePointChange | StreamChange | EncryptionChange;

    /// <summary>Reasons that change any value the store keeps (size, alloc, attributes, mtime, links).</summary>
    public const uint ValueMask = DataMask | BasicInfoChange | HardLinkChange | FileCreate;

    /// <summary>ReasonMask passed to FSCTL_READ_USN_JOURNAL.</summary>
    public const uint ReadMask = DataOverwrite | DataExtend | DataTruncation |
        NamedDataOverwrite | NamedDataExtend | NamedDataTruncation |
        FileCreate | FileDelete | RenameOldName | RenameNewName | BasicInfoChange |
        HardLinkChange | CompressionChange | ReparsePointChange | StreamChange | Close;
}

/// <summary>One parsed USN_RECORD_V2 / V3 (the name is returned separately as a span into the buffer).</summary>
public struct UsnRecord
{
    public ushort MajorVersion;
    public ushort MinorVersion;
    /// <summary>Low 64 bits of the file reference (the whole FRN on NTFS).</summary>
    public ulong Frn;
    /// <summary>High 64 bits of a V3 128-bit id (0 on NTFS; non-zero only on ReFS).</summary>
    public ulong FrnHigh;
    public ulong ParentFrn;
    public ulong ParentFrnHigh;
    public long Usn;
    public long TimeStamp;
    public uint Reason;
    public uint SourceInfo;
    public uint SecurityId;
    public uint FileAttributes;
    public int RecordLength;
}

/// <summary>Parses USN records from raw buffers. Layouts:
/// <list type="bullet">
/// <item>V2: RecordLength u32 @0, Major u16 @4, Minor u16 @6, FRN u64 @8, ParentFRN u64 @16, Usn i64 @24,
/// TimeStamp i64 @32, Reason u32 @40, SourceInfo u32 @44, SecurityId u32 @48, FileAttributes u32 @52,
/// FileNameLength u16 @56 (bytes), FileNameOffset u16 @58, FileName @60.</item>
/// <item>V3: FRN 128-bit @8, ParentFRN 128-bit @24, Usn @40, TimeStamp @48, Reason @56, SourceInfo @60,
/// SecurityId @64, FileAttributes @68, FileNameLength @72, FileNameOffset @74, FileName @76.</item>
/// </list></summary>
public static class UsnRecordParser
{
    public const int V2HeaderSize = 60;
    public const int V3HeaderSize = 76;

    /// <summary>
    /// Parses the record at the start of <paramref name="span"/>. Returns false for a malformed record or an
    /// unsupported version (V4 range records are skipped by the caller via <see cref="UsnRecord.RecordLength"/>
    /// when it is still valid).
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> span, out UsnRecord record, out ReadOnlySpan<char> name)
    {
        record = default;
        name = default;
        if (span.Length < 8) return false;
        int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(span);
        if (length < 8 || length > span.Length) return false;
        record.RecordLength = length;
        record.MajorVersion = BinaryPrimitives.ReadUInt16LittleEndian(span[4..]);
        record.MinorVersion = BinaryPrimitives.ReadUInt16LittleEndian(span[6..]);
        int nameLen, nameOff, header;
        ReadOnlySpan<byte> r = span[..length];
        switch (record.MajorVersion)
        {
            case 2:
                if (length < V2HeaderSize) return false;
                record.Frn = BinaryPrimitives.ReadUInt64LittleEndian(r[8..]);
                record.ParentFrn = BinaryPrimitives.ReadUInt64LittleEndian(r[16..]);
                record.Usn = BinaryPrimitives.ReadInt64LittleEndian(r[24..]);
                record.TimeStamp = BinaryPrimitives.ReadInt64LittleEndian(r[32..]);
                record.Reason = BinaryPrimitives.ReadUInt32LittleEndian(r[40..]);
                record.SourceInfo = BinaryPrimitives.ReadUInt32LittleEndian(r[44..]);
                record.SecurityId = BinaryPrimitives.ReadUInt32LittleEndian(r[48..]);
                record.FileAttributes = BinaryPrimitives.ReadUInt32LittleEndian(r[52..]);
                nameLen = BinaryPrimitives.ReadUInt16LittleEndian(r[56..]);
                nameOff = BinaryPrimitives.ReadUInt16LittleEndian(r[58..]);
                header = V2HeaderSize;
                break;
            case 3:
                if (length < V3HeaderSize) return false;
                record.Frn = BinaryPrimitives.ReadUInt64LittleEndian(r[8..]);
                record.FrnHigh = BinaryPrimitives.ReadUInt64LittleEndian(r[16..]);
                record.ParentFrn = BinaryPrimitives.ReadUInt64LittleEndian(r[24..]);
                record.ParentFrnHigh = BinaryPrimitives.ReadUInt64LittleEndian(r[32..]);
                record.Usn = BinaryPrimitives.ReadInt64LittleEndian(r[40..]);
                record.TimeStamp = BinaryPrimitives.ReadInt64LittleEndian(r[48..]);
                record.Reason = BinaryPrimitives.ReadUInt32LittleEndian(r[56..]);
                record.SourceInfo = BinaryPrimitives.ReadUInt32LittleEndian(r[60..]);
                record.SecurityId = BinaryPrimitives.ReadUInt32LittleEndian(r[64..]);
                record.FileAttributes = BinaryPrimitives.ReadUInt32LittleEndian(r[68..]);
                nameLen = BinaryPrimitives.ReadUInt16LittleEndian(r[72..]);
                nameOff = BinaryPrimitives.ReadUInt16LittleEndian(r[74..]);
                header = V3HeaderSize;
                break;
            default:
                return false;
        }
        if ((nameLen & 1) != 0 || nameOff < header || nameOff + nameLen > length) return false;
        name = MemoryMarshal.Cast<byte, char>(r.Slice(nameOff, nameLen));
        return true;
    }
}

/// <summary>
/// Iterates the output of FSCTL_READ_USN_JOURNAL: 8 bytes of next-USN, then back-to-back records.
/// Malformed records stop the iteration (<see cref="Malformed"/> becomes true); unknown versions are skipped.
/// </summary>
public ref struct UsnBufferReader
{
    private readonly ReadOnlySpan<byte> _buffer;
    private int _offset;

    public UsnBufferReader(ReadOnlySpan<byte> buffer)
    {
        _buffer = buffer;
        _offset = 8;
        NextUsn = buffer.Length >= 8 ? BinaryPrimitives.ReadInt64LittleEndian(buffer) : 0;
        Current = default;
        CurrentName = default;
        Malformed = buffer.Length < 8;
    }

    /// <summary>The USN to pass as StartUsn of the next read.</summary>
    public long NextUsn { get; }
    public UsnRecord Current;
    public ReadOnlySpan<char> CurrentName;
    public bool Malformed { get; private set; }

    public bool MoveNext()
    {
        while (_offset + 8 <= _buffer.Length)
        {
            ReadOnlySpan<byte> rest = _buffer[_offset..];
            int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(rest);
            if (length < 8 || length > rest.Length)
            {
                Malformed = true;
                return false;
            }
            _offset += length;
            if (UsnRecordParser.TryParse(rest, out Current, out CurrentName)) return true;
            ushort major = BinaryPrimitives.ReadUInt16LittleEndian(rest[4..]);
            if (major is 2 or 3)
            {
                Malformed = true; // a known version that does not parse: stop rather than guess
                return false;
            }
            // Other versions (V4 range-tracking records) are skipped.
        }
        return false;
    }
}
