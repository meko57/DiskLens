using DiskLens.App.Interop;
using DiskLens.App.Localization;
using DiskLens.Core.Format;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;

namespace DiskLens.App.Services;

/// <summary>One resolved context-menu target.</summary>
internal readonly record struct ShellTarget(uint Node, string Path, long Size, bool IsDirectory, NodeStore? Store = null)
{
    /// <summary>Path without the <c>\\?\</c> prefix, as shell APIs expect.</summary>
    public string ShellPath => PathNormalizer.StripExtendedPrefix(Path);
    public bool TooLongForShell => PathNormalizer.IsTooLongForShell(ShellPath);

    /// <summary>
    /// Why the shell cannot be given <see cref="ShellPath"/> (null: it can): too long, or a name the Win32/shell path
    /// parsing would turn into a different file (see <see cref="ShellPathRules"/>).
    /// </summary>
    public S? ShellProblem => ShellPathRules.Problem(ShellPath);

    /// <summary>The folder "Scan this folder" scans: the target itself, or a file's folder.</summary>
    public string ScanFolderPath => IsDirectory ? Path : System.IO.Path.GetDirectoryName(Path) ?? Path;
}

/// <summary>
/// Which DOS paths the shell APIs (SHFileOperation, ShellExecute, ILCreateFromPath, SHObjectProperties) and a plain
/// Win32 path round trip handle exactly. NTFS stores names as written, but Win32 path parsing strips trailing dots and
/// spaces (<c>report.</c> → <c>report</c>, a different file), maps reserved device names (<c>nul</c>, <c>COM1</c>) to
/// devices, and the shell treats <c>*</c> and <c>?</c> as wildcards. Such a path would make Recycle, Open or Properties
/// act on another item, so those actions are refused for it.
/// </summary>
internal static class ShellPathRules
{
    /// <summary>The reason a path must not go to the shell, or null.</summary>
    public static S? Problem(string dosPath)
    {
        ArgumentNullException.ThrowIfNull(dosPath);
        if (PathNormalizer.IsTooLongForShell(dosPath)) return S.PathTooLong;
        return HasUnsafeComponent(dosPath) ? S.PathUnsafeName : null;
    }

    /// <summary>True when a component below the root is not handled exactly by Win32 / shell path parsing.</summary>
    public static bool HasUnsafeComponent(string dosPath)
    {
        ArgumentNullException.ThrowIfNull(dosPath);
        var rest = dosPath.AsSpan(RootLength(dosPath));
        while (!rest.IsEmpty)
        {
            int sep = rest.IndexOf('\\');
            var name = sep < 0 ? rest : rest[..sep];
            if (!name.IsEmpty && IsUnsafeName(name)) return true;
            rest = sep < 0 ? ReadOnlySpan<char>.Empty : rest[(sep + 1)..];
        }
        return false;
    }

    /// <summary>One file or folder name: a trailing dot or space, a reserved character, or a DOS device name.</summary>
    internal static bool IsUnsafeName(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty) return false;
        if (name[^1] is '.' or ' ') return true;
        foreach (char ch in name)
            if (ch < 0x20 || ch is '"' or '*' or '?' or '<' or '>' or '|' or '/' or ':') return true;
        return IsDeviceName(name);
    }

    /// <summary>
    /// CON, PRN, AUX, NUL, COM1–9, LPT1–9 (also with the superscript digits ¹²³), CONIN$ and CONOUT$, bare or with an
    /// extension (<c>nul.txt</c> is a device before Windows 11, so it is refused everywhere).
    /// </summary>
    internal static bool IsDeviceName(ReadOnlySpan<char> name)
    {
        int dot = name.IndexOf('.');
        var stem = (dot >= 0 ? name[..dot] : name).TrimEnd(' ');
        if (stem.Length == 3)
            return stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
                   stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase);
        if (stem.Length == 4 && (stem[..3].Equals("COM", StringComparison.OrdinalIgnoreCase) || stem[..3].Equals("LPT", StringComparison.OrdinalIgnoreCase)))
            return stem[3] is (>= '1' and <= '9') or '\u00B9' or '\u00B2' or '\u00B3';
        return stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) || stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Length of the root (<c>C:\</c>, <c>\\server\share\</c>, <c>\\?\Volume{…}\</c>), which is never checked.</summary>
    private static int RootLength(string p)
    {
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal) || p.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            int s = p.IndexOf('\\', 4);
            return s < 0 ? p.Length : s + 1;
        }
        if (p.Length >= 2 && p[1] == ':') return p.Length >= 3 && p[2] == '\\' ? 3 : 2;
        if (p.StartsWith(@"\\", StringComparison.Ordinal))
        {
            int server = p.IndexOf('\\', 2);
            if (server < 0) return p.Length;
            int share = p.IndexOf('\\', server + 1);
            return share < 0 ? p.Length : share + 1;
        }
        return 0;
    }
}

