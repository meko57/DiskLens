using System.Globalization;

namespace DiskLens.Setup.Core.Text;

/// <summary>
/// Byte sizes for the UI. The setup runs with InvariantGlobalization, so the Turkish decimal comma is applied by hand
/// instead of through a tr-TR CultureInfo.
/// </summary>
public static class SizeFormat
{
    public static string Format(long bytes, SetupLanguage lang)
    {
        if (bytes < 0) bytes = 0;
        string unit;
        double value;
        if (bytes < 1024) return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        if (bytes < 1024L * 1024) { value = bytes / 1024.0; unit = "KB"; }
        else if (bytes < 1024L * 1024 * 1024) { value = bytes / (1024.0 * 1024); unit = "MB"; }
        else { value = bytes / (1024.0 * 1024 * 1024); unit = "GB"; }
        string number = value.ToString("0.0", CultureInfo.InvariantCulture);
        if (lang == SetupLanguage.Turkish) number = number.Replace('.', ',');
        return number + " " + unit;
    }
}
