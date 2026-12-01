using System.Drawing.Drawing2D;
using System.Drawing.Text;
using DiskLens.App.Interop;

namespace DiskLens.App.Theming;

/// <summary>
/// Toolbar glyphs rendered at runtime (per DPI and theme) from "Segoe Fluent Icons", falling back to
/// "Segoe MDL2 Assets" on Windows 10. Code points are shared by both fonts.
/// </summary>
internal static class Glyphs
{
    public const char Folder = '\uE838';
    public const char Drive = '\uEDA2';
    public const char Play = '\uE768';
    public const char Stop = '\uE71A';
    public const char Refresh = '\uE72C';
    public const char Back = '\uE72B';
    public const char Forward = '\uE72A';
    public const char Up = '\uE74A';
    public const char Search = '\uE721';
    public const char Settings = '\uE713';
    public const char Globe = '\uE774';
    public const char Theme = '\uE790';
    public const char Info = '\uE946';
    public const char Warning = '\uE7BA';
    public const char Mode = '\uE9D2';
    public const char Unit = '\uE8EF';
    public const char Expand = '\uE8A9';
    public const char ShieldGlyph = '\uEA18';
    public const char Sync = '\uE895';
    public const char ChevronRight = '\uE76C';
    public const char ChevronDown = '\uE70D';
    public const char Close = '\uE711';

    private static string? _family;

    /// <summary>The icon font family that is installed (Fluent on Windows 11, MDL2 on Windows 10).</summary>
    public static string FamilyName
    {
        get
        {
            if (_family != null) return _family;
            _family = IsInstalled("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
            return _family;
        }
    }

    private static bool IsInstalled(string name)
    {
        try
        {
            using var f = new FontFamily(name);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Renders <paramref name="glyph"/> into a square ARGB bitmap of <paramref name="sizePx"/> pixels.</summary>
    /// <summary>The icon font sized for <see cref="Render(char, int, Color, Font?)"/> at <paramref name="sizePx"/>.</summary>
    public static Font CreateFont(int sizePx) => new(FamilyName, Math.Max(8, sizePx) * 0.78f, FontStyle.Regular, GraphicsUnit.Pixel);

    public static Bitmap Render(char glyph, int sizePx, Color color) => Render(glyph, sizePx, color, null);

    /// <summary>Renders with a caller-owned font from <see cref="CreateFont"/> (avoids one font per glyph).</summary>
    public static Bitmap Render(char glyph, int sizePx, Color color, Font? font)
    {
        sizePx = Math.Max(8, sizePx);
        var bmp = new Bitmap(sizePx, sizePx, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Font? owned = font == null ? CreateFont(sizePx) : null;
        using var brush = new SolidBrush(color);
        using var fmt = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
        };
        g.DrawString(glyph.ToString(), font ?? owned!, brush, new RectangleF(0, 0, sizePx, sizePx), fmt);
        owned?.Dispose();
        return bmp;
    }

    /// <summary>The UAC shield as a bitmap (SHGetStockIconInfo(SIID_SHIELD)), or a glyph fallback.</summary>
    public static unsafe Bitmap Shield(int sizePx, Color fallbackColor)
    {
        var info = new SHSTOCKICONINFO { cbSize = (uint)sizeof(SHSTOCKICONINFO) };
        uint flags = Shell32.SHGSI_ICON | (sizePx <= 20 ? Shell32.SHGSI_SMALLICON : 0);
        if (Shell32.SHGetStockIconInfo(Shell32.SIID_SHIELD, flags, &info) == 0 && info.hIcon != 0)
        {
            try
            {
                using var icon = Icon.FromHandle(info.hIcon);
                using var raw = icon.ToBitmap();
                if (raw.Width == sizePx) return new Bitmap(raw);
                var scaled = new Bitmap(sizePx, sizePx, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using var g = Graphics.FromImage(scaled);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(raw, new Rectangle(0, 0, sizePx, sizePx));
                return scaled;
            }
            finally
            {
                User32.DestroyIcon(info.hIcon);
            }
        }
        return Render(ShieldGlyph, sizePx, fallbackColor);
    }
}