/// <summary>
/// Item actions shared by the tree, the treemap and Largest Files through one <see cref="ContextMenuStrip"/>:
/// Open, Show in Explorer, Copy path, Delete (to the Recycle Bin), Delete permanently, Properties, Scan this folder,
/// Zoom in treemap. Shell items are disabled for paths of 260+ characters and for names the shell would resolve to
/// another item (<see cref="ShellPathRules"/>); both delete items also for the scanned root and for a treemap
/// "N small items" tile.
/// </summary>
internal sealed class ShellActions : IDisposable
{
    /// <summary>Paths named in the delete confirmations; the rest are counted.</summary>
    internal const int ConfirmNames = 3;

    private readonly ScanController _scan;
    private readonly Func<(SizeUnit Unit, int Decimals)> _format;
    private readonly ContextMenuStrip _menu = new();
    private readonly ToolStripMenuItem _open = new(), _reveal = new(), _copy = new(), _recycle = new(), _delete = new(), _props = new(), _scanFolder = new(), _zoom = new();
    private List<ShellTarget> _targets = [];
    private bool _aggregate;
    private Control? _owner;

    public ShellActions(ScanController scan, Func<(SizeUnit Unit, int Decimals)> format)
    {
        _scan = scan;
        _format = format;
        _menu.Items.AddRange([_open, _reveal, _copy, new ToolStripSeparator(), _recycle, _delete, new ToolStripSeparator(), _props, new ToolStripSeparator(), _scanFolder, _zoom]);
        _open.Click += (_, _) => Open(_targets);
        _reveal.Click += (_, _) => Reveal(_targets);
        _copy.Click += (_, _) => CopyPaths(_targets);
        _recycle.Click += (_, _) => { if (!_aggregate) Recycle(_targets); };
        _delete.Click += (_, _) => { if (!_aggregate) DeletePermanently(_targets); };
        _props.Click += (_, _) => Properties(_targets);
        _scanFolder.Click += (_, _) =>
        {
            if (_targets.Count == 0) return;
            string folder = _targets[0].ScanFolderPath;
            if (!ShellPathRules.HasUnsafeComponent(PathNormalizer.StripExtendedPrefix(folder))) ScanFolderRequested?.Invoke(folder);
        };
        _zoom.Click += (_, _) => { if (_targets.Count > 0) ZoomRequested?.Invoke(_targets[0].Node); };
        ApplyStrings();
    }

    /// <summary>The menu items (tests).</summary>
    internal ToolStripMenuItem OpenItem => _open;
    internal ToolStripMenuItem RevealItem => _reveal;
    internal ToolStripMenuItem RecycleItem => _recycle;
    internal ToolStripMenuItem DeleteItem => _delete;
    internal ToolStripMenuItem PropertiesItem => _props;
    internal ToolStripMenuItem ScanFolderItem => _scanFolder;
    internal ToolStripMenuItem CopyItem => _copy;

    public ContextMenuStrip Menu => _menu;

    /// <summary>
    /// Tests: replaces the Yes/No confirmation of Delete and Delete permanently (gets the question, returns whether
    /// the user said Yes). Null in the app: a <see cref="MessageBox"/> with the warning icon and No as the default.
    /// </summary>
    internal Func<string, bool>? ConfirmOverride { get; set; }

