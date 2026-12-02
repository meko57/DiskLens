using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.App.Settings;
using DiskLens.App.Startup;
using DiskLens.App.Views;
using DiskLens.Core.Format;
using DiskLens.Core.Interop;
using DiskLens.Core.Scanning;
using Microsoft.Win32;

namespace DiskLens.App.Tests;

public partial class LocalizationTests
{
    [GeneratedRegex(@"\{(\d+)[^}]*\}")]
    private static partial Regex Placeholder();

    [Theory]
    [InlineData("en")]
    [InlineData("tr")]
    [InlineData("es")]
    [InlineData("fr")]
    [InlineData("zh")]
    [InlineData("hi")]
    [InlineData("pt")]
    public void Table_covers_every_key_exactly_and_has_no_empty_values(string lang)
    {
        var map = Loc.LoadRaw(lang);
        var keys = Enum.GetNames<S>().ToHashSet(StringComparer.Ordinal);
        Assert.Empty(keys.Except(map.Keys, StringComparer.Ordinal));      // missing
        Assert.Empty(map.Keys.Except(keys, StringComparer.Ordinal));      // unknown / typo
        Assert.All(map, kv => Assert.False(string.IsNullOrWhiteSpace(kv.Value), kv.Key));
    }

    [Fact]
    public void Every_language_has_a_table_and_uses_the_same_placeholders_as_english()
    {
        var en = Loc.LoadRaw("en");
        foreach (var info in Loc.Languages)
        {
            var map = Loc.LoadRaw(info.Code);
            Assert.NotEmpty(map);
            Assert.NotNull(CultureInfo.GetCultureInfo(info.CultureName));
            foreach (var key in Enum.GetNames<S>())
            {
                var a = Placeholder().Matches(en[key]).Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal);
                var b = Placeholder().Matches(map[key]).Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal);
                Assert.True(a.SequenceEqual(b), info.Code + ":" + key);
                // Every value must format without throwing.
                _ = string.Format(CultureInfo.InvariantCulture, map[key], "x", "y", "z");
            }
        }
    }

    [Fact]
    public void Language_resolution_and_runtime_switch()
    {
        Assert.Equal("tr", Loc.ResolveLanguage(null, null, "tr")); // Turkish Windows: Turkish
        Assert.Equal("en", Loc.ResolveLanguage(null, null, "en"));
        Assert.Equal("en", Loc.ResolveLanguage(null, null, "de")); // any other system language: English
        Assert.Equal("tr", Loc.ResolveLanguage(null, "tr", "en")); // a saved choice beats the system language
        Assert.Equal("en", Loc.ResolveLanguage(null, "en"));
        Assert.Equal("tr", Loc.ResolveLanguage("tr-TR", "en"));
        Assert.Null(Loc.Normalize("de"));
        Assert.Equal("es", Loc.ResolveLanguage(null, null, "es-MX"));
        Assert.Equal("zh", Loc.ResolveLanguage(null, null, "zh-CN"));
        Assert.Equal("en", Loc.ResolveLanguage(null, null, "zh-TW")); // Traditional Chinese: only a Simplified table exists
        Assert.Equal("pt", Loc.Normalize("pt_BR"));
        Assert.Null(Loc.Normalize("est"));                              // a longer code is not the language "es"
        Assert.Equal("hi", Loc.ResolveLanguage("hi", "tr", "en"));       // command line beats saved beats system

        Loc.Initialize("tr");
        int changed = 0;
        Action h = () => changed++;
        Loc.Changed += h;
        try
        {
            Assert.Equal("Tara", Loc.T(S.TbScan));
            Assert.Equal("tr-TR", Loc.Culture.Name);
            Assert.Equal("Boş: 1,5 GB / 2,0 GB", Loc.F(S.StatusFree,
                SizeFormatter.Format(1536L << 20, SizeUnit.Auto, 1, Loc.Culture), SizeFormatter.Format(2048L << 20, SizeUnit.Auto, 1, Loc.Culture)));
            Loc.SetLanguage("en");
            Assert.Equal(1, changed);
            Assert.Equal("Scan", Loc.T(S.TbScan));
            Assert.Equal("1,234,567", SizeFormatter.FormatCount(1234567, Loc.Culture));
            Loc.SetLanguage("en");
            Assert.Equal(1, changed); // no-op switch raises nothing
        }
        finally
        {
            Loc.Changed -= h;
            Loc.Initialize("tr");
        }
        Assert.Equal("1.234.567", SizeFormatter.FormatCount(1234567, Loc.Culture));
    }
}

