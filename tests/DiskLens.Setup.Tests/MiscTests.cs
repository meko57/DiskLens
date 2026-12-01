using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using DiskLens.App.Services;
using DiskLens.App.Settings;
using DiskLens.App.Startup;
using DiskLens.Setup.Core;
using DiskLens.Setup.Core.CommandLine;
using DiskLens.Setup.Core.Engine;
using DiskLens.Setup.Core.Locations;
using DiskLens.Setup.Core.Processes;
using DiskLens.Setup.Core.Registry;
using DiskLens.Setup.Core.Text;
using DiskLens.Setup.Ui;
using Microsoft.Win32;

namespace DiskLens.Setup.Tests;

public sealed partial class StringsTests
{
    [Fact]
    public void Both_languages_define_every_key()
    {
        foreach (StringId id in Enum.GetValues<StringId>())
        {
            Assert.True(Strings.Table(SetupLanguage.Turkish).TryGetValue(id, out string? tr) && !string.IsNullOrWhiteSpace(tr), "TR missing " + id);
            Assert.True(Strings.Table(SetupLanguage.English).TryGetValue(id, out string? en) && !string.IsNullOrWhiteSpace(en), "EN missing " + id);
            Assert.Equal(Placeholders(en!), Placeholders(tr!));
        }
        Assert.Equal(Enum.GetValues<StringId>().Length, Strings.Table(SetupLanguage.Turkish).Count);
        Assert.Equal(Enum.GetValues<StringId>().Length, Strings.Table(SetupLanguage.English).Count);
    }

    [Fact]
    public void Required_texts()
    {
        Assert.Equal("DiskLens Kurulumu", Strings.Get(SetupLanguage.Turkish, StringId.SetupWindowTitle));
        Assert.Equal("DiskLens 1.0.0 kurulacak", Strings.Format(SetupLanguage.Turkish, StringId.InstallInstruction, "1.0.0"));
        Assert.Equal("DiskLens 1.0.0 → 1.1.0 güncellenecek", Strings.Format(SetupLanguage.Turkish, StringId.UpgradeInstruction, "1.0.0", "1.1.0"));
        Assert.Equal("Yönetici izni gerekmez.", Strings.Get(SetupLanguage.Turkish, StringId.ConfirmNoAdmin));
        Assert.Equal("Kur", Strings.Get(SetupLanguage.Turkish, StringId.InstallButton));
        Assert.Equal("Güncelle", Strings.Get(SetupLanguage.Turkish, StringId.UpdateButton));
        Assert.Equal("Masaüstüne kısayol oluştur", Strings.Get(SetupLanguage.Turkish, StringId.DesktopShortcut));
        Assert.Equal("Kurulum tamamlandı", Strings.Get(SetupLanguage.Turkish, StringId.InstallDoneInstruction));
        Assert.Equal("DiskLens'i başlat", Strings.Get(SetupLanguage.Turkish, StringId.LaunchButton));
        Assert.Equal("Kapat", Strings.Get(SetupLanguage.Turkish, StringId.CloseButton));
        Assert.Equal("DiskLens kaldırılsın mı?", Strings.Get(SetupLanguage.Turkish, StringId.UninstallInstruction));
        Assert.Equal("Ayarlarımı da sil", Strings.Get(SetupLanguage.Turkish, StringId.RemoveSettings));
        Assert.Equal("DiskLens açık. Kapatıp Yeniden Dene'ye basın.", Strings.Get(SetupLanguage.Turkish, StringId.RunningContent));
    }