    public event Action<string>? ScanFolderRequested;
    public event Action<uint>? ZoomRequested;
    /// <summary>Nodes were removed from the store after a recycle or a permanent delete (UI thread).</summary>
    public event Action? NodesRemoved;
    /// <summary>A message for the info bar (UI thread), built again when the UI language changes.</summary>
    public event Action<Func<string>>? Notice;

    public void ApplyStrings()
    {
        _open.Text = Loc.T(S.CmOpen);
        _reveal.Text = Loc.T(S.CmReveal);
        _copy.Text = Loc.T(S.CmCopyPath);
        _recycle.Text = Loc.T(S.CmRecycle);
        _delete.Text = Loc.T(S.CmDeletePermanent);
        _props.Text = Loc.T(S.CmProperties);
        _scanFolder.Text = Loc.T(S.CmScanFolder);
        _zoom.Text = Loc.T(S.CmZoom);
        _recycle.ShortcutKeyDisplayString = "Del";
        _delete.ShortcutKeyDisplayString = "Shift+Del";
        _recycle.ToolTipText = Loc.T(S.CmRecycleTip);
        _delete.ToolTipText = Loc.T(S.CmDeletePermanentTip);
        _copy.ShortcutKeyDisplayString = "Ctrl+C";
        _props.ShortcutKeyDisplayString = "Alt+Enter";
    }

    /// <summary>Resolves node paths under the read lock (UI thread, non-blocking). Empty if the lock is busy.</summary>
    public List<ShellTarget> Resolve(IReadOnlyList<uint> nodes)
    {
        var store = _scan.Store;
        var list = new List<ShellTarget>(nodes.Count);
        using var scope = ReadScope.TryEnter(store);
        if (!scope.Acquired || store == null) return list;
        foreach (uint n in nodes)
        {
            if (n == NodeStore.None || n >= store.ReadableNodeCount || !store.IsLive(n)) continue;
            list.Add(new ShellTarget(n, PathBuilder.GetFullPath(store, n), store.GetTotalSize(n), store.IsDir(n), store));
        }
        return list;
    }

    /// <param name="aggregate">The node stands for a treemap "N small items" tile (its container folder): it may be
    /// opened, revealed, copied, scanned or zoomed, but never deleted (recycled or permanently) as a whole.</param>
    public void Show(Control owner, Point screenLocation, IReadOnlyList<uint> nodes, bool aggregate = false)
    {
        if (!PrepareMenu(owner, nodes, aggregate)) return;
        _menu.Renderer = new Theming.ThemedToolStripRenderer(Theming.ThemeManager.Current);
        _menu.BackColor = Theming.ThemeManager.Current.Surface;
        _menu.ShowItemToolTips = true;
        _menu.Show(screenLocation);
    }

    /// <summary>Resolves the targets and enables the menu items for them; false when there is nothing to show.</summary>
    internal bool PrepareMenu(Control owner, IReadOnlyList<uint> nodes, bool aggregate)
    {
        _owner = owner;
        _targets = Resolve(nodes);
        _aggregate = aggregate;
        if (_targets.Count == 0) return false;
        S? problem = FirstProblem(_targets);
        bool shellOk = problem == null;
        bool single = _targets.Count == 1;
        bool hasRoot = _targets.Exists(IsScanRoot);
        _open.Enabled = shellOk && single;
        _reveal.Enabled = shellOk && single;
        // Delete permanently follows exactly the rules of Delete (Recycle Bin): same paths, same refusals.
        _recycle.Enabled = _delete.Enabled = shellOk && !hasRoot && !aggregate;
        _props.Enabled = shellOk && single;
        // "Scan this folder" goes through Win32 path normalization too (it would scan "x" for a folder named "x.").
        _scanFolder.Enabled = single && !ShellPathRules.HasUnsafeComponent(PathNormalizer.StripExtendedPrefix(_targets[0].ScanFolderPath));
        _zoom.Enabled = single;
        string tip = problem is S p ? Loc.T(p) : "";
        _open.ToolTipText = _reveal.ToolTipText = _props.ToolTipText = tip;
        _recycle.ToolTipText = problem is S rp ? Loc.T(rp) : aggregate ? Loc.T(S.RecycleAggregate) : hasRoot ? Loc.T(S.RecycleScanRoot) : Loc.T(S.CmRecycleTip);
        _delete.ToolTipText = problem is S dp ? Loc.T(dp) : aggregate ? Loc.T(S.DeleteAggregate) : hasRoot ? Loc.T(S.DeleteScanRoot) : Loc.T(S.CmDeletePermanentTip);
        return true;
    }

