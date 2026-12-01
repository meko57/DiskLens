using DiskLens.Engines.Mft;

namespace DiskLens.Mft.Tests;

public class RunListDecoderTests
{
    private static List<DataRun> Decode(byte[] pairs, long start = 0)
    {
        var runs = new List<DataRun>();
        Assert.True(RunListDecoder.TryDecode(pairs, start, runs, out long next));
        Assert.Equal(start + runs.Sum(r => r.Length), next);
        return runs;
    }

    [Fact]
    public void Known_encoding_with_negative_delta_and_sparse_run()
    {
        // 0x11: len 1 byte, off 1 byte. Run 1: 16 clusters @ 64. Run 2: 8 clusters, delta -16 → 48.
        // 0x01: sparse run of 32 clusters. 0x21: 2-byte delta +0x1000 → 0x1030.
        byte[] pairs = [0x11, 0x10, 0x40, 0x11, 0x08, 0xF0, 0x01, 0x20, 0x21, 0x04, 0x00, 0x10, 0x00];
        var runs = Decode(pairs, 100);
        Assert.Equal(
            new[] { new DataRun(100, 64, 16), new DataRun(116, 48, 8), new DataRun(124, -1, 32), new DataRun(156, 48 + 0x1000, 4) },
            runs);
        Assert.True(runs[2].IsSparse);
    }

    [Fact]
    public void Every_field_size_from_1_to_8_bytes_round_trips()
    {
        var rng = new Random(7);
        for (int iter = 0; iter < 300; iter++)
        {
            var input = new List<(long? Lcn, long Length)>();
            long lcn = 0;
            int count = rng.Next(1, 12);
            for (int i = 0; i < count; i++)
            {
                int lenBytes = rng.Next(1, 9);
                long length = lenBytes == 8 ? rng.NextInt64(1L << 55, long.MaxValue / 64) : rng.NextInt64(1, 1L << Math.Min(62, 8 * lenBytes - 1));
                if (rng.Next(6) == 0)
                {
                    input.Add((null, length));
                    continue;
                }
                int offBytes = rng.Next(1, 9);
                long delta = offBytes == 8 ? rng.NextInt64(1L << 56, 1L << 58) : rng.NextInt64(1, 1L << Math.Min(61, 8 * offBytes - 1));
                if (rng.Next(2) == 0 && lcn - delta >= 0) delta = -delta;
                lcn += delta;
                input.Add((lcn, length));
            }
            byte[] pairs = RunListEncoder.Encode(input.ToArray());
            var runs = Decode(pairs);
            Assert.Equal(input.Count, runs.Count);
            long vcn = 0;
            for (int i = 0; i < runs.Count; i++)
            {
                Assert.Equal(vcn, runs[i].Vcn);
                Assert.Equal(input[i].Length, runs[i].Length);
                Assert.Equal(input[i].Lcn ?? -1, runs[i].Lcn);
                vcn += runs[i].Length;
            }
        }
    }

    [Fact]
    public void Eight_byte_fields_decode_extremes()
    {
        // length = 0x00FF_FFFF_FFFF_FFFF (8 bytes), delta = +0x0100_0000_0000_0000 (8 bytes)
        byte[] pairs = [0x88, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00];
        var runs = Decode(pairs);
        Assert.Equal(new DataRun(0, 0x0100_0000_0000_0000, 0x00FF_FFFF_FFFF_FFFF), Assert.Single(runs));
    }

    [Theory]
    [InlineData(new byte[] { 0x11, 0x10, 0x40 })]                 // missing terminator
    [InlineData(new byte[] { 0x10, 0x40, 0x00 })]                 // length size 0
    [InlineData(new byte[] { 0x19, 0x10, 0x40, 0x00 })]           // length size 9
    [InlineData(new byte[] { 0x91, 0x10, 0x40, 0x00 })]           // offset size 9
    [InlineData(new byte[] { 0x21, 0x10, 0x40 })]                 // truncated offset
    [InlineData(new byte[] { 0x11, 0x00, 0x40, 0x00 })]           // zero length
    [InlineData(new byte[] { 0x11, 0x80, 0x40, 0x00 })]           // negative length (signed byte)
    [InlineData(new byte[] { 0x11, 0x10, 0xC0, 0x00 })]           // LCN < 0
    [InlineData(new byte[] { 0x11, 0x10, 0x40, 0x11, 0x10, 0xA0, 0x00 })] // second delta goes below 0
    [InlineData(new byte[] { })]
    public void Malformed_run_lists_are_rejected(byte[] pairs)
    {
        Assert.False(RunListDecoder.TryDecode(pairs, 0, new List<DataRun>(), out _));
    }

    [Fact]
    public void Agreement_and_coverage()
    {
        DataRun[] a = [new(0, 100, 10), new(10, 50, 6)];
        DataRun[] b = [new(0, 100, 4), new(4, 104, 6), new(10, 50, 3), new(13, 53, 3)];
        Assert.True(RunListDecoder.Agree(a, b, 16));
        Assert.Equal(16, RunListDecoder.ContiguousClusters(a));
        DataRun[] c = [new(0, 100, 10), new(10, 51, 6)];
        Assert.False(RunListDecoder.Agree(a, c, 16));
        Assert.True(RunListDecoder.Agree(a, c, 10));
        Assert.False(RunListDecoder.Agree(a, [new(0, 100, 10)], 12)); // b does not cover the range
        Assert.Equal(10, RunListDecoder.ContiguousClusters([new(0, 1, 10), new(12, 5, 3)]));
    }
}
