using System.Globalization;
using DiskLens.App.Localization;
using DiskLens.Core.Format;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;

namespace DiskLens.App.Controls;

/// <summary>Values of one tree row, read under the store lock and painted without it.</summary>
internal struct TreeRowData
{
    public uint Key;
    public int Depth;
    public bool IsPseudo;
    public bool IsDir;
    public bool IsRoot;
    public bool Expandable;
    public bool Expanded;
    public bool Pending;
    public bool Secondary;
    public bool Compressed;
    public bool Inaccessible;
    public string Name;
    public string ExtName;
    public long Size;
    public long Alloc;
    /// <summary>Files counted in the totals (directories, pseudo rows); a hard-link secondary counts 0.</summary>
    public long Files;
    /// <summary>Pseudo rows: the file rows it groups, secondaries included (the "[N files]" label).</summary>
    public long PseudoRows;
    public long Folders;
    public long MTime;
    public uint Attr;
    public NodeFlags Flags;
    public int Links;
    /// <summary>Metric share of the parent (0..1); 1 for the root.</summary>
    public double ParentFraction;
    /// <summary>Metric share of the tree root (for the 15% bold rule).</summary>
    public double TotalFraction;
    public string? FullPath;
    public int Icon;
}

/// <summary>Reads <see cref="TreeRowData"/> from the store (caller holds the read lock).</summary>
internal static class TreeRowReader
{
    public static TreeRowData Read(NodeStore s, RowList rows, int index, MetricKind metric, long rootMetric, bool wantPath)
    {
        uint key = rows.KeyAt(index);
        var d = new TreeRowData { Key = key, Depth = rows.DepthAt(index), Name = "", ExtName = "" };
        // The shares use the counted value: a hard-link secondary is excluded from its parent's total, so it gets no
        // share of it (its own size is still shown in the Size / Allocated columns).
        long value = rows.CountedMetricOf(key, metric);
        uint parent = rows.ParentNodeOf(key);
        if (parent != NodeStore.None && parent < s.ReadableNodeCount)
        {
            long pv = rows.MetricOf(parent, metric);
            d.ParentFraction = pv > 0 ? Math.Clamp(value / (double)pv, 0, 1) : 0;
        }
        else d.ParentFraction = 1;
        d.TotalFraction = rootMetric > 0 ? value / (double)rootMetric : 0;

        if (RowList.IsPseudo(key))
        {
            var p = rows.GetPseudoInfo(RowList.DirOfPseudo(key));
            d.IsPseudo = true;
            d.Expandable = true;
            d.Expanded = rows.IsExpanded(key);
            d.Size = p.Size;
            d.Alloc = p.Alloc;
            d.Files = p.CountedFiles;
            d.PseudoRows = p.FileCount;
            d.MTime = p.LatestMTime;
            if (wantPath) d.FullPath = PathBuilder.GetFullPath(s, rows.NodeOf(key));
            return d;
        }

        var flags = s.GetFlags(key);
        d.Flags = flags;
        d.IsDir = flags.Has(NodeFlags.IsDir);
        d.IsRoot = key == rows.Root;
        d.Name = s.GetNameString(key);
        d.Attr = s.Attr[key];
        d.Size = s.GetTotalSize(key);
        d.Alloc = s.GetTotalAlloc(key);
        d.MTime = s.GetLatestMTime(key);
        d.Links = s.LinkCount[key];
        d.Secondary = flags.Has(NodeFlags.HardLinkSecondary);
        d.Compressed = flags.Has(NodeFlags.Compressed) || flags.Has(NodeFlags.Wof) || (d.Attr & FileAttr.Compressed) != 0;
        d.Inaccessible = flags.Has(NodeFlags.Inaccessible);
        if (d.IsDir)
        {
            d.Files = s.GetFileCount(key);
            d.Folders = s.GetDirCount(key);
            d.Pending = s.IsPending(key);
            d.Expandable = rows.CanExpand(key);
            d.Expanded = rows.IsExpanded(key);
        }
        else
        {
            d.ExtName = s.Extensions.GetName(s.ExtId[key]);
            d.Files = d.Secondary ? 0 : 1;
        }
        if (wantPath) d.FullPath = PathBuilder.GetFullPath(s, key);
        return d;
    }
}

/// <summary>Text of each tree cell (uses Core <see cref="SizeFormatter"/> with the UI culture).</summary>
internal static class CellFormatter
{
    public static string Format(in TreeRowData d, TreeColumn column, SizeUnit unit, int decimals, CultureInfo culture)
    {
        switch (column)
        {
            case TreeColumn.Name:
                return d.IsPseudo ? PseudoLabel(d.PseudoRows, culture) : d.Name;
            case TreeColumn.Size:
                return SizeFormatter.Format(d.Size, unit, decimals, culture);
            case TreeColumn.Allocated:
                return SizeFormatter.Format(d.Alloc, unit, decimals, culture);
            case TreeColumn.PercentParent:
                return SizeFormatter.FormatPercent(d.ParentFraction, culture);
            case TreeColumn.Files:
                return d.IsDir || d.IsPseudo ? SizeFormatter.FormatCount(d.Files, culture) : "";
            case TreeColumn.Folders:
                return d.IsDir ? SizeFormatter.FormatCount(d.Folders, culture) : "";
            case TreeColumn.LastModified:
                return FileTimeFormatter.Format(d.MTime, culture);
            case TreeColumn.Attributes:
                return d.IsPseudo ? "" : AttributeFormatter.Format(d.Attr, d.Flags);
            case TreeColumn.Extension:
                return d.IsDir || d.IsPseudo ? "" : d.ExtName;
            case TreeColumn.LinkCount:
                return d.IsDir || d.IsPseudo ? "" : d.Links.ToString("N0", culture);
            case TreeColumn.FullPath:
                return d.FullPath ?? "";
            default:
                return "";
        }
    }

    /// <summary>"[1.234 dosya]" / "[1,234 files]".</summary>
    public static string PseudoLabel(long fileCount, CultureInfo culture) =>
        string.Format(culture, Loc.T(fileCount == 1 ? S.PseudoFilesOne : S.PseudoFiles), SizeFormatter.FormatCount(fileCount, culture));

    public static bool IsNumeric(TreeColumn c) => c is TreeColumn.Size or TreeColumn.Allocated or TreeColumn.PercentParent
        or TreeColumn.Files or TreeColumn.Folders or TreeColumn.LinkCount;
}
