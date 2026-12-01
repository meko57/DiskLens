using System.Runtime.CompilerServices;

namespace DiskLens.Treemap;

/// <summary>File-type categories used for keys outside the top 12.</summary>
public enum ColorCategory : byte
{
    Other = 0,
    Video,
    Audio,
    Image,
    Archive,
    /// <summary>Executables and libraries (exe, dll, sys, msi...).</summary>
    Executable,
    Document,
    Code,
    /// <summary>Disk images and databases (iso, vhdx, vmdk, mdf, sqlite...).</summary>
    DiskImage,
}

/// <summary>Maps a color key (extension id) to a category. Called lazily, possibly from a render thread; must be thread-safe.</summary>
public delegate ColorCategory ColorCategoryResolver(ushort key);

/// <summary>Total weight of one color key below the current root (e.g. from Core's ExtensionStats).</summary>
public readonly record struct KeyWeight(ushort Key, long Weight);

public enum TreemapTheme : byte
{
    Light = 0,
    Dark = 1,
}

/// <summary>
/// Tile colors (BGRA32 as <c>0xAARRGGBB</c>, alpha always 0xFF). The 12 heaviest keys under the root
/// get the distinct hues of a fixed qualitative palette in rank order; other keys fall back to their
/// category color, and everything else is neutral gray. Lookups are lock-free and lazily cached.
/// </summary>
public sealed class ColorMap
{
    /// <summary>Number of keys that get a distinct palette hue.</summary>
    public const int DistinctCount = 12;

    private static readonly uint[] s_paletteLight =
    [
        0xFF3D7DD8, // blue
        0xFFF28E2B, // orange
        0xFFE15759, // red
        0xFF2CA6A4, // teal
        0xFF59A14F, // green
        0xFFEDC948, // yellow
        0xFF9467BD, // purple
        0xFFFF9DA7, // pink
        0xFF9C755F, // brown
        0xFF7FC7FF, // sky
        0xFFB8D84E, // lime
        0xFFD45FA8, // magenta
    ];

    private static readonly uint[] s_categoryLight =
    [
        0xFFB0B0B0, // Other (gray)
        0xFFC6A5E0, // Video
        0xFF9ED9C9, // Audio
        0xFFF4C29F, // Image
        0xFFD6C493, // Archive
        0xFFA9B9DA, // Executable
        0xFFE8DD9E, // Document
        0xFFB4D49F, // Code
        0xFFDDA5A5, // DiskImage / database
    ];

    private static readonly uint[] s_paletteDark = Scale(s_paletteLight, 0.80f);
    private static readonly uint[] s_categoryDark = Scale(s_categoryLight, 0.62f);

    private readonly uint[] _table = new uint[65536]; // 0 = not resolved yet
    private readonly ushort[] _top;
    private readonly ColorCategoryResolver? _resolver;
    private readonly uint[] _palette;
    private readonly uint[] _categories;
    private readonly float _tintMix;
    private readonly float _tintDarken;

    private ColorMap(ushort[] top, ColorCategoryResolver? resolver, TreemapTheme theme)
    {
        _top = top;
        _resolver = resolver;
        Theme = theme;
        bool dark = theme == TreemapTheme.Dark;
        _palette = dark ? s_paletteDark : s_paletteLight;
        _categories = dark ? s_categoryDark : s_categoryLight;
        for (int i = 0; i < top.Length; i++) _table[top[i]] = _palette[i];

        FolderLeaf = dark ? 0xFF607083 : 0xFF9AAABD;
        SmallItems = dark ? 0xFF5E5E5E : 0xFF999999;
        SmallItemsHatch = dark ? 0xFF484848 : 0xFF7A7A7A;
        SmallItemsTexture = dark ? 0xFF545454 : 0xFF8C8C8C;
        _tintMix = dark ? 0.30f : 0.34f;
        _tintDarken = dark ? 0.94f : 0.90f;
        FreeSpace = dark ? 0xFF2E2E2E : 0xFFF0F0F0;
        FreeSpaceHatch = dark ? 0xFF3E3E3E : 0xFFD6D6D6;
        Background = dark ? 0xFF1E1E1E : 0xFFFFFFFF;
        DarkText = 0xFF141414;
        LightText = 0xFFF4F4F4;
        Selection = dark ? 0xFFFFFFFF : 0xFF000000;
        Hover = dark ? 0xFFFFD866 : 0xFF1F5FBF;
    }

    public TreemapTheme Theme { get; }

    /// <summary>Keys with a distinct hue, heaviest first (the legend's first 12 entries).</summary>
    public ReadOnlySpan<ushort> TopKeys => _top;

    /// <summary>Folder leaf without a dominant key (empty, or tints off).</summary>
    public uint FolderLeaf { get; }
    public uint SmallItems { get; }
    public uint SmallItemsHatch { get; }

