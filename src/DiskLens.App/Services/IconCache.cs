using System.Collections.Concurrent;
using DiskLens.App.Interop;

namespace DiskLens.App.Services;

/// <summary>
/// System small icons and type names per extension, resolved with <c>SHGetFileInfo(SHGFI_USEFILEATTRIBUTES)</c> (no disk
/// access, never per file) on a background STA thread so the UI never waits for the shell.
/// </summary>
/// <remarks>
/// <para>The UI thread never touches the shell's shared system image list. The shell locks that list while it adds an
/// icon, and adding one can mean loading an icon resource from disk; during a scan the disk is saturated, and
/// <c>ImageList_Draw</c> on the UI thread waited behind such a lookup (3.5–4.3 ms in the first tree paint with real rows
/// of every C:\ scan; the 100–120 ms <c>VirtualTreeGrid.paint</c> stalls 1 s into some scans came at that same paint).
/// Instead the worker copies each system icon once (<c>ImageList_GetIcon</c>) into a private image list that only it
/// adds to, and the UI draws from that list (<c>ImageList_Draw</c>; <c>DrawIconEx</c> per icon was 2–5 ms a paint).</para>
/// <para>Type names (File Types view, treemap tooltips) are looked up with <c>SHGFI_TYPENAME</c> alone: asking for the
/// icon index as well made the shell extract and cache an icon for every extension shown in File Types.</para>
/// </remarks>
internal sealed unsafe class IconCache : IDisposable
{
    public const int Pending = -2;
    public const int Unavailable = -1;
    private const string FolderKey = "\u0001folder";
    private const string FileKey = "\u0001file";

    private readonly ConcurrentDictionary<string, int> _icons = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _types = new(StringComparer.Ordinal);
    /// <summary>System image list index → index in <see cref="_list"/> (worker thread only).</summary>
    private readonly Dictionary<int, int> _private = [];
    /// <summary>The private image list (created by the worker with the first icon; 0 until then).</summary>
    private nint _list;
    private nint _workerList;
    private readonly BlockingCollection<string> _iconQueue = new();
    private readonly BlockingCollection<string> _typeQueue = new();
    private readonly ConcurrentDictionary<string, byte> _iconQueued = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _typeQueued = new(StringComparer.Ordinal);
    private readonly Thread _worker;
    private readonly SynchronizationContext? _ui;
    private int _iconSize = 16;
    private int _resolvedPosted;
    private volatile bool _disposed;

    public IconCache(SynchronizationContext? ui)
    {
        _ui = ui;
        _worker = new Thread(Work) { IsBackground = true, Name = "DL-IconCache" };
        _worker.SetApartmentState(ApartmentState.STA);
        _worker.Start();
        RequestIcon(FolderKey);
        RequestIcon(FileKey);
    }

    /// <summary>True once at least one icon can be drawn.</summary>
    public bool HasIcons => Volatile.Read(ref _list) != 0;

    public int IconSize => _iconSize;

    /// <summary>Raised on the UI thread (coalesced) when new entries were resolved.</summary>
    public event Action? Resolved;

    public int FolderIcon => LookupIcon(FolderKey);
    public int FileIcon => LookupIcon(FileKey);

    /// <summary>Icon index for a file extension (lower-case, without dot; "" = none).</summary>
    public int GetFileIcon(string extension) => LookupIcon(extension.Length == 0 ? FileKey : extension);

    /// <summary>Shell type name for an extension ("" while pending).</summary>
    public string GetTypeName(string extension)
    {
        TryGetTypeName(extension, out string typeName);
        return typeName;
    }

    public bool TryGetTypeName(string extension, out string typeName)
    {
        string key = extension.Length == 0 ? FileKey : extension;
        if (_types.TryGetValue(key, out string? t))
        {
            typeName = t;
            return true;
        }
        Request(key, _typeQueue, _typeQueued);
        typeName = "";
        return false;
    }

