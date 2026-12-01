using System.Buffers.Binary;
using DiskLens.Engines.Mft;

namespace DiskLens.Mft.Tests;

/// <summary>
/// Synthesizes valid NTFS FILE records (1024 or 4096 bytes, NTFS 3.1 or legacy 3.0 header) with a correct update
/// sequence array. <see cref="Build"/> returns the on-disk ("protected") form by default.
/// </summary>
internal sealed class MftRecordBuilder
{
    public const int Cluster = 4096;
    private readonly List<byte[]> _attrs = new();
    private int _fileNames;

    public MftRecordBuilder(uint recordNumber, ushort sequence = 1, int recordSize = 1024)
    {
        RecordNumber = recordNumber;
        Sequence = sequence;
        RecordSize = recordSize;
    }

    public uint RecordNumber { get; }
    public ushort Sequence { get; }
    public int RecordSize { get; }
    public ushort Flags { get; set; } = NtfsConst.RecordInUse;
    public ulong BaseRef { get; set; }
    public ushort Usn { get; set; } = 0x1A2B;
    public bool LegacyHeader { get; set; }
    public ushort? HeaderLinkCount { get; set; }

    public MftRecordBuilder Dir() { Flags |= NtfsConst.RecordIsDirectory; return this; }
    public MftRecordBuilder Free() { Flags &= unchecked((ushort)~NtfsConst.RecordInUse); return this; }
    public MftRecordBuilder ExtensionOf(uint baseRecord, ushort baseSeq) { BaseRef = NtfsConst.MakeReference(baseRecord, baseSeq); return this; }

    public MftRecordBuilder StdInfo(long lastWrite = 0x01D9_0000_0000_0000, uint attributes = 0x20)
    {
        var v = new byte[0x48];
        W64(v, 0, lastWrite - 100);
        W64(v, 8, lastWrite);
        W64(v, 0x10, lastWrite);
        W64(v, 0x18, lastWrite);
        W32(v, 0x20, attributes);
        return Resident(NtfsConst.AttrStandardInformation, v);
    }

    public MftRecordBuilder Name(uint parentRec, ushort parentSeq, string name, byte ns = NtfsConst.NamespaceWin32AndDos,
        uint fnAttributes = 0, uint reparseTag = 0)
    {
        var v = new byte[0x42 + name.Length * 2];
        W64(v, 0, NtfsConst.MakeReference(parentRec, parentSeq));
        W64(v, 0x28, 999_999); // stale size copies must be ignored
        W64(v, 0x30, 999_999);
        W32(v, 0x38, fnAttributes);
        W32(v, 0x3C, reparseTag);
        v[0x40] = (byte)name.Length;
        v[0x41] = ns;
        for (int i = 0; i < name.Length; i++) W16(v, 0x42 + 2 * i, name[i]);
        _fileNames++;
        return Resident(NtfsConst.AttrFileName, v, flags: 0, indexed: true);
    }

    public MftRecordBuilder Resident(uint type, byte[] value, string? name = null, ushort flags = 0, bool indexed = false)
    {
        int nameLen = name?.Length ?? 0;
        int valueOff = Align8(0x18 + nameLen * 2);
        int len = Align8(valueOff + value.Length);
        var a = new byte[len];
        W32(a, 0, type);
        W32(a, 4, (uint)len);
        a[8] = 0;
        a[9] = (byte)nameLen;
        W16(a, 0xA, 0x18);
        W16(a, 0xC, flags);
        W32(a, 0x10, (uint)value.Length);
        W16(a, 0x14, (ushort)valueOff);
        a[0x16] = (byte)(indexed ? 1 : 0);
        for (int i = 0; i < nameLen; i++) W16(a, 0x18 + 2 * i, name![i]);
        value.CopyTo(a, valueOff);
        _attrs.Add(a);
        return this;
    }

    /// <summary>Resident $DATA of <paramref name="length"/> bytes (pattern filled so it crosses sector tails).</summary>
    public MftRecordBuilder Data(int length, string? name = null, ushort flags = 0)
    {
        var v = new byte[length];
        for (int i = 0; i < length; i++) v[i] = (byte)(0x30 + i % 61);
        return Resident(NtfsConst.AttrData, v, name, flags);
    }

