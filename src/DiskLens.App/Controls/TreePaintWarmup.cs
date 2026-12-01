using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using DiskLens.App.Services;
using DiskLens.App.Theming;
using DiskLens.Core.Format;
using DiskLens.Core.Interop;

namespace DiskLens.App.Controls;

/// <summary>
/// Draws everything a tree row draws once into a throwaway bitmap on a pool thread when the first scan starts: the
/// four font styles and the icon font (font realization maps the font files), a gradient size bar and an alpha bar
/// (GDI+ code paths), ellipsis and right-aligned text, every cell formatter (number, date and percent formats of the UI
/// culture, the local time zone) and the row sort. Without it the first paint that showed real rows (about a second
/// into a scan, after the first re-sort) paid these first-time costs on the UI thread while the disk was saturated by
/// the scan (14–16 ms normally, more when a page had to be read from disk).
/// </summary>
internal static class TreePaintWarmup
{
    public sealed record Fonts(string Family, float SizePt, string GlyphFamily, float GlyphSizePt);

    public static void Run(Fonts fonts, CultureInfo culture, IconCache? icons)
    {
        try
        {
            using var bmp = new Bitmap(360, 48, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(bmp);
            g.Clear(Color.White);
            const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                                          TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
            var cell = new Rectangle(0, 0, 90, 20);
            foreach (var style in new[] { FontStyle.Regular, FontStyle.Bold, FontStyle.Italic, FontStyle.Bold | FontStyle.Italic })
            {
                using var f = new Font(fonts.Family, fonts.SizePt, style, GraphicsUnit.Point);
                TextRenderer.DrawText(g, "Program Files (x86) ÇĞİÖŞÜçğıöşü [1.234 dosya]", f, cell, Color.Black, flags | TextFormatFlags.Left);
                TextRenderer.DrawText(g, "1.234,5 MB", f, cell, Color.Gray, flags | TextFormatFlags.Right);
                _ = TextRenderer.MeasureText("12,3 %", f);
            }
            using (var glyphs = new Font(fonts.GlyphFamily, fonts.GlyphSizePt, FontStyle.Regular, GraphicsUnit.Point))
            {
                var glyphFlags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
                TextRenderer.DrawText(g, Glyphs.ChevronDown.ToString(), glyphs, new Rectangle(0, 20, 16, 20), Color.Gray, glyphFlags);
                TextRenderer.DrawText(g, Glyphs.ChevronRight.ToString(), glyphs, new Rectangle(16, 20, 16, 20), Color.Gray, glyphFlags);
                TextRenderer.DrawText(g, Glyphs.Sync.ToString(), glyphs, new Rectangle(32, 20, 16, 20), Color.Blue, glyphFlags);
            }
            using (var lg = new LinearGradientBrush(new Rectangle(40, 22, 200, 14), Color.FromArgb(120, 0x30, 0x80, 0xE0),
                       Color.FromArgb(120, 0xE0, 0x60, 0x30), LinearGradientMode.Horizontal))
                g.FillRectangle(lg, new Rectangle(40, 24, 150, 10));
            using (var b = new SolidBrush(Color.FromArgb(90, 0x30, 0x80, 0xE0))) g.FillRectangle(b, new Rectangle(200, 24, 60, 10));
            using (var b = new SolidBrush(Color.LightBlue)) g.FillRectangle(b, new Rectangle(0, 40, 360, 8));
            using (var pen = new Pen(Color.Black)) g.DrawRectangle(pen, 0, 0, 359, 47);
            if (icons is { HasIcons: true })
            {
                nint hdc = g.GetHdc();
                try { icons.Draw(hdc, icons.FolderIcon, 300, 2); }
                finally { g.ReleaseHdc(hdc); }
            }

            long now = DateTime.UtcNow.ToFileTimeUtc();
            var d = new TreeRowData
            {
                Name = "Windows", ExtName = "dll", Size = 34_359_738_368, Alloc = 34_400_000_000, Files = 251_234, Folders = 30_210,
                MTime = now, Attr = FileAttr.Archive | FileAttr.Compressed, ParentFraction = 0.4321, IsDir = true, Links = 2,
            };
            foreach (TreeColumn c in Enum.GetValues<TreeColumn>())
                foreach (var unit in new[] { SizeUnit.Auto, SizeUnit.B, SizeUnit.MB, SizeUnit.GB })
                    _ = CellFormatter.Format(d, c, unit, 1, culture);
            _ = CellFormatter.PseudoLabel(1234, culture);
            _ = FileTimeFormatter.Format(now - 864_000_000_000L * 400, culture);
            RowList.WarmUpSort();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.ExternalException)
        {
            // Diagnostics only: a failed warm-up just means the first real paint is a little slower.
        }
    }
}
