using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using DiskLens.App.Settings;
using DiskLens.Core.Model;
using DiskLens.Treemap;

namespace DiskLens.App.Controls.Treemap;

/// <summary>What the treemap tiles are sized by (follows <see cref="ViewMode"/>; Percent uses Size).</summary>
internal enum TreemapWeight
{
    Size = 0,
    Allocated = 1,
    FileCount = 2,
}

/// <summary>
/// <see cref="ITreemapSource"/> over a <see cref="NodeStore"/> (TreemapIntegration step 1). A struct, so the layout
/// builder specializes on it. Children come straight from the store's child blocks; tombstoned (Deleted), unpublished
/// (!Valid) and hard-link secondary nodes report weight 0, which the builder skips. Every member only reads published
/// fields, so it is safe for the parallel BFS while the caller holds the store's read lock (and, during a scan, under
/// the store's lock-free publication protocol).
/// </summary>
internal readonly struct NodeStoreTreemapSource : ITreemapSource
{
    private readonly NodeStore _store;
    private readonly TreemapWeight _weight;
    private readonly bool _sorted;
    private readonly bool _sizeOrdered;

    public NodeStoreTreemapSource(NodeStore store, TreemapWeight weight)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _weight = weight;
        // Finalize sorts every child block by descending total size; live batches may append out of order (the builder
        // verifies the hint in O(k) and sorts a copy when it is wrong).
        _sorted = weight == TreemapWeight.Size && store.Phase == StorePhase.Complete;
        // Allocated sizes follow logical sizes closely, so the size order also finds the dominant child in that mode.
        _sizeOrdered = weight != TreemapWeight.FileCount && store.Phase == StorePhase.Complete;
    }

    public NodeStore Store => _store;
    public TreemapWeight WeightKind => _weight;

    public static TreemapWeight WeightFor(ViewMode mode) => mode switch
    {
        ViewMode.Allocated => TreemapWeight.Allocated,
        ViewMode.FileCount => TreemapWeight.FileCount,
        _ => TreemapWeight.Size,
    };

    public bool IsSortedDescending => _sorted;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<uint> GetChildren(uint node) => _store.GetChildrenOfNode(node);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ChildCount(uint node) => _store.GetChildrenOfNode(node).Length;

    public long Weight(uint node)
    {
        ushort f = Volatile.Read(ref _store.Flags[node]);
        if ((f & (ushort)NodeFlags.Valid) == 0 || (f & (ushort)NodeFlags.Deleted) != 0) return 0;
        if ((f & (ushort)NodeFlags.IsDir) != 0)
        {
            uint d = _store.DirIdOf[node];
            if (d == NodeStore.None) return 0;
            return _weight switch
            {
                TreemapWeight.Allocated => Volatile.Read(ref _store.Dirs.TotAlloc[d]),
                TreemapWeight.FileCount => Volatile.Read(ref _store.Dirs.Files[d]),
                _ => Volatile.Read(ref _store.Dirs.TotSize[d]),
            };
        }
        // A secondary hard link is counted at its primary link only (also excluded from every total).
        if ((f & (ushort)NodeFlags.HardLinkSecondary) != 0) return 0;
        return _weight switch
        {
            TreemapWeight.Allocated => _store.Alloc[node],
            TreemapWeight.FileCount => 1,
            _ => _store.Size[node],
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsContainer(uint node) => (Volatile.Read(ref _store.Flags[node]) & (ushort)NodeFlags.IsDir) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort ColorKey(uint node) => _store.ExtId[node];

    /// <summary>
    /// Dominant content of a folder drawn as one tile: follows the largest child down to a file and returns its extension
    /// id. A complete store keeps every child block sorted by descending total size, so in Size and Allocated mode the
    /// first counted child is taken (O(depth), typically one weight read per level); otherwise (scanning, FileCount) each
    /// level scans for the maximum, capped at <see cref="TreemapLayoutBuilder.DominantKeyMaxScan"/> children. At most
    /// <see cref="TreemapLayoutBuilder.DominantKeyMaxDepth"/> levels; no allocation; reads published fields only (same
    /// concurrency rules as the other members).
    /// </summary>
    public int DominantColorKey(uint container)
    {
        bool first = _sizeOrdered;
        uint node = container;
        for (int depth = 0; depth < TreemapLayoutBuilder.DominantKeyMaxDepth; depth++)
        {
            ReadOnlySpan<uint> kids = _store.GetChildrenOfNode(node);
            int n = Math.Min(kids.Length, TreemapLayoutBuilder.DominantKeyMaxScan);
            uint best = NodeStore.None;
            long bestWeight = 0;
            for (int i = 0; i < n; i++)
            {
                long w = Weight(kids[i]); // 0 for deleted, unpublished and secondary hard links: skipped
                if (w <= bestWeight) continue;
                bestWeight = w;
                best = kids[i];
                if (first) break;
            }
            if (best == NodeStore.None) return TreemapLayoutBuilder.NoColorKey;
            if (!IsContainer(best)) return _store.ExtId[best];
            node = best;
        }
        return TreemapLayoutBuilder.NoColorKey;
    }
}

/// <summary>Extension → <see cref="ColorCategory"/> for tiles outside the top 12 extensions (plan §4 "Renk").</summary>
internal static class ExtensionCategories
{
    private static readonly FrozenDictionary<string, ColorCategory> Map = Build();

    private static FrozenDictionary<string, ColorCategory> Build()
    {
        var d = new Dictionary<string, ColorCategory>(StringComparer.Ordinal);
        void Add(ColorCategory c, params string[] exts)
        {
            foreach (string e in exts) d[e] = c;
        }
        Add(ColorCategory.Video, "mp4", "mkv", "avi", "mov", "wmv", "flv", "webm", "m4v", "mpg", "mpeg", "m2ts", "mts", "ts", "vob", "3gp", "ogv", "divx");
        Add(ColorCategory.Audio, "mp3", "wav", "flac", "aac", "ogg", "oga", "opus", "wma", "m4a", "aiff", "aif", "alac", "mid", "midi", "ape", "wv");
        Add(ColorCategory.Image, "jpg", "jpeg", "png", "gif", "bmp", "tif", "tiff", "webp", "heic", "heif", "raw", "cr2", "cr3", "nef", "arw", "dng",
            "psd", "svg", "ico", "avif", "jxl", "xcf", "tga", "exr", "hdr");
        Add(ColorCategory.Archive, "zip", "7z", "rar", "tar", "gz", "tgz", "bz2", "xz", "zst", "lz", "lzma", "cab", "nupkg", "jar", "war", "apk",
            "appx", "msix", "msixbundle", "whl", "deb", "rpm", "z", "pak");
        Add(ColorCategory.Executable, "exe", "dll", "sys", "msi", "msp", "msu", "ocx", "drv", "efi", "mui", "com", "scr", "cpl", "so", "dylib",
            "lib", "a", "pdb", "winmd", "node", "pyd", "ax", "tlb", "manifest", "cat");
        Add(ColorCategory.Document, "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "odt", "ods", "odp", "rtf", "txt", "md", "epub", "chm",
            "xps", "oxps", "one", "pages", "numbers", "key", "csv", "tsv", "log", "htm", "html", "mobi", "djvu");
        Add(ColorCategory.Code, "cs", "c", "cpp", "cc", "cxx", "h", "hpp", "hxx", "java", "kt", "py", "js", "mjs", "ts", "tsx", "jsx", "go", "rs",
            "rb", "php", "swift", "m", "mm", "sh", "ps1", "psm1", "bat", "cmd", "lua", "pl", "r", "scala", "fs", "vb", "sql", "json", "xml",
            "yaml", "yml", "toml", "ini", "css", "scss", "less", "xaml", "csproj", "sln", "slnx", "props", "targets", "resx", "razor", "cshtml",
            "vue", "dart", "asm", "s", "cmake", "gradle", "ipynb", "map", "config");
        Add(ColorCategory.DiskImage, "iso", "img", "vhd", "vhdx", "vmdk", "vdi", "qcow2", "wim", "esd", "swm", "dmg", "bin", "nrg", "mdf", "ldf",
            "ndf", "db", "sqlite", "sqlite3", "db3", "accdb", "mdb", "edb", "dbf", "frm", "ibd", "pst", "ost", "vmem", "vmsn", "avhdx", "hds",
            "sav");
        // "ts" is both an MPEG transport stream and TypeScript (listed in both; the later Code entry wins: source trees dominate).
        return d.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>Category of a lower-case extension without the dot ("" = no extension → Other).</summary>
    public static ColorCategory Of(string extension) =>
        extension.Length != 0 && Map.TryGetValue(extension, out var c) ? c : ColorCategory.Other;

    /// <summary>A thread-safe resolver over <paramref name="store"/>'s extension table.</summary>
    public static ColorCategoryResolver ResolverFor(NodeStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var table = store.Extensions;
        return key => Of(table.GetName(key));
    }
}
