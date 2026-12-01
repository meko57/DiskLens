using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Engines.Mft;

namespace DiskLens.Mft.Tests;

public class RecordParserTests
{
    private static (MftParsedRecord P, MftNameRef[] Names, byte[] Raw) Parse(MftRecordBuilder b, FixupMode mode = FixupMode.Apply)
    {
        byte[] raw = b.Build(protect: mode != FixupMode.AlreadyApplied);
        var names = new MftNameRef[MftRecordParser.MaxNamesPerRecord(raw.Length)];
        var p = new MftParsedRecord();
        Assert.Equal(MftRecordStatus.Ok, MftRecordParser.Parse(raw, b.RecordNumber, mode, ref p, names));
        Assert.False(p.AttributesCorrupt);
        return (p, names, raw);
    }

    private static (long Size, long Alloc, NodeFlags Flags) Own(in MftParsedRecord p, bool includeIndex = false)
    {
        MftSizing.Contribution(in p, p.IsDirectory, includeIndex, takeData: true, out _, out long size, out long alloc, out NodeFlags f);
        return (size, alloc, f);
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(4096)]
    public void Resident_data_has_zero_allocation(int recordSize)
    {
        var (p, names, raw) = Parse(new MftRecordBuilder(100, 9, recordSize).StdInfo(0x01D9_1111_2222_3333, 0x21).Name(5, 5, "tiny.txt").Data(123));
        Assert.Equal((ushort)9, p.SequenceNumber);
        Assert.Equal(100u, p.HeaderRecordNumber);
        Assert.True(p.InUse);
        Assert.False(p.IsDirectory);
        Assert.Equal(0x01D9_1111_2222_3333, p.LastWriteTime);
        Assert.Equal(0x21u, p.FileAttributes);
        Assert.True(p.HasUnnamedData && p.DataResident);
        var own = Own(p);
        Assert.Equal(123, own.Size);
        Assert.Equal(0, own.Alloc);
        Assert.True(own.Flags.Has(NodeFlags.Resident));
        Assert.Equal("tiny.txt", new string(MftRecordParser.GetName(raw, names[0])));
        Assert.Equal(NtfsConst.MakeReference(5, 5), names[0].ParentRef);
    }

    [Fact]
    public void Non_resident_data_uses_data_size_and_allocated_size()
    {
        var (p, _, _) = Parse(new MftRecordBuilder(101).StdInfo().Name(5, 5, "big.bin").DataNonResident(1_000_001, 1_003_520));
        var own = Own(p);
        Assert.Equal(1_000_001, own.Size);
        Assert.Equal(1_003_520, own.Alloc);
        Assert.False(own.Flags.Has(NodeFlags.Resident));
    }

    [Fact]
    public void Compressed_uses_total_allocated_only_with_the_long_header()
    {
        var (p, _, _) = Parse(new MftRecordBuilder(102).StdInfo(attributes: 0x820).Name(5, 5, "c.log")
            .DataNonResident(300_000, 327_680, flags: 0x0001, totalAllocated: 65_536));
        var own = Own(p);
        Assert.Equal(300_000, own.Size);
        Assert.Equal(65_536, own.Alloc);
        Assert.True(own.Flags.Has(NodeFlags.Compressed));

        // Compression flag but MappingPairsOffset 0x40: there is no TotalAllocated field → AllocatedSize.
        var (q, _, _) = Parse(new MftRecordBuilder(103).StdInfo().Name(5, 5, "c2.log")
            .NonResident(NtfsConst.AttrData, 300_000, 327_680, flags: 0x0001, totalAllocated: 65_536, forceShortHeader: true));
        Assert.Equal(327_680, Own(q).Alloc);
    }

    [Fact]
    public void Sparse_uses_total_allocated()
    {
        var (p, _, _) = Parse(new MftRecordBuilder(104).StdInfo(attributes: 0x220).Name(5, 5, "sparse.vhd")
            .DataNonResident(10L << 30, 10L << 30, flags: NtfsConst.AttrFlagSparse, totalAllocated: 1 << 20));
        var own = Own(p);
        Assert.Equal(10L << 30, own.Size);
        Assert.Equal(1 << 20, own.Alloc);
        Assert.True(own.Flags.Has(NodeFlags.Sparse));
    }

