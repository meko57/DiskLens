using System.Buffers.Binary;
using DiskLens.Engines.Mft;

namespace DiskLens.Mft.Tests;

public class FixupTests
{
    private static MftRecordBuilder Sample(int size) =>
        new MftRecordBuilder(42, 7, size).StdInfo().Name(5, 5, "file.txt").Data(size == 1024 ? 700 : 3500);

    [Theory]
    [InlineData(1024)]
    [InlineData(4096)]
    public void Apply_restores_every_sector_tail(int size)
    {
        var b = Sample(size);
        byte[] clean = b.Build(protect: false);
        byte[] disk = b.Build(protect: true);
        Assert.NotEqual(clean, disk);
        for (int i = 1; i <= size / 512; i++)
            Assert.Equal(b.Usn, BinaryPrimitives.ReadUInt16LittleEndian(disk.AsSpan(i * 512 - 2)));

        Assert.Equal(FixupStatus.Applied, MftRecordParser.ApplyFixups(disk, FixupMode.Apply));
        Assert.Equal(clean, disk);
    }

    [Theory]
    [InlineData(1024, 2)]
    [InlineData(4096, 1)]
    [InlineData(4096, 8)]
    public void Torn_sector_is_detected_and_record_left_untouched(int size, int sector)
    {
        byte[] disk = Sample(size).Build();
        BinaryPrimitives.WriteUInt16LittleEndian(disk.AsSpan(sector * 512 - 2), 0x9999);
        byte[] before = disk.ToArray();

        Assert.Equal(FixupStatus.Torn, MftRecordParser.ApplyFixups(disk, FixupMode.Apply));
        Assert.Equal(before, disk);

        var p = new MftParsedRecord();
        Assert.Equal(MftRecordStatus.Torn, MftRecordParser.Parse(disk, 42, FixupMode.Apply, ref p, new MftNameRef[16]));
        Assert.Equal(before, disk);
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(4096)]
    public void Detect_accepts_a_cached_record_changed_since_its_last_write(int size)
    {
        // FSCTL_GET_NTFS_FILE_RECORD returns the cached copy. NTFS refreshes the saved words of the update sequence
        // array only when it writes the record, so after an in-memory change a sector tail (here inside the resident
        // $DATA value) no longer equals its saved word. That is not a torn record.
        byte[] cached = Sample(size).Build(protect: false);
        int tail = 512 - 2;
        BinaryPrimitives.WriteUInt16LittleEndian(cached.AsSpan(tail), 0x7E7E);
        byte[] before = cached.ToArray();

        Assert.Equal(FixupStatus.AlreadyApplied, MftRecordParser.ApplyFixups(cached, FixupMode.Detect));
        Assert.Equal(before, cached);

        var p = new MftParsedRecord();
        var names = new MftNameRef[16];
        Assert.Equal(MftRecordStatus.Ok, MftRecordParser.Parse(cached, 42, FixupMode.Detect, ref p, names));
        Assert.Equal(size == 1024 ? 700 : 3500, p.DataSize);
        Assert.Equal("file.txt", new string(MftRecordParser.GetName(cached, names[0])));
        Assert.Equal(before, cached);
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(4096)]
    public void AlreadyApplied_and_Detect_modes(int size)
    {
        var b = Sample(size);
        byte[] clean = b.Build(protect: false);

        // Re-applying fixups to an in-memory copy would flag every record as torn (critique #4).
        Assert.Equal(FixupStatus.Torn, MftRecordParser.ApplyFixups(clean.ToArray(), FixupMode.Apply));
        Assert.Equal(FixupStatus.AlreadyApplied, MftRecordParser.ApplyFixups(clean.ToArray(), FixupMode.AlreadyApplied));
        byte[] detected = clean.ToArray();
        Assert.Equal(FixupStatus.AlreadyApplied, MftRecordParser.ApplyFixups(detected, FixupMode.Detect));
        Assert.Equal(clean, detected);

        byte[] disk = b.Build(protect: true);
        Assert.Equal(FixupStatus.Applied, MftRecordParser.ApplyFixups(disk, FixupMode.Detect));
        Assert.Equal(clean, disk);

        // Both forms parse to the same result with Detect.
        var names = new MftNameRef[16];
        var p1 = new MftParsedRecord();
        var p2 = new MftParsedRecord();
        byte[] c2 = clean.ToArray(), d2 = b.Build(protect: true);
        Assert.Equal(MftRecordStatus.Ok, MftRecordParser.Parse(c2, 42, FixupMode.Detect, ref p1, names));
        Assert.Equal(MftRecordStatus.Ok, MftRecordParser.Parse(d2, 42, FixupMode.Detect, ref p2, names));
        Assert.Equal(p1.DataSize, p2.DataSize);
        Assert.Equal(size == 1024 ? 700 : 3500, p1.DataSize);
        Assert.Equal(c2, d2);
        Assert.Equal(MftRecordStatus.Ok, MftRecordParser.Parse(clean.ToArray(), 42, FixupMode.AlreadyApplied, ref p1, names));
    }

    [Fact]
    public void Inconsistent_update_sequence_array_is_rejected()
    {
        var names = new MftNameRef[16];
        var p = new MftParsedRecord();

        byte[] r = Sample(1024).Build();
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(6), 0); // UsaCount 0
        Assert.Equal(FixupStatus.Invalid, MftRecordParser.ApplyFixups(r, FixupMode.Apply));
        Assert.Equal(MftRecordStatus.InvalidHeader, MftRecordParser.Parse(r, 42, FixupMode.Apply, ref p, names));

        r = Sample(1024).Build();
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(6), 4); // 3 sectors do not divide 1024
        Assert.Equal(FixupStatus.Invalid, MftRecordParser.ApplyFixups(r, FixupMode.Apply));

        r = Sample(1024).Build();
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(4), 0x31); // odd offset
        Assert.Equal(FixupStatus.Invalid, MftRecordParser.ApplyFixups(r, FixupMode.Apply));

        r = Sample(1024).Build();
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(4), 0x1FA); // array would overlap the first sector tail
        Assert.Equal(FixupStatus.Invalid, MftRecordParser.ApplyFixups(r, FixupMode.Apply));

        r = Sample(1024).Build();
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(4), 0x1F8); // last valid position (ends at the tail)
        Assert.NotEqual(FixupStatus.Invalid, MftRecordParser.ApplyFixups(r, FixupMode.Apply));
    }

    [Fact]
    public void Legacy_ntfs30_header_has_no_record_number()
    {
        var b = new MftRecordBuilder(77, 3) { LegacyHeader = true }.StdInfo().Name(5, 5, "old.txt").Data(10);
        byte[] r = b.Build();
        var p = new MftParsedRecord();
        var names = new MftNameRef[8];
        Assert.Equal(MftRecordStatus.Ok, MftRecordParser.Parse(r, 77, FixupMode.Apply, ref p, names));
        Assert.Equal(uint.MaxValue, p.HeaderRecordNumber);
        Assert.Equal(1, p.NameCount);
        Assert.Equal("old.txt", new string(MftRecordParser.GetName(r, names[0])));
    }
}