    /// <summary>Non-resident attribute. <paramref name="totalAllocated"/> selects the compressed/sparse header form (0x48).</summary>
    public MftRecordBuilder NonResident(uint type, long dataSize, long allocated, string? name = null, ushort flags = 0,
        long? totalAllocated = null, long lowestVcn = 0, long? highestVcn = null, byte[]? runs = null, bool forceShortHeader = false)
    {
        int nameLen = name?.Length ?? 0;
        int hdr = totalAllocated.HasValue && !forceShortHeader ? 0x48 : 0x40;
        int nameOff = hdr;
        int mpo = Align8(hdr + nameLen * 2);
        long clusters = Math.Max(1, (allocated + Cluster - 1) / Cluster);
        runs ??= RunListEncoder.Encode((1000 + RecordNumber * 8L, clusters));
        int len = Align8(mpo + runs.Length);
        var a = new byte[len];
        W32(a, 0, type);
        W32(a, 4, (uint)len);
        a[8] = 1;
        a[9] = (byte)nameLen;
        W16(a, 0xA, (ushort)nameOff);
        W16(a, 0xC, flags);
        W64(a, 0x10, lowestVcn);
        W64(a, 0x18, highestVcn ?? (lowestVcn + clusters - 1));
        W16(a, 0x20, (ushort)mpo);
        a[0x22] = (byte)((flags & NtfsConst.AttrFlagCompressionMask) != 0 ? 4 : 0);
        W64(a, 0x28, allocated);
        W64(a, 0x30, dataSize);
        W64(a, 0x38, dataSize);
        if (hdr == 0x48) W64(a, 0x40, totalAllocated!.Value);
        else if (totalAllocated.HasValue && forceShortHeader) { /* field absent: parser must use AllocatedSize */ }
        for (int i = 0; i < nameLen; i++) W16(a, nameOff + 2 * i, name![i]);
        runs.CopyTo(a, mpo);
        _attrs.Add(a);
        return this;
    }

    public MftRecordBuilder DataNonResident(long size, long allocated, string? name = null, ushort flags = 0, long? totalAllocated = null,
        long lowestVcn = 0, long? highestVcn = null, byte[]? runs = null) =>
        NonResident(NtfsConst.AttrData, size, allocated, name, flags, totalAllocated, lowestVcn, highestVcn, runs);

    public MftRecordBuilder IndexRoot() => Resident(NtfsConst.AttrIndexRoot, new byte[0x30], "$I30");

    public MftRecordBuilder IndexAllocation(long allocated, string name = "$I30") =>
        NonResident(NtfsConst.AttrIndexAllocation, allocated, allocated, name);

    public MftRecordBuilder Reparse(uint tag, string? substituteName = null)
    {
        byte[] v;
        if (substituteName != null)
        {
            int subLen = substituteName.Length * 2;
            v = new byte[16 + subLen + 4];
            W32(v, 0, tag);
            W16(v, 4, (ushort)(v.Length - 8));
            W16(v, 8, 0);
            W16(v, 10, (ushort)subLen);
            W16(v, 12, (ushort)(subLen + 2));
            W16(v, 14, 0);
            for (int i = 0; i < substituteName.Length; i++) W16(v, 16 + 2 * i, substituteName[i]);
        }
        else
        {
            v = new byte[16];
            W32(v, 0, tag);
            W16(v, 4, 8);
        }
        return Resident(NtfsConst.AttrReparsePoint, v);
    }

    public MftRecordBuilder AttributeList(params (uint Type, long LowestVcn, ulong SegmentRef, string? Name)[] entries)
    {
        var parts = new List<byte[]>();
        ushort instance = 0;
        foreach (var e in entries)
        {
            int nl = e.Name?.Length ?? 0;
            var x = new byte[Align8(0x1A + nl * 2)];
            W32(x, 0, e.Type);
            W16(x, 4, (ushort)x.Length);
            x[6] = (byte)nl;
            x[7] = 0x1A;
            W64(x, 8, e.LowestVcn);
            W64(x, 0x10, e.SegmentRef);
            W16(x, 0x18, instance++);
            for (int i = 0; i < nl; i++) W16(x, 0x1A + 2 * i, e.Name![i]);
            parts.Add(x);
        }
        return Resident(NtfsConst.AttrAttributeList, parts.SelectMany(p => p).ToArray());
    }

