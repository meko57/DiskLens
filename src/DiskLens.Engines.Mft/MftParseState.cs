using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DiskLens.Core.Memory;
using DiskLens.Core.Model;

namespace DiskLens.Engines.Mft;

/// <summary>One kept (non-DOS) name of a base record = one future node. 20 bytes.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct MftLink
{
    /// <summary>Owning base record (for names found in extension records: the base).</summary>
    public uint Rec;
    public uint ParentRec;
    /// <summary>Offset of the name in the store's <see cref="NameStore"/>.</summary>
    public uint NameOff;
    public ushort ParentSeq;
    /// <summary>Sequence number the owner must have (detects stale extension records).</summary>
    public ushort OwnerSeq;
    public byte NameLen;
    public byte Namespace;
    /// <summary>Tree-builder state (0 = dropped).</summary>
    public byte State;
    public byte Reserved;
}

/// <summary>What an extension record contributes to its base record (applied serially after the parallel pass).</summary>
internal struct ExtContribution
{
    public uint BaseRec;
    public ushort BaseSeq;
    public MftParsedRecord Parsed;
    public string? MountTarget;
}

/// <summary>
/// Transient per-record parse results, struct-of-arrays indexed by record number, plus the global link array.
/// Native (VirtualArray) memory, freed after the build.
/// </summary>
internal sealed class MftParseState : IDisposable
{
    public const ushort InUse = 0x1;
    public const ushort Directory = 0x2;
    public const ushort HasData = 0x4;
    public const ushort Extension = 0x8;
    public const ushort Meta = 0x10;
    public const ushort CutParent = 0x20;

    private long _linkCount;

    public MftParseState(uint recordCount, int recordSize)
    {
        RecordCount = recordCount;
        RecordSize = recordSize;
        uint cap = Math.Max(1u, recordCount);
        Flags = new VirtualArray<ushort>(cap);
        Seq = new VirtualArray<ushort>(cap);
        NodeFlagBits = new VirtualArray<ushort>(cap);
        Attr = new VirtualArray<uint>(cap);
        MTime = new VirtualArray<long>(cap);
        Size = new VirtualArray<long>(cap);
        Alloc = new VirtualArray<long>(cap);
        Flags.EnsureCommitted(recordCount);
        Seq.EnsureCommitted(recordCount);
        NodeFlagBits.EnsureCommitted(recordCount);
        Attr.EnsureCommitted(recordCount);
        MTime.EnsureCommitted(recordCount);
        Size.EnsureCommitted(recordCount);
        Alloc.EnsureCommitted(recordCount);
        ulong linkCap = (ulong)recordCount * (ulong)MftRecordParser.MaxNamesPerRecord(recordSize) + 4096;
        Links = new VirtualArray<MftLink>((uint)Math.Min(linkCap, int.MaxValue));
    }

    public uint RecordCount { get; }
    public int RecordSize { get; }

    public readonly VirtualArray<ushort> Flags;
    public readonly VirtualArray<ushort> Seq;
    /// <summary><see cref="NodeFlags"/> derived from the record's attributes (no IsDir/Valid).</summary>
    public readonly VirtualArray<ushort> NodeFlagBits;
    public readonly VirtualArray<uint> Attr;
    public readonly VirtualArray<long> MTime;
    public readonly VirtualArray<long> Size;
    public readonly VirtualArray<long> Alloc;
    public readonly VirtualArray<MftLink> Links;

    public long LinkCount => Volatile.Read(ref _linkCount);

    // Merged side data (filled after the parallel pass).
    public readonly List<ExtContribution> Extensions = new();
    public readonly List<(uint Rec, uint Tag)> ReparseTags = new();
    public readonly List<(uint Rec, string Target)> MountTargets = new();
    public readonly List<(uint Rec, long Bytes, int Count)> Ads = new();
    public readonly List<uint> TornRecords = new();

    public long InUseRecords;
    public long ExtensionRecords;
    public long BadRecords;
    public long CorruptAttributeRecords;
    public long RefetchedRecords;

    /// <summary>Reserves <paramref name="count"/> link slots (thread-safe) and commits them.</summary>
    public uint ReserveLinks(int count)
    {
        long end = Interlocked.Add(ref _linkCount, count);
        if (end > Links.Capacity) throw new InsufficientMemoryException("MFT link array capacity exceeded.");
        Links.EnsureCommitted((uint)end);
        return (uint)(end - count);
    }

    public void Dispose()
    {
        Flags.Dispose();
        Seq.Dispose();
        NodeFlagBits.Dispose();
        Attr.Dispose();
        MTime.Dispose();
        Size.Dispose();
        Alloc.Dispose();
        Links.Dispose();
    }
}

/// <summary>Per-thread parser: turns raw records into <see cref="MftParseState"/> slots and links. Not thread-safe.</summary>
internal sealed class MftParseWorker
{
    private readonly MftParseState _s;
    private readonly NameStore.Writer _names;
    private readonly bool _includeIndexAllocation;
    private readonly MftNameRef[] _nameRefs;
    private readonly MftLink[] _staging = new MftLink[4096];
    private int _staged;
    private MftParsedRecord _p;

    public readonly List<ExtContribution> Extensions = new();
    public readonly List<(uint Rec, uint Tag)> ReparseTags = new();
    public readonly List<(uint Rec, string Target)> MountTargets = new();
    public readonly List<(uint Rec, long Bytes, int Count)> Ads = new();
    public readonly List<uint> Torn = new();
    public long InUse, ExtensionRecords, Bad, CorruptAttributes;

