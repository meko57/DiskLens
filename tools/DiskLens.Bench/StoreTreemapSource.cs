using System.Runtime.CompilerServices;
using DiskLens.Core.Model;
using DiskLens.Treemap;

namespace DiskLens.Bench;

/// <summary>
/// <see cref="ITreemapSource"/> over a finalized <see cref="NodeStore"/> (the Bench's own copy of the App's adapter,
/// following <c>TreemapIntegration</c> step 1). Reads only immutable data while the caller holds the store's read
/// lock, so concurrent reads from the layout workers are safe; <see cref="GetChildren"/> returns spans over the
/// store's child pool (no shared scratch buffer).
/// </summary>
internal readonly struct StoreTreemapSource : ITreemapSource
{
    private readonly NodeStore _store;
    private readonly WeightMode _mode;
    private readonly bool _sorted;

    public StoreTreemapSource(NodeStore store, WeightMode mode)
    {
        _store = store;
        _mode = mode;
        // The finalizer sorts every child block by descending size (secondaries and deleted nodes weigh 0).
        _sorted = mode == WeightMode.Size && store.Phase == StorePhase.Complete;
    }

    public bool IsSortedDescending => _sorted;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<uint> GetChildren(uint node) => _store.GetChildrenOfNode(node);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ChildCount(uint node) => _store.GetChildrenOfNode(node).Length;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long Weight(uint node)
    {
        ushort f = _store.Flags[node];
        if ((f & (ushort)NodeFlags.Valid) == 0 || (f & (ushort)NodeFlags.Deleted) != 0) return 0;
        if ((f & (ushort)NodeFlags.IsDir) != 0)
        {
            uint d = _store.DirIdOf[node];
            if (d == NodeStore.None) return 0;
            return _mode switch
            {
                WeightMode.Size => _store.Dirs.TotSize[d],
                WeightMode.Alloc => _store.Dirs.TotAlloc[d],
                _ => _store.Dirs.Files[d],
            };
        }
        if ((f & (ushort)NodeFlags.HardLinkSecondary) != 0) return 0;
        return _mode switch
        {
            WeightMode.Size => _store.Size[node],
            WeightMode.Alloc => _store.Alloc[node],
            _ => 1,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsContainer(uint node) => (_store.Flags[node] & (ushort)NodeFlags.IsDir) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort ColorKey(uint node) => _store.ExtId[node];
}

/// <summary>Extension → <see cref="ColorCategory"/> for the color map (keys outside the top 12).</summary>
internal static class ExtensionCategories
{
    private static readonly Dictionary<string, ColorCategory> Map = Build();

    private static Dictionary<string, ColorCategory> Build()
    {
        var m = new Dictionary<string, ColorCategory>(StringComparer.Ordinal);
        void Add(ColorCategory c, string list)
        {
            foreach (string e in list.Split(' ', StringSplitOptions.RemoveEmptyEntries)) m[e] = c;
        }
        Add(ColorCategory.Video, "mp4 mkv avi mov wmv webm m4v mpg mpeg flv m2ts vob 3gp");
        Add(ColorCategory.Audio, "mp3 wav flac aac ogg wma m4a opus aiff mid");
        Add(ColorCategory.Image, "jpg jpeg png gif bmp tif tiff webp heic raw cr2 nef svg ico psd dds tga");
        Add(ColorCategory.Archive, "zip rar 7z tar gz tgz bz2 xz zst cab nupkg jar msu appx msix whl");
        Add(ColorCategory.Executable, "exe dll sys msi ocx drv efi com scr mui winmd cpl node");
        Add(ColorCategory.Document, "pdf doc docx xls xlsx ppt pptx txt rtf odt ods odp md csv chm xps epub log");
        Add(ColorCategory.Code, "cs c cpp cc h hpp js ts tsx jsx py java go rs json xml html htm css ps1 psm1 bat cmd sh yml yaml " +
                                "csproj vcxproj sln slnx props targets config pdb lib obj resx xaml cshtml razor lua rb php");
        Add(ColorCategory.DiskImage, "iso img vhd vhdx vmdk vdi qcow2 wim esd mdf ldf sqlite db edb pst ost bak");
        return m;
    }

    /// <summary>A thread-safe resolver over <paramref name="store"/>'s extension table (precomputed array).</summary>
    public static ColorCategoryResolver For(NodeStore store)
    {
        var table = new ColorCategory[65536];
        int n = Math.Min(store.Extensions.Count, 65535);
        for (int i = 1; i < n; i++)
            table[i] = Map.TryGetValue(store.Extensions.GetName((ushort)i), out var c) ? c : ColorCategory.Other;
        return key => table[key];
    }
}