    [Fact]
    public void Alternate_streams_add_allocation_only_and_wof_is_not_an_ads()
    {
        var (p, _, _) = Parse(new MftRecordBuilder(105).StdInfo().Name(5, 5, "dl.zip")
            .DataNonResident(5000, 8192)
            .Data(26, name: "Zone.Identifier")
            .DataNonResident(9000, 12288, name: "thumb"));
        Assert.Equal(2, p.AdsCount);
        Assert.Equal(26 + 9000, p.AdsSize);
        Assert.Equal(12288, p.AdsAllocated);
        var own = Own(p);
        Assert.Equal(5000, own.Size);
        Assert.Equal(8192 + 12288, own.Alloc);
        Assert.True(own.Flags.Has(NodeFlags.HasAds));

        // CompactOS: sparse unnamed stream with nothing allocated + WofCompressedData backing stream + WOF reparse tag.
        var (w, _, _) = Parse(new MftRecordBuilder(106).StdInfo(attributes: 0x620).Name(5, 5, "app.exe")
            .DataNonResident(100_000, 102_400, flags: NtfsConst.AttrFlagSparse, totalAllocated: 0)
            .Reparse(ReparseTag.Wof)
            .DataNonResident(30_000, 32_768, name: NtfsConst.WofStreamName));
        Assert.True(w.HasWofData);
        Assert.Equal(0, w.AdsCount);
        var wo = Own(w);
        Assert.Equal(100_000, wo.Size);
        Assert.Equal(32_768, wo.Alloc);
        Assert.True(wo.Flags.Has(NodeFlags.Wof));
        Assert.True(wo.Flags.Has(NodeFlags.Reparse));
        Assert.False(wo.Flags.Has(NodeFlags.HasAds));
    }

    [Fact]
    public void Win32_dos_pair_keeps_one_link_and_header_link_count_is_ignored()
    {
        var (p, names, raw) = Parse(new MftRecordBuilder(107).StdInfo()
            .Name(40, 2, "A long file name.txt", NtfsConst.NamespaceWin32)
            .Name(40, 2, "ALONGF~1.TXT", NtfsConst.NamespaceDos)
            .Data(5));
        Assert.Equal((ushort)2, p.HeaderLinkCount);
        Assert.Equal(1, p.NameCount);
        Assert.Equal("A long file name.txt", new string(MftRecordParser.GetName(raw, names[0])));
        Assert.Equal(NtfsConst.NamespaceWin32, names[0].Namespace);
    }

    [Fact]
    public void Posix_hard_links_are_separate_links()
    {
        var (p, names, raw) = Parse(new MftRecordBuilder(108).StdInfo()
            .Name(40, 2, "Readme", NtfsConst.NamespacePosix)
            .Name(41, 3, "readme", NtfsConst.NamespacePosix)
            .Name(42, 1, "copy.txt", NtfsConst.NamespaceWin32AndDos)
            .Data(5));
        Assert.Equal(3, p.NameCount);
        Assert.Equal(NtfsConst.MakeReference(41, 3), names[1].ParentRef);
        Assert.Equal("readme", new string(MftRecordParser.GetName(raw, names[1])));
    }

    [Fact]
    public void Extension_record_with_continuation_segment_contributes_no_size()
    {
        var b = new MftRecordBuilder(300, 4).ExtensionOf(120, 6)
            .DataNonResident(1, 1, lowestVcn: 4096, runs: RunListEncoder.Encode((700L, 64L)))
            .Name(40, 2, "second link.txt", NtfsConst.NamespaceWin32AndDos);
        var (p, _, _) = Parse(b);
        Assert.True(p.IsExtension);
        Assert.Equal(NtfsConst.MakeReference(120, 6), p.BaseRecordRef);
        Assert.False(p.HasUnnamedData);
        Assert.True(p.HasDataContinuation);
        Assert.Equal(4096, p.DataRunsLowestVcn);
        Assert.Equal(1, p.NameCount);
        Assert.False(p.HasExtensionContribution);
    }

    [Fact]
    public void Attribute_list_is_reported_and_enumerable()
    {
        var b = new MftRecordBuilder(121, 6).StdInfo().Name(5, 5, "frag.bin")
            .AttributeList(
                (NtfsConst.AttrStandardInformation, 0, NtfsConst.MakeReference(121, 6), null),
                (NtfsConst.AttrData, 0, NtfsConst.MakeReference(121, 6), null),
                (NtfsConst.AttrData, 4096, NtfsConst.MakeReference(300, 4), null),
                (NtfsConst.AttrData, 0, NtfsConst.MakeReference(301, 1), "Zone.Identifier"))
            .DataNonResident(50_000_000, 50_003_968, highestVcn: 4095);
        var (p, _, raw) = Parse(b);
        Assert.True(p.HasAttributeList);
        Assert.False(p.AttributeListNonResident);
        var list = MftRecordParser.GetAttributeList(raw, p);
        int off = 0;
        var entries = new List<MftAttributeListEntry>();
        while (MftRecordParser.TryReadAttributeListEntry(list, ref off, out var e)) entries.Add(e);
        Assert.Equal(4, entries.Count);
        Assert.Equal(4096, entries[2].LowestVcn);
        Assert.Equal(300u, NtfsConst.RecordOf(entries[2].SegmentRef));
        Assert.Equal(15, entries[3].NameLength);
        Assert.Equal(off, list.Length);
    }