    public MftParseWorker(MftParseState state, NameStore names, bool includeIndexAllocation)
    {
        _s = state;
        _names = new NameStore.Writer(names);
        _includeIndexAllocation = includeIndexAllocation;
        _nameRefs = new MftNameRef[MftRecordParser.MaxNamesPerRecord(state.RecordSize) + 8];
    }

    /// <summary>Parses <paramref name="count"/> raw (on-disk) records starting at <paramref name="firstRecord"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void ProcessChunk(Span<byte> data, uint firstRecord, int count)
    {
        int rs = _s.RecordSize;
        for (int i = 0; i < count; i++)
            ProcessRecord(data.Slice(i * rs, rs), firstRecord + (uint)i, FixupMode.Apply);
        Flush();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void ProcessRecord(Span<byte> rec, uint recNo, FixupMode mode)
    {
        if (recNo >= _s.RecordCount) return;
        MftRecordStatus st = MftRecordParser.Parse(rec, recNo, mode, ref _p, _nameRefs);
        switch (st)
        {
            case MftRecordStatus.Ok:
                break;
            case MftRecordStatus.NotInUse:
            case MftRecordStatus.Empty:
                return;
            case MftRecordStatus.Torn:
                Torn.Add(recNo);
                return;
            default:
                Bad++;
                return;
        }
        if (_p.HeaderRecordNumber != uint.MaxValue && _p.HeaderRecordNumber != recNo)
        {
            Bad++; // record landed in the wrong slot: the run list does not describe this MFT
            return;
        }
        if (_p.AttributesCorrupt || _p.NamesTruncated) CorruptAttributes++;

        uint owner;
        ushort ownerSeq;
        if (_p.IsExtension)
        {
            ulong b = _p.BaseRecordRef & NtfsConst.RecordMask;
            if (b >= _s.RecordCount || b == recNo)
            {
                Bad++;
                return;
            }
            owner = (uint)b;
            ownerSeq = NtfsConst.SequenceOf(_p.BaseRecordRef);
            ExtensionRecords++;
            _s.Flags[recNo] = MftParseState.Extension;
            _s.Seq[recNo] = _p.SequenceNumber;
            if (_p.HasExtensionContribution)
            {
                Extensions.Add(new ExtContribution
                {
                    BaseRec = owner,
                    BaseSeq = ownerSeq,
                    Parsed = _p,
                    MountTarget = _p.IsVolumeMountPoint ? MftSizing.NormalizeMountTarget(MftRecordParser.GetMountTarget(rec, _p)) : null,
                });
            }
        }
        else
        {
            owner = recNo;
            ownerSeq = _p.SequenceNumber;
            bool isDir = _p.IsDirectory;
            MftSizing.Contribution(in _p, isDir, _includeIndexAllocation, takeData: true,
                out bool took, out long size, out long alloc, out NodeFlags nf);
            _s.Seq[recNo] = _p.SequenceNumber;
            _s.Attr[recNo] = _p.FileAttributes;
            _s.MTime[recNo] = _p.LastWriteTime;
            _s.Size[recNo] = size;
            _s.Alloc[recNo] = alloc;
            _s.NodeFlagBits[recNo] = (ushort)nf;
            _s.Flags[recNo] = (ushort)(MftParseState.InUse | (isDir ? MftParseState.Directory : 0) | (took ? MftParseState.HasData : 0));
            InUse++;
            if (_p.HasReparsePoint) ReparseTags.Add((recNo, _p.ReparseTag));
            if (_p.IsVolumeMountPoint) MountTargets.Add((recNo, MftSizing.NormalizeMountTarget(MftRecordParser.GetMountTarget(rec, _p))));
            if (_p.AdsCount > 0) Ads.Add((recNo, _p.AdsSize, _p.AdsCount));
        }

        int n = _p.NameCount;
        for (int i = 0; i < n; i++)
        {
            if (_staged == _staging.Length) Flush();
            ref MftNameRef nr = ref _nameRefs[i];
            ReadOnlySpan<char> name = MftRecordParser.GetName(rec, nr);
            ref MftLink l = ref _staging[_staged++];
            l.Rec = owner;
            l.OwnerSeq = ownerSeq;
            l.ParentRec = NtfsConst.RecordOf(nr.ParentRef);
            l.ParentSeq = NtfsConst.SequenceOf(nr.ParentRef);
            l.NameOff = _names.Append(name);
            l.NameLen = nr.NameLength;
            l.Namespace = nr.Namespace;
            l.State = 0;
            l.Reserved = 0;
        }
    }

    /// <summary>Copies staged links into the shared link array (one interlocked reservation per flush).</summary>
    public void Flush()
    {
        if (_staged == 0) return;
        uint start = _s.ReserveLinks(_staged);
        _staging.AsSpan(0, _staged).CopyTo(_s.Links.AsSpan(start, _staged));
        _staged = 0;
    }

    /// <summary>Moves this worker's side lists and counters into the shared state (single-threaded).</summary>
    public void MergeInto(MftParseState s)
    {
        Flush();
        s.Extensions.AddRange(Extensions);
        s.ReparseTags.AddRange(ReparseTags);
        s.MountTargets.AddRange(MountTargets);
        s.Ads.AddRange(Ads);
        s.TornRecords.AddRange(Torn);
        s.InUseRecords += InUse;
        s.ExtensionRecords += ExtensionRecords;
        s.BadRecords += Bad;
        s.CorruptAttributeRecords += CorruptAttributes;
        Extensions.Clear(); ReparseTags.Clear(); MountTargets.Clear(); Ads.Clear(); Torn.Clear();
        InUse = ExtensionRecords = Bad = CorruptAttributes = 0;
    }
}
