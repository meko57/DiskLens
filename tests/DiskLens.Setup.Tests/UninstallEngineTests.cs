using DiskLens.Setup.Core;
using DiskLens.Setup.Core.Engine;
using DiskLens.Setup.Core.Processes;
using DiskLens.Setup.Core.Registry;
using DiskLens.Setup.Core.Shell;

namespace DiskLens.Setup.Tests;

public sealed class UninstallEngineTests
{
    private static string Command(string exe) => "\"" + exe + "\" \"%V\"";

    private static void AddVerb(IRegistry reg, string target, string exe)
    {
        string key = SetupConstants.ShellVerbKeyPath(target);
        reg.SetValue(key, RegValue.String("", "DiskLens ile tara"));
        reg.SetValue(key, RegValue.String("Icon", "\"" + exe + "\",0"));
        reg.SetValue(key + "\\command", RegValue.String("", Command(exe)));
    }

    [Fact]
    public void Removes_only_our_files_keys_and_shortcuts()
    {
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0", ("a.dll", "A"), ("sub/b.dat", "B")), desktop: true);
        string dir = bed.InstallDir;
        string exe = Path.Combine(dir, "DiskLens.exe");
        var reg = bed.Registry;
        // Explorer verb as the app registers it: two point into the install, one was taken over by another copy.
        AddVerb(reg, "Directory", exe);
        AddVerb(reg, @"Directory\Background", exe);
        AddVerb(reg, "Drive", @"C:\Other\DiskLens\DiskLens.exe");
        reg.SetValue(@"Software\Classes\Directory\shell\OtherTool\command", RegValue.String("", "\"C:\\tool.exe\" \"%V\""));
        reg.SetValue(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\DiskLens2", RegValue.String("DisplayName", "Not us"));
        // A foreign desktop shortcut with our name.
        var links = new ShellLinkShortcutService();
        File.Delete(bed.Env.DesktopShortcut);
        string notepad = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        links.Create(bed.Env.DesktopShortcut, notepad, Environment.SystemDirectory, notepad, 0, "foreign");
        string otherLink = Path.Combine(bed.Env.StartMenuDir, "Other.lnk");
        links.Create(otherLink, exe, dir, exe, 0, "user's own link");

        var result = new UninstallEngine(bed.Ctx).Uninstall(dir, removeSettings: false);

        Assert.True(result.FolderRemoved);
        Assert.False(Directory.Exists(dir));
        Assert.False(File.Exists(bed.Env.StartMenuShortcut));
        Assert.True(File.Exists(bed.Env.DesktopShortcut));
        Assert.True(File.Exists(otherLink));
        Assert.False(reg.KeyExists(SetupConstants.ShellVerbKeyPath("Directory")));
        Assert.False(reg.KeyExists(SetupConstants.ShellVerbKeyPath(@"Directory\Background")));
        Assert.Equal(Command(@"C:\Other\DiskLens\DiskLens.exe"), reg.GetString(SetupConstants.ShellVerbKeyPath("Drive") + "\\command", ""));
        Assert.True(reg.KeyExists(@"Software\Classes\Directory\shell\OtherTool"));
        Assert.Null(reg.GetValues(SetupConstants.UninstallKeyPath));
        Assert.Equal("Not us", reg.GetString(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\DiskLens2", "DisplayName"));
    }

    [Fact]
    public void Unknown_files_keep_the_folder()
    {
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0", ("a.dll", "A"), ("sub/b.dat", "B")));
        string dir = bed.InstallDir;
        File.WriteAllText(Path.Combine(dir, "user.txt"), "mine");
        Directory.CreateDirectory(Path.Combine(dir, "sub", "mine"));
        File.WriteAllText(Path.Combine(dir, "sub", "mine", "keep.txt"), "keep");

        var result = new UninstallEngine(bed.Ctx).Uninstall(dir, removeSettings: false);
        Assert.False(result.FolderRemoved);
        Assert.Equal(["sub\\mine\\keep.txt", "user.txt"], result.UnknownLeftovers.Order(StringComparer.OrdinalIgnoreCase).ToArray());
        // The user's files plus the (hidden) former-install marker that lets the next setup use the folder again.
        Assert.Equal([SetupConstants.FormerInstallMarkerName, "sub\\mine\\keep.txt", "user.txt"],
            Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(dir, f)).Order(StringComparer.OrdinalIgnoreCase).ToArray());
        Assert.True(File.GetAttributes(Path.Combine(dir, SetupConstants.FormerInstallMarkerName)).HasFlag(FileAttributes.Hidden));
        Assert.Null(bed.Registry.GetValues(SetupConstants.UninstallKeyPath));
        Assert.Null(new UninstallEngine(bed.Ctx).FindRegisteredInstall());
        Assert.Equal(SetupExitCode.NotInstalled, Assert.Throws<SetupException>(() => new UninstallEngine(bed.Ctx).Inspect(dir)).Code);
    }

    [Fact]
    public void Install_outside_the_test_root_is_never_touched()
    {
        // safety-2: Uninstall.exe --test-root X (or --target outside X) used to delete a real install.
        using var other = new TestBed();
        other.Install(other.Package("1.0.0", ("a.dll", "A")));
        string before = other.Snapshot();
        using var bed = new TestBed();
        var engine = new UninstallEngine(bed.Ctx);
        var ex = Assert.Throws<SetupException>(() => engine.Uninstall(other.InstallDir, removeSettings: true));
        Assert.Equal(SetupExitCode.NotInstalled, ex.Code);
        Assert.Contains("outside the test root", ex.Message, StringComparison.Ordinal);
        Assert.Throws<SetupException>(() => engine.Inspect(other.InstallDir));
        // A registry entry of this test root pointing outside it is ignored too.
        bed.Registry.SetValue(SetupConstants.UninstallKeyPath, RegValue.String("InstallLocation", other.InstallDir));
        Assert.Null(engine.FindRegisteredInstall());
        Assert.Equal(before, other.Snapshot());
    }

    [Fact]
    public void Remove_settings_never_deletes_a_settings_folder_that_is_the_install_folder()
    {
        // safety-5: an install inside %LOCALAPPDATA%\DiskLens (made before the validator refused it) with a user file.
        using var bed = new TestBed();
        string dir = bed.Env.LocalSettingsDir;
        Directory.CreateDirectory(Path.Combine(dir, "MyNotes"));
        File.WriteAllText(Path.Combine(dir, "DiskLens.exe"), "exe");
        File.WriteAllText(Path.Combine(dir, "Uninstall.exe"), "stub");
        File.WriteAllText(Path.Combine(dir, "MyNotes", "important.txt"), "keep");
        new InstallManifest { Version = "1.0.0", Files = ["DiskLens.exe", "Uninstall.exe"] }.Write(dir);
        Directory.CreateDirectory(bed.Env.RoamingSettingsDir);
        File.WriteAllText(Path.Combine(bed.Env.RoamingSettingsDir, "settings.json"), "{}");

        var result = new UninstallEngine(bed.Ctx).Uninstall(dir, removeSettings: true);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(dir, "MyNotes", "important.txt")));
        Assert.False(File.Exists(Path.Combine(dir, "DiskLens.exe")));
        Assert.False(result.SettingsRemoved);                          // the overlapping one was left alone...
        Assert.False(Directory.Exists(bed.Env.RoamingSettingsDir));    // ...the other one was removed
        Assert.Contains(bed.Log.Lines, l => l.Contains("overlaps the install folder", StringComparison.Ordinal));
    }

