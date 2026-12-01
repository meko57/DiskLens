namespace DiskLens.Engines.Mft;

/// <summary>Derives the extents of the <c>$MFT</c> data stream from record 0 (cross-check / fallback source).</summary>
internal static class MftExtentResolver
{
    /// <summary>
    /// Decodes the run list of <c>$MFT:$DATA</c> from record 0. When record 0 carries a resident <c>$ATTRIBUTE_LIST</c>
    /// (very fragmented MFT), the listed extension segments are fetched through <paramref name="fetchSegment"/>
    /// (record number → raw record bytes, or null). Returns the runs sorted by VCN, or null with an error.
    /// <paramref name="complete"/> is false when some segments could not be resolved (runs then cover a prefix).
    /// </summary>
    public static List<DataRun>? TryFromRecord0(Span<byte> record0, FixupMode mode, Func<uint, byte[]?>? fetchSegment,
        out bool complete, out string? error)
    {
        complete = false;
        var names = new MftNameRef[MftRecordParser.MaxNamesPerRecord(record0.Length) + 8];
        var p = new MftParsedRecord();
        if (MftRecordParser.Parse(record0, NtfsConst.MftRecord, mode, ref p, names) != MftRecordStatus.Ok || p.IsExtension)
        {
            error = "record 0 is not a valid in-use base record";
            return null;
        }
        if (!p.HasUnnamedData || p.DataResident || p.DataRunsOffset == 0 || p.DataRunsLowestVcn != 0)
        {
            error = "record 0 has no non-resident $DATA starting at VCN 0";
            return null;
        }
        var runs = new List<DataRun>();
        if (!RunListDecoder.TryDecode(MftRecordParser.GetDataRuns(record0, p), 0, runs, out long next) || next != p.DataRunsHighestVcn + 1)
        {
            error = "record 0 run list is malformed";
            return null;
        }
        bool missing = false; // coverage against the valid length is checked by the caller (Choose)
        if (p.HasAttributeList)
        {
            if (p.AttributeListNonResident)
            {
                missing = true;
            }
            else
            {
                ReadOnlySpan<byte> list = MftRecordParser.GetAttributeList(record0, p);
                int off = 0;
                var seen = new HashSet<uint>();
                while (MftRecordParser.TryReadAttributeListEntry(list, ref off, out var e))
                {
                    if (e.Type != NtfsConst.AttrData || e.NameLength != 0 || e.LowestVcn == 0) continue;
                    uint seg = NtfsConst.RecordOf(e.SegmentRef);
                    if (seg == NtfsConst.MftRecord || !seen.Add(seg)) continue;
                    byte[]? raw = fetchSegment?.Invoke(seg);
                    if (raw == null) { missing = true; continue; }
                    var sp = new MftParsedRecord();
                    if (MftRecordParser.Parse(raw, seg, FixupMode.Detect, ref sp, names) != MftRecordStatus.Ok ||
                        NtfsConst.RecordOf(sp.BaseRecordRef) != NtfsConst.MftRecord || !sp.IsExtension ||
                        sp.DataRunsOffset == 0)
                    {
                        missing = true;
                        continue;
                    }
                    if (!RunListDecoder.TryDecode(MftRecordParser.GetDataRuns(raw, sp), sp.DataRunsLowestVcn, runs, out long segNext) ||
                        segNext != sp.DataRunsHighestVcn + 1)
                    {
                        error = "an $MFT extension segment has a malformed run list";
                        return null;
                    }
                }
            }
        }
        runs.Sort((a, b) => a.Vcn.CompareTo(b.Vcn));
        // Must be contiguous from VCN 0 without overlaps.
        long v = 0;
        foreach (var r in runs)
        {
            if (r.Vcn < v) { error = "overlapping $MFT runs"; return null; }
            if (r.Vcn > v) { missing = true; break; }
            v = r.NextVcn;
        }
        complete = !missing;
        error = null;
        return runs;
    }

    /// <summary>
    /// Chooses the extents: the OS view (FSCTL_GET_RETRIEVAL_POINTERS) is primary; record 0 cross-checks it on the VCN
    /// range both cover. Throws <see cref="MftValidationException"/> on disagreement or when neither source covers
    /// <paramref name="neededClusters"/>.
    /// </summary>
    public static IReadOnlyList<DataRun> Choose(IReadOnlyList<DataRun>? retrievalPointers, IReadOnlyList<DataRun>? record0Runs,
        long neededClusters, out string? note)
    {
        note = null;
        long rpCovered = retrievalPointers == null ? 0 : RunListDecoder.ContiguousClusters(retrievalPointers);
        long r0Covered = record0Runs == null ? 0 : RunListDecoder.ContiguousClusters(record0Runs);
        if (retrievalPointers != null && rpCovered >= neededClusters)
        {
            if (record0Runs != null && r0Covered > 0)
            {
                long upTo = Math.Min(neededClusters, r0Covered);
                if (!RunListDecoder.Agree(retrievalPointers, record0Runs, upTo))
                    throw new MftValidationException("MFT extents from FSCTL_GET_RETRIEVAL_POINTERS disagree with the record-0 run list.");
            }
            else
            {
                note = "record-0 cross-check unavailable";
            }
            return retrievalPointers;
        }
        if (record0Runs != null && r0Covered >= neededClusters)
        {
            note = "FSCTL_GET_RETRIEVAL_POINTERS unavailable; using the record-0 run list";
            return record0Runs;
        }
        throw new MftValidationException("Could not determine the extents of $MFT (run list error).");
    }
}