    /// <summary>Base color of a textured SmallItems tile without a dominant key (the cell cushions shade it).</summary>
    public uint SmallItemsTexture { get; }
    public uint FreeSpace { get; }
    public uint FreeSpaceHatch { get; }
    public uint Background { get; }
    public uint DarkText { get; }
    public uint LightText { get; }

    /// <summary>Suggested selection outline color.</summary>
    public uint Selection { get; }

    /// <summary>Suggested hover outline color.</summary>
    public uint Hover { get; }

    /// <summary>
    /// Creates a map. <paramref name="keyWeights"/> may be in any order and contain duplicates (summed);
    /// ties are broken by key so the result is deterministic.
    /// </summary>
    public static ColorMap Create(ReadOnlySpan<KeyWeight> keyWeights, ColorCategoryResolver? categoryOf = null,
        TreemapTheme theme = TreemapTheme.Light)
    {
        var sums = new Dictionary<ushort, long>(Math.Min(keyWeights.Length, 4096));
        foreach (var kw in keyWeights)
        {
            if (kw.Weight <= 0) continue;
            sums.TryGetValue(kw.Key, out long s);
            sums[kw.Key] = s > long.MaxValue - kw.Weight ? long.MaxValue : s + kw.Weight;
        }
        var list = new List<KeyValuePair<ushort, long>>(sums);
        list.Sort(static (a, b) => a.Value != b.Value ? b.Value.CompareTo(a.Value) : a.Key.CompareTo(b.Key));
        int n = Math.Min(DistinctCount, list.Count);
        var top = new ushort[n];
        for (int i = 0; i < n; i++) top[i] = list[i].Key;
        return new ColorMap(top, categoryOf, theme);
    }

    /// <summary>Same keys and resolver with another theme.</summary>
    public ColorMap WithTheme(TreemapTheme theme) => theme == Theme ? this : new ColorMap(_top, _resolver, theme);

    /// <summary>Rank of <paramref name="key"/> among the top keys, or -1.</summary>
    public int GetRank(ushort key) => Array.IndexOf(_top, key);

    /// <summary>Base color of a leaf with <paramref name="key"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint GetKeyColor(ushort key)
    {
        uint c = Volatile.Read(ref _table[key]);
        return c != 0 ? c : Resolve(key);
    }

    private uint Resolve(ushort key)
    {
        ColorCategory cat = _resolver?.Invoke(key) ?? ColorCategory.Other;
        uint c = GetCategoryColor(cat);
        Volatile.Write(ref _table[key], c); // idempotent: racing threads write the same value
        return c;
    }

    public ColorCategory GetCategory(ushort key) => _resolver?.Invoke(key) ?? ColorCategory.Other;

    public uint GetCategoryColor(ColorCategory category)
    {
        int i = (int)category;
        return (uint)i < (uint)_categories.Length ? _categories[i] : _categories[0];
    }

    /// <summary>Palette hue <paramref name="index"/> (0..11) of a theme.</summary>
    public static uint GetPaletteColor(int index, TreemapTheme theme)
    {
        var p = theme == TreemapTheme.Dark ? s_paletteDark : s_paletteLight;
        return p[(int)((uint)index % (uint)p.Length)];
    }

    /// <summary>Padding/frame color of an expanded container at <paramref name="depth"/>.</summary>
    public uint GetFrameColor(int depth)
    {
        int d = Math.Clamp(depth, 0, 12);
        return Theme == TreemapTheme.Dark
            ? Gray(0x34 + d * 3)
            : Gray(0xB4 - d * 5);
    }

    /// <summary>Header strip color of an expanded container at <paramref name="depth"/>.</summary>
    public uint GetHeaderColor(int depth)
    {
        int d = Math.Clamp(depth, 0, 12);
        return Theme == TreemapTheme.Dark
            ? Rgb(0x42 + d * 6, 0x49 + d * 6, 0x53 + d * 6)
            : Rgb(0xE6 - d * 7, 0xEA - d * 7, 0xF0 - d * 7);
    }

    /// <summary>
    /// Color of a folder tile tinted by its dominant content <paramref name="key"/>: the key's color mixed a third of the
    /// way toward <see cref="FolderLeaf"/> and slightly darkened, so tinted folders stay distinguishable from real files
    /// of that type while the map keeps its colors. Cheap (no table), thread-safe.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint GetFolderTint(ushort key) => Darken(Mix(GetKeyColor(key), FolderLeaf, _tintMix), _tintDarken);

    /// <summary>Base color of a rect as the rasterizer paints it (header color for expanded containers).</summary>
    public uint GetTileColor(in TmRect rect) => rect.Kind switch
    {
        TmKind.Container => GetHeaderColor(rect.Depth),
        TmKind.SmallItems => (rect.Flags & TmRectFlags.Textured) == 0 ? SmallItems
            : rect.HasDominantKey ? GetFolderTint(rect.ColorKey) : SmallItemsTexture,
        TmKind.FreeSpace => FreeSpace,
        _ => (rect.Flags & TmRectFlags.CollapsedContainer) == 0 ? GetKeyColor(rect.ColorKey)
            : rect.HasDominantKey ? GetFolderTint(rect.ColorKey) : FolderLeaf,
    };