    /// <summary>
    /// Keyboard entry points (Ctrl+C / Del / Shift+Del / Alt+Enter in the tree, the treemap and Largest Files):
    /// <c>Keys.C</c>, <c>Keys.Delete</c> (Recycle Bin), <c>Keys.Shift | Keys.Delete</c> (permanent), <c>Keys.Enter</c>.
    /// </summary>
    /// <param name="aggregate">See <see cref="Show"/>: Del and Shift+Del are refused for a "N small items" selection.</param>
    public void Invoke(Control owner, IReadOnlyList<uint> nodes, Keys key, bool aggregate = false)
    {
        _owner = owner;
        var targets = Resolve(nodes);
        if (targets.Count == 0) return;
        switch (key)
        {
            case Keys.C: CopyPaths(targets); break;
            case Keys.Delete:
                if (aggregate) Notice?.Invoke(() => Loc.T(S.RecycleAggregate));
                else Recycle(targets);
                break;
            case Keys.Shift | Keys.Delete:
                if (aggregate) Notice?.Invoke(() => Loc.T(S.DeleteAggregate));
                else DeletePermanently(targets);
                break;
            case Keys.Enter: Properties(targets); break;
        }
    }

    private nint OwnerHandle => _owner is { IsHandleCreated: true } o ? o.FindForm()?.Handle ?? o.Handle : 0;

    private static bool IsScanRoot(ShellTarget t) => t.Node == NodeStore.RootNode || (t.Store != null && t.Node == t.Store.ScanRoot);

    private static S? FirstProblem(IReadOnlyList<ShellTarget> targets)
    {
        foreach (var t in targets)
            if (t.ShellProblem is S p) return p;
        return null;
    }

    /// <summary>A path the shell would not handle exactly is never handed to it (it would act on another item).</summary>
    private bool RejectUnsafe(ShellTarget t)
    {
        if (t.ShellProblem is not S p) return false;
        Notice?.Invoke(() => Loc.T(p));
        return true;
    }

    public void Open(IReadOnlyList<ShellTarget> targets)
    {
        if (targets.Count == 0 || RejectUnsafe(targets[0])) return;
        _ = Shell32.ShellExecute(OwnerHandle, "open", targets[0].ShellPath, null, null, User32.SW_SHOWNORMAL);
    }

    public unsafe void Reveal(IReadOnlyList<ShellTarget> targets)
    {
        if (targets.Count == 0 || RejectUnsafe(targets[0])) return;
        nint pidl = Shell32.ILCreateFromPath(targets[0].ShellPath);
        if (pidl == 0) return;
        try { _ = Shell32.SHOpenFolderAndSelectItems(pidl, 0, null, 0); }
        finally { Shell32.ILFree(pidl); }
    }

