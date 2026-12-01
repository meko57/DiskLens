using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace DiskLens.Setup.Core.Payload;

/// <summary>
/// The Authenticode certificate table of a PE file (IMAGE_DIRECTORY_ENTRY_SECURITY). Its "virtual address" is a file
/// offset; signtool appends the table at the end of the file. <see cref="SecurityEntryOffset"/> and
/// <see cref="CheckSumOffset"/> are the file offsets of the header fields signing changes.
/// </summary>
internal readonly record struct PeSignature(long CertOffset, long CertSize, long SecurityEntryOffset, long CheckSumOffset)
{
    private const int SecurityDirectoryIndex = 4;

    /// <summary>Null when the file is not a PE image or has no certificate table.</summary>
    public static PeSignature? TryRead(SafeFileHandle h, long fileLength)
    {
        Span<byte> dos = stackalloc byte[64];
        if (fileLength < 512 || RandomAccess.Read(h, dos, 0) != dos.Length || dos[0] != (byte)'M' || dos[1] != (byte)'Z') return null;
        long peOffset = BinaryPrimitives.ReadUInt32LittleEndian(dos[0x3C..]);
        if (peOffset <= 0 || peOffset > 4096 || peOffset + 24 + 240 > fileLength) return null;

        Span<byte> nt = stackalloc byte[24 + 240];
        if (RandomAccess.Read(h, nt, peOffset) != nt.Length) return null;
        if (!nt[..4].SequenceEqual("PE\0\0"u8)) return null;
        ushort sizeOfOptionalHeader = BinaryPrimitives.ReadUInt16LittleEndian(nt[20..]);
        var opt = nt[24..];
        ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(opt);
        int numberOfRvaAndSizesAt, dataDirectoriesAt;
        if (magic == 0x20B) { numberOfRvaAndSizesAt = 108; dataDirectoriesAt = 112; } // PE32+
        else if (magic == 0x10B) { numberOfRvaAndSizesAt = 92; dataDirectoriesAt = 96; } // PE32
        else return null;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(opt[numberOfRvaAndSizesAt..]);
        int entryAt = dataDirectoriesAt + SecurityDirectoryIndex * 8;
        if (count <= SecurityDirectoryIndex || entryAt + 8 > sizeOfOptionalHeader || entryAt + 8 > opt.Length) return null;
        uint certOffset = BinaryPrimitives.ReadUInt32LittleEndian(opt[entryAt..]);
        uint certSize = BinaryPrimitives.ReadUInt32LittleEndian(opt[(entryAt + 4)..]);
        if (certOffset == 0 || certSize == 0 || certOffset + (long)certSize > fileLength) return null;
        return new PeSignature(certOffset, certSize, peOffset + 24 + entryAt, peOffset + 24 + 64);
    }
}
