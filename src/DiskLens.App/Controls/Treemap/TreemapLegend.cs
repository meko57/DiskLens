using DiskLens.App.Localization;
using DiskLens.Core.Model;
using DiskLens.Treemap;

namespace DiskLens.App.Controls.Treemap;

/// <summary>One legend entry: one of the 12 distinct extension hues, or a fallback category.</summary>
internal readonly record struct LegendItem(int ExtId, ColorCategory Category, string Extension, long Weight, uint Color)
{
    public bool IsCategory => ExtId < 0;
}

/// <summary>
/// Legend content for the current treemap root (UX critique 3): the 12 top extensions with their totals, then the
/// categories (video, audio, …, other) summed over every other extension. Built from the same weights as the
/// <see cref="ColorMap"/>, so legend, tiles and the File Types swatches always agree.
/// </summary>
internal static class TreemapLegend
{
    public static LegendItem[] Build(ColorMap colors, ReadOnlySpan<KeyWeight> weights, ExtensionTable extensions)
    {
        ArgumentNullException.ThrowIfNull(colors);
        ArgumentNullException.ThrowIfNull(extensions);
        var top = colors.TopKeys;
        var topWeights = new long[top.Length];
        var catWeights = new long[(int)ColorCategory.DiskImage + 1];
        foreach (var kw in weights)
        {
            if (kw.Weight <= 0) continue;
            int rank = top.IndexOf(kw.Key);
            if (rank >= 0) topWeights[rank] += kw.Weight;
            else
            {
                int c = (int)colors.GetCategory(kw.Key);
                if ((uint)c < (uint)catWeights.Length) catWeights[c] += kw.Weight;
            }
        }
        var list = new List<LegendItem>(top.Length + catWeights.Length);
        for (int i = 0; i < top.Length; i++)
            list.Add(new LegendItem(top[i], ColorCategory.Other, extensions.GetName(top[i]), topWeights[i], colors.GetKeyColor(top[i])));
        // Categories by weight (largest first); "Other" (gray) last.
        var cats = new List<(ColorCategory Cat, long W)>();
        for (int c = 1; c < catWeights.Length; c++)
            if (catWeights[c] > 0) cats.Add(((ColorCategory)c, catWeights[c]));
        cats.Sort((a, b) => b.W != a.W ? b.W.CompareTo(a.W) : a.Cat.CompareTo(b.Cat));
        foreach (var (cat, w) in cats) list.Add(new LegendItem(-1, cat, "", w, colors.GetCategoryColor(cat)));
        if (catWeights[0] > 0) list.Add(new LegendItem(-1, ColorCategory.Other, "", catWeights[0], colors.GetCategoryColor(ColorCategory.Other)));
        return [.. list];
    }

    /// <summary>Display name of an entry (".ext", "(uzantısız)" or the category).</summary>
    public static string NameOf(in LegendItem item)
    {
        if (!item.IsCategory) return item.Extension.Length == 0 ? Loc.T(S.NoExtension) : "." + item.Extension;
        return item.Category switch
        {
            ColorCategory.Video => Loc.T(S.CatVideo),
            ColorCategory.Audio => Loc.T(S.CatAudio),
            ColorCategory.Image => Loc.T(S.CatImage),
            ColorCategory.Archive => Loc.T(S.CatArchive),
            ColorCategory.Executable => Loc.T(S.CatExecutable),
            ColorCategory.Document => Loc.T(S.CatDocument),
            ColorCategory.Code => Loc.T(S.CatCode),
            ColorCategory.DiskImage => Loc.T(S.CatDiskImage),
            _ => Loc.T(S.CatOther),
        };
    }

    /// <summary>Every extension id of the store that falls into <paramref name="category"/> and has no distinct hue.</summary>
    public static ushort[] KeysOf(ColorCategory category, ColorMap colors, ExtensionTable extensions)
    {
        var keys = new List<ushort>();
        int n = extensions.Count;
        var top = colors.TopKeys;
        for (int k = 0; k < n && k < ExtensionTable.Overflow; k++)
        {
            ushort key = (ushort)k;
            if (top.IndexOf(key) >= 0) continue;
            if (colors.GetCategory(key) == category) keys.Add(key);
        }
        if (category == ColorCategory.Other && top.IndexOf(ExtensionTable.Overflow) < 0) keys.Add(ExtensionTable.Overflow);
        return [.. keys];
    }
}