    [Fact]
    public void Foreign_shortcuts_that_existed_before_the_install_survive_install_and_uninstall()
    {
        // safety-3: the install used to overwrite them silently, and the uninstall then deleted them.
        using var bed = new TestBed();
        var links = new ShellLinkShortcutService();
        string portable = Path.Combine(bed.Temp.Sub("Portable"), "DiskLens.exe");
        File.WriteAllText(portable, "portable copy");
        links.Create(bed.Env.DesktopShortcut, portable, Path.GetDirectoryName(portable)!, portable, 0, "my portable DiskLens");
        links.Create(bed.Env.StartMenuShortcut, portable, Path.GetDirectoryName(portable)!, portable, 0, "my portable DiskLens");
        byte[] desktopBefore = File.ReadAllBytes(bed.Env.DesktopShortcut);
        string pkg = bed.Package("1.0.0");
        Assert.False(bed.Plan(pkg).DesktopShortcutDefault); // not offered: it could not be created anyway

        bed.Install(pkg, desktop: true);
        Assert.Equal(portable, links.TryGetTarget(bed.Env.DesktopShortcut), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(portable, links.TryGetTarget(bed.Env.StartMenuShortcut), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(desktopBefore, File.ReadAllBytes(bed.Env.DesktopShortcut));
        Assert.Contains(bed.Log.Lines, l => l.Contains("Kept foreign shortcut", StringComparison.Ordinal));

        new UninstallEngine(bed.Ctx).Uninstall(bed.InstallDir, removeSettings: false);
        Assert.Equal(portable, links.TryGetTarget(bed.Env.DesktopShortcut), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(portable, links.TryGetTarget(bed.Env.StartMenuShortcut), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Running_uninstaller_is_moved_out_of_the_install_folder()
    {
        // lifecycle-1: the parent Uninstall.exe now waits for the relocated copy, so its image is running while the copy
        // finishes; it cannot be deleted but can be renamed into the copy's own folder (removed later with that folder).
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0", ("a.dll", "A")));
        string dir = bed.InstallDir;
        string uninstaller = Path.Combine(dir, SetupConstants.UninstallExeName);
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), uninstaller, overwrite: true);
        using var running = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uninstaller, "-n 60 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = bed.Root,
        })!;
        try
        {
            Assert.False(FileOps.TryDeleteFile(uninstaller, null, attempts: 1)); // a running image cannot be deleted
            string park = bed.Temp.Sub(@"root\Temp\DiskLensUninstall-0123abcd");
            var ctx = new SetupContext(bed.Env, bed.Log) { Processes = new NativeProcessSource(), IgnoredPids = [running.Id] };
            var result = new UninstallEngine(ctx) { RunningUninstallerParkDir = park }.Uninstall(dir, removeSettings: false);
            Assert.True(result.FolderRemoved);
            Assert.False(Directory.Exists(dir));
            Assert.Single(Directory.GetFiles(park, "parent-*-Uninstall.exe"));
            Assert.False(running.HasExited);
        }
        finally
        {
            if (!running.HasExited) running.Kill();
            running.WaitForExit();
        }
    }

    [Fact]
    public void Running_uninstaller_blocks_when_it_is_not_the_waiting_parent()
    {
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0"));
        bed.Processes.List.Add(new ProcessEntry(321, "Uninstall", Path.Combine(bed.InstallDir, SetupConstants.UninstallExeName), false));
        Assert.Equal(SetupExitCode.AppRunning, Assert.Throws<SetupException>(() => new UninstallEngine(bed.Ctx).Uninstall(bed.InstallDir, false)).Code);
        var ctx = new SetupContext(bed.Env, bed.Log) { Processes = bed.Processes, IgnoredPids = [321] };
        Assert.True(new UninstallEngine(ctx).Uninstall(bed.InstallDir, false).FolderRemoved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Settings_are_removed_only_on_request(bool remove)
    {
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0"));
        Directory.CreateDirectory(bed.Env.RoamingSettingsDir);
        File.WriteAllText(Path.Combine(bed.Env.RoamingSettingsDir, "settings.json"), "{}");
        Directory.CreateDirectory(Path.Combine(bed.Env.LocalSettingsDir, "crash"));
        File.WriteAllText(Path.Combine(bed.Env.LocalSettingsDir, "crash", "crash-1.txt"), "x");

        var result = new UninstallEngine(bed.Ctx).Uninstall(bed.InstallDir, removeSettings: remove);
        Assert.Equal(remove, result.SettingsRemoved);
        Assert.Equal(!remove, Directory.Exists(bed.Env.RoamingSettingsDir));
        Assert.Equal(!remove, Directory.Exists(bed.Env.LocalSettingsDir));
        Assert.True(Directory.Exists(Path.Combine(bed.Root, "AppData", "Roaming"))); // only DiskLens's own folder goes
    }

    [Fact]
    public void Uninstall_key_pointing_elsewhere_is_left_alone()
    {
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0"));
        bed.Registry.SetValue(SetupConstants.UninstallKeyPath, RegValue.String("InstallLocation", @"D:\Somewhere\Else"));
        new UninstallEngine(bed.Ctx).Uninstall(bed.InstallDir, removeSettings: false);
        Assert.Equal(@"D:\Somewhere\Else", bed.Registry.GetString(SetupConstants.UninstallKeyPath, "InstallLocation"));
    }

    [Fact]
    public void Running_app_blocks_uninstall()
    {
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0"));
        string before = bed.Snapshot();
        bed.Processes.List.Add(new ProcessEntry(777, "DiskLens", Path.Combine(bed.InstallDir, "DiskLens.exe"), false));
        var ex = Assert.Throws<SetupException>(() => new UninstallEngine(bed.Ctx).Uninstall(bed.InstallDir, true));
        Assert.Equal(SetupExitCode.AppRunning, ex.Code);
        Assert.Equal(before, bed.Snapshot());
    }

    [Fact]
    public void Locked_file_keeps_the_install_registered_so_uninstall_can_be_repeated()
    {
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0", ("a.dll", "A")));
        string locked = Path.Combine(bed.InstallDir, "a.dll");
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var ex = Assert.Throws<SetupException>(() => new UninstallEngine(bed.Ctx).Uninstall(bed.InstallDir, false));
            Assert.Equal(Core.Text.StringId.ErrorPartialUninstall, ex.MessageId);
        }
        Assert.True(File.Exists(Path.Combine(bed.InstallDir, SetupConstants.UninstallExeName)));
        Assert.NotNull(InstallManifest.TryRead(bed.InstallDir));
        Assert.NotNull(bed.Registry.GetValues(SetupConstants.UninstallKeyPath));
        Assert.True(File.Exists(bed.Env.StartMenuShortcut));
        // Second attempt succeeds.
        Assert.True(new UninstallEngine(bed.Ctx).Uninstall(bed.InstallDir, false).FolderRemoved);
    }

    [Fact]
    public void Tampered_manifest_cannot_delete_outside_the_install()
    {
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0"));
        string victim = Path.Combine(bed.Root, "victim.txt");
        File.WriteAllText(victim, "keep me");
        var m = InstallManifest.TryRead(bed.InstallDir)!;
        m.Files.Add(@"..\..\victim.txt");
        m.Files.Add(victim);
        m.Write(bed.InstallDir);
        new UninstallEngine(bed.Ctx).Uninstall(bed.InstallDir, false);
        Assert.Equal("keep me", File.ReadAllText(victim));
    }

    [Fact]
    public void Not_an_install_is_refused()
    {
        using var bed = new TestBed();
        string dir = bed.Temp.Sub("root\\notinstalled");
        File.WriteAllText(Path.Combine(dir, "x.txt"), "x");
        var ex = Assert.Throws<SetupException>(() => new UninstallEngine(bed.Ctx).Uninstall(dir, true));
        Assert.Equal(SetupExitCode.NotInstalled, ex.Code);
        Assert.True(File.Exists(Path.Combine(dir, "x.txt")));
        Assert.Null(new UninstallEngine(bed.Ctx).FindRegisteredInstall());
    }

    [Fact]
    public void Registered_install_is_found()
    {
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0"));
        Assert.Equal(bed.InstallDir, new UninstallEngine(bed.Ctx).FindRegisteredInstall());
    }
}