    /// <summary>Draws icon <paramref name="index"/> (from <see cref="GetFileIcon"/>) at (x, y); no-op while it is pending.</summary>
    public void Draw(nint hdc, int index, int x, int y)
    {
        nint list = Volatile.Read(ref _list);
        if (index < 0 || list == 0) return;
        ComCtl32.ImageList_Draw(list, index, hdc, x, y, ComCtl32.ILD_TRANSPARENT);
    }

    private int LookupIcon(string key)
    {
        if (_icons.TryGetValue(key, out int v)) return v;
        RequestIcon(key);
        return Pending;
    }

    private void RequestIcon(string key) => Request(key, _iconQueue, _iconQueued);

    private static void Request(string key, BlockingCollection<string> queue, ConcurrentDictionary<string, byte> queued)
    {
        if (queue.IsAddingCompleted) return;
        if (queued.TryAdd(key, 0))
        {
            try { queue.Add(key); } catch (InvalidOperationException) { }
        }
    }

    private void Work()
    {
        BlockingCollection<string>[] queues = [_iconQueue, _typeQueue]; // TakeFromAny prefers icons (the tree is waiting)
        try
        {
            while (!_disposed)
            {
                int which = BlockingCollection<string>.TakeFromAny(queues, out string? key);
                if (_disposed || key == null) break;
                if (which == 0) _icons[key] = ResolveIcon(key);
                else _types[key] = ResolveType(key);
                if (Interlocked.Exchange(ref _resolvedPosted, 1) == 0)
                {
                    if (_ui != null) _ui.Post(_ => { Volatile.Write(ref _resolvedPosted, 0); Resolved?.Invoke(); }, null);
                    else Volatile.Write(ref _resolvedPosted, 0);
                }
            }
        }
        catch (ArgumentException) { } // every queue completed (disposed)
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
        finally
        {
            Volatile.Write(ref _list, 0);
            if (_workerList != 0) ComCtl32.ImageList_Destroy(_workerList);
            _workerList = 0;
        }
    }

    private static (string Name, uint Attr) ShellNameOf(string key) => key switch
    {
        FolderKey => ("folder", 0x10u),
        FileKey => ("file", 0x80u),
        _ => ("file." + key, 0x80u),
    };

    private int ResolveIcon(string key)
    {
        var (name, attr) = ShellNameOf(key);
        var info = default(SHFILEINFOW);
        nint il = Shell32.SHGetFileInfo(name, attr, &info, (uint)sizeof(SHFILEINFOW),
            Shell32.SHGFI_USEFILEATTRIBUTES | Shell32.SHGFI_SYSICONINDEX | Shell32.SHGFI_SMALLICON);
        if (il == 0) return Unavailable;
        if (_private.TryGetValue(info.iIcon, out int mine)) return mine;
        nint list = _workerList;
        if (list == 0)
        {
            if (ComCtl32.ImageList_GetIconSize(il, out int cx, out int cy) == 0 || cx <= 0 || cy <= 0) (cx, cy) = (16, 16);
            list = ComCtl32.ImageList_Create(cx, cy, ComCtl32.ILC_COLOR32 | ComCtl32.ILC_MASK, 16, 16);
            if (list == 0) return Unavailable;
            _workerList = list;
            _iconSize = cx;
        }
        nint h = ComCtl32.ImageList_GetIcon(il, info.iIcon, ComCtl32.ILD_TRANSPARENT);
        if (h == 0) return Unavailable;
        mine = ComCtl32.ImageList_ReplaceIcon(list, -1, h);
        User32.DestroyIcon(h);
        if (mine < 0) return Unavailable;
        _private[info.iIcon] = mine;
        Volatile.Write(ref _list, list); // published only once it holds an icon
        return mine;
    }

    private static string ResolveType(string key)
    {
        var (name, attr) = ShellNameOf(key);
        var info = default(SHFILEINFOW);
        nint ok = Shell32.SHGetFileInfo(name, attr, &info, (uint)sizeof(SHFILEINFOW), Shell32.SHGFI_USEFILEATTRIBUTES | Shell32.SHGFI_TYPENAME);
        return ok != 0 ? new string(info.szTypeName) : "";
    }

    public void Dispose()
    {
        _disposed = true;
        _iconQueue.CompleteAdding();
        _typeQueue.CompleteAdding();
    }
}