    [Fact]
    public void BadClus_bad_stream_is_ignored_only_in_record_8()
    {
        MftRecordBuilder Make(uint rec) => new MftRecordBuilder(rec, 8).StdInfo().Name(5, 5, "$BadClus").Data(0)
            .DataNonResident(1L << 40, 1L << 40, name: "$Bad", flags: NtfsConst.AttrFlagSparse, totalAllocated: 4096);
        var (p, _, _) = Parse(Make(NtfsConst.BadClusRecord));
        Assert.Equal(0, p.AdsCount);
        var own = Own(p);
        Assert.Equal(0, own.Size);
        Assert.Equal(0, own.Alloc);

        var (q, _, _) = Parse(Make(200));
        Assert.Equal(1, q.AdsCount);
    }

    [Theory]
    [InlineData(0x9000001Au, true)]   // IO_REPARSE_TAG_CLOUD
    [InlineData(0x9000301Au, true)]   // CLOUD_3
    [InlineData(0x9000001Cu, false)]  // ProjFS
    [InlineData(0x90001018u, false)]  // WCI
    public void Cloud_tag_mask(uint tag, bool cloud)
    {
        var (p, _, _) = Parse(new MftRecordBuilder(130).StdInfo(attributes: 0x400420).Name(5, 5, "c.docx").Reparse(tag)
            .DataNonResident(40_000, 40_960, flags: NtfsConst.AttrFlagSparse, totalAllocated: 0));
        var own = Own(p);
        Assert.Equal(tag, p.ReparseTag);
        Assert.Equal(cloud, own.Flags.Has(NodeFlags.CloudPlaceholder));
        Assert.Equal(40_000, own.Size);
        Assert.Equal(0, own.Alloc);
    }

    [Fact]
    public void Mount_point_vs_junction()
    {
        var (mp, _, raw) = Parse(new MftRecordBuilder(140).Dir().StdInfo(attributes: 0x410).Name(5, 5, "mnt").IndexRoot()
            .Reparse(ReparseTag.MountPoint, @"\??\Volume{12345678-aaaa-bbbb-cccc-1234567890ab}\"));
        Assert.True(mp.IsVolumeMountPoint);
        Assert.True(Own(mp).Flags.Has(NodeFlags.MountPoint));
        Assert.Equal(@"\\?\Volume{12345678-aaaa-bbbb-cccc-1234567890ab}\",
            MftSizing.NormalizeMountTarget(MftRecordParser.GetMountTarget(raw, mp)));

        var (j, _, _) = Parse(new MftRecordBuilder(141).Dir().StdInfo(attributes: 0x410).Name(5, 5, "junction").IndexRoot()
            .Reparse(ReparseTag.MountPoint, @"\??\C:\Users\Public"));
        Assert.False(j.IsVolumeMountPoint);
        var jf = Own(j).Flags;
        Assert.True(jf.Has(NodeFlags.Reparse));
        Assert.False(jf.Has(NodeFlags.MountPoint));
    }

    [Fact]
    public void Directory_index_allocation_is_optional_own_allocation()
    {
        var (p, _, _) = Parse(new MftRecordBuilder(150).Dir().StdInfo(attributes: 0x10).Name(5, 5, "folder").IndexRoot()
            .IndexAllocation(16384).IndexAllocation(4096, name: "$SDH"));
        Assert.True(p.IsDirectory);
        Assert.True(p.HasIndexAllocation);
        Assert.Equal(16384, p.IndexAllocated);
        Assert.Equal(0, Own(p).Alloc);
        Assert.Equal(16384, Own(p, includeIndex: true).Alloc);
    }

    [Fact]
    public void Non_file_records_have_a_status_and_never_throw()
    {
        var names = new MftNameRef[16];
        var p = new MftParsedRecord();
        Assert.Equal(MftRecordStatus.Empty, MftRecordParser.Parse(new byte[1024], 1, FixupMode.Apply, ref p, names));
        Assert.Equal(MftRecordStatus.NotInUse, MftRecordParser.Parse(MftRecordBuilder.FreeRecord(2), 2, FixupMode.Apply, ref p, names));
        Assert.Equal(MftRecordStatus.BadSignature, MftRecordParser.Parse(MftRecordBuilder.BaadRecord(3), 3, FixupMode.Apply, ref p, names));
        Assert.Equal(MftRecordStatus.InvalidHeader, MftRecordParser.Parse(new byte[20], 3, FixupMode.Apply, ref p, names));

        // Attribute length running past BytesInUse: walk stops, record still reported.
        byte[] r = new MftRecordBuilder(4).StdInfo().Name(5, 5, "x").Data(10).Build(protect: false);
        int first = BitConverter.ToUInt16(r, 0x14);
        int second = first + BitConverter.ToInt32(r, first + 4);
        BitConverter.GetBytes(0x7FFF_FFF8).CopyTo(r, second + 4);
        Assert.Equal(MftRecordStatus.Ok, MftRecordParser.Parse(r, 4, FixupMode.AlreadyApplied, ref p, names));
        Assert.True(p.AttributesCorrupt);
        Assert.True(p.HasStandardInformation);
        Assert.Equal(0, p.NameCount);
    }
}
