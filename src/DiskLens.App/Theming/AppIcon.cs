namespace DiskLens.App.Theming;

/// <summary>
/// The DiskLens logo (assets\logo\DiskLens.ico, embedded as "DiskLens.AppIcon.ico"). The exe icon comes from
/// &lt;ApplicationIcon&gt;; window icons are set from this multi-size icon so title bars and the taskbar pick the size that
/// matches the DPI.
/// </summary>
internal static class AppIcon
{
    private const string ResourceName = "DiskLens.AppIcon.ico";
    private static Icon? _icon;
    private static bool _loaded;

    /// <summary>The shared multi-size icon, or null when the resource is missing (never throws).</summary>
    public static Icon? Get()
    {
        if (_loaded) return _icon;
        _loaded = true;
        try
        {
            using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream(ResourceName);
            if (stream != null) _icon = new Icon(stream);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or System.Runtime.InteropServices.ExternalException)
        {
            _icon = null;
        }
        return _icon;
    }

    /// <summary>Sets the logo as the window icon of <paramref name="form"/> (no-op without the resource).</summary>
    public static void Apply(Form form)
    {
        if (Get() is Icon icon) form.Icon = icon;
    }

    /// <summary>The logo drawn at <paramref name="size"/> pixels (largest frame scaled down), or null.</summary>
    public static Bitmap? Bitmap(int size)
    {
        if (Get() is not Icon icon) return null;
        try
        {
            using var sized = new Icon(icon, new Size(size, size));
            return sized.ToBitmap();
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
