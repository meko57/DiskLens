using System.Globalization;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;

namespace DiskLens.Core.Format;

public enum SizeUnit
{
    Auto = 0,
    B = 1,
    KB = 2,
    MB = 3,
    GB = 4,
    TB = 5,
}

/// <summary>Formats byte counts and numbers with the chosen UI culture (1024-based units).</summary>
public static class SizeFormatter
{
    private static readonly string[] UnitNames = ["B", "KB", "MB", "GB", "TB", "PB"];

    /// <summary>Formats <paramref name="bytes"/>; e.g. tr-TR: <c>1,5 GB</c>, en-US: <c>1.5 GB</c>.</summary>
    public static string Format(long bytes, SizeUnit unit, int decimals, CultureInfo culture)
    {
        decimals = Math.Clamp(decimals, 0, 3);
        int u = unit == SizeUnit.Auto ? AutoUnit(bytes) : (int)unit - 1;
        if (u == 0) return bytes.ToString("N0", culture) + " B";
        double value = bytes / Math.Pow(1024, u);
        return value.ToString("N" + decimals.ToString(CultureInfo.InvariantCulture), culture) + " " + UnitNames[u];
    }

    /// <summary>Auto unit index: largest unit with value ≥ 1 (0 = bytes).</summary>
    public static int AutoUnit(long bytes)
    {
        long a = Math.Abs(bytes);
        int u = 0;
        while (u < UnitNames.Length - 1 && a >= 1024L << (10 * u)) u++;
        return u;
    }

    /// <summary>Thousands-separated integer (tr-TR: <c>1.234.567</c>).</summary>
    public static string FormatCount(long n, CultureInfo culture) => n.ToString("N0", culture);

    /// <summary>Percentage with one decimal (tr-TR: <c>%12,5</c> is not used; we render <c>12,5 %</c>).</summary>
    public static string FormatPercent(double fraction, CultureInfo culture) =>
        (fraction * 100).ToString("0.0", culture) + " %";
}

/// <summary>Formats file attributes using the letters <c>RHSDACPTOLEZ</c>.</summary>
public static class AttributeFormatter
{
    public static string Format(uint attr, NodeFlags flags)
    {
        Span<char> buf = stackalloc char[12];
        int n = 0;
        if ((attr & FileAttr.ReadOnly) != 0) buf[n++] = 'R';
        if ((attr & FileAttr.Hidden) != 0) buf[n++] = 'H';
        if ((attr & FileAttr.System) != 0) buf[n++] = 'S';
        if ((attr & FileAttr.Directory) != 0 || (flags & NodeFlags.IsDir) != 0) buf[n++] = 'D';
        if ((attr & FileAttr.Archive) != 0) buf[n++] = 'A';
        if ((attr & FileAttr.Compressed) != 0 || (flags & NodeFlags.Compressed) != 0) buf[n++] = 'C';
        if ((attr & FileAttr.SparseFile) != 0 || (flags & NodeFlags.Sparse) != 0) buf[n++] = 'P';
        if ((attr & FileAttr.Temporary) != 0) buf[n++] = 'T';
        if ((attr & FileAttr.Offline) != 0 || (flags & NodeFlags.Offline) != 0) buf[n++] = 'O';
        if ((attr & FileAttr.ReparsePoint) != 0 || (flags & NodeFlags.Reparse) != 0) buf[n++] = 'L';
        if ((attr & FileAttr.Encrypted) != 0) buf[n++] = 'E';
        if ((flags & NodeFlags.HasAds) != 0) buf[n++] = 'Z';
        return new string(buf[..n]);
    }
}

/// <summary>FILETIME helpers.</summary>
public static class FileTimeFormatter
{
    public static DateTime ToLocal(long fileTimeUtc) =>
        fileTimeUtc <= 0 ? DateTime.MinValue : DateTime.FromFileTimeUtc(fileTimeUtc).ToLocalTime();

    public static string Format(long fileTimeUtc, CultureInfo culture, bool withTime = true)
    {
        if (fileTimeUtc <= 0) return "";
        var dt = ToLocal(fileTimeUtc);
        return withTime ? dt.ToString("g", culture) : dt.ToString("d", culture);
    }
}
