using System.IO.Compression;
using System.Text;
using DiskLens.Treemap;

namespace DiskLens.Treemap.Tests;

/// <summary>
/// Writes rendered scenes as PNG for visual review when the environment variable
/// <c>DISKLENS_TREEMAP_DUMP</c> names an existing directory (no-op otherwise).
/// </summary>
public class ImageDump
{
    [Fact]
    public void DumpScenes()
    {
        string? dir = Environment.GetEnvironmentVariable("DISKLENS_TREEMAP_DUMP");
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        var tree = ArrayTree.Generate(200_000, seed: 42);
        var src = tree.Source();
        var builder = new TreemapLayoutBuilder();
        var scenes = new (string Name, TreemapOptions O, TreemapTheme Theme)[]
        {
            ("nested-cushion", TreemapOptions.Default with { FreeSpaceWeight = tree.Weight[0] / 5 }, TreemapTheme.Light),
            ("nested-cushion-dark", TreemapOptions.Default, TreemapTheme.Dark),
            ("leaves-cushion", new TreemapOptions { Layout = TreemapLayoutMode.LeavesOnly }, TreemapTheme.Light),
            ("nested-flat", TreemapOptions.Default with { Shading = TreemapShading.Flat }, TreemapTheme.Light),
        };
        foreach (var (name, o, theme) in scenes)
        {
            using var l = builder.Build(ref src, 0, 1280, 800, o);
            var colors = RendererTests.Colors(l, theme);
            var img = new RendererTests.Image(1280, 800, 1280);
            img.Render(new TreemapRenderer(), l, colors, o);
            WritePng(Path.Combine(dir, name + ".png"), img.Pixels, 1280, 800, 1280);
        }
        {
            var (t, o) = (TreeBuilder.Flat(1), new TreemapOptions { Layout = TreemapLayoutMode.LeavesOnly });
            var s2 = t.Source();
            using var l = builder.Build(ref s2, 0, 256, 256, o);
            var img = new RendererTests.Image(256, 256, 256);
            img.Render(new TreemapRenderer(), l, ColorMap.Create([new KeyWeight(t.Key[1], 1)]), o);
            WritePng(Path.Combine(dir, "single.png"), img.Pixels, 256, 256, 256);
        }
    }

    internal static void WritePng(string path, uint[] bgra, int w, int h, int stride)
    {
        var raw = new byte[(w * 3 + 1) * h];
        int p = 0;
        for (int y = 0; y < h; y++)
        {
            raw[p++] = 0;
            for (int x = 0; x < w; x++)
            {
                uint c = bgra[y * stride + x];
                raw[p++] = (byte)(c >> 16);
                raw[p++] = (byte)(c >> 8);
                raw[p++] = (byte)c;
            }
        }
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true)) z.Write(raw);
        using var f = File.Create(path);
        f.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        WriteBE(ihdr, 0, (uint)w);
        WriteBE(ihdr, 4, (uint)h);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        Chunk(f, "IHDR", ihdr);
        Chunk(f, "IDAT", ms.ToArray());
        Chunk(f, "IEND", []);
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        WriteBE(len, 0, (uint)data.Length);
        s.Write(len);
        byte[] t = Encoding.ASCII.GetBytes(type);
        s.Write(t);
        s.Write(data);
        uint crc = Crc(Crc(0xFFFFFFFFu, t), data) ^ 0xFFFFFFFFu;
        var c = new byte[4];
        WriteBE(c, 0, crc);
        s.Write(c);
    }

    private static uint Crc(uint crc, byte[] data)
    {
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return crc;
    }

    private static void WriteBE(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24);
        b[o + 1] = (byte)(v >> 16);
        b[o + 2] = (byte)(v >> 8);
        b[o + 3] = (byte)v;
    }
}