    [Fact]
    public void Not_enough_space_message_is_formatted_per_language()
    {
        // packaging-ux-3: the sizes used to be formatted in English when the exception was thrown.
        var ex = new SetupException(SetupExitCode.NotEnoughSpace, StringId.ErrorNoSpace, [], sizes: [(long)(154.1 * 1024 * 1024), (long)(100.3 * 1024 * 1024)]);
        Assert.Equal("Hedef sürücüde yeterli boş alan yok. Gereken: 154,1 MB, boş: 100,3 MB. Sürücüde yer açıp yeniden deneyin.", ex.Describe(SetupLanguage.Turkish));
        Assert.Equal("Not enough free space on the target drive. Required: 154.1 MB, free: 100.3 MB. Free up space on the drive and try again.", ex.Describe(SetupLanguage.English));
        Assert.StartsWith("Not enough free space", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sizes_use_the_turkish_decimal_comma()
    {
        Assert.Equal("111,3 MB", SizeFormat.Format((long)(111.3 * 1024 * 1024), SetupLanguage.Turkish));
        Assert.Equal("111.3 MB", SizeFormat.Format((long)(111.3 * 1024 * 1024), SetupLanguage.English));
        Assert.Equal("512 B", SizeFormat.Format(512, SetupLanguage.Turkish));
        Assert.Equal("1,5 GB", SizeFormat.Format(3L * 512 * 1024 * 1024, SetupLanguage.Turkish));
        Assert.Equal("2,0 KB", SizeFormat.Format(2048, SetupLanguage.Turkish));
    }

    [Fact]
    public void Language_detection_and_override()
    {
        Assert.Equal(SetupLanguage.Turkish, LanguageDetector.FromLangId(0x041F)); // tr-TR
        Assert.Equal(SetupLanguage.English, LanguageDetector.FromLangId(0x0409)); // en-US
        Assert.Equal(SetupLanguage.English, LanguageDetector.FromLangId(0x0407)); // de-DE
        Assert.Equal(SetupLanguage.Turkish, Strings.ParseLanguage("TR"));
        Assert.Equal(SetupLanguage.English, Strings.ParseLanguage("en-US"));
        Assert.Null(Strings.ParseLanguage("de"));
    }

    private static string[] Placeholders(string s) => [.. PlaceholderRegex().Matches(s).Select(m => m.Value).Distinct().Order(StringComparer.Ordinal)];

    [GeneratedRegex(@"\{\d+\}")]
    private static partial Regex PlaceholderRegex();
}

public sealed unsafe class TaskDialogLayoutTests
{
    [Fact]
    public void Config_is_byte_packed_with_the_documented_x64_size()
    {
        Assert.Equal(8, IntPtr.Size);
        Assert.Equal(TaskDialogNative.ExpectedConfigSizeX64, sizeof(TASKDIALOGCONFIG));
        Assert.Equal(160, Unsafe.SizeOf<TASKDIALOGCONFIG>());
        Assert.Equal(160, Marshal.SizeOf<TASKDIALOGCONFIG>());
        Assert.Equal(TaskDialogNative.ExpectedButtonSizeX64, sizeof(TASKDIALOG_BUTTON));
        Assert.Equal(12, Marshal.SizeOf<TASKDIALOG_BUTTON>());

        TASKDIALOGCONFIG c = default;
        byte* b = (byte*)&c;
        Assert.Equal(4, (byte*)&c.hwndParent - b);
        Assert.Equal(12, (byte*)&c.hInstance - b);
        Assert.Equal(20, (byte*)&c.dwFlags - b);
        Assert.Equal(28, (byte*)&c.pszWindowTitle - b);
        Assert.Equal(36, (byte*)&c.hMainIcon - b);
        Assert.Equal(60, (byte*)&c.cButtons - b);
        Assert.Equal(64, (byte*)&c.pButtons - b);
        Assert.Equal(72, (byte*)&c.nDefaultButton - b);
        Assert.Equal(92, (byte*)&c.pszVerificationText - b);
        Assert.Equal(132, (byte*)&c.pszFooter - b);
        Assert.Equal(140, (byte*)&c.pfCallback - b);
        Assert.Equal(148, (byte*)&c.lpCallbackData - b);
        Assert.Equal(156, (byte*)&c.cxWidth - b);

        TASKDIALOG_BUTTON btn = default;
        Assert.Equal(4, (byte*)&btn.pszButtonText - (byte*)&btn);
    }
}

public sealed class ParityTests
{
    [Fact]
    public void Explorer_verb_constants_match_the_app()
    {
        Assert.Equal(ShellIntegration.VerbName, SetupConstants.ShellVerbName);
        Assert.Equal(ShellIntegration.DefaultClassesPath, SetupConstants.ShellClassesPath);
        Assert.Equal(ShellIntegration.Targets, SetupConstants.ShellVerbTargets);
        var si = new ShellIntegration(Registry.CurrentUser); // constructing it does not touch the registry
        foreach (string t in ShellIntegration.Targets) Assert.Equal(si.VerbKeyPath(t), SetupConstants.ShellVerbKeyPath(t));
    }

    [Theory]
    [InlineData(@"C:\Users\Jane Doe\AppData\Local\Programs\DiskLens\DiskLens.exe")]
    [InlineData(@"D:\x\DiskLens.exe")]
    public void App_command_lines_are_parsed_back(string exe)
    {
        string cmd = ShellIntegration.BuildCommand(exe);
        Assert.Equal(exe, ShellVerbCleanup.ParseCommandExe(cmd));
        Assert.True(ShellVerbCleanup.CommandPointsInto(cmd, Path.GetDirectoryName(exe)!));
        Assert.False(ShellVerbCleanup.CommandPointsInto(cmd, Path.GetDirectoryName(exe)! + "2"));
        Assert.False(ShellVerbCleanup.CommandPointsInto(cmd, @"C:\Elsewhere"));
    }

    [Fact]
    public void App_exe_and_data_folders_match()
    {
        Assert.Equal(SetupConstants.AppExeName, typeof(ShellIntegration).Assembly.GetName().Name + ".exe");
        var env = SetupEnvironment.CreateReal();
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SettingsService.DataDirVariable)))
        {
            Assert.Equal(SettingsService.DefaultDirectory, env.RoamingSettingsDir, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(CrashHandler.CrashDirectory, Path.Combine(env.LocalSettingsDir, "crash"), StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Setup_and_app_share_the_product_version()
    {
        Assert.Equal(typeof(ShellIntegration).Assembly.GetName().Version, typeof(SetupApp).Assembly.GetName().Version);
        // No literal: a version bump in Directory.Build.props must not turn the tests red.
        Assert.NotEqual(new Version(0, 0, 0, 0), typeof(SetupApp).Assembly.GetName().Version);
    }
}

public sealed class ProcessDetectionTests
{
    private const string Dir = @"C:\Users\u\AppData\Local\Programs\DiskLens";

    [Fact]
    public void Finds_processes_running_from_the_install_dir()
    {
        var list = new[]
        {
            new ProcessEntry(10, "DiskLens", Dir + @"\DiskLens.exe", false),
            new ProcessEntry(11, "helper", Dir + @"\sub\helper.exe", false),
            new ProcessEntry(12, "DiskLens", @"C:\Other\DiskLens.exe", false),
            new ProcessEntry(13, "DiskLens", Dir + @"2\DiskLens.exe", false),        // sibling folder with the same prefix
            new ProcessEntry(14, "DiskLens", null, true),                             // elevated copy we cannot query
            new ProcessEntry(15, "explorer", null, true),
            new ProcessEntry(16, "DiskLens", null, false),                            // exited while listing
            new ProcessEntry(17, "Uninstall", Dir.ToUpperInvariant() + @"\UNINSTALL.EXE", false),
            new ProcessEntry(99, "DiskLensSetup", Dir + @"\Uninstall.exe", false),   // ourselves
        };
        var found = RunningAppDetector.FindBlocking(list, Dir + "\\", selfPid: 99).Select(p => p.Pid).ToArray();
        Assert.Equal([10, 11, 14, 17], found);
    }

    [Fact]
    public void Unreadable_DiskLens_of_another_session_does_not_block()
    {
        // lifecycle-5: another signed-in user's DiskLens (session 2) is unreadable for us but never runs from our folder.
        var list = new[]
        {
            new ProcessEntry(4242, "DiskLens", null, true, SessionId: 2),        // other user (fast user switching / RDP)
            new ProcessEntry(4243, "DiskLens", null, true, SessionId: 1),        // our own elevated copy
            new ProcessEntry(4244, "DiskLens", Dir + @"\DiskLens.exe", false, SessionId: 2), // readable and inside: blocks anywhere
            new ProcessEntry(4245, "DiskLens", null, true),                      // session unknown: conservative
        };
        Assert.Equal([4243, 4244, 4245], RunningAppDetector.FindBlocking(list, Dir, selfPid: 1, currentSessionId: 1).Select(p => p.Pid).ToArray());
        // Without the session filter (the old behaviour) the other user's process blocked too.
        Assert.Contains(4242, RunningAppDetector.FindBlocking(list, Dir, selfPid: 1).Select(p => p.Pid));
    }

    [Fact]
    public void Ignored_parent_uninstaller_does_not_block()
    {
        var list = new[]
        {
            new ProcessEntry(500, "Uninstall", Dir + @"\Uninstall.exe", false, 1),
            new ProcessEntry(501, "DiskLens", Dir + @"\DiskLens.exe", false, 1),
        };
        Assert.Equal([501], RunningAppDetector.FindBlocking(list, Dir, selfPid: 1, currentSessionId: 1, ignoredPids: [500]).Select(p => p.Pid).ToArray());
    }

    [Fact]
    public void Snapshot_carries_session_ids()
    {
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        var self = new NativeProcessSource().Snapshot().Single(p => p.Pid == Environment.ProcessId);
        Assert.Equal(me.SessionId, self.SessionId);
    }

    [Fact]
    public void Real_process_query_reports_our_own_image()
    {
        var me = NativeProcessSource.Query(Environment.ProcessId, "self");
        Assert.False(me.AccessDenied);
        Assert.Equal(Environment.ProcessPath, me.ImagePath, StringComparer.OrdinalIgnoreCase);
        var snapshot = new NativeProcessSource().Snapshot();
        Assert.Contains(snapshot, p => p.Pid == Environment.ProcessId);
        Assert.Empty(RunningAppDetector.FindBlocking(snapshot, Path.Combine(Path.GetTempPath(), "no-such-dir-" + Guid.NewGuid().ToString("N")), Environment.ProcessId));
    }
}

public sealed class CommandLineTests
{
    [Fact]
    public void Parses_setup_switches()
    {
        var o = SetupOptions.Parse(["/S", "--dir", @"D:\Apps\DiskLens", "--no-desktop-shortcut", "--launch", "--lang", "en", "--log", @"C:\t\x.log", "--allow-downgrade"]);
        Assert.Empty(o.Errors);
        Assert.True(o.Silent);
        Assert.Equal(@"D:\Apps\DiskLens", o.Dir);
        Assert.False(o.DesktopShortcut);
        Assert.True(o.Launch);
        Assert.True(o.AllowDowngrade);
        Assert.Equal(SetupLanguage.English, o.Language);
        Assert.Equal(@"C:\t\x.log", o.LogFile);
        Assert.True(SetupOptions.Parse(["--desktop-shortcut"]).DesktopShortcut);
        Assert.True(SetupOptions.Parse(["--SILENT"]).Silent);
        Assert.True(SetupOptions.Parse(["/?"]).Help);
    }

    [Theory]
    [InlineData("--bogus")]
    [InlineData("positional")]
    [InlineData("--lang", "de")]
    [InlineData("--lang")]
    [InlineData("--dir")]
    [InlineData("--parent-pid", "abc")]
    [InlineData("--wait-pid", "12")]
    [InlineData("--uninstall", "--desktop-shortcut")]
    public void Reports_errors(params string[] args) => Assert.NotEmpty(SetupOptions.Parse(args).Errors);

    [Fact]
    public void Errors_are_localized()
    {
        var o = SetupOptions.Parse(["--bogus", "--lang"]);
        Assert.Equal("bilinmeyen anahtar: --bogus; --lang: değer eksik", o.DescribeErrors(SetupLanguage.Turkish));
        Assert.Equal("unknown switch: --bogus; --lang: missing value", o.DescribeErrors(SetupLanguage.English));
        Assert.Equal(["unknown switch: --bogus", "--lang: missing value"], o.Errors);
    }

    [Fact]
    public void Relocated_arguments_round_trip()
    {
        var o = SetupOptions.Parse(["--silent", "--remove-settings", "--lang", "tr", "--test-root", @"C:\t\root"]);
        var child = SetupOptions.Parse(o.ToRelocatedArguments(@"C:\t\root\Programs\DiskLens", 1234));
        Assert.Empty(child.Errors);
        Assert.True(child.Uninstall);
        Assert.Equal(@"C:\t\root\Programs\DiskLens", child.Target);
        Assert.Equal(1234, child.ParentPid);
        Assert.True(child.Silent);
        Assert.True(child.RemoveSettings);
        Assert.Equal(SetupLanguage.Turkish, child.Language);
        Assert.Equal(@"C:\t\root", child.TestRoot);
        Assert.False(SetupOptions.Parse(SetupOptions.Parse(["--keep-settings"]).ToRelocatedArguments("C:\\x", 1)).RemoveSettings);
    }
}

public sealed class RelocationTests
{
    [Fact]
    public void Self_delete_command_only_names_our_folder()
    {
        string temp = Path.GetTempPath().TrimEnd('\\');
        string dir = Path.Combine(temp, "DiskLensUninstall-0a1b2c3d");
        var psi = UninstallRelocation.BuildSelfDelete(dir, Environment.SystemDirectory);
        Assert.Equal(Path.Combine(Environment.SystemDirectory, "cmd.exe"), psi.FileName);
        Assert.Equal(temp, psi.WorkingDirectory, StringComparer.OrdinalIgnoreCase);
        Assert.True(psi.CreateNoWindow);
        Assert.False(psi.UseShellExecute);
        Assert.StartsWith("/d /q /c \"", psi.Arguments, StringComparison.Ordinal);
        Assert.Contains("rd /s /q \"DiskLensUninstall-0a1b2c3d\"", psi.Arguments, StringComparison.Ordinal);
        Assert.Contains("\"" + Path.Combine(Environment.SystemDirectory, "PING.EXE") + "\" -n 3 127.0.0.1", psi.Arguments, StringComparison.Ordinal);
        Assert.DoesNotContain(temp, psi.Arguments, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<ArgumentException>(() => UninstallRelocation.BuildSelfDelete(Path.Combine(temp, "Other"), Environment.SystemDirectory));
        Assert.Throws<ArgumentException>(() => UninstallRelocation.BuildSelfDelete(Path.Combine(temp, "DiskLensUninstall-0A1B2C3D"), Environment.SystemDirectory));
        Assert.Throws<ArgumentException>(() => UninstallRelocation.BuildSelfDelete(dir, @"C:\Win%dows\System32"));
    }

    [Fact]
    public void Copy_lands_in_a_private_folder_and_is_recognized()
    {
        using var t = new TempDir();
        string self = Path.Combine(t.Path, "Uninstall.exe");
        File.WriteAllBytes(self, Packages.Stub);
        string temp = t.Sub("Temp");
        string copy = UninstallRelocation.CreateCopy(self, temp);
        Assert.Equal(Packages.Stub, File.ReadAllBytes(copy));
        Assert.True(UninstallRelocation.IsRelocatedCopy(copy, temp));
        Assert.False(UninstallRelocation.IsRelocatedCopy(self, temp));
        Assert.True(UninstallRelocation.IsRelocationDirName(Path.GetFileName(Path.GetDirectoryName(copy)!)));
    }
}

public sealed class RegistryTests
{
    [Fact]
    public void File_registry_persists_and_is_case_insensitive()
    {
        using var t = new TempDir();
        string file = Path.Combine(t.Path, "registry.json");
        var reg = new FileRegistry(file);
        reg.SetValue(@"Software\A\B", RegValue.String("Name", "değer"));
        reg.SetValue(@"Software\A\B", RegValue.DWord("N", 7));
        reg.SetValue(@"Software\A\B\C", new RegValue("Q", RegistryValueKind.QWord, 1L << 40));
        reg.SetValue(@"Software\A\B2", RegValue.String("", "sibling"));
        var again = new FileRegistry(file);
        Assert.Equal("değer", again.GetString(@"software\a\b", "NAME"));
        Assert.Equal(7, (int)again.GetValue(@"Software\A\B", "n")!.Data);
        Assert.Equal(1L << 40, (long)again.GetValue(@"Software\A\B\C", "Q")!.Data);
        Assert.True(again.KeyExists(@"Software\A"));
        Assert.Equal(["B", "B2"], again.GetSubKeyNames(@"Software\A"));

        var snap = again.Snapshot(@"Software\A\B");
        again.DeleteTree(@"Software\A\B");
        Assert.False(again.KeyExists(@"Software\A\B"));
        Assert.False(again.KeyExists(@"Software\A\B\C"));
        Assert.Equal("sibling", again.GetString(@"Software\A\B2", "")); // a prefix sibling survives
        again.Restore(@"Software\A\B", snap);
        Assert.Equal(1L << 40, (long)new FileRegistry(file).GetValue(@"Software\A\B\C", "Q")!.Data);
        again.Restore(@"Software\A\B", null);
        Assert.False(new FileRegistry(file).KeyExists(@"Software\A\B"));
    }
}

public sealed class JsonBomTests
{
    [Fact]
    public void Json_files_with_a_utf8_bom_are_read()
    {
        // packaging-ux-10: a manifest re-saved by Notepad / Windows PowerShell made a real install look foreign.
        byte[] bom = [0xEF, 0xBB, 0xBF];
        using var t = new TempDir();
        string dir = t.Sub("inst");
        new InstallManifest { Version = "1.2.3", Files = ["DiskLens.exe"] }.Write(dir);
        File.WriteAllBytes(InstallManifest.PathIn(dir), [.. bom, .. File.ReadAllBytes(InstallManifest.PathIn(dir))]);
        Assert.Equal("1.2.3", InstallManifest.TryRead(dir)!.Version);

        string regFile = Path.Combine(t.Path, "registry.json");
        new FileRegistry(regFile).SetValue(@"Software\X", RegValue.String("A", "b"));
        File.WriteAllBytes(regFile, [.. bom, .. File.ReadAllBytes(regFile)]);
        Assert.Equal("b", new FileRegistry(regFile).GetString(@"Software\X", "A"));

        var m = Packages.Manifest(Packages.Entry("DiskLens.exe", [1, 2, 3]));
        Assert.Equal(1, Core.Payload.PayloadManifest.Parse([.. bom, .. m.ToJsonBytes()]).FileCount);
    }
}

public sealed class LogTests
{
    [Fact]
    public void Two_writers_on_one_file_never_overwrite_each_other()
    {
        using var t = new TempDir();
        string file = Path.Combine(t.Path, "setup.log");
        using var a = new Core.Logging.SetupLog(file); // e.g. Uninstall.exe and its relocated copy
        using var b = new Core.Logging.SetupLog(file);
        for (int i = 0; i < 20; i++)
        {
            a.Info("A" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + " çğış");
            b.Info("B" + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        byte[] raw = File.ReadAllBytes(file);
        Assert.Equal([0xEF, 0xBB, 0xBF], raw[..3]);
        var lines = File.ReadAllLines(file);
        Assert.Equal(40, lines.Length);
        Assert.Contains(lines, l => l.EndsWith("A19 çğış", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.EndsWith("B19", StringComparison.Ordinal));
        Assert.Equal(20, a.Lines.Count);
    }

    [Fact]
    public void Large_log_is_rotated()
    {
        using var t = new TempDir();
        string file = Path.Combine(t.Path, "DiskLensSetup.log");
        File.WriteAllBytes(file, new byte[Core.Logging.SetupLog.RotateBytes + 1]);
        using (var log = new Core.Logging.SetupLog(file)) log.Info("fresh");
        Assert.True(File.Exists(Path.Combine(t.Path, "DiskLensSetup.1.log")));
        Assert.Single(File.ReadAllLines(file));
    }
}

public sealed class PackToolTests
{
    [Fact]
    public void Pack_builds_and_self_verifies_with_the_real_setup_stub()
    {
        string stub = Path.Combine(AppContext.BaseDirectory, "DiskLensSetup.exe");
        Assert.True(File.Exists(stub), "DiskLensSetup.exe (apphost) should be next to the tests");
        Assert.Empty(Core.Payload.PeManifest.CheckSetupManifest(Core.Payload.PeManifest.TryRead(stub)));
        using var t = new TempDir();
        string app = t.Sub("app");
        File.WriteAllText(Path.Combine(app, "DiskLens.exe"), "fake app");
        File.WriteAllText(Path.Combine(app, "a.dll"), new string('a', 100_000));
        string output = Path.Combine(t.Path, "dist", "DiskLensSetup.exe");
        var sw = new StringWriter();
        var r = Pack.Program.Run(Pack.PackOptions.Parse(["--app", app, "--setup", stub, "--out", output, "--version", "1.0.0", "--quality", "5", "--window", "20"]), sw);
        Assert.Equal(2, r.Files);
        Assert.Equal(new FileInfo(stub).Length, r.StubBytes);
        Assert.True(File.Exists(output + ".sha256"));
        Assert.StartsWith(r.Sha256 + "  DiskLensSetup.exe", File.ReadAllText(output + ".sha256"), StringComparison.Ordinal);
        Assert.Contains("SHA-256", sw.ToString(), StringComparison.Ordinal);
        Assert.True(Core.Payload.SetupPackage.HasOverlay(output));
        // Packing an already packed exe is refused.
        Assert.Throws<InvalidDataException>(() => Pack.Program.Run(Pack.PackOptions.Parse(["--app", app, "--setup", output, "--out", output + "2"]), TextWriter.Null));
    }
}