public class SettingsTests
{
    [Fact]
    public void Round_trips_every_field()
    {
        using var tmp = new TempDir();
        var svc = new SettingsService(tmp.Path);
        var s = new AppSettings
        {
            Language = "en",
            Theme = ThemeMode.Dark,
            Window = new WindowBounds { X = 10, Y = 20, Width = 900, Height = 700, Maximized = true },
            TreeSplitRatio = 0.4,
            TreemapSplitRatio = 0.7,
            TreemapPosition = TreemapPosition.Bottom,
            Columns = [new ColumnSetting { Id = "Size", Width = 120, Visible = false, Order = 3 }],
            SortColumn = "Files",
            SortDescending = false,
            Mode = ViewMode.Allocated,
            Unit = SizeUnit.GB,
            Decimals = 2,
            Engine = ScanEngineKind.Dir,
            Threads = 6,
            SkipUnpopulatedCloudDirs = false,
            CountHardLinksOnce = false,
            ShowNtfsMetadata = true,
            IncludeDirIndexAllocation = true,
            FilesInTree = true,
            LiveUpdates = false,
            ExplorerContextMenu = true,
            TreemapShading = TreemapShading.Flat,
            TreemapLayout = TreemapLayoutKind.LeavesOnly,
            TreemapLegend = false,
            TreemapMinTilePx = 5,
            AdminHintDismissed = true,
            TopN = 250,
            AlwaysElevated = true,
            SingleInstance = false,
            BottomTab = 1,
        };
        s.AddRecentPath(@"C:\a");
        s.AddRecentPath(@"D:\b");
        Assert.True(svc.Save(s));
        Assert.False(File.Exists(svc.FilePath + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".tmp"));

        var back = svc.Load();
        Assert.False(svc.RecoveredFromCorruptFile);
        Assert.Equal(JsonSerializer.Serialize(s, SettingsJsonContext.Default.AppSettings), JsonSerializer.Serialize(back, SettingsJsonContext.Default.AppSettings));
        Assert.Equal(new[] { @"D:\b", @"C:\a" }, back.RecentPaths);
        Assert.Contains("\"Dark\"", File.ReadAllText(svc.FilePath), StringComparison.Ordinal); // enums as strings
    }

    [Fact]
    public void Corrupt_file_is_kept_as_bad_json_and_defaults_are_used()
    {
        using var tmp = new TempDir();
        var svc = new SettingsService(tmp.Path);
        File.WriteAllText(svc.FilePath, "{ \"Theme\": \"Dark\", \"Decimals\": [oops");
        var s = svc.Load();
        Assert.True(svc.RecoveredFromCorruptFile);
        Assert.Equal(ThemeMode.System, s.Theme);
        Assert.True(File.Exists(Path.Combine(tmp.Path, SettingsService.BadFileName)));
        Assert.False(File.Exists(svc.FilePath));

        // Next save works and the following load is clean.
        Assert.True(svc.Save(s));
        svc.Load();
        Assert.False(svc.RecoveredFromCorruptFile);
    }

    [Fact]
    public void Missing_file_gives_defaults_and_values_are_sanitized()
    {
        using var tmp = new TempDir();
        var svc = new SettingsService(tmp.Path);
        var d = svc.Load();
        Assert.Equal(ViewMode.Size, d.Mode);
        Assert.True(d.SingleInstance);
        Assert.Equal(1000, d.TopN);

        File.WriteAllText(svc.FilePath, "{ \"Decimals\": 9, \"TopN\": 1, \"TreeSplitRatio\": 5, \"Threads\": -3 }");
        var s = svc.Load();
        Assert.Equal(3, s.Decimals);
        Assert.Equal(10, s.TopN);
        Assert.Equal(0.9, s.TreeSplitRatio);
        Assert.Equal(0, s.Threads);
    }

