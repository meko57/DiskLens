using DiskLens.App.Controls.Treemap;
using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.App.Startup;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Mft;
using DiskLens.Live;

namespace DiskLens.App;

/// <summary>Integration wiring: treemap, engine notices, re-root, live updates and device removal.</summary>
internal sealed partial class MainForm
{
    private double _tmFirstFrameAtMs = -1, _tmCompleteFrameAtMs = -1, _tmMaxComposeMs = -1;

    /// <summary>Live updates for new scans: the setting, unless <c>--no-live</c>.</summary>
    private bool LiveEnabled => _settings.LiveUpdates && !_cl.NoLive;

    private void WireIntegration()
    {
        // Treemap ↔ shared context menu (an "N small items" tile stands for its container: never recycled as a whole)
        // and its shortcut keys, File Types swatches, diagnostics.
        _treemap.ContextMenuRequested += (pt, node, kind) => _shell.Show(_treemap, pt, [node], aggregate: kind == TreemapHitKind.SmallItems);
        _treemap.ShellKeyRequested += (key, node, aggregate) => _shell.Invoke(_treemap, [node], key, aggregate);
        _treemap.RenderFailed += OnTreemapRenderFailed;
        _treemap.FreeBytesOf = _scan.FreeBytesOf;
        _scan.FreeSpaceChanged += () =>
        {
            UpdateStatus();
            _treemap.OnFreeSpaceChanged();
        };
        _treemap.ColorsChanged += _extView.InvalidateSwatches;
        _extView.SwatchColor = ext => _treemap.GetSwatchColor(ext);
        _treemap.FrameShown += () =>
        {
            if (!TraceTiming.Enabled) return;
            if (_tmFirstFrameAtMs < 0) _tmFirstFrameAtMs = TraceTiming.NowMs;
            if (_tmCompleteFrameAtMs < 0 && _treemap.CurrentFrameTag is { Complete: true }) _tmCompleteFrameAtMs = TraceTiming.NowMs;
            _tmMaxComposeMs = Math.Max(_tmMaxComposeMs, _treemap.LastComposeMs);
        };
        _infoBar.LayoutRequested += PositionInfoBar;
        _infoBar.VisibleChanged += (_, _) => { if (_infoBar.Visible) PositionInfoBar(); };

        _scan.EngineChosen += c => { double t0 = TraceTiming.NowMs; OnEngineChosen(c); TraceTiming.Span("engineChosen", t0); };
        _scan.LiveStateChanged += () => { double t0 = TraceTiming.NowMs; OnLiveStateChanged(); TraceTiming.Span("liveState", t0); };
        _scan.LiveBatchApplied += OnLiveBatch;

        _devices.QueryRemove += volume =>
        {
            _scan.OnDeviceQueryRemove(volume);
            _infoBar.ShowNotice("device", () => Loc.T(S.LiveDeviceRemoval), warning: true);
            UpdateStatus();
            UpdateToolbarState();
        };
        _devices.QueryRemoveFailed += volume =>
        {
            _scan.OnDeviceQueryRemoveFailed(volume);
            _infoBar.HideIf("device");
            UpdateStatus();
        };
        _devices.RemoveComplete += volume =>
        {
            _scan.OnDeviceRemoveComplete(volume);
            UpdateStatus();
        };
    }

    /// <summary>The engines were chosen: a forced MFT request that cannot run says why (and offers the elevated restart).</summary>
    private void OnEngineChosen(EngineChoice choice)
    {
        // The scan really started (its folder exists and its volume answered): only now is it a recent path, so a
        // deleted folder or an ejected drive clicked in "Recent" does not jump back to the top of the list.
        if (_scan.CurrentPath is { } started)
        {
            _settings.AddRecentPath(started);
            _start.SetRecent(_settings.RecentPaths);
        }
        // The status bar follows on the store attach / next progress tick (keeps this message short).
        TrackDevices();
        if (!choice.MftRequestedButUnavailable) return;
        string? reasonKey = choice.MftReason;
        string MftText()
        {
            string reason = EngineNotices.Reason(reasonKey);
            return string.IsNullOrEmpty(reason) ? Loc.T(S.InfoMftUnavailable) : Loc.F(S.InfoMftUnavailableReason, reason);
        }
        string? path = _scan.CurrentPath;
        if (string.Equals(choice.MftReason, MftScanEngine.Reasons.NotElevated, StringComparison.Ordinal))
            _infoBar.ShowNotice("mft", MftText, warning: true, (() => Loc.T(S.InfoRestartAdmin), () => RestartElevated(path)));
        else
            _infoBar.ShowNotice("mft", MftText, warning: true);
    }

    /// <summary>Treemap failures already reported (one notice and crash report per store and root).</summary>
    private (NodeStore? Store, uint Root) _renderFailureShown = (null, NodeStore.None);

    /// <summary>Render faults that reached the UI (tests).</summary>
    internal int RenderFailures { get; private set; }

    /// <summary>
    /// A treemap render job threw on the render thread (a layout or raster bug for this tree): the previous frame stays.
    /// The failure is recorded like a crash (<see cref="CrashHandler.Write"/>) and the user is told once per store and
    /// root; every retry for the same view would fail the same way.
    /// </summary>
    private void OnTreemapRenderFailed(Exception ex)
    {
        RenderFailures++;
        var key = (_treemap.Store, _treemap.Root);
        if (ReferenceEquals(key.Store, _renderFailureShown.Store) && key.Root == _renderFailureShown.Root) return;
        _renderFailureShown = key;
        CrashHandler.Write(ex, "treemap render");
        string message = ex.Message;
        _infoBar.ShowNotice("render", () => Loc.F(S.InfoRenderFailed, message), warning: true);
    }

