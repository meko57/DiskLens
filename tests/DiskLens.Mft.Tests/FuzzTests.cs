using System.Buffers.Binary;
using DiskLens.Engines.Mft;

namespace DiskLens.Mft.Tests;

/// <summary>Random and mutated input must never throw (out of range, overflow) or read outside the record.</summary>
public class FuzzTests
{
    private static List<byte[]> Corpus(int recordSize)
    {
        var model = MftModel.Random(21, dirCount: 15, fileCount: 250, recordSize);
        var img = model.ToImage();
        var corpus = img.Records.Values.ToList();
        corpus.Add(new MftRecordBuilder(0, 1, recordSize).StdInfo().Name(5, 5, "$MFT")
            .AttributeList((NtfsConst.AttrData, 0, 0x0001_0000_0000_0000, null), (NtfsConst.AttrData, 100, NtfsConst.MakeReference(16, 1), null))
            .DataNonResident(1 << 20, 1 << 20, runs: RunListEncoder.Encode((100L, 64L), (20L, 64L), (null, 8L), (5000L, 120L)), highestVcn: 255)
            .Reparse(ReparseTag(), @"\??\Volume{0}\").Build());
        return corpus;

        static uint ReparseTag() => 0xA0000003;
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(4096)]
    public void Mutated_records_never_throw(int recordSize)
    {
        var rng = new Random(recordSize);
        var corpus = Corpus(recordSize);
        var names = new MftNameRef[MftRecordParser.MaxNamesPerRecord(recordSize)];
        var p = new MftParsedRecord();
        var runs = new List<DataRun>();
        for (int iter = 0; iter < 20_000; iter++)
        {
            byte[] r = corpus[rng.Next(corpus.Count)].ToArray();
            int mutations = rng.Next(1, 10);
            for (int m = 0; m < mutations; m++)
            {
                int at = rng.Next(r.Length);
                switch (rng.Next(5))
                {
                    case 0: r[at] = (byte)rng.Next(256); break;
                    case 1: r[at] ^= (byte)(1 << rng.Next(8)); break;
                    case 2 when at + 4 <= r.Length: BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(at), (uint)rng.Next()); break;
                    case 3 when at + 2 <= r.Length: BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(at), (ushort)rng.Next(0, 0x50)); break;
                    case 4 when at + 8 <= r.Length: BinaryPrimitives.WriteInt64LittleEndian(r.AsSpan(at), rng.NextInt64(long.MinValue, long.MaxValue)); break;
                }
            }
            var mode = (FixupMode)rng.Next(3);
            var st = MftRecordParser.Parse(r, (uint)rng.Next(64), mode, ref p, names);
            if (st != MftRecordStatus.Ok) continue;

            // Everything the parser hands out must be addressable.
            for (int i = 0; i < p.NameCount; i++) _ = MftRecordParser.GetName(r, names[i]).Length;
            _ = MftRecordParser.GetMountTarget(r, p).Length;
            var list = MftRecordParser.GetAttributeList(r, p);
            int off = 0;
            while (MftRecordParser.TryReadAttributeListEntry(list, ref off, out _)) { }
            runs.Clear();
            RunListDecoder.TryDecode(MftRecordParser.GetDataRuns(r, p), p.DataRunsLowestVcn, runs, out _);
            MftSizing.Contribution(in p, p.IsDirectory, true, true, out _, out long size, out long alloc, out _);
            Assert.True(size >= 0 && alloc >= 0);
        }
    }

    [Fact]
    public void Random_bytes_never_throw()
    {
        var rng = new Random(99);
        var names = new MftNameRef[48];
        var p = new MftParsedRecord();
        var buf = new byte[4096];
        for (int iter = 0; iter < 20_000; iter++)
        {
            int len = rng.Next(4) switch { 0 => 1024, 1 => 4096, 2 => rng.Next(0, 64), _ => rng.Next(64, 4096) };
            var r = buf.AsSpan(0, len);
            rng.NextBytes(r);
            if (len >= 0x30 && rng.Next(2) == 0)
            {
                // Plausible header so the walk is reached.
                BinaryPrimitives.WriteUInt32LittleEndian(r, NtfsConst.FileSignature);
                BinaryPrimitives.WriteUInt16LittleEndian(r[4..], 0x30);
                BinaryPrimitives.WriteUInt16LittleEndian(r[6..], (ushort)(len / 512 + 1));
                BinaryPrimitives.WriteUInt16LittleEndian(r[0x14..], (ushort)rng.Next(0x38, 0x80));
                BinaryPrimitives.WriteUInt16LittleEndian(r[0x16..], 1);
                BinaryPrimitives.WriteUInt32LittleEndian(r[0x18..], (uint)rng.Next(0, len + 64));
            }
            MftRecordParser.Parse(r, 0, (FixupMode)rng.Next(3), ref p, names);
            MftRecordParser.ApplyFixups(r, FixupMode.Detect);
        }
    }

    [Fact]
    public void Random_run_lists_and_attribute_lists_never_throw()
    {
        var rng = new Random(5);
        var runs = new List<DataRun>();
        var buf = new byte[96];
        for (int iter = 0; iter < 50_000; iter++)
        {
            var s = buf.AsSpan(0, rng.Next(0, buf.Length));
            rng.NextBytes(s);
            runs.Clear();
            if (RunListDecoder.TryDecode(s, rng.NextInt64(0, 1L << 40), runs, out long next))
                Assert.True(next >= 0);
            foreach (var r in runs) Assert.True(r.Length > 0 && (r.IsSparse || r.Lcn >= 0));
            int off = rng.Next(-2, s.Length + 2);
            while (MftRecordParser.TryReadAttributeListEntry(s, ref off, out var e)) Assert.True(e.NameOffset + e.NameLength * 2 <= s.Length);
        }
    }

    [Fact]
    public void Decoders_over_mutated_records_never_throw()
    {
        var rng = new Random(3);
        var corpus = Corpus(1024);
        for (int iter = 0; iter < 3000; iter++)
        {
            byte[] r = corpus[rng.Next(corpus.Count)].ToArray();
            for (int m = rng.Next(0, 6); m > 0; m--) r[rng.Next(r.Length)] = (byte)rng.Next(256);
            byte[]? Fetch(uint seg)
            {
                if (rng.Next(3) == 0) return null;
                byte[] x = corpus[rng.Next(corpus.Count)].ToArray();
                x[rng.Next(x.Length)] ^= 0x40;
                return x;
            }
            _ = MftFileRecordReader.Decode(r.ToArray(), (uint)rng.Next(100), Fetch, includeDirIndexAllocation: true);
            _ = MftExtentResolver.TryFromRecord0(r.ToArray(), FixupMode.Apply, Fetch, out _, out _);
        }
    }

    [Fact]
    public void Corrupted_images_either_scan_or_fail_validation()
    {
        var model = MftModel.Random(31, dirCount: 20, fileCount: 400);
        var rng = new Random(31);
        for (int iter = 0; iter < 12; iter++)
        {
            var img = model.ToImage();
            var keys = img.Records.Keys.ToArray();
            int damage = iter < 6 ? 2 : 40;
            for (int d = 0; d < damage; d++)
            {
                byte[] rec = img.Records[keys[rng.Next(keys.Length)]];
                for (int m = rng.Next(1, 8); m > 0; m--) rec[rng.Next(rec.Length)] = (byte)rng.Next(256);
            }
            try
            {
                var (store, _) = img.Scan();
                using (store) StoreAssert.AssertStructure(store);
            }
            catch (MftValidationException)
            {
                // acceptable: the runner falls back to the directory engine
            }
        }
    }
}
