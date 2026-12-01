using DiskLens.App.Interop;

namespace DiskLens.App.Controls.Treemap;

/// <summary>
/// A top-down 32 bpp DIB section selected into its own memory DC: the treemap's display buffer. The frame is copied
/// (or highlighted) into <see cref="Bits"/>, labels are drawn with GDI into <see cref="Hdc"/>, and the result is blitted
/// with <c>SetDIBitsToDevice</c> (or stretched from <see cref="Hdc"/> while a resize is pending).
/// </summary>
internal sealed unsafe class DibSection : IDisposable
{
    private nint _hdc;
    private nint _bitmap;
    private nint _oldBitmap;
    private BITMAPINFOHEADER _bmi;

    private DibSection(int width, int height)
    {
        Width = width;
        Height = height;
        _bmi = new BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(BITMAPINFOHEADER),
            biWidth = width,
            biHeight = -height, // top-down rows, like the treemap frame
            biPlanes = 1,
            biBitCount = 32,
            biCompression = Gdi32.BI_RGB,
        };
    }

    public int Width { get; }
    public int Height { get; }

    /// <summary>Row pitch in pixels (32 bpp rows are always DWORD aligned).</summary>
    public int Stride => Width;

    public uint* Bits { get; private set; }
    public nint Hdc => _hdc;

    public static DibSection? TryCreate(int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        var d = new DibSection(width, height);
        nint hdc = Gdi32.CreateCompatibleDC(0);
        if (hdc == 0) return null;
        void* bits = null;
        BITMAPINFOHEADER bmi = d._bmi;
        nint bmp = Gdi32.CreateDIBSection(hdc, &bmi, Gdi32.DIB_RGB_COLORS, &bits, 0, 0);
        if (bmp == 0 || bits == null)
        {
            if (bmp != 0) Gdi32.DeleteObject(bmp);
            Gdi32.DeleteDC(hdc);
            return null;
        }
        d._hdc = hdc;
        d._bitmap = bmp;
        d._oldBitmap = Gdi32.SelectObject(hdc, bmp);
        d.Bits = (uint*)bits;
        return d;
    }

    public DiskLens.Treemap.PixelTarget Target => new(Bits, Stride, null, 0, Width, Height);

    /// <summary>Blits the whole buffer 1:1 at (x, y) with SetDIBitsToDevice.</summary>
    public void Blit(nint hdcDest, int x, int y)
    {
        if (Bits == null) return;
        Gdi32.GdiFlush(); // GDI text drawn into the section must land before the bits are read
        BITMAPINFOHEADER bmi = _bmi;
        Gdi32.SetDIBitsToDevice(hdcDest, x, y, (uint)Width, (uint)Height, 0, 0, 0, (uint)Height, Bits, &bmi, Gdi32.DIB_RGB_COLORS);
    }

    /// <summary>Stretches the buffer into <paramref name="dest"/> (stale frame during the resize debounce).</summary>
    public void StretchTo(nint hdcDest, Rectangle dest)
    {
        if (_hdc == 0) return;
        Gdi32.GdiFlush();
        Gdi32.SetStretchBltMode(hdcDest, Gdi32.COLORONCOLOR);
        Gdi32.StretchBlt(hdcDest, dest.X, dest.Y, dest.Width, dest.Height, _hdc, 0, 0, Width, Height, Gdi32.SRCCOPY);
    }

    public void Fill(uint color)
    {
        if (Bits == null) return;
        new Span<uint>(Bits, Width * Height).Fill(color);
    }

    public void Dispose()
    {
        if (_hdc != 0)
        {
            if (_oldBitmap != 0) Gdi32.SelectObject(_hdc, _oldBitmap);
            Gdi32.DeleteDC(_hdc);
            _hdc = 0;
        }
        if (_bitmap != 0)
        {
            Gdi32.DeleteObject(_bitmap);
            _bitmap = 0;
        }
        Bits = null;
    }
}
