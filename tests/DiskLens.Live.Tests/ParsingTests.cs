using System.Buffers.Binary;
using System.Text;
using DiskLens.Core.Interop;
using DiskLens.Live.Interop;
using DiskLens.Live.Notify;
using DiskLens.Live.Usn;

namespace DiskLens.Live.Tests;

public class UsnRecordParsingTests
{
    private static byte[] V2(ulong frn, ulong parent, long usn, uint reason, uint attr, string name, long timeStamp = 0x01DA_0000_0000_0000)
    {
        int nameBytes = name.Length * 2;
        int len = (60 + nameBytes + 7) & ~7; // records are 8-byte aligned
        var b = new byte[len];
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0), (uint)len);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(6), 0);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(8), frn);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(16), parent);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(24), usn);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(32), timeStamp);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(40), reason);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(44), 0);      // SourceInfo
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(48), 0x123);  // SecurityId
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(52), attr);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(56), (ushort)nameBytes);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(58), 60);
        Encoding.Unicode.GetBytes(name).CopyTo(b, 60);
        return b;
    }

    private static byte[] V3(ulong frnLow, ulong frnHigh, ulong parentLow, ulong parentHigh, long usn, uint reason, uint attr, string name)
    {
        int nameBytes = name.Length * 2;
        int len = (76 + nameBytes + 7) & ~7;
        var b = new byte[len];
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0), (uint)len);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4), 3);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(8), frnLow);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(16), frnHigh);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(24), parentLow);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(32), parentHigh);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(40), usn);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(48), 77);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(56), reason);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(60), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(64), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(68), attr);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(72), (ushort)nameBytes);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(74), 76);
        Encoding.Unicode.GetBytes(name).CopyTo(b, 76);
        return b;
    }

    private static byte[] ReadOutput(long nextUsn, params byte[][] records)
    {
        var b = new byte[8 + records.Sum(r => r.Length)];
        BinaryPrimitives.WriteInt64LittleEndian(b, nextUsn);
        int off = 8;
        foreach (var r in records) { r.CopyTo(b, off); off += r.Length; }
        return b;
    }

    [Fact]
    public void V2_record_fields_at_documented_offsets()
    {
        ulong frn = 0x0003_0000_0001_2345, parent = 0x0001_0000_0000_0005;
        var bytes = V2(frn, parent, 123456789, UsnReason.FileCreate | UsnReason.Close, FileAttr.Archive, "çğıöşü İI.txt");
        Assert.True(UsnRecordParser.TryParse(bytes, out var r, out var name));
        Assert.Equal(2, r.MajorVersion);
        Assert.Equal(frn, r.Frn);
        Assert.Equal(0UL, r.FrnHigh);
        Assert.Equal(parent, r.ParentFrn);
        Assert.Equal(123456789, r.Usn);
        Assert.Equal(0x01DA_0000_0000_0000, r.TimeStamp);
        Assert.Equal(UsnReason.FileCreate | UsnReason.Close, r.Reason);
        Assert.Equal(0x123u, r.SecurityId);
        Assert.Equal(FileAttr.Archive, r.FileAttributes);
        Assert.Equal("çğıöşü İI.txt", name.ToString());
        Assert.Equal(bytes.Length, r.RecordLength);
    }

    [Fact]
    public void V3_record_fields_at_documented_offsets()
    {
        var bytes = V3(0x0002_0000_0000_0042, 0, 0x0001_0000_0000_0005, 0, 987, UsnReason.RenameNewName, FileAttr.Directory, "New folder");
        Assert.True(UsnRecordParser.TryParse(bytes, out var r, out var name));
        Assert.Equal(3, r.MajorVersion);
        Assert.Equal(0x0002_0000_0000_0042UL, r.Frn);
        Assert.Equal(0x0001_0000_0000_0005UL, r.ParentFrn);
        Assert.Equal(987, r.Usn);
        Assert.Equal(77, r.TimeStamp);
        Assert.Equal(UsnReason.RenameNewName, r.Reason);
        Assert.Equal(FileAttr.Directory, r.FileAttributes);
        Assert.Equal("New folder", name.ToString());
    }

    [Fact]
    public void Buffer_reader_returns_next_usn_records_and_skips_unknown_versions()
    {
        var v4 = new byte[48];
        BinaryPrimitives.WriteUInt32LittleEndian(v4, 48);
        BinaryPrimitives.WriteUInt16LittleEndian(v4.AsSpan(4), 4); // range-tracking record: skipped
        var buf = ReadOutput(5555,
            V2(10, 5, 100, UsnReason.DataExtend, 0, "a"),
            v4,
            V3(11, 0, 5, 0, 200, UsnReason.FileDelete | UsnReason.Close, 0, "bb"));
        var reader = new UsnBufferReader(buf);
        Assert.Equal(5555, reader.NextUsn);
        var seen = new List<(ulong, string)>();
        while (reader.MoveNext()) seen.Add((reader.Current.Frn, reader.CurrentName.ToString()));
        Assert.False(reader.Malformed);
        Assert.Equal([(10UL, "a"), (11UL, "bb")], seen);
    }

    [Fact]
    public void Malformed_records_are_rejected_without_overrun()
    {
        var good = V2(10, 5, 100, UsnReason.DataExtend, 0, "name");
        // Name runs past the record.
        var badName = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badName.AsSpan(56), 200);
        Assert.False(UsnRecordParser.TryParse(badName, out _, out _));
        // Record length larger than the buffer.
        var badLen = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badLen, 4096);
        Assert.False(UsnRecordParser.TryParse(badLen, out _, out _));
        var reader = new UsnBufferReader(ReadOutput(1, good, badLen));
        Assert.True(reader.MoveNext());
        Assert.False(reader.MoveNext());
        Assert.True(reader.Malformed);
        // Odd name length / offset inside the header.
        var odd = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(odd.AsSpan(58), 40);
        Assert.False(UsnRecordParser.TryParse(odd, out _, out _));
    }

    [Fact]
    public void V3_ids_beyond_64_bits_are_counted_as_unmapped()
    {
        var batch = new UsnChangeBatch();
        Assert.True(UsnRecordParser.TryParse(V3(1, 7, 5, 0, 1, UsnReason.FileCreate, 0, "refs"), out var r, out var name));
        batch.Add(r, name);
        Assert.True(batch.IsEmpty);
        Assert.Equal(1, batch.Unmapped);
    }

    [Fact]
    public unsafe void Interop_struct_sizes_match_win32()
    {
        Assert.Equal(48, sizeof(READ_USN_JOURNAL_DATA_V1));
        Assert.Equal(80, sizeof(USN_JOURNAL_DATA_V2));
        Assert.Equal(24, sizeof(FILE_STANDARD_INFO));
        Assert.Equal(40, sizeof(FILE_BASIC_INFO));
        Assert.Equal(16, sizeof(FILE_COMPRESSION_INFO));
        Assert.Equal(36, sizeof(WIN32_FILE_ATTRIBUTE_DATA));
        Assert.Equal(24, sizeof(FILE_ID_DESCRIPTOR));
        var rd = default(READ_USN_JOURNAL_DATA_V1);
        byte* p = (byte*)&rd;
        Assert.Equal(40, (int)((byte*)&rd.MinMajorVersion - p));
        Assert.Equal(32, (int)((byte*)&rd.UsnJournalID - p));
    }
}