    /// <summary>Linear mix of the RGB channels: <c>a + (b - a) * t</c>.</summary>
    public static uint Mix(uint a, uint b, float t)
    {
        float u = 1f - t;
        uint r = (uint)(((a >> 16) & 0xFF) * u + ((b >> 16) & 0xFF) * t + 0.5f);
        uint g = (uint)(((a >> 8) & 0xFF) * u + ((b >> 8) & 0xFF) * t + 0.5f);
        uint bl = (uint)((a & 0xFF) * u + (b & 0xFF) * t + 0.5f);
        return 0xFF000000u | (Math.Min(r, 255u) << 16) | (Math.Min(g, 255u) << 8) | Math.Min(bl, 255u);
    }

    /// <summary>Text color (dark or light) readable on <paramref name="background"/>.</summary>
    public uint GetTextColor(uint background) => Luminance(background) > 0.55f ? DarkText : LightText;

    /// <summary>Relative luminance (Rec. 709 weights on gamma-encoded values), 0..1.</summary>
    public static float Luminance(uint bgra)
    {
        float r = (bgra >> 16) & 0xFF, g = (bgra >> 8) & 0xFF, b = bgra & 0xFF;
        return (0.2126f * r + 0.7152f * g + 0.0722f * b) / 255f;
    }

    /// <summary>Multiplies the RGB channels by <paramref name="f"/> (0..1).</summary>
    public static uint Darken(uint bgra, float f)
    {
        uint r = (uint)(((bgra >> 16) & 0xFF) * f), g = (uint)(((bgra >> 8) & 0xFF) * f), b = (uint)((bgra & 0xFF) * f);
        return 0xFF000000u | (r << 16) | (g << 8) | b;
    }

    private static uint Gray(int v) => Rgb(v, v, v);

    private static uint Rgb(int r, int g, int b) =>
        0xFF000000u | ((uint)Math.Clamp(r, 0, 255) << 16) | ((uint)Math.Clamp(g, 0, 255) << 8) | (uint)Math.Clamp(b, 0, 255);

    private static uint[] Scale(uint[] src, float f)
    {
        var dst = new uint[src.Length];
        for (int i = 0; i < src.Length; i++) dst[i] = Darken(src[i], f);
        return dst;
    }
}

/// <summary>Helpers to compute the <see cref="KeyWeight"/> input of <see cref="ColorMap.Create"/>.</summary>
public static class KeyWeights
{
    /// <summary>
    /// Sums visible file weights per color key (cheap, O(rects)). Only real file tiles count: tinted folder leaves and
    /// textured SmallItems tiles carry a dominant key for coloring, but their weight is not one key's, so they are skipped
    /// (as are culled files).
    /// </summary>
    public static KeyWeight[] FromLayout(TreemapLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        long[] sums = RentSums();
        try
        {
            foreach (ref readonly TmRect r in layout.Rects)
            {
                if (r.Kind == TmKind.Leaf && (r.Flags & TmRectFlags.CollapsedContainer) == 0 && r.Weight > 0)
                    sums[r.ColorKey] += r.Weight;
            }
            return Collect(sums);
        }
        finally
        {
            System.Buffers.ArrayPool<long>.Shared.Return(sums);
        }
    }

    /// <summary>Exact per-key totals of every leaf below <paramref name="root"/> (DFS over the source).</summary>
    public static KeyWeight[] FromSource<TSrc>(ref TSrc source, uint root, CancellationToken cancellationToken = default)
        where TSrc : struct, ITreemapSource
    {
        long[] sums = RentSums();
        try
        {
            var stack = new Stack<uint>();
            stack.Push(root);
            int tick = 0;
            while (stack.Count > 0)
            {
                if ((++tick & 0xFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
                uint n = stack.Pop();
                if (source.IsContainer(n))
                {
                    foreach (uint c in source.GetChildren(n)) stack.Push(c);
                }
                else
                {
                    long w = source.Weight(n);
                    if (w > 0) sums[source.ColorKey(n)] += w;
                }
            }
            return Collect(sums);
        }
        finally
        {
            System.Buffers.ArrayPool<long>.Shared.Return(sums);
        }
    }

    // 512 KB scratch: pooled so repeated calls do not churn the large object heap.
    private static long[] RentSums()
    {
        long[] a = System.Buffers.ArrayPool<long>.Shared.Rent(65536);
        Array.Clear(a, 0, 65536);
        return a;
    }

    private static KeyWeight[] Collect(long[] sums)
    {
        var list = new List<KeyWeight>();
        for (int i = 0; i < 65536; i++)
            if (sums[i] > 0) list.Add(new KeyWeight((ushort)i, sums[i]));
        return [.. list];
    }
}
