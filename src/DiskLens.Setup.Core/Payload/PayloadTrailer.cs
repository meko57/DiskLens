using System.Buffers.Binary;
using System.Text;

namespace DiskLens.Setup.Core.Payload;

/// <summary>
/// Fixed 64-byte little-endian trailer at the very end of DiskLensSetup.exe:
/// <c>[setup exe][payload][trailer]</c>.
/// <code>
///  0  8  magic "DLSETUP1"
///  8  8  payloadOffset (u64) = length of the setup exe (the uninstaller) in front of the payload
/// 16  8  payloadLength (u64)
/// 24 32  SHA-256 of the payload bytes
/// 56  4  format version (u32) = 1
/// 60  4  reserved (0)
/// </code>
/// </summary>
public readonly record struct PayloadTrailer(long PayloadOffset, long PayloadLength, byte[] Sha256, uint FormatVersion)
{
    public const int Size = 64;
    public const uint CurrentVersion = 1;
    public static ReadOnlySpan<byte> Magic => "DLSETUP1"u8;

    public void WriteTo(Span<byte> dest)
    {
        if (dest.Length < Size) throw new ArgumentException("Trailer buffer too small.", nameof(dest));
        if (Sha256 is not { Length: 32 }) throw new InvalidOperationException("SHA-256 must be 32 bytes.");
        dest[..Size].Clear();
        Magic.CopyTo(dest);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[8..], (ulong)PayloadOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[16..], (ulong)PayloadLength);
        Sha256.CopyTo(dest[24..]);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[56..], FormatVersion);
    }

    public byte[] ToArray()
    {
        var b = new byte[Size];
        WriteTo(b);
        return b;
    }

    public static bool HasMagic(ReadOnlySpan<byte> trailer) => trailer.Length >= Size && trailer[..8].SequenceEqual(Magic);

    /// <summary>
    /// Parses and validates a trailer read from the end of a file of <paramref name="fileLength"/> bytes.
    /// Returns null (with <paramref name="error"/>) when the magic is present but the trailer is inconsistent.
    /// </summary>
    public static PayloadTrailer? Parse(ReadOnlySpan<byte> trailer, long fileLength, out string? error)
    {
        error = null;
        if (!HasMagic(trailer)) { error = "no trailer magic"; return null; }
        ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(trailer[8..]);
        ulong length = BinaryPrimitives.ReadUInt64LittleEndian(trailer[16..]);
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(trailer[56..]);
        uint reserved = BinaryPrimitives.ReadUInt32LittleEndian(trailer[60..]);
        if (version != CurrentVersion) { error = "unsupported trailer version " + version.ToString(System.Globalization.CultureInfo.InvariantCulture); return null; }
        if (reserved != 0) { error = "reserved trailer field is not zero"; return null; }
        if (offset == 0 || length == 0 || offset > (ulong)fileLength || length > (ulong)fileLength ||
            offset + length + Size != (ulong)fileLength)
        {
            error = "trailer offsets do not match the file length";
            return null;
        }
        return new PayloadTrailer((long)offset, (long)length, trailer.Slice(24, 32).ToArray(), version);
    }

    public override string ToString() =>
        "offset=" + PayloadOffset.ToString(System.Globalization.CultureInfo.InvariantCulture) +
        " length=" + PayloadLength.ToString(System.Globalization.CultureInfo.InvariantCulture) +
        " sha256=" + Convert.ToHexStringLower(Sha256) + " v" + FormatVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);

    internal static string MagicText => Encoding.ASCII.GetString(Magic);
}
