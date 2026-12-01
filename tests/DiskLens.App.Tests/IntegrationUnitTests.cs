using DiskLens.App.Controls.Treemap;
using DiskLens.App.Services;
using DiskLens.App.Settings;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;
using DiskLens.Engines.Dir;
using DiskLens.Engines.Mft;
using DiskLens.Live;
using DiskLens.Treemap;

namespace DiskLens.App.Tests;

/// <summary>NodeStoreTreemapSource, engine selection, re-root and live/engine localization (pure, no UI).</summary>
public class IntegrationUnitTests
{
    // ---- NodeStoreTreemapSource ------------------------------------------------------------------

    [Fact]
    public void Treemap_source_weights_follow_the_mode()
    {
        using var t = new FixtureTree();
        var s = t.Store;
        var size = new NodeStoreTreemapSource(s, TreemapWeight.Size);
        var alloc = new NodeStoreTreemapSource(s, TreemapWeight.Allocated);
        var count = new NodeStoreTreemapSource(s, TreemapWeight.FileCount);

        Assert.Equal(8100, size.Weight(t.Big));
        Assert.Equal(8192 + 4096 + 4096, alloc.Weight(t.Big));
        Assert.Equal(3, count.Weight(t.Big));
        Assert.Equal(5000, size.Weight(t.A));
        Assert.Equal(8192, alloc.Weight(t.A));
        Assert.Equal(1, count.Weight(t.A));
        Assert.Equal(0, size.Weight(t.Empty));
        Assert.Equal(8860, size.Weight(NodeStore.RootNode));
        Assert.Equal(6, count.Weight(NodeStore.RootNode));

        Assert.True(size.IsContainer(t.Big));
        Assert.False(size.IsContainer(t.A));
        Assert.Equal(s.ExtId[t.A], size.ColorKey(t.A));
        Assert.Equal("bin", s.Extensions.GetName(size.ColorKey(t.A)));
        // Children come straight from the store's child blocks.
        Assert.Equal(s.GetChildrenOfNode(t.Big).ToArray(), size.GetChildren(t.Big).ToArray());
        Assert.Equal(3, size.ChildCount(t.Big));
        Assert.Equal(0, size.ChildCount(t.A));

        Assert.Equal(TreemapWeight.Size, NodeStoreTreemapSource.WeightFor(ViewMode.Size));
        Assert.Equal(TreemapWeight.Size, NodeStoreTreemapSource.WeightFor(ViewMode.Percent));
        Assert.Equal(TreemapWeight.Allocated, NodeStoreTreemapSource.WeightFor(ViewMode.Allocated));
        Assert.Equal(TreemapWeight.FileCount, NodeStoreTreemapSource.WeightFor(ViewMode.FileCount));
    }

    [Fact]
    public void Treemap_source_sorted_hint_only_for_size_on_a_complete_store()
    {
        using (var t = new FixtureTree(finalize: true))
        {
            Assert.Equal(StorePhase.Complete, t.Store.Phase);
            Assert.True(new NodeStoreTreemapSource(t.Store, TreemapWeight.Size).IsSortedDescending);
            Assert.False(new NodeStoreTreemapSource(t.Store, TreemapWeight.Allocated).IsSortedDescending);
            Assert.False(new NodeStoreTreemapSource(t.Store, TreemapWeight.FileCount).IsSortedDescending);
            t.Store.Phase = StorePhase.Stale; // live batches may append out of order
            Assert.False(new NodeStoreTreemapSource(t.Store, TreemapWeight.Size).IsSortedDescending);
        }
        using (var t = new FixtureTree(finalize: false))
        {
            Assert.Equal(StorePhase.Scanning, t.Store.Phase);
            Assert.False(new NodeStoreTreemapSource(t.Store, TreemapWeight.Size).IsSortedDescending);
        }
    }

