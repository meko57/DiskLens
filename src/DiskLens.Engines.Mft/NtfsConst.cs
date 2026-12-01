namespace DiskLens.Engines.Mft;

/// <summary>On-disk NTFS constants used by the MFT engine (FILE records, attributes, namespaces).</summary>
public static class NtfsConst
{
    /// <summary>"FILE" multi-sector header signature.</summary>
    public const uint FileSignature = 0x454C4946;
    /// <summary>"BAAD" signature written by chkdsk / NTFS for a record that failed its fixup.</summary>
    public const uint BaadSignature = 0x44414142;
    /// <summary>Attribute type that terminates the attribute list of a record.</summary>
    public const uint EndMarker = 0xFFFFFFFF;

    public const uint AttrStandardInformation = 0x10;
    public const uint AttrAttributeList = 0x20;
    public const uint AttrFileName = 0x30;
    public const uint AttrObjectId = 0x40;
    public const uint AttrSecurityDescriptor = 0x50;
    public const uint AttrVolumeName = 0x60;
    public const uint AttrVolumeInformation = 0x70;
    public const uint AttrData = 0x80;
    public const uint AttrIndexRoot = 0x90;
    public const uint AttrIndexAllocation = 0xA0;
    public const uint AttrBitmap = 0xB0;
    public const uint AttrReparsePoint = 0xC0;
    public const uint AttrEaInformation = 0xD0;
    public const uint AttrEa = 0xE0;
    public const uint AttrLoggedUtilityStream = 0x100;

    /// <summary>FILE record header flag: record is in use.</summary>
    public const ushort RecordInUse = 0x1;
    /// <summary>FILE record header flag: record is a directory (has a $I30 index).</summary>
    public const ushort RecordIsDirectory = 0x2;

    /// <summary>Attribute header flags: compression method mask, encrypted, sparse.</summary>
    public const ushort AttrFlagCompressionMask = 0x00FF;
    public const ushort AttrFlagEncrypted = 0x4000;
    public const ushort AttrFlagSparse = 0x8000;

    /// <summary>$FILE_NAME namespaces.</summary>
    public const byte NamespacePosix = 0;
    public const byte NamespaceWin32 = 1;
    public const byte NamespaceDos = 2;
    public const byte NamespaceWin32AndDos = 3;

    public const uint MftRecord = 0;
    /// <summary>Record of the root directory ("."), whose parent is itself.</summary>
    public const uint RootRecord = 5;
    public const uint BadClusRecord = 8;
    public const uint ExtendRecord = 11;
    /// <summary>Records below this number are NTFS system files ($MFT ... $Extend and reserved slots).</summary>
    public const uint FirstUserRecord = 16;

    /// <summary>Low 48 bits of a file reference = record number; high 16 bits = sequence number.</summary>
    public const ulong RecordMask = 0x0000_FFFF_FFFF_FFFFUL;

    public const string WofStreamName = "WofCompressedData";
    public const string BadClusStreamName = "$Bad";
    public const string DirectoryIndexName = "$I30";

    public static uint RecordOf(ulong fileReference) => (uint)Math.Min(fileReference & RecordMask, uint.MaxValue);
    public static ushort SequenceOf(ulong fileReference) => (ushort)(fileReference >> 48);
    public static ulong MakeReference(uint record, ushort sequence) => ((ulong)sequence << 48) | record;
}