public class NotifyParsingTests
{
    private static byte[] Basic(params (uint Action, string Name)[] entries)
    {
        var ms = new MemoryStream();
        for (int i = 0; i < entries.Length; i++)
        {
            byte[] name = Encoding.Unicode.GetBytes(entries[i].Name);
            int len = (12 + name.Length + 3) & ~3;
            var e = new byte[len];
            BinaryPrimitives.WriteUInt32LittleEndian(e, i == entries.Length - 1 ? 0u : (uint)len);
            BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(4), entries[i].Action);
            BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(8), (uint)name.Length);
            name.CopyTo(e, 12);
            ms.Write(e);
        }
        return ms.ToArray();
    }

    private static byte[] Extended(params (uint Action, string Name, ulong Id, ulong Parent, uint Attr)[] entries)
    {
        var ms = new MemoryStream();
        for (int i = 0; i < entries.Length; i++)
        {
            byte[] name = Encoding.Unicode.GetBytes(entries[i].Name);
            int len = (84 + name.Length + 7) & ~7;
            var e = new byte[len];
            BinaryPrimitives.WriteUInt32LittleEndian(e, i == entries.Length - 1 ? 0u : (uint)len);
            BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(4), entries[i].Action);
            BinaryPrimitives.WriteInt64LittleEndian(e.AsSpan(48), 999_999); // FileSize: must be ignored by consumers
            BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(56), entries[i].Attr);
            BinaryPrimitives.WriteUInt64LittleEndian(e.AsSpan(64), entries[i].Id);
            BinaryPrimitives.WriteUInt64LittleEndian(e.AsSpan(72), entries[i].Parent);
            BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(80), (uint)name.Length);
            name.CopyTo(e, 84);
            ms.Write(e);
        }
        return ms.ToArray();
    }

    [Fact]
    public void Basic_and_extended_notifications_parse()
    {
        var list = new List<DirChangeEvent>();
        Assert.Equal(3, NotifyParser.Parse(Basic((1, @"a\b.txt"), (4, "old"), (5, "new")), extended: false, list));
        Assert.Equal(new DirChangeEvent(FileAction.Added, @"a\b.txt"), list[0]);
        Assert.Equal(FileAction.RenamedOldName, list[1].Action);
        Assert.Equal("new", list[2].RelativePath);

        list.Clear();
        Assert.Equal(2, NotifyParser.Parse(Extended((2, "x", 0x10, 0x5, FileAttr.Archive), (3, @"d\y", 0x11, 0x6, FileAttr.Directory)), extended: true, list));
        Assert.Equal(new DirChangeEvent(FileAction.Removed, "x", 0x10, 0x5, FileAttr.Archive), list[0]);
        Assert.Equal(new DirChangeEvent(FileAction.Modified, @"d\y", 0x11, 0x6, FileAttr.Directory), list[1]);
    }

    [Fact]
    public void Truncated_notification_stops_cleanly()
    {
        var buf = Basic((1, "first"), (1, "second-entry-name"));
        var list = new List<DirChangeEvent>();
        NotifyParser.Parse(buf.AsSpan(0, buf.Length - 6), extended: false, list);
        Assert.Single(list);
        Assert.Equal("first", list[0].RelativePath);
    }
}
