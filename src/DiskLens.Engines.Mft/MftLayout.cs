using System.Globalization;

namespace DiskLens.Engines.Mft;

/// <summary>One physical read of a chunk: <c>Length</c> bytes at <c>VolumeOffset</c> into the chunk buffer at <c>BufferOffset</c>.</summary>
internal readonly record struct ReadPiece(long VolumeOffset, int BufferOffset, int Length);

/// <summary>A record-aligned slice of the logical MFT stream, assembled from one or more extent pieces.</summary>
internal sealed class MftChunk
{
    public required uint FirstRecord { get; init; }
    public required int RecordCount { get; init; }
    /// <summary>Bytes of records in the chunk (RecordCount × RecordSize).</summary>
    public required int ByteLength { get; init; }
    public required ReadPiece[] Pieces { get; init; }

    public long ReadBytes
    {
        get
        {
            long n = 0;
            foreach (var p in Pieces) n += p.Length;
            return n;
        }
    }
}

/// <summary>
/// Geometry of the MFT on a volume: record size, cluster/sector size, valid record count and the extents of the
/// <c>$MFT</c> data stream (VCN → LCN). Validates the run list and plans aligned chunk reads.
/// </summary>
internal sealed class MftLayout
{
    private MftLayout(int recordSize, int clusterSize, int sectorSize, uint recordCount, DataRun[] extents)
    {
        RecordSize = recordSize;
        ClusterSize = clusterSize;
        SectorSize = sectorSize;
        RecordCount = recordCount;
        Extents = extents;
    }

    public int RecordSize { get; }
    public int ClusterSize { get; }
    public int SectorSize { get; }
    public uint RecordCount { get; }
    public DataRun[] Extents { get; }

    /// <summary>
    /// Builds the layout and clips the extents to <paramref name="validDataLength"/>.
    /// Throws <see cref="MftValidationException"/> for an unusable run list.
    /// </summary>
    public static MftLayout Create(int recordSize, int clusterSize, int sectorSize, long validDataLength, IReadOnlyList<DataRun> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (!IsPow2(recordSize) || recordSize < 256 || recordSize > 65536)
            throw Fail($"unsupported file record size {recordSize}");
        if (!IsPow2(sectorSize) || sectorSize < 512 || sectorSize > 65536)
            throw Fail($"unsupported sector size {sectorSize}");
        if (!IsPow2(clusterSize) || clusterSize < sectorSize)
            throw Fail($"unsupported cluster size {clusterSize}");
        if (validDataLength < 0) throw Fail("negative MFT valid data length");

        long recordCount = validDataLength / recordSize;
        if (recordCount > uint.MaxValue - 1) throw Fail("MFT too large");
        long needBytes = recordCount * recordSize;

        var clipped = new List<DataRun>(runs.Count);
        long vcn = 0, bytes = 0;
        foreach (var r in runs)
        {
            if (bytes >= needBytes) break;
            if (r.Vcn != vcn) throw Fail($"run list is not contiguous at VCN {vcn}");
            if (r.Length <= 0) throw Fail("run list has an empty run");
            if (r.IsSparse) throw Fail($"sparse run in $MFT at VCN {r.Vcn}");
            long runBytes = r.Length * clusterSize;
            if (runBytes / clusterSize != r.Length) throw Fail("run length overflow");
            long take = Math.Min(runBytes, needBytes - bytes);
            long clusters = (take + clusterSize - 1) / clusterSize;
            clipped.Add(new DataRun(r.Vcn, r.Lcn, clusters));
            vcn = r.NextVcn;
            bytes += runBytes;
        }
        if (bytes < needBytes)
            throw Fail($"run list covers {bytes} bytes but the MFT holds {needBytes}");
        return new MftLayout(recordSize, clusterSize, sectorSize, (uint)recordCount, clipped.ToArray());
    }

    /// <summary>
    /// Splits the logical MFT stream into record-aligned chunks of at most <paramref name="chunkBytes"/>. Each chunk
    /// lists its physical pieces (a record straddling two extents is assembled in the chunk buffer). Every piece offset
    /// and length is sector-aligned (unbuffered I/O).
    /// </summary>
    public List<MftChunk> PlanChunks(int chunkBytes)
    {
        int align = Math.Max(RecordSize, SectorSize);
        chunkBytes = Math.Max(align, chunkBytes / align * align);
        long total = (long)RecordCount * RecordSize;
        var chunks = new List<MftChunk>((int)Math.Min(int.MaxValue, total / chunkBytes + 1));
        int ext = 0;
        long extStart = 0; // logical byte offset of Extents[ext]
        var pieces = new List<ReadPiece>(4);
        for (long start = 0; start < total; start += chunkBytes)
        {
            int len = (int)Math.Min(chunkBytes, total - start);
            long pos = start, end = start + len;
            pieces.Clear();
            while (pos < end)
            {
                while (pos >= extStart + Extents[ext].Length * ClusterSize)
                {
                    extStart += Extents[ext].Length * ClusterSize;
                    ext++;
                }
                DataRun e = Extents[ext];
                long inExt = pos - extStart;
                long avail = e.Length * ClusterSize - inExt;
                long take = Math.Min(avail, end - pos);
                long readLen = (take + SectorSize - 1) / SectorSize * SectorSize;
                if (readLen > avail) throw Fail("extent is not sector aligned");
                pieces.Add(new ReadPiece(e.Lcn * ClusterSize + inExt, (int)(pos - start), (int)readLen));
                pos += take;
            }
            chunks.Add(new MftChunk
            {
                FirstRecord = (uint)(start / RecordSize),
                RecordCount = len / RecordSize,
                ByteLength = len,
                Pieces = pieces.ToArray(),
            });
        }
        return chunks;
    }

    /// <summary>Volume byte offset of MFT record <paramref name="record"/> (null if a record straddles extents).</summary>
    public long? VolumeOffsetOf(uint record)
    {
        long logical = (long)record * RecordSize;
        long extStart = 0;
        foreach (var e in Extents)
        {
            long len = e.Length * ClusterSize;
            if (logical < extStart + len)
            {
                long inExt = logical - extStart;
                return inExt + RecordSize <= len ? e.Lcn * ClusterSize + inExt : null;
            }
            extStart += len;
        }
        return null;
    }

    private static bool IsPow2(int v) => v > 0 && (v & (v - 1)) == 0;

    private static MftValidationException Fail(FormattableString message) =>
        new("MFT layout: " + message.ToString(CultureInfo.InvariantCulture));

    private static MftValidationException Fail(string message) => new("MFT layout: " + message);
}
