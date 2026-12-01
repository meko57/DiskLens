namespace DiskLens.Engines.Mft;

/// <summary>A run of clusters: VCN range <c>[Vcn, Vcn + Length)</c> mapped to <c>Lcn</c> (−1 = sparse).</summary>
public readonly record struct DataRun(long Vcn, long Lcn, long Length)
{
    public bool IsSparse => Lcn < 0;
    public long NextVcn => Vcn + Length;
}

/// <summary>Decoder for NTFS mapping pairs (run lists).</summary>
public static class RunListDecoder
{
    /// <summary>
    /// Decodes <paramref name="mappingPairs"/> starting at <paramref name="startingVcn"/> and appends the runs.
    /// Header byte = (offset size &lt;&lt; 4) | length size; lengths are signed and must be positive; LCN deltas are
    /// signed; an offset size of 0 marks a sparse run. Returns false (runs possibly partially appended) on malformed
    /// input: missing terminator, field sizes outside 1–8 / 0–8, truncated fields, non-positive length, LCN &lt; 0,
    /// or overflow.
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<byte> mappingPairs, long startingVcn, List<DataRun> runs, out long nextVcn)
    {
        ArgumentNullException.ThrowIfNull(runs);
        nextVcn = startingVcn;
        if (startingVcn < 0) return false;
        long vcn = startingVcn, lcn = 0;
        int pos = 0;
        while (true)
        {
            if (pos >= mappingPairs.Length) return false; // no terminator
            int header = mappingPairs[pos++];
            if (header == 0)
            {
                nextVcn = vcn;
                return true;
            }
            int lenSize = header & 0x0F;
            int offSize = header >> 4;
            if (lenSize == 0 || lenSize > 8 || offSize > 8) return false;
            if (pos + lenSize + offSize > mappingPairs.Length) return false;
            long length = ReadSigned(mappingPairs.Slice(pos, lenSize));
            pos += lenSize;
            if (length <= 0 || vcn > long.MaxValue - length) return false;
            if (offSize == 0)
            {
                runs.Add(new DataRun(vcn, -1, length));
            }
            else
            {
                long delta = ReadSigned(mappingPairs.Slice(pos, offSize));
                pos += offSize;
                if (delta > 0 && lcn > long.MaxValue - delta) return false;
                long next = lcn + delta;
                if (next < 0) return false;
                lcn = next;
                runs.Add(new DataRun(vcn, lcn, length));
            }
            vcn += length;
        }
    }

    /// <summary>Little-endian two's-complement integer of 1–8 bytes.</summary>
    internal static long ReadSigned(ReadOnlySpan<byte> b)
    {
        long v = (sbyte)b[^1];
        for (int i = b.Length - 2; i >= 0; i--) v = (v << 8) | b[i];
        return v;
    }

    /// <summary>Number of clusters covered contiguously from VCN 0 (runs sorted by VCN).</summary>
    public static long ContiguousClusters(IReadOnlyList<DataRun> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        long v = 0;
        foreach (var r in runs)
        {
            if (r.Vcn != v) break;
            v = r.NextVcn;
        }
        return v;
    }

    /// <summary>
    /// True when both run lists map every VCN in <c>[0, upToVcn)</c> to the same LCN (sparse = sparse).
    /// Both lists must be sorted by VCN.
    /// </summary>
    public static bool Agree(IReadOnlyList<DataRun> a, IReadOnlyList<DataRun> b, long upToVcn)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        int i = 0, j = 0;
        long v = 0;
        while (v < upToVcn)
        {
            while (i < a.Count && a[i].NextVcn <= v) i++;
            while (j < b.Count && b[j].NextVcn <= v) j++;
            if (i >= a.Count || j >= b.Count) return false;
            DataRun ra = a[i], rb = b[j];
            if (ra.Vcn > v || rb.Vcn > v) return false;
            long la = ra.IsSparse ? -1 : ra.Lcn + (v - ra.Vcn);
            long lb = rb.IsSparse ? -1 : rb.Lcn + (v - rb.Vcn);
            if (la != lb) return false;
            v = Math.Min(Math.Min(ra.NextVcn, rb.NextVcn), upToVcn);
        }
        return true;
    }
}