    [Fact]
    public void Treemap_source_gives_deleted_and_secondary_nodes_weight_zero()
    {
        using var t = new FixtureTree();
        var s = t.Store;
        var src = new NodeStoreTreemapSource(s, TreemapWeight.Size);
        var cnt = new NodeStoreTreemapSource(s, TreemapWeight.FileCount);

        // A hard-link secondary is counted at its primary only.
        s.SetFlags(t.R2, NodeFlags.HardLinkSecondary);
        Assert.Equal(0, src.Weight(t.R2));
        Assert.Equal(0, cnt.Weight(t.R2));
        Assert.Equal(0, new NodeStoreTreemapSource(s, TreemapWeight.Allocated).Weight(t.R2));

        // A tombstoned folder (still referenced by an old layout) weighs nothing, its old children neither.
        uint[] bigChildren = s.GetChildrenOfNode(t.Big).ToArray();
        s.Lock.EnterWriteLock();
        try { StoreMutator.Remove(s, t.Big); s.BumpVersion(); }
        finally { s.Lock.ExitWriteLock(); }
        Assert.Equal(0, src.Weight(t.Big));
        foreach (uint c in bigChildren) Assert.Equal(0, src.Weight(c));
        Assert.Equal(10 + 700 + 50, src.Weight(NodeStore.RootNode)); // totals already exclude the removed subtree
        Assert.DoesNotContain(t.Big, src.GetChildren(NodeStore.RootNode).ToArray());

        // An unpublished node (no Valid flag yet) weighs nothing.
        uint fresh = s.ReserveNodes(1);
        Assert.Equal(0, src.Weight(fresh));
    }

    [Fact]
    public void Treemap_layout_of_the_store_source_has_every_live_tile()
    {
        using var t = new FixtureTree();
        var src = new NodeStoreTreemapSource(t.Store, TreemapWeight.Size);
        using var layout = new TreemapLayoutBuilder().Build(ref src, NodeStore.RootNode, 400, 300, new TreemapOptions { MinTilePx = 1 }, CancellationToken.None);
        Assert.Equal(8860, layout.TotalWeight);
        // small\ (10 bytes) is too small to nest: it is a folder leaf, so d.txt inside it has no tile of its own.
        foreach (uint n in new[] { t.Big, t.Small, t.A, t.B, t.C, t.R1, t.R2, t.Sub })
            Assert.True(layout.TryGetRect(n, out _), "missing tile for node " + n);
        Assert.True(layout.TryGetRect(t.Small, out int si) && (layout[si].Flags & TmRectFlags.CollapsedContainer) != 0);
        Assert.False(layout.TryGetRect(t.D, out _));
        Assert.False(layout.TryGetRect(t.Empty, out _)); // weight 0
    }

    [Fact]
    public void Extension_categories_cover_the_plan_groups()
    {
        Assert.Equal(ColorCategory.Video, ExtensionCategories.Of("mkv"));
        Assert.Equal(ColorCategory.Audio, ExtensionCategories.Of("flac"));
        Assert.Equal(ColorCategory.Image, ExtensionCategories.Of("jpg"));
        Assert.Equal(ColorCategory.Archive, ExtensionCategories.Of("zip"));
        Assert.Equal(ColorCategory.Executable, ExtensionCategories.Of("dll"));
        Assert.Equal(ColorCategory.Document, ExtensionCategories.Of("pdf"));
        Assert.Equal(ColorCategory.Code, ExtensionCategories.Of("cs"));
        Assert.Equal(ColorCategory.Code, ExtensionCategories.Of("ts"));
        Assert.Equal(ColorCategory.DiskImage, ExtensionCategories.Of("vhdx"));
        Assert.Equal(ColorCategory.DiskImage, ExtensionCategories.Of("sqlite"));
        Assert.Equal(ColorCategory.Other, ExtensionCategories.Of(""));
        Assert.Equal(ColorCategory.Other, ExtensionCategories.Of("zzz"));

        using var t = new FixtureTree();
        var resolve = ExtensionCategories.ResolverFor(t.Store);
        Assert.Equal(ColorCategory.Image, resolve(t.Store.ExtId[t.C])); // c.jpg
        Assert.Equal(ColorCategory.Document, resolve(t.Store.ExtId[t.B])); // b.txt
    }

    [Fact]
    public void Legend_lists_top_keys_then_categories_with_sizes()
    {
        using var t = new FixtureTree();
        var s = t.Store;
        var stats = Core.Stats.ExtensionStats.Compute(s, NodeStore.RootNode);
        var weights = TreemapControl.ToKeyWeights(stats, TreemapWeight.Size);
        var map = ColorMap.Create(weights, ExtensionCategories.ResolverFor(s));
        var items = TreemapLegend.Build(map, weights, s.Extensions);
        // Every extension of the fixture is in the top 12, largest first; no category entry is needed.
        Assert.Equal(new[] { "bin", "jpg", "dat", "txt" }, items.Select(i => i.Extension).ToArray());
        Assert.Equal(5000, items[0].Weight);
        Assert.Equal(750, items[2].Weight);
        Assert.Equal(map.GetKeyColor(s.ExtId[t.A]), items[0].Color);
        Assert.Equal(map.TopKeys.ToArray(), TreemapControl.TopKeysOf(weights));
    }