    /// <summary>Every <see cref="LiveFallbackReason"/> is localized (<see cref="LiveNotices"/>); null when there is none.</summary>
    private string? LiveFallbackText() => LiveNotices.Text(_scan.LiveFallback, _scan.LiveNotice);

    private void OnLiveStateChanged()
    {
        UpdateStatus();
        if (_scan.Live == LiveMode.Stale)
            _infoBar.ShowNotice("stale", () => Loc.T(S.InfoStale), warning: true, (() => Loc.T(S.InfoRescan), RefreshScan));
        else _infoBar.HideIf("stale");
        if (_scan.LiveFallback == LiveFallbackReason.AttachFailed && _infoBar.CurrentKey is null or "live")
            _infoBar.ShowNotice("live", () => LiveFallbackText() ?? "", warning: true);
    }

    /// <summary>
    /// A live batch was applied (plan §3 "Uygulama"): tree rows are rebuilt keeping selection and anchor by NodeId (a
    /// deleted selection moves to its nearest live ancestor), the stats views recompute after their debounce, and the
    /// treemap relayouts only when the change is visible (at most once per second).
    /// </summary>
    private void OnLiveBatch(long version, IReadOnlyCollection<uint> affectedDirIds)
    {
        var store = _scan.Store;
        if (store == null || _closing) return;
        _lastStoreVersion = store.Version; // the progress tick must not handle the same change again
        _tree.RefreshRows(resort: false);
        _selection.Repair();
        _extView.MarkDirty();
        _topView.MarkDirty();
        _treemap.OnLiveBatch(version, affectedDirIds);
        UpdateBreadcrumb();
        UpdateStatus();
    }

    /// <summary>Registers device-removal notifications for the volumes the app holds handles on.</summary>
    private void TrackDevices()
    {
        if (!IsHandleCreated) return;
        _devices.Track([_scan.Session?.Volume, _scan.Store?.Volume]);
    }

    // ---- re-root (plan §2a.6 / §2c) --------------------------------------------------------------

    /// <summary>
    /// When the shown store is a complete (or live) MFT store of the same volume and <paramref name="normalized"/>
    /// resolves to a directory in it (directly, or junction/SUBST-resolved), the UI root moves there instantly instead
    /// of rescanning. Never for network paths (the volume query could block the UI thread).
    /// </summary>
    private bool TryReRoot(string normalized)
    {
        var lease = _scan.Current;
        var store = lease?.Store;
        var request = BuildRequest(normalized);
        if (lease == null || store == null || !EngineSelector.IsReRootCandidate(store, _scan.IsScanning, request.Engine)) return false;
        // Options changed since the store was built (hard links, NTFS metadata, index space, language): scan anew.
        if (!EngineSelector.SameBuild(lease.BuildOptions, lease.BuildLanguage, request.Options, Loc.Language)) return false;
        if (normalized.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        string final = normalized;
        VolumeInfo volume;
        try
        {
            if (!Directory.Exists(normalized)) return false;
            if (!normalized.StartsWith(store.RootPath, StringComparison.OrdinalIgnoreCase)) final = PathNormalizer.ResolveFinalPath(normalized);
            volume = VolumeInspector.Inspect(final);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
        uint node;
        using (var scope = ReadScope.TryEnter(store))
        {
            if (!scope.Acquired) return false;
            // SUBST / other-letter targets were resolved above (their volume is the final path's); junctions inside the
            // store's volume resolve lazily (only when the path itself lands on a junction node).
            string resolved = final;
            Func<string, string> resolve = ReferenceEquals(resolved, normalized) ? PathNormalizer.ResolveFinalPath : _ => resolved;
            if (!EngineSelector.TryResolveReRoot(store, _scan.IsScanning, request.Engine, normalized, volume, resolve, out node))
                return false;
        }
        ApplyReRoot(normalized, request, node);
        return true;
    }

    private void ApplyReRoot(string path, ScanRequest request, uint node)
    {
        var lease = _scan.Current!;
        var store = lease.Store;
        _scan.ReRoot(path, request, node);
        _infoBar.HideIf("start");
        _tree.SetStore(lease); // re-reads ScanRoot
        _selection.Reset(new StoreTopology(store)); // treemap root, stats scope, history
        _settings.AddRecentPath(path);
        _start.SetRecent(_settings.RecentPaths);
        ShowWorkspace(true);
        Text = path + " — " + Loc.T(S.AppName);
        UpdateBreadcrumb();
        UpdateNavButtons();
        UpdateToolbarState();
        UpdateStatus();
    }

    // ---- options ---------------------------------------------------------------------------------

    /// <summary>Applies the treemap and live options after the Options dialog.</summary>
    private void ApplyIntegrationSettings(bool liveWas)
    {
        _treemap.ApplySettings(TreemapViewSettings.From(_settings));
        if (liveWas == _settings.LiveUpdates || _cl.NoLive) return;
        if (_settings.LiveUpdates) _scan.StartLiveForCurrent();
        else _scan.StopLive();
        UpdateStatus();
    }
}
