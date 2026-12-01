using DiskLens.Core.Model;
using DiskLens.Engines.Mft;

namespace DiskLens.Mft.Tests;

/// <summary>Single-record decode (live re-queries) and $MFT extent resolution from record 0.</summary>
public class RecordDecodeTests
{
    [Fact]
    public void Decode_merges_extension_records_from_the_attribute_list()
    {
        byte[] baseRec = new MftRecordBuilder(500, 7).StdInfo(0x01DA_0000_0000_0001, 0x20).Name(40, 2, "main.db")
            .AttributeList((NtfsConst.AttrFileName, 0, NtfsConst.MakeReference(501, 3), null),
                           (NtfsConst.AttrData, 0, NtfsConst.MakeReference(501, 3), null),
                           (NtfsConst.AttrData, 0, NtfsConst.MakeReference(502, 1), "Zone.Identifier"))
            .Build(protect: false); // FSCTL output may already be fixed up
        var segments = new Dictionary<uint, byte[]>
        {
            [501] = new MftRecordBuilder(501, 3).ExtensionOf(500, 7).Name(41, 9, "link.db", NtfsConst.NamespacePosix)
                .DataNonResident(123_456, 126_976).Build(),
            [502] = new MftRecordBuilder(502, 1).ExtensionOf(500, 7).Data(26, name: "Zone.Identifier").Build(),
        };

        var info = MftFileRecordReader.Decode(baseRec, 500, s => segments.TryGetValue(s, out var r) ? r.ToArray() : null, false);
        Assert.Equal(MftRecordStatus.Ok, info.Status);
        Assert.True(info.InUse && info.IsComplete && !info.IsDirectory && !info.IsExtension);
        Assert.Equal(NtfsConst.MakeReference(500, 7), info.Frn);
        Assert.Equal(123_456, info.Size);
        Assert.Equal(126_976, info.Allocated);
        Assert.Equal(0x01DA_0000_0000_0001, info.LastWriteTime);
        Assert.Equal(2, info.LinkCount);
        Assert.Contains(info.Links, l => l is { Name: "link.db", Namespace: NtfsConst.NamespacePosix } && l.ParentFrn == NtfsConst.MakeReference(41, 9));
        Assert.Equal(1, info.AdsCount);
        Assert.Equal(26, info.AdsSize);
        Assert.True(info.Flags.Has(NodeFlags.HasAds));

        // A missing or stale segment leaves the result incomplete instead of wrong.
        segments[501] = new MftRecordBuilder(501, 3).ExtensionOf(500, 6).Name(41, 9, "stale.db").Build();
        var partial = MftFileRecordReader.Decode(baseRec.ToArray(), 500, s => segments.TryGetValue(s, out var r) ? r.ToArray() : null, false);
        Assert.False(partial.IsComplete);
        Assert.Equal(1, partial.LinkCount);
        Assert.Equal(0, partial.Size);
    }

    [Fact]
    public void Decode_reports_not_in_use_and_directories()
    {
        var free = MftFileRecordReader.Decode(MftRecordBuilder.FreeRecord(9), 9, null, false);
        Assert.Equal(MftRecordStatus.NotInUse, free.Status);
        Assert.False(free.InUse);
        Assert.Empty(free.Links);

        var dir = MftFileRecordReader.Decode(new MftRecordBuilder(77, 2).Dir().StdInfo(attributes: 0).Name(5, 5, "Dir")
            .IndexRoot().IndexAllocation(8192).Build(), 77, null, includeDirIndexAllocation: true);
        Assert.True(dir.IsDirectory);
        Assert.True(dir.Flags.Has(NodeFlags.IsDir));
        Assert.Equal(0x10u, dir.Attributes);
        Assert.Equal(0, dir.Size);
        Assert.Equal(8192, dir.Allocated);
        Assert.Equal(8192, dir.IndexAllocated);
    }

    private static readonly DataRun[] Extents = [new(0, 5000, 33), new(33, 120, 64), new(97, 9000, 31)];

    [Fact]
    public void Record0_run_list_is_decoded_and_cross_checked()
    {
        byte[] rec0 = new MftRecordBuilder(0, 1).StdInfo().Name(5, 5, "$MFT")
            .DataNonResident(128L * 4096, 128L * 4096, runs: RunListEncoder.Encode(Extents), highestVcn: 127).Build();
        var runs = MftExtentResolver.TryFromRecord0(rec0, FixupMode.Apply, null, out bool complete, out string? error);
        Assert.Null(error);
        Assert.True(complete);
        Assert.Equal(Extents, runs);

        Assert.Same(Extents, MftExtentResolver.Choose(Extents, runs, 128, out string? note));
        Assert.Null(note);
        DataRun[] other = [new(0, 5000, 33), new(33, 121, 64), new(97, 9000, 31)];
        Assert.Throws<MftValidationException>(() => MftExtentResolver.Choose(other, runs, 128, out _));
        Assert.Same(runs, MftExtentResolver.Choose(null, runs, 128, out note));
        Assert.NotNull(note);
        Assert.Throws<MftValidationException>(() => MftExtentResolver.Choose(null, runs, 129, out _));
        Assert.Throws<MftValidationException>(() => MftExtentResolver.Choose(null, null, 1, out _));
    }

    [Fact]
    public void Record0_attribute_list_segments_are_followed()
    {
        // Record 0 maps VCN 0..32; extension record 17 maps VCN 33..127.
        byte[] rec0 = new MftRecordBuilder(0, 1).StdInfo().Name(5, 5, "$MFT")
            .AttributeList((NtfsConst.AttrStandardInformation, 0, NtfsConst.MakeReference(0, 1), null),
                           (NtfsConst.AttrData, 0, NtfsConst.MakeReference(0, 1), null),
                           (NtfsConst.AttrData, 33, NtfsConst.MakeReference(17, 2), null))
            .DataNonResident(128L * 4096, 128L * 4096, runs: RunListEncoder.Encode(Extents[..1]), highestVcn: 32).Build();
        // Continuation run list deltas restart from LCN 0 in every segment.
        byte[] ext17 = new MftRecordBuilder(17, 2).ExtensionOf(0, 1)
            .DataNonResident(1, 1, lowestVcn: 33, highestVcn: 127, runs: RunListEncoder.Encode(Extents[1..])).Build(protect: false);

        var runs = MftExtentResolver.TryFromRecord0(rec0.ToArray(), FixupMode.Apply, s => s == 17 ? ext17.ToArray() : null, out bool complete, out _);
        Assert.True(complete);
        Assert.Equal(Extents, runs);

        var prefix = MftExtentResolver.TryFromRecord0(rec0.ToArray(), FixupMode.Apply, null, out complete, out _);
        Assert.False(complete);
        Assert.Equal(33, RunListDecoder.ContiguousClusters(prefix!));
        // A prefix still cross-checks the OS extents on the range it covers.
        Assert.Same(Extents, MftExtentResolver.Choose(Extents, prefix, 128, out _));
    }
}