    [Fact]
    public void Read_only_service_never_writes_and_recent_list_is_capped()
    {
        using var tmp = new TempDir();
        var svc = new SettingsService(tmp.Path) { ReadOnly = true };
        Assert.False(svc.Save(new AppSettings()));
        Assert.False(File.Exists(svc.FilePath));

        var s = new AppSettings();
        for (int i = 0; i < 15; i++) s.AddRecentPath(@"C:\p" + i.ToString(CultureInfo.InvariantCulture));
        s.AddRecentPath(@"c:\P3");
        Assert.Equal(AppSettings.MaxRecentPaths, s.RecentPaths.Count);
        Assert.Equal(@"c:\P3", s.RecentPaths[0]);
        Assert.Single(s.RecentPaths, p => string.Equals(p, @"C:\p3", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(s.RecentPaths, s.DeepCopy().RecentPaths);
    }
}

public class ShellIntegrationTests
{
    private const string TestRoot = @"Software\DiskLensTest";

    [Fact]
    public void Key_and_command_composition()
    {
        Assert.Equal("\"C:\\Apps\\DiskLens\\DiskLens.exe\" \"%V\"", ShellIntegration.BuildCommand(@"C:\Apps\DiskLens\DiskLens.exe"));
        Assert.Equal("\"C:\\Apps\\DiskLens\\DiskLens.exe\",0", ShellIntegration.BuildIcon(@"C:\Apps\DiskLens\DiskLens.exe"));
        var si = ShellIntegration.ForCurrentUser();
        Assert.Equal(@"Software\Classes\Directory\Background\shell\DiskLens", si.VerbKeyPath(@"Directory\Background"));
    }

    [Fact]
    public void Register_sync_and_unregister_against_a_scratch_root()
    {
        string classes = TestRoot + @"\Classes";
        var si = new ShellIntegration(Registry.CurrentUser, classes);
        try
        {
            Assert.True(si.Sync(true, @"C:\Old\DiskLens.exe", "DiskLens ile tara"));
            foreach (string t in ShellIntegration.Targets)
            {
                using var verb = Registry.CurrentUser.OpenSubKey(classes + "\\" + t + @"\shell\DiskLens");
                Assert.NotNull(verb);
                Assert.Equal("DiskLens ile tara", verb!.GetValue(""));
                Assert.Equal("\"C:\\Old\\DiskLens.exe\",0", verb.GetValue("Icon"));
                using var cmd = verb.OpenSubKey("command");
                Assert.Equal("\"C:\\Old\\DiskLens.exe\" \"%V\"", cmd!.GetValue(""));
            }
            Assert.True(si.IsRegistered(out _, out string? text));
            Assert.Equal("DiskLens ile tara", text);

            Assert.False(si.Sync(true, @"C:\Old\DiskLens.exe", "DiskLens ile tara")); // nothing changed
            Assert.True(si.Sync(true, @"C:\New\DiskLens.exe", "DiskLens ile tara"));  // exe moved → rewritten
            Assert.True(si.IsRegistered(out string? command, out _));
            Assert.Equal("\"C:\\New\\DiskLens.exe\" \"%V\"", command);
            Assert.True(si.Sync(true, @"C:\New\DiskLens.exe", "Scan with DiskLens")); // language changed

            Assert.True(si.Sync(false, @"C:\New\DiskLens.exe", ""));
            Assert.False(si.IsRegistered(out _, out _));
            Assert.False(si.Sync(false, @"C:\New\DiskLens.exe", ""));
            foreach (string t in ShellIntegration.Targets)
                Assert.Null(Registry.CurrentUser.OpenSubKey(classes + "\\" + t + @"\shell\DiskLens"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(TestRoot, throwOnMissingSubKey: false);
        }
    }
}

public class SingleInstanceTests
{
    [Fact]
    public void Payload_encoding_round_trips_and_rejects_foreign_data()
    {
        string[] args = ["--engine", "mft", @"D:\a b\", "ç ğ ı İ"];
        Assert.Equal(args, SingleInstance.Decode(SingleInstance.Encode(args)));
        Assert.Null(SingleInstance.Decode("hello"u8));
        Assert.Equal("D:P(A;;GA;;;S-1-5-21-1)(A;;GA;;;SY)S:(ML;;NW;;;ME)", SingleInstance.BuildSddl("S-1-5-21-1"));
    }

    [Fact]
    public async Task Primary_receives_forwarded_arguments_over_the_labelled_pipe()
    {
        string name = "DiskLensTest-" + Guid.NewGuid().ToString("N");
        using var primary = SingleInstance.TryCreatePrimary(waitForPrevious: false, name);
        Assert.NotNull(primary); // pipe with user DACL + Medium label created without privileges
        Assert.Null(SingleInstance.TryCreatePrimary(waitForPrevious: false, name)); // FIRST_PIPE_INSTANCE

        var received = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        primary!.ArgumentsReceived += a => received.TrySetResult(a);
        primary.Start();
        string[] sent = ["--lang", "en", @"C:\"];
        Assert.True(SingleInstance.TryForward(sent, 5000, name));
        Assert.Equal(sent, await received.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // A second client is served by the next pipe instance.
        var second = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        primary.ArgumentsReceived += a => second.TrySetResult(a);
        Assert.True(SingleInstance.TryForward([@"D:\x"], 5000, name));
        Assert.Single(await second.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        primary.Release();
        Assert.False(SingleInstance.TryForward(["x"], 300, name));
        Assert.True(primary.TryReacquire());
    }
}

public class MiscTests
{
    [Fact]
    public void Error_rows_translate_ntstatus_through_win32()
    {
        string msg = ErrorListForm.Describe(NtStatus.AccessDenied, null);
        Assert.False(string.IsNullOrWhiteSpace(msg));
        Assert.Contains("detail", ErrorListForm.Describe(NtStatus.AccessDenied, "detail"), StringComparison.Ordinal);
        var row = ErrorListForm.ToRow(null, new ScanError(42, NtStatus.SharingViolation));
        Assert.Equal("0xC0000043", row.Code);
    }

    [Fact]
    public void Store_lease_disposes_on_last_release_only()
    {
        var store = new Core.Model.NodeStore(@"X:\", 1024);
        store.CreateRoot();
        var lease = new StoreLease(store, initialRefs: 2);
        Assert.True(lease.TryAddRef());
        lease.Release();
        lease.Release();
        Assert.True(lease.IsAlive);
        Assert.Equal(1u, store.NodeCount); // still readable
        lease.Release();
        Assert.False(lease.IsAlive);
        Assert.False(lease.TryAddRef());
    }

    [Fact]
    public void Elevation_benefit_only_for_local_ntfs_root_or_depth_one()
    {
        if (ElevationService.IsElevated) return; // the hint never shows when elevated
        var ntfs = new VolumeInfo { RootPath = @"C:\", FileSystem = "NTFS", DriveType = VolumeDriveType.Fixed };
        Assert.True(DriveCatalog.BenefitsFromElevation(@"C:\", ntfs));
        Assert.True(DriveCatalog.BenefitsFromElevation(@"C:\Users", ntfs));
        Assert.False(DriveCatalog.BenefitsFromElevation(@"C:\Users\me", ntfs));
        Assert.False(DriveCatalog.BenefitsFromElevation(@"C:\", ntfs with { FileSystem = "exFAT" }));
        Assert.False(DriveCatalog.BenefitsFromElevation(@"C:\", ntfs with { DriveType = VolumeDriveType.Remote }));
    }

    [Fact]
    public void Crash_report_contains_the_exception()
    {
        string report = CrashHandler.BuildReport(new InvalidOperationException("boom"), "test");
        Assert.Contains("boom", report, StringComparison.Ordinal);
        Assert.Contains("Origin: test", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Engine_catalog_is_the_single_engine_choice_point()
    {
        var req = new ScanRequest { RootPath = @"C:\" };
        var vol = new VolumeInfo { RootPath = @"C:\", FileSystem = "NTFS", DriveType = VolumeDriveType.Fixed };
        EngineCatalog.ElevatedOverride = false;
        try
        {
            var engines = EngineCatalog.CreateEngines(req, vol);
            Assert.Equal(2, engines.Count); // not elevated: directory engine, reference walker as the last resort
            Assert.IsType<DiskLens.Engines.Dir.DirScanEngine>(engines[0]);
            Assert.IsType<ReferenceWalker>(engines[1]);
            EngineCatalog.InjectScanFault = true;
            try { Assert.Equal(3, EngineCatalog.CreateEngines(req, vol).Count); }
            finally { EngineCatalog.InjectScanFault = false; }
        }
        finally { EngineCatalog.ElevatedOverride = null; }
    }
}