    public static void CopyPaths(IReadOnlyList<ShellTarget> targets)
    {
        if (targets.Count == 0) return;
        string text = string.Join(Environment.NewLine, targets.Select(t => t.ShellPath));
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.ExternalException) { }
    }

    public void Properties(IReadOnlyList<ShellTarget> targets)
    {
        if (targets.Count == 0 || RejectUnsafe(targets[0])) return;
        _ = Shell32.SHObjectProperties(OwnerHandle, Shell32.SHOP_FILEPATH, targets[0].ShellPath, null);
    }

    /// <summary>
    /// The delete confirmation: count and total size, then the first <see cref="ConfirmNames"/> paths (one per line)
    /// and how many more there are, so the user sees exactly what goes. <paramref name="permanent"/>: the permanent
    /// delete question, which ends with the warning that it cannot be undone.
    /// </summary>
    internal static string ConfirmText(IReadOnlyList<ShellTarget> targets, string totalSize, bool permanent = false)
    {
        var lines = new List<string>(ConfirmNames + 1);
        for (int i = 0; i < targets.Count && i < ConfirmNames; i++) lines.Add(targets[i].ShellPath);
        if (targets.Count > ConfirmNames) lines.Add(Loc.F(S.RecycleMore, targets.Count - ConfirmNames));
        string names = string.Join("\n", lines);
        return permanent
            ? Loc.Plural(targets.Count, S.DeleteConfirm, S.DeleteConfirmOne, targets.Count, totalSize, names)
            : Loc.Plural(targets.Count, S.RecycleConfirm, S.RecycleConfirmOne, targets.Count, totalSize, names);
    }

    /// <summary>
    /// Own confirmation ("N items (X) to the Recycle Bin?" with their paths), then SHFileOperationW(FO_DELETE,
    /// FOF_ALLOWUNDO | FOF_WANTNUKEWARNING | FOF_NOCONFIRMATION). Afterwards every target that is gone from disk is
    /// removed from the store (write lock + version bump, off the UI thread) unless a live watcher will report the
    /// deletion or a scan is still writing the store.
    /// </summary>
    public void Recycle(IReadOnlyList<ShellTarget> targets) => Delete(targets, permanent: false);

    /// <summary>
    /// Like <see cref="Recycle"/> (same refusals, same nested-item handling, same store update), but without the
    /// Recycle Bin: own confirmation that says it cannot be undone, then SHFileOperationW(FO_DELETE,
    /// FOF_NOCONFIRMATION) without FOF_ALLOWUNDO. FOF_NOERRORUI stays off, so the shell reports per-item errors
    /// (access denied, file in use) itself. SHFileOperation rather than IFileOperation: it is the call Recycle already
    /// makes, so both deletes share one code path, the same path rules (<see cref="ShellPathRules"/>), the same
    /// progress and error UI and the same result handling; IFileOperation would add COM interop for no difference
    /// in behaviour here.
    /// </summary>
    public void DeletePermanently(IReadOnlyList<ShellTarget> targets) => Delete(targets, permanent: true);

    private unsafe void Delete(IReadOnlyList<ShellTarget> targets, bool permanent)
    {
        if (targets.Count == 0) return;
        if (targets.Any(IsScanRoot)) { Notice?.Invoke(() => Loc.T(permanent ? S.DeleteScanRoot : S.RecycleScanRoot)); return; }
        // Checked before the confirmation: SHFileOperation would delete "Backup" for a selected "Backup " (and the
        // node of the selected item would then be dropped from the tree although it still exists).
        if (FirstProblem(targets) is S problem) { Notice?.Invoke(() => Loc.T(problem)); return; }
        // A multi-selection may contain a folder and items inside it: deleting the folder already covers them, and
        // passing both would make SHFileOperation fail on the vanished children (and count their size twice).
        targets = RemoveNested(targets);
        long total = 0;
        foreach (var t in targets) total += t.Size;
        var (unit, decimals) = _format();
        string question = ConfirmText(targets, SizeFormatter.Format(total, unit, decimals, Loc.Culture), permanent);
        if (!Confirm(question)) return;

        string from = string.Join('\0', targets.Select(t => t.ShellPath)) + "\0\0";
        ushort flags = permanent
            ? Shell32.FOF_NOCONFIRMATION
            : (ushort)(Shell32.FOF_ALLOWUNDO | Shell32.FOF_WANTNUKEWARNING | Shell32.FOF_NOCONFIRMATION);
        int result;
        fixed (char* pFrom = from)
        {
            var op = new SHFILEOPSTRUCTW
            {
                hwnd = OwnerHandle,
                wFunc = Shell32.FO_DELETE,
                pFrom = pFrom,
                fFlags = flags,
            };
            result = Shell32.SHFileOperation(&op);
        }
        if (result != 0)
        {
            string code = "0x" + result.ToString("X", System.Globalization.CultureInfo.InvariantCulture);
            Notice?.Invoke(() => Loc.F(permanent ? S.DeleteFailed : S.RecycleFailed, code));
        }
        // Even a failed or partly aborted operation (fAnyOperationsAborted, e.g. "No" on the permanent-delete warning
        // for one item, or Cancel in the progress dialog) may already have deleted some items. RemoveFromStore drops
        // exactly the targets that no longer exist on disk, so the tree never keeps ghosts of deleted items.
        RemoveFromStore(targets, permanent ? S.DeleteDuringScan : S.RecycleDuringScan);
    }

    /// <summary>The Yes/No question before a delete: warning icon, No as the default button.</summary>
    private bool Confirm(string question)
    {
        if (ConfirmOverride is { } hook) return hook(question);
        var owner = _owner?.FindForm();
        return MessageBox.Show(owner, question, Loc.T(S.AppName), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }

    /// <summary>Drops duplicate targets and targets that lie inside another target folder (case-insensitive).</summary>
    internal static IReadOnlyList<ShellTarget> RemoveNested(IReadOnlyList<ShellTarget> targets)
    {
        if (targets.Count < 2) return targets;
        var result = new List<ShellTarget>(targets.Count);
        foreach (var t in targets)
        {
            bool nested = false;
            foreach (var other in targets)
            {
                if (!other.IsDirectory || other.Node == t.Node) continue;
                string prefix = other.ShellPath.EndsWith('\\') ? other.ShellPath : other.ShellPath + "\\";
                if (t.ShellPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { nested = true; break; }
            }
            if (!nested && !result.Exists(r => r.Node == t.Node)) result.Add(t);
        }
        return result;
    }

    /// <summary>
    /// Whether the item still exists under its exact name: the extended-length form skips Win32 normalization, which
    /// would test "report" for "report." (and answer for a different file).
    /// </summary>
    internal static bool ExistsExactly(ShellTarget t)
    {
        string exact = PathNormalizer.ToExtended(t.ShellPath);
        return File.Exists(exact) || Directory.Exists(exact);
    }

    /// <param name="duringScan">The notice when a scan is still writing the store (recycled or deleted wording).</param>
    internal void RemoveFromStore(IReadOnlyList<ShellTarget> targets, S duringScan = S.RecycleDuringScan)
    {
        if (_scan.LiveWatcherActive) return; // the watcher reports the deletion
        var nodes = targets.Where(t => !ExistsExactly(t)).Select(t => t.Node).ToArray();
        if (nodes.Length == 0) return;
        var lease = _scan.Current;
        if (lease == null) return;
        // Node ids belong to the store the targets were resolved from. A forwarded command line can start (and
        // finish) another scan while the confirmation or the shell's progress dialog is open; never apply these ids
        // to a different store.
        if (targets.Any(t => !ReferenceEquals(t.Store, lease.Store))) return;
        if (_scan.IsScanning)
        {
            // Scan writers may still publish below these nodes; mutating now would corrupt totals.
            Notice?.Invoke(() => Loc.T(duringScan));
            return;
        }
        if (!lease.TryAddRef()) return;
        var ui = SynchronizationContext.Current;
        Task.Run(() =>
        {
            try
            {
                var store = lease.Store;
                store.Lock.EnterWriteLock();
                try
                {
                    foreach (uint n in nodes)
                        if (n < store.ReadableNodeCount && store.IsLive(n)) StoreMutator.Remove(store, n);
                    store.BumpVersion();
                }
                finally
                {
                    store.Lock.ExitWriteLock();
                }
            }
            finally
            {
                lease.Release();
            }
            ui?.Post(_ => NodesRemoved?.Invoke(), null);
        });
    }

    public void Dispose() => _menu.Dispose();
}
