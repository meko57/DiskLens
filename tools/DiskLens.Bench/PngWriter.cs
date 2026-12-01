using System.Buffers.Binary;
using System.IO.Compression;

namespace DiskLens.Bench;

/// <summary>Minimal PNG encoder (8-bit RGB, filter "Sub", zlib via <see cref="ZLibStream"/>) for BGRA32 frames.</summary>
internal static unsafe class PngWriter
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <summary>Writes <paramref name="width"/> x <paramref name="height"/> pixels (0xAARRGGBB, rows of <paramref name="stride"/>).</summary>
    public static void Write(string path, uint* pixels, int width, int height, int stride)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..], (uint)height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 2;  // color type: RGB
        ihdr[10] = 0; // deflate
        ihdr[11] = 0; // adaptive filtering
        ihdr[12] = 0; // no interlace
        WriteChunk(file, "IHDR"u8, ihdr);

        using var idat = new MemoryStream();
        using (var z = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[1 + width * 3];
            row[0] = 1; // filter type Sub: byte - byte of the previous pixel (treemaps are mostly runs)
            for (int y = 0; y < height; y++)
            {
                uint* src = pixels + (nint)y * stride;
                byte pr = 0, pg = 0, pb = 0;
                for (int x = 0, o = 1; x < width; x++, o += 3)
                {
                    uint c = src[x];
                    byte r = (byte)(c >> 16), g = (byte)(c >> 8), b = (byte)c;
                    row[o] = (byte)(r - pr);
                    row[o + 1] = (byte)(g - pg);
                    row[o + 2] = (byte)(b - pb);
                    pr = r;
                    pg = g;
                    pb = b;
                }
                z.Write(row);
            }
        }
        WriteChunk(file, "IDAT"u8, idat.GetBuffer().AsSpan(0, (int)idat.Length));
        WriteChunk(file, "IEND"u8, []);
    }

    private static void WriteChunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> head = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(head, (uint)data.Length);
        type.CopyTo(head[4..]);
        s.Write(head);
        s.Write(data);
        uint crc = Crc(Crc(0xFFFFFFFFu, type), data) ^ 0xFFFFFFFFu;
        Span<byte> tail = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(tail, crc);
        s.Write(tail);
    }

    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }
}