    /// <summary>Serializes the record. <paramref name="protect"/> = on-disk form (sector tails replaced by the USN).</summary>
    public byte[] Build(bool protect = true)
    {
        var rec = new byte[RecordSize];
        int usaCount = RecordSize / 512 + 1;
        int usaOff = LegacyHeader ? 0x2A : 0x30;
        int firstAttr = Align8(usaOff + 2 * usaCount);
        W32(rec, 0, NtfsConst.FileSignature);
        W16(rec, 4, (ushort)usaOff);
        W16(rec, 6, (ushort)usaCount);
        W64(rec, 8, 0x1234_5678);
        W16(rec, 0x10, Sequence);
        W16(rec, 0x12, HeaderLinkCount ?? (ushort)_fileNames);
        W16(rec, 0x14, (ushort)firstAttr);
        W16(rec, 0x16, Flags);
        W32(rec, 0x1C, (uint)RecordSize);
        W64(rec, 0x20, BaseRef);
        W16(rec, 0x28, (ushort)(_attrs.Count + 1));
        if (!LegacyHeader) W32(rec, 0x2C, RecordNumber);
        int off = firstAttr;
        ushort instance = 0;
        foreach (var a in _attrs)
        {
            if (off + a.Length + 8 > RecordSize) throw new InvalidOperationException($"Record {RecordNumber} overflows {RecordSize} bytes.");
            a.CopyTo(rec, off);
            W16(rec, off + 0xE, instance++);
            off += a.Length;
        }
        W32(rec, off, NtfsConst.EndMarker);
        off += 8;
        W32(rec, 0x18, (uint)off);
        ApplyUsa(rec, usaOff, usaCount, Usn, protect);
        return rec;
    }

    /// <summary>Writes the update sequence array; with <paramref name="protect"/> the sector tails become the USN.</summary>
    public static void ApplyUsa(byte[] rec, int usaOff, int usaCount, ushort usn, bool protect)
    {
        int stride = rec.Length / (usaCount - 1);
        W16(rec, usaOff, usn);
        for (int i = 1; i < usaCount; i++)
        {
            int tail = i * stride - 2;
            W16(rec, usaOff + 2 * i, BinaryPrimitives.ReadUInt16LittleEndian(rec.AsSpan(tail)));
            if (protect) W16(rec, tail, usn);
        }
    }

    /// <summary>A FILE record that is not in use.</summary>
    public static byte[] FreeRecord(uint recordNumber, int recordSize = 1024) => new MftRecordBuilder(recordNumber, 3, recordSize).Free().Build();

    /// <summary>A "BAAD" record.</summary>
    public static byte[] BaadRecord(uint recordNumber, int recordSize = 1024)
    {
        var r = new MftRecordBuilder(recordNumber, 1, recordSize).StdInfo().Build();
        W32(r, 0, NtfsConst.BaadSignature);
        return r;
    }

    public static int Align8(int v) => (v + 7) & ~7;
    public static void W16(byte[] b, int o, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o), v);
    public static void W16(byte[] b, int o, char v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o), v);
    public static void W32(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), v);
    public static void W64(byte[] b, int o, long v) => BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(o), v);
    public static void W64(byte[] b, int o, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(o), v);
}

/// <summary>Encodes NTFS mapping pairs with minimal signed field sizes (inverse of <see cref="RunListDecoder"/>).</summary>
internal static class RunListEncoder
{
    /// <summary>Runs as (LCN or null for sparse, cluster count).</summary>
    public static byte[] Encode(params (long? Lcn, long Length)[] runs)
    {
        var o = new List<byte>();
        long prev = 0;
        foreach (var (lcn, length) in runs)
        {
            byte[] len = Signed(length);
            byte[] off = lcn.HasValue ? Signed(lcn.Value - prev) : [];
            o.Add((byte)((off.Length << 4) | len.Length));
            o.AddRange(len);
            o.AddRange(off);
            if (lcn.HasValue) prev = lcn.Value;
        }
        o.Add(0);
        return o.ToArray();
    }

    public static byte[] Encode(IEnumerable<DataRun> runs) => Encode(runs.Select(r => (r.IsSparse ? (long?)null : r.Lcn, r.Length)).ToArray());

    /// <summary>Minimal little-endian two's complement encoding (1–8 bytes).</summary>
    public static byte[] Signed(long v)
    {
        for (int n = 1; n <= 8; n++)
        {
            long min = n == 8 ? long.MinValue : -(1L << (8 * n - 1));
            long max = n == 8 ? long.MaxValue : (1L << (8 * n - 1)) - 1;
            if (v >= min && v <= max)
            {
                var b = new byte[n];
                for (int i = 0; i < n; i++) b[i] = (byte)(v >> (8 * i));
                return b;
            }
        }
        throw new InvalidOperationException();
    }
}