    // ---- engine selection ------------------------------------------------------------------------

    private static VolumeInfo Vol(string fs = "NTFS", VolumeDriveType type = VolumeDriveType.Fixed, string root = @"C:\", string? guid = @"\\?\Volume{11111111-2222-3333-4444-555555555555}\") =>
        new() { RootPath = root, FileSystem = fs, DriveType = type, VolumeGuidPath = guid, SerialNumber = 0x1234 };

    [Theory]
    // elevated, local NTFS: root and depth 1 → MFT; deeper → Dir
    [InlineData(true, "NTFS", VolumeDriveType.Fixed, @"C:\", ScanEngineKind.Auto, new[] { ScanEngineKind.Mft, ScanEngineKind.Dir, ScanEngineKind.Reference }, false)]
    [InlineData(true, "NTFS", VolumeDriveType.Fixed, @"C:\Users", ScanEngineKind.Auto, new[] { ScanEngineKind.Mft, ScanEngineKind.Dir, ScanEngineKind.Reference }, false)]
    [InlineData(true, "NTFS", VolumeDriveType.Fixed, @"C:\Users\", ScanEngineKind.Auto, new[] { ScanEngineKind.Mft, ScanEngineKind.Dir, ScanEngineKind.Reference }, false)]
    [InlineData(true, "NTFS", VolumeDriveType.Removable, @"C:\Data", ScanEngineKind.Auto, new[] { ScanEngineKind.Mft, ScanEngineKind.Dir, ScanEngineKind.Reference }, false)]
    [InlineData(true, "NTFS", VolumeDriveType.Fixed, @"C:\Users\me", ScanEngineKind.Auto, new[] { ScanEngineKind.Dir, ScanEngineKind.Reference }, false)]
    [InlineData(true, "NTFS", VolumeDriveType.Fixed, @"C:\Users\me\Documents", ScanEngineKind.Auto, new[] { ScanEngineKind.Dir, ScanEngineKind.Reference }, false)]
    // not NTFS / not local → Dir, whatever the depth
    [InlineData(true, "ReFS", VolumeDriveType.Fixed, @"C:\", ScanEngineKind.Auto, new[] { ScanEngineKind.Dir, ScanEngineKind.Reference }, false)]
    [InlineData(true, "exFAT", VolumeDriveType.Removable, @"C:\", ScanEngineKind.Auto, new[] { ScanEngineKind.Dir, ScanEngineKind.Reference }, false)]
    [InlineData(true, "NTFS", VolumeDriveType.Remote, @"C:\", ScanEngineKind.Auto, new[] { ScanEngineKind.Dir, ScanEngineKind.Reference }, false)]
    // not elevated → Dir
    [InlineData(false, "NTFS", VolumeDriveType.Fixed, @"C:\", ScanEngineKind.Auto, new[] { ScanEngineKind.Dir, ScanEngineKind.Reference }, false)]
    [InlineData(false, "NTFS", VolumeDriveType.Fixed, @"C:\Users", ScanEngineKind.Auto, new[] { ScanEngineKind.Dir, ScanEngineKind.Reference }, false)]
    [InlineData(false, "ReFS", VolumeDriveType.Fixed, @"C:\", ScanEngineKind.Auto, new[] { ScanEngineKind.Dir, ScanEngineKind.Reference }, false)]
    // forced MFT: first when possible (any depth), else Dir + "requested but unavailable"
    [InlineData(true, "NTFS", VolumeDriveType.Fixed, @"C:\Users\me\deep", ScanEngineKind.Mft, new[] { ScanEngineKind.Mft, ScanEngineKind.Dir, ScanEngineKind.Reference }, false)]
    [InlineData(false, "NTFS", VolumeDriveType.Fixed, @"C:\", ScanEngineKind.Mft, new[] { ScanEngineKind.Dir, ScanEngineKind.Reference }, true)]
    [InlineData(true, "ReFS", VolumeDriveType.Fixed, @"C:\", ScanEngineKind.Mft, new[] { ScanEngineKind.Dir, ScanEngineKind.Reference }, true)]
    [InlineData(true, "NTFS", VolumeDriveType.Remote, @"C:\", ScanEngineKind.Mft, new[] { ScanEngineKind.Dir, ScanEngineKind.Reference }, true)]
    // forced Dir: Dir (+ Reference fallback) even where MFT would run
    [InlineData(true, "NTFS", VolumeDriveType.Fixed, @"C:\", ScanEngineKind.Dir, new[] { ScanEngineKind.Dir, ScanEngineKind.Reference }, false)]
    [InlineData(false, "NTFS", VolumeDriveType.Fixed, @"C:\", ScanEngineKind.Dir, new[] { ScanEngineKind.Dir, ScanEngineKind.Reference }, false)]
    [InlineData(true, "NTFS", VolumeDriveType.Fixed, @"C:\", ScanEngineKind.Reference, new[] { ScanEngineKind.Reference }, false)]
    public void Engine_selector_decisions(bool elevated, string fs, VolumeDriveType type, string target, ScanEngineKind requested,
        ScanEngineKind[] expected, bool mftUnavailable)
    {
        var choice = EngineSelector.Choose(requested, elevated, Vol(fs, type), target);
        Assert.Equal(expected, choice.Engines);
        Assert.Equal(expected[0], choice.Primary);
        Assert.Equal(mftUnavailable, choice.MftRequestedButUnavailable);
        if (mftUnavailable) Assert.NotNull(choice.MftReason);
    }

    [Fact]
    public void Engine_selector_reasons_follow_the_mft_engine_order()
    {
        Assert.Equal(MftScanEngine.Reasons.NotElevated, EngineSelector.MftUnavailableReason(false, Vol("ReFS", VolumeDriveType.Remote)));
        Assert.Equal(MftScanEngine.Reasons.NotNtfs, EngineSelector.MftUnavailableReason(true, Vol("ReFS", VolumeDriveType.Remote)));
        Assert.Equal(MftScanEngine.Reasons.NotLocal, EngineSelector.MftUnavailableReason(true, Vol("NTFS", VolumeDriveType.Remote)));
        Assert.Equal(MftScanEngine.Reasons.NoDevicePath, EngineSelector.MftUnavailableReason(true, Vol(root: @"C:\Mount\Data\", guid: null)));
        Assert.Null(EngineSelector.MftUnavailableReason(true, Vol()));
        // The real engine agrees with the pure rule for this (unelevated) process.
        var real = new MftScanEngine();
        bool can = real.CanScan(new ScanRequest { RootPath = @"C:\" }, Vol(), out string? reason);
        Assert.Equal(EngineSelector.MftUnavailableReason(Privileges.IsElevated, Vol()) == null, can);
        if (!can) Assert.Equal(EngineSelector.MftUnavailableReason(Privileges.IsElevated, Vol()), reason);
    }

    [Fact]
    public void Engine_catalog_builds_the_chosen_engine_instances()
    {
        var mft = EngineCatalog.CreateEngines(new EngineChoice([ScanEngineKind.Mft, ScanEngineKind.Dir, ScanEngineKind.Reference], false, null));
        Assert.IsType<MftScanEngine>(mft[0]);
        Assert.IsType<DirScanEngine>(mft[1]);
        Assert.IsType<ReferenceWalker>(mft[2]);
        EngineCatalog.ElevatedOverride = false;
        try
        {
            var engines = EngineCatalog.CreateEngines(new ScanRequest { RootPath = @"C:\" }, Vol());
            Assert.Equal(2, engines.Count);
            Assert.IsType<DirScanEngine>(engines[0]);
            Assert.IsType<ReferenceWalker>(engines[1]);
            EngineCatalog.ElevatedOverride = true;
            Assert.IsType<MftScanEngine>(EngineCatalog.CreateEngines(new ScanRequest { RootPath = @"C:\Users" }, Vol())[0]);
            Assert.IsType<DirScanEngine>(EngineCatalog.CreateEngines(new ScanRequest { RootPath = @"C:\Users", Engine = ScanEngineKind.Dir }, Vol())[0]);
        }
        finally { EngineCatalog.ElevatedOverride = null; }
    }

    [Fact]
    public void Depth_rule_and_same_volume()
    {
        var v = Vol(root: @"D:\");
        Assert.True(EngineSelector.IsRootOrDepthOne(@"D:\", v));
        Assert.True(EngineSelector.IsRootOrDepthOne(@"d:\projects", v));
        Assert.False(EngineSelector.IsRootOrDepthOne(@"D:\Projects\DiskLens", v));
        Assert.False(EngineSelector.IsRootOrDepthOne(@"E:\Projects", v));
        Assert.True(EngineSelector.IsRootOrDepthOne(@"C:\Mount\Data\Sub", Vol(root: @"C:\Mount\Data\")));

        Assert.True(EngineSelector.SameVolume(Vol(), Vol(root: @"X:\")));            // same GUID, other letter
        Assert.False(EngineSelector.SameVolume(Vol(), Vol(guid: @"\\?\Volume{99999999-2222-3333-4444-555555555555}\")));
        Assert.True(EngineSelector.SameVolume(Vol(guid: null), Vol(guid: null)));     // serial + root
        Assert.False(EngineSelector.SameVolume(Vol(guid: null), Vol(guid: null) with { SerialNumber = 7 }));
    }

    // ---- re-root ---------------------------------------------------------------------------------

    private static FixtureTree MftLikeStore()
    {
        var t = new FixtureTree();
        t.Store.EngineName = "MFT";
        t.Store.Volume = Vol(root: @"X:\");
        return t;
    }

    [Fact]
    public void Re_root_needs_a_complete_mft_store_of_the_same_volume()
    {
        using var t = MftLikeStore();
        var s = t.Store;
        var vol = s.Volume!;
        static string NoResolve(string p) => p;

        Assert.True(EngineSelector.IsReRootCandidate(s, scanning: false, ScanEngineKind.Auto));
        Assert.True(EngineSelector.IsReRootCandidate(s, scanning: false, ScanEngineKind.Mft));
        Assert.False(EngineSelector.IsReRootCandidate(s, scanning: true, ScanEngineKind.Auto));   // a scan is writing
        Assert.False(EngineSelector.IsReRootCandidate(s, scanning: false, ScanEngineKind.Dir));   // Dir forced: rescan
        Assert.False(EngineSelector.IsReRootCandidate(null, scanning: false, ScanEngineKind.Auto));

        Assert.True(EngineSelector.TryResolveReRoot(s, false, ScanEngineKind.Auto, @"X:\big\sub", vol, NoResolve, out uint node));
        Assert.Equal(t.Sub, node);
        Assert.True(EngineSelector.TryResolveReRoot(s, false, ScanEngineKind.Auto, @"x:\BIG", vol, NoResolve, out node));
        Assert.Equal(t.Big, node);
        Assert.True(EngineSelector.TryResolveReRoot(s, false, ScanEngineKind.Auto, @"X:\", vol, NoResolve, out node));
        Assert.Equal(NodeStore.RootNode, node);

        // Files, missing folders, other volumes and Dir stores never re-root.
        Assert.False(EngineSelector.TryResolveReRoot(s, false, ScanEngineKind.Auto, @"X:\r1.dat", vol, NoResolve, out _));
        Assert.False(EngineSelector.TryResolveReRoot(s, false, ScanEngineKind.Auto, @"X:\nope", vol, NoResolve, out _));
        Assert.False(EngineSelector.TryResolveReRoot(s, false, ScanEngineKind.Auto, @"X:\big", Vol(guid: @"\\?\Volume{00000000-0000-0000-0000-000000000000}\"), NoResolve, out _));
        s.EngineName = "Dir";
        Assert.False(EngineSelector.TryResolveReRoot(s, false, ScanEngineKind.Auto, @"X:\big", vol, NoResolve, out _));
        s.EngineName = "MFT";
        s.Phase = StorePhase.Scanning;
        Assert.False(EngineSelector.TryResolveReRoot(s, false, ScanEngineKind.Auto, @"X:\big", vol, NoResolve, out _));
        s.Phase = StorePhase.Complete;
        // A stale (live) store is rescanned rather than trusted for a new root.
        s.Phase = StorePhase.Stale;
        Assert.False(EngineSelector.TryResolveReRoot(s, false, ScanEngineKind.Auto, @"X:\big", vol, NoResolve, out _));
    }

    [Fact]
    public void Re_root_resolves_junctions_and_subst_through_the_final_path()
    {
        using var t = MftLikeStore();
        var s = t.Store;
        // "junction" is a name-surrogate reparse folder inside big\ pointing at X:\small.
        uint junction;
        s.Lock.EnterWriteLock();
        try
        {
            junction = StoreMutator.AddDirectory(s, s.DirIdOf[t.Big], "junction", FileAttr.Directory | FileAttr.ReparsePoint, 5, NodeFlags.Reparse);
            s.ReparseTags[junction] = 0xA0000003; // IO_REPARSE_TAG_MOUNT_POINT (junction)
            s.BumpVersion();
        }
        finally { s.Lock.ExitWriteLock(); }

        Assert.False(EngineSelector.IsUsableRoot(s, junction));
        Assert.False(EngineSelector.TryResolveReRoot(s, false, ScanEngineKind.Auto, @"X:\big\junction", s.Volume, p => p, out _));
        Assert.True(EngineSelector.TryResolveReRoot(s, false, ScanEngineKind.Auto, @"X:\big\junction", s.Volume,
            p => string.Equals(p, @"X:\big\junction", StringComparison.OrdinalIgnoreCase) ? @"X:\small" : p, out uint node));
        Assert.Equal(t.Small, node);
        // SUBST S: → X:\big (the caller passes the final path's volume).
        Assert.True(EngineSelector.TryResolveReRoot(s, false, ScanEngineKind.Auto, @"S:\sub", s.Volume, _ => @"X:\big\sub", out node));
        Assert.Equal(t.Sub, node);
        // A junction to another volume resolves to a path the store cannot answer.
        Assert.False(EngineSelector.TryResolveReRoot(s, false, ScanEngineKind.Auto, @"X:\big\junction", s.Volume, _ => @"Q:\elsewhere", out _));
    }

    // ---- localization of engine and live texts -------------------------------------------------

    [Fact]
    public void Engine_notices_and_reasons_are_localized()
    {
        Localization.Loc.Initialize(Localization.Loc.Turkish);
        try
        {
            Assert.Equal("Dizin", EngineNotices.EngineDisplayName("Dir"));
            Assert.Equal("Referans", EngineNotices.EngineDisplayName("Reference"));
            Assert.Equal("MFT", EngineNotices.EngineDisplayName("MFT"));
            foreach (string key in new[] { MftScanEngine.Reasons.NotElevated, MftScanEngine.Reasons.NotNtfs, MftScanEngine.Reasons.NotLocal, MftScanEngine.Reasons.NoDevicePath })
            {
                string text = EngineNotices.Reason(key);
                Assert.False(string.IsNullOrEmpty(text));
                Assert.DoesNotContain("Mft.", text, StringComparison.Ordinal);
            }
            string notice = EngineNotices.Localize("MFT: Mft.NotElevated | Dir: Directory not found.");
            Assert.Contains("yönetici", notice, StringComparison.Ordinal);
            Assert.Contains("klasör bulunamadı", notice, StringComparison.Ordinal);
            Assert.Equal("Bellek yetersiz: tarama erken durdu (kısmi sonuçlar).", EngineNotices.Localize("Out of memory: the scan stopped early (partial results)."));

            Localization.Loc.SetLanguage(Localization.Loc.English);
            Assert.Equal("Directory", EngineNotices.EngineDisplayName("Dir"));
            Assert.DoesNotContain("Mft.", EngineNotices.Reason(MftScanEngine.Reasons.NotLocal), StringComparison.Ordinal);
        }
        finally { Localization.Loc.Initialize(Localization.Loc.Turkish); }
    }

    [Fact]
    public void Every_live_fallback_reason_has_a_localized_text()
    {
        try
        {
            foreach (string lang in new[] { Localization.Loc.Turkish, Localization.Loc.English })
            {
                var raw = Localization.Loc.LoadRaw(lang);
                foreach (var key in new[] { "LiveFallbackJournal", "LiveFallbackNoFrn", "LiveFallbackAttach", "LiveFallbackOther", "LiveStale", "LiveDeviceRemoval", "InfoMftUnavailableReason" })
                    Assert.False(string.IsNullOrWhiteSpace(raw[key]), lang + ":" + key);
                Localization.Loc.Initialize(lang);
                Assert.Null(LiveNotices.KeyOf(LiveFallbackReason.None));
                Assert.Null(LiveNotices.Text(LiveFallbackReason.None, "x"));
                // Every value Live defines (also one added later) has its own string in both tables: a value without a
                // mapping falls to the generic LiveFallbackOther, which this rejects.
                foreach (var reason in Enum.GetValues<LiveFallbackReason>().Where(r => r != LiveFallbackReason.None))
                {
                    var key = LiveNotices.KeyOf(reason);
                    Assert.NotNull(key);
                    Assert.NotEqual(Localization.S.LiveFallbackOther, key);
                    Assert.False(string.IsNullOrWhiteSpace(raw[key.Value.ToString()]), lang + ":" + reason);
                    string text = LiveNotices.Text(reason, "diag")!;
                    Assert.StartsWith(Localization.Loc.T(key.Value).Split('{')[0].TrimEnd(), text, StringComparison.Ordinal);
                    Assert.DoesNotContain(reason.ToString(), text, StringComparison.Ordinal);
                }
                // A value this build does not know still gets a localized sentence, never just the enum name.
                string unknown = LiveNotices.Text((LiveFallbackReason)99, null)!;
                Assert.StartsWith(Localization.Loc.T(Localization.S.LiveFallbackOther).Split('{')[0].TrimEnd(), unknown, StringComparison.Ordinal);
            }
            Localization.Loc.Initialize(Localization.Loc.Turkish);
            Assert.Equal("USN değişiklik günlüğü kullanılamadı; dizin izleyicisi kullanılıyor. (Access is denied.)",
                LiveNotices.Text(LiveFallbackReason.JournalUnavailable, "Access is denied."));
            Assert.Equal("Canlı güncelleme başlatılamadı: boom", LiveNotices.Text(LiveFallbackReason.AttachFailed, "boom"));
        }
        finally { Localization.Loc.Initialize(Localization.Loc.Turkish); }
    }

    [Fact]
    public void Diagnostic_switches_parse_and_round_trip()
    {
        var o = Startup.CommandLine.Parse(["--theme", "dark", "--treemap-screenshot", @"D:\t.png", "--no-live", @"D:\x"]);
        Assert.Equal(ThemeMode.Dark, o.Theme);
        Assert.Equal(@"D:\t.png", o.TreemapScreenshotFile);
        Assert.True(o.NoLive);
        Assert.Empty(o.Errors);
        var back = Startup.CommandLine.Parse(Startup.CommandLine.ToArgumentList(o, includeTestSwitches: true));
        Assert.Equal(o.Theme, back.Theme);
        Assert.Equal(o.TreemapScreenshotFile, back.TreemapScreenshotFile);
        Assert.Equal(o.Path, back.Path);
        Assert.Contains(Startup.CommandLine.Parse(["--theme", "pink"]).Errors, e => e.StartsWith("--theme", StringComparison.Ordinal));
    }

    [Fact]
    public void Mft_metadata_adapter_maps_record_info()
    {
        var info = new MftRecordInfo
        {
            Frn = 0x0005_0000_0000_1234,
            SequenceNumber = 5,
            InUse = true,
            Size = 1000,
            Allocated = 8192,
            LastWriteTime = 77,
            Attributes = FileAttr.Archive | FileAttr.Compressed,
            Flags = NodeFlags.Compressed | NodeFlags.HasAds,
            Links = [new MftLinkName(5, "a.txt", 1), new MftLinkName(6, "b.txt", 1)],
        };
        var meta = MftMetadataSource.Map(in info);
        Assert.Equal(Live.Metadata.MetadataStatus.Ok, meta.Status);
        Assert.Equal(1000, meta.Size);
        Assert.Equal(8192, meta.Alloc);
        Assert.Equal(2, meta.LinkCount);
        Assert.Equal(0x0005_0000_0000_1234UL, meta.FileId);
        Assert.True(meta.Flags.Has(NodeFlags.Compressed));
        Assert.False(meta.Flags.Has(NodeFlags.HasAds)); // only attribute-derived flags may be changed by a re-query
        var dir = MftMetadataSource.Map(info with { IsDirectory = true });
        Assert.True(dir.IsDirectory);
        Assert.Equal(0, dir.Size);
        Assert.True(dir.Flags.Has(NodeFlags.IsDir));
    }
}
