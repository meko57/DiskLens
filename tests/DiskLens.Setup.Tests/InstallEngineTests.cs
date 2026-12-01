using DiskLens.Setup.Core;
using DiskLens.Setup.Core.Engine;
using DiskLens.Setup.Core.Payload;
using DiskLens.Setup.Core.Processes;
using DiskLens.Setup.Core.Registry;
using DiskLens.Setup.Core.Shell;
using DiskLens.Setup.Core.Text;
using Microsoft.Win32;

namespace DiskLens.Setup.Tests;

public sealed class InstallEngineTests
{
    [Fact]
    public void Fresh_install_into_an_empty_test_root()
    {
        using var bed = new TestBed();
        string pkg = bed.Package("1.0.0", ("a.dll", "AAA"), ("sub/b.dat", "BBB"));
        var plan = bed.Plan(pkg);
        Assert.Equal(InstallKind.Fresh, plan.Kind);
        Assert.Equal(bed.InstallDir, plan.TargetDir);
        Assert.True(plan.DesktopShortcutDefault);

        var result = bed.Install(pkg, desktop: true);
        string dir = bed.InstallDir;
        Assert.Equal(dir, result.InstallDir);
        Assert.Equal("exe 1.0.0", File.ReadAllText(Path.Combine(dir, "DiskLens.exe")));
        Assert.Equal("BBB", File.ReadAllText(Path.Combine(dir, "sub", "b.dat")));
        Assert.Equal(Packages.Stub, File.ReadAllBytes(Path.Combine(dir, SetupConstants.UninstallExeName)));
        Assert.False(File.Exists(Path.Combine(dir, SetupConstants.StagingMarkerName)));

        var im = InstallManifest.TryRead(dir)!;
        Assert.Equal("1.0.0", im.Version);
        Assert.True(im.DesktopShortcut);
        Assert.Equal(["a.dll", "DiskLens.exe", "sub\\b.dat", "Uninstall.exe"], im.Files.Order(StringComparer.OrdinalIgnoreCase).ToArray());

        var reg = bed.Registry;
        string key = SetupConstants.UninstallKeyPath;
        Assert.Equal("DiskLens", reg.GetString(key, "DisplayName"));
        Assert.Equal("1.0.0", reg.GetString(key, "DisplayVersion"));
        Assert.Equal("DiskLens", reg.GetString(key, "Publisher"));
        Assert.Equal(dir + "\\DiskLens.exe,0", reg.GetString(key, "DisplayIcon"));
        Assert.Equal(dir, reg.GetString(key, "InstallLocation"));
        Assert.Equal("\"" + dir + "\\Uninstall.exe\"", reg.GetString(key, "UninstallString"));
        Assert.Equal("\"" + dir + "\\Uninstall.exe\" --silent", reg.GetString(key, "QuietUninstallString"));
        Assert.Equal("20261119", reg.GetString(key, "InstallDate"));
        var size = reg.GetValue(key, "EstimatedSize")!;
        Assert.Equal(RegistryValueKind.DWord, size.Kind);
        Assert.True((int)size.Data >= 1);
        Assert.Equal(1, (int)reg.GetValue(key, "NoModify")!.Data);
        Assert.Equal(1, (int)reg.GetValue(key, "NoRepair")!.Data);
        Assert.Equal(RegistryValueKind.DWord, reg.GetValue(key, "NoRepair")!.Kind);

        var links = new ShellLinkShortcutService();
        Assert.Equal(Path.Combine(dir, "DiskLens.exe"), links.TryGetTarget(bed.Env.StartMenuShortcut), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Path.Combine(dir, "DiskLens.exe"), links.TryGetTarget(bed.Env.DesktopShortcut), StringComparer.OrdinalIgnoreCase);

        // Nothing besides the install, the shortcuts and the fake registry; no staging leftovers.
        Assert.Equal(["Desktop", "Programs", "registry.json", "StartMenu"],
            Directory.EnumerateFileSystemEntries(bed.Root).Select(p => Path.GetFileName(p)).Order(StringComparer.OrdinalIgnoreCase).ToArray());
        Assert.Equal(["DiskLens"], Directory.EnumerateFileSystemEntries(Path.Combine(bed.Root, "Programs")).Select(p => Path.GetFileName(p)).ToArray());
    }

    [Fact]
    public void Install_without_desktop_shortcut()
    {
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0"), desktop: false);
        Assert.True(File.Exists(bed.Env.StartMenuShortcut));
        Assert.False(File.Exists(bed.Env.DesktopShortcut));
        Assert.False(Directory.Exists(bed.Env.DesktopDir));
        // On the next run the checkbox defaults to "no desktop shortcut".
        Assert.False(bed.Plan(bed.Package("1.1.0")).DesktopShortcutDefault);
    }

    [Fact]
    public void Upgrade_removes_old_files_and_keeps_user_files()
    {
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0", ("a.dll", "A1"), ("old.dll", "OLD"), ("sub/x.dat", "X1")));
        string dir = bed.InstallDir;
        File.WriteAllText(Path.Combine(dir, "user.txt"), "mine");
        Directory.CreateDirectory(Path.Combine(dir, "notes", "deep"));
        File.WriteAllText(Path.Combine(dir, "notes", "deep", "n.txt"), "note");
        Directory.CreateDirectory(Path.Combine(dir, "emptyUserDir"));

        string v2 = bed.Package("2.0.0", ("a.dll", "A2"), ("new.dll", "NEW"));
        var plan = bed.Plan(v2);
        Assert.Equal(InstallKind.Upgrade, plan.Kind);
        Assert.Equal("1.0.0", plan.ExistingVersion);
        var result = bed.Install(v2);
        Assert.Equal("1.0.0", result.PreviousVersion);
        Assert.False(result.OldFolderLeftBehind);

        Assert.Equal("A2", File.ReadAllText(Path.Combine(dir, "a.dll")));
        Assert.Equal("NEW", File.ReadAllText(Path.Combine(dir, "new.dll")));
        Assert.False(File.Exists(Path.Combine(dir, "old.dll")));
        Assert.False(Directory.Exists(Path.Combine(dir, "sub")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(dir, "user.txt")));
        Assert.Equal("note", File.ReadAllText(Path.Combine(dir, "notes", "deep", "n.txt")));
        Assert.True(Directory.Exists(Path.Combine(dir, "emptyUserDir")));
        Assert.Equal("2.0.0", InstallManifest.TryRead(dir)!.Version);
        Assert.DoesNotContain("user.txt", InstallManifest.TryRead(dir)!.Files);
        Assert.Equal("2.0.0", bed.Registry.GetString(SetupConstants.UninstallKeyPath, "DisplayVersion"));
        Assert.Equal(["DiskLens"], Directory.EnumerateFileSystemEntries(Path.Combine(bed.Root, "Programs")).Select(p => Path.GetFileName(p)).ToArray());
    }

    [Fact]
    public void Reinstall_and_downgrade_are_classified()
    {
        using var bed = new TestBed();
        bed.Install(bed.Package("2.0.0"));
        Assert.Equal(InstallKind.Reinstall, bed.Plan(bed.Package("2.0.0")).Kind);
        string old = bed.Package("1.5.0");
        Assert.Equal(InstallKind.Downgrade, bed.Plan(old).Kind);
        var ex = Assert.Throws<SetupException>(() => bed.Install(old));
        Assert.Equal(SetupExitCode.DowngradeRefused, ex.Code);
        Assert.Equal("2.0.0", InstallManifest.TryRead(bed.InstallDir)!.Version);
        bed.Install(old, allowDowngrade: true);
        Assert.Equal("1.5.0", InstallManifest.TryRead(bed.InstallDir)!.Version);
    }

    [Fact]
    public void Failure_mid_extract_rolls_back_a_fresh_install()
    {
        int n = 0;
        using var bed = new TestBed(new SetupHooks { AfterFileExtracted = _ => { if (++n == 2) throw new IOException("injected disk error"); } });
        string pkg = bed.Package("1.0.0", ("a.dll", "A"), ("b.dll", "B"), ("c.dll", "C"));
        string before = bed.Snapshot();
        var ex = Assert.Throws<SetupException>(() => bed.Install(pkg));
        Assert.Equal(SetupExitCode.Error, ex.Code);
        Assert.Contains("injected", ex.Message, StringComparison.Ordinal);
        Assert.Equal(before, bed.Snapshot());
        Assert.False(Directory.Exists(Path.Combine(bed.Root, "Programs")));
    }

    [Fact]
    public void Failure_mid_extract_rolls_back_an_upgrade_exactly()
    {
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0", ("a.dll", "A1"), ("old.dll", "OLD")));
        File.WriteAllText(Path.Combine(bed.InstallDir, "user.txt"), "mine");
        string before = bed.Snapshot();
        int n = 0;
        bed.NewContext(new SetupHooks { AfterFileExtracted = _ => { if (++n == 2) throw new InvalidOperationException("injected"); } });
        Assert.Throws<SetupException>(() => bed.Install(bed.Package("2.0.0", ("a.dll", "A2"), ("new.dll", "NEW"))));
        Assert.Equal(before, WithoutPackages(bed));
    }

    [Theory]
    [InlineData("BeforeSwap")]
    [InlineData("AfterRegistry")]
    public void Failure_after_staging_restores_the_previous_install_registry_and_shortcuts(string where)
    {
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0", ("a.dll", "A1")), desktop: false);
        string before = bed.Snapshot();
        Action boom = () => throw new IOException("injected " + where);
        bed.NewContext(where == "BeforeSwap" ? new SetupHooks { BeforeSwap = boom } : new SetupHooks { AfterRegistry = boom });
        Assert.Throws<SetupException>(() => bed.Install(bed.Package("2.0.0", ("a.dll", "A2")), desktop: true));
        Assert.Equal(before, WithoutPackages(bed));
        Assert.Equal("1.0.0", bed.Registry.GetString(SetupConstants.UninstallKeyPath, "DisplayVersion"));
        Assert.False(File.Exists(bed.Env.DesktopShortcut));
    }

    [Fact]
    public void Failure_after_registry_on_a_fresh_install_leaves_nothing()
    {
        using var bed = new TestBed(new SetupHooks { AfterRegistry = () => throw new IOException("injected") });
        string pkg = bed.Package("1.0.0");
        string before = bed.Snapshot();
        Assert.Throws<SetupException>(() => bed.Install(pkg));
        Assert.Equal(before, bed.Snapshot());
        Assert.Null(bed.Registry.GetValues(SetupConstants.UninstallKeyPath));
    }

    [Fact]
    public void Cancel_rolls_back_to_the_previous_state()
    {
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0", ("a.dll", "A1")));
        string before = bed.Snapshot();
        using var cts = new CancellationTokenSource();
        bed.NewContext(new SetupHooks { AfterFileExtracted = _ => cts.Cancel() });
        Assert.Throws<OperationCanceledException>(() => bed.Install(bed.Package("2.0.0", ("a.dll", "A2"), ("b.dll", "B"), ("c.dll", "C")), ct: cts.Token));
        Assert.Equal(before, WithoutPackages(bed));
    }

    [Fact]
    public void Running_app_blocks_the_swap_and_nothing_changes()
    {
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0"));
        string before = bed.Snapshot();
        bed.Processes.List.Add(new ProcessEntry(4242, "DiskLens", Path.Combine(bed.InstallDir, "DiskLens.exe"), false));
        var ex = Assert.Throws<SetupException>(() => bed.Install(bed.Package("2.0.0")));
        Assert.Equal(SetupExitCode.AppRunning, ex.Code);
        Assert.Equal(before, WithoutPackages(bed));
    }

    [Fact]
    public void Not_enough_space_is_refused_before_anything_is_written()
    {
        using var bed = new TestBed(freeBytes: 1000);
        string pkg = bed.Package("1.0.0");
        string before = bed.Snapshot();
        var ex = Assert.Throws<SetupException>(() => bed.Install(pkg));
        Assert.Equal(SetupExitCode.NotEnoughSpace, ex.Code);
        Assert.Equal(before, bed.Snapshot());
    }

    [Fact]
    public void Foreign_non_empty_dir_is_refused_and_untouched()
    {
        using var bed = new TestBed();
        string foreign = Path.Combine(bed.Root, "Mine");
        Directory.CreateDirectory(foreign);
        File.WriteAllText(Path.Combine(foreign, "thesis.docx"), "precious");
        string before = bed.Snapshot();
        var ex = Assert.Throws<SetupException>(() => bed.Install(bed.Package("1.0.0"), dir: foreign));
        Assert.Equal(SetupExitCode.InvalidTargetDir, ex.Code);
        Assert.Equal(StringId.DirReasonForeign, ex.ReasonId);
        Assert.Equal(before, WithoutPackages(bed));
    }

    [Fact]
    public void Custom_dir_empty_or_missing_is_accepted_and_reused_on_upgrade()
    {
        using var bed = new TestBed();
        string custom = Path.Combine(bed.Root, "Apps", "DL");
        Directory.CreateDirectory(custom);
        bed.Install(bed.Package("1.0.0"), dir: custom);
        Assert.True(File.Exists(Path.Combine(custom, "DiskLens.exe")));
        Assert.Equal(custom, bed.Registry.GetString(SetupConstants.UninstallKeyPath, "InstallLocation"));
        // No --dir on the next run: the registered location is used.
        Assert.Equal(custom, bed.Plan(bed.Package("1.1.0")).TargetDir);
        Assert.False(Directory.Exists(bed.InstallDir));
    }

    [Fact]
    public void Stale_siblings_are_cleaned_and_foreign_ones_kept()
    {
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0"));
        string programs = Path.Combine(bed.Root, "Programs");
        string staleNew = Path.Combine(programs, "DiskLens.new-0123abcd");
        Directory.CreateDirectory(staleNew);
        File.WriteAllText(Path.Combine(staleNew, SetupConstants.StagingMarkerName), "");
        File.WriteAllText(Path.Combine(staleNew, "half.dll"), "x");
        string staleOld = Path.Combine(programs, "DiskLens.old-89abcdef");
        Directory.CreateDirectory(staleOld);
        new InstallManifest { Version = "0.9.0", Files = ["DiskLens.exe"] }.Write(staleOld);
        string emptyNew = Path.Combine(programs, "DiskLens.new-00000000");
        Directory.CreateDirectory(emptyNew);
        string foreignPattern = Path.Combine(programs, "DiskLens.old-01234567");
        Directory.CreateDirectory(foreignPattern);
        File.WriteAllText(Path.Combine(foreignPattern, "user.txt"), "not ours");
        string notPattern = Path.Combine(programs, "DiskLens.new-zzzzzzzz");
        Directory.CreateDirectory(notPattern);

        bed.Install(bed.Package("1.1.0"));
        Assert.False(Directory.Exists(staleNew));
        Assert.False(Directory.Exists(staleOld));
        Assert.False(Directory.Exists(emptyNew));
        Assert.True(File.Exists(Path.Combine(foreignPattern, "user.txt")));
        Assert.True(Directory.Exists(notPattern));
    }

    [Fact]
    public void Crashed_swap_is_recovered_from_the_old_copy()
    {
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0"));
        // Simulate a crash between "rename dir → .old-" and "rename staging → dir".
        Directory.Move(bed.InstallDir, bed.InstallDir + ".old-a1b2c3d4");
        StaleCleanup.Run(bed.InstallDir, bed.Log);
        Assert.Equal("1.0.0", InstallManifest.TryRead(bed.InstallDir)!.Version);
        Assert.False(Directory.Exists(bed.InstallDir + ".old-a1b2c3d4"));
    }

    [Fact]
    public void Corrupt_package_is_rejected_before_touching_the_disk()
    {
        using var bed = new TestBed();
        string pkgPath = bed.Package("1.0.0", ("a.dll", new string('q', 10000)));
        using var pkg = SetupPackage.TryOpen(pkgPath, out _)!;
        var engine = new InstallEngine(bed.Ctx);
        var plan = engine.Plan(pkg, pkg.ReadManifest(), null);
        byte[] bytes = File.ReadAllBytes(pkgPath);
        pkg.Dispose();
        bytes[Packages.Stub.Length + 40] ^= 0xFF;
        File.WriteAllBytes(pkgPath, bytes);
        using var corrupted = SetupPackage.TryOpen(pkgPath, out _)!;
        string before = bed.Snapshot();
        Assert.Equal(SetupExitCode.CorruptPayload, Assert.Throws<SetupException>(() => engine.Install(corrupted, plan, true, false)).Code);
        Assert.Equal(before, bed.Snapshot());
    }

    [Fact]
    public void Every_test_root_location_is_inside_the_root()
    {
        using var bed = new TestBed();
        foreach (string p in bed.Env.WritableLocations())
            Assert.True(Core.Locations.SetupEnvironment.IsSameOrUnder(p, bed.Root), p + " is outside " + bed.Root);
        Assert.Contains("-test-", bed.Env.MutexName, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => Core.Locations.SetupEnvironment.CreateForTestRoot(bed.Root, logOverride: @"C:\elsewhere.log"));
        Assert.Throws<ArgumentException>(() => Core.Locations.SetupEnvironment.CreateForTestRoot("relative"));
    }

    [Fact]
    public void Install_and_uninstall_touch_nothing_outside_the_test_root()
    {
        using var bed = new TestBed();
        var outside = Directory.EnumerateFileSystemEntries(bed.Temp.Path).Select(p => Path.GetFileName(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string pkg = bed.Package("1.0.0", ("a.dll", "A"));
        outside.UnionWith(Directory.EnumerateFileSystemEntries(bed.Temp.Path).Select(p => Path.GetFileName(p)));
        bed.Install(pkg);
        new UninstallEngine(bed.Ctx).Uninstall(bed.InstallDir, removeSettings: true);
        Assert.Equal(outside.Order(StringComparer.OrdinalIgnoreCase), Directory.EnumerateFileSystemEntries(bed.Temp.Path).Select(p => Path.GetFileName(p)).Order(StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void Folder_in_use_as_a_working_directory_gives_a_retryable_error_and_changes_nothing()
    {
        // lifecycle-2: a process whose current directory is inside the install folder blocks the rename to .old-.
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0", ("a.dll", "A1")));
        string before = bed.Snapshot();
        string v2 = bed.Package("2.0.0", ("a.dll", "A2"));
        using var holder = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "PING.EXE"), "-n 60 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.Combine(bed.InstallDir),
        })!;
        try
        {
            var ex = Assert.Throws<SetupException>(() => bed.Install(v2));
            Assert.Equal(SetupExitCode.AppRunning, ex.Code);
            Assert.Equal(StringId.ErrorFolderInUse, ex.MessageId);
            Assert.StartsWith("Kurulum klasörü başka bir program tarafından kullanılıyor", ex.Describe(SetupLanguage.Turkish), StringComparison.Ordinal);
            Assert.Equal(before, bed.Snapshot());
        }
        finally
        {
            if (!holder.HasExited) holder.Kill();
            holder.WaitForExit();
        }
        bed.Install(v2); // once the holder is gone the same install succeeds
        Assert.Equal("A2", File.ReadAllText(Path.Combine(bed.InstallDir, "a.dll")));
    }

    [Fact]
    public void Shortcuts_never_use_the_install_folder_as_working_directory()
    {
        using var bed = new TestBed();
        var recorder = new RecordingShortcuts();
        bed.NewContext(null);
        var ctx = new SetupContext(bed.Env, bed.Log) { Processes = bed.Processes, DiskSpace = bed.Disk, Shortcuts = recorder };
        string pkg = bed.Package("1.0.0");
        using (var p = SetupPackage.TryOpen(pkg, out _)!)
        {
            var engine = new InstallEngine(ctx);
            engine.Install(p, engine.Plan(p, p.ReadManifest(), null), desktopShortcut: true, allowDowngrade: false);
        }
        Assert.Equal(2, recorder.Created.Count);
        Assert.All(recorder.Created, c => Assert.Equal(bed.Env.AppWorkingDir, c.WorkingDirectory));
        Assert.All(recorder.Created, c => Assert.False(Core.Locations.SetupEnvironment.IsSameOrUnder(c.WorkingDirectory, bed.InstallDir)));
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Core.Locations.SetupEnvironment.CreateReal().AppWorkingDir, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Former_install_folder_with_user_files_is_reused_by_the_next_install()
    {
        // lifecycle-3: after an uninstall that kept user files, the default folder used to be refused as "foreign" (exit 6).
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0", ("a.dll", "A")));
        string dir = bed.InstallDir;
        File.WriteAllText(Path.Combine(dir, "my-notes.txt"), "notes");
        Assert.False(new UninstallEngine(bed.Ctx).Uninstall(dir, removeSettings: false).FolderRemoved);

        string pkg = bed.Package("1.0.0", ("a.dll", "A"));
        var plan = bed.Plan(pkg);
        Assert.Equal(TargetDirState.FormerInstall, plan.Target.State);
        Assert.Equal(InstallKind.Fresh, plan.Kind);
        Assert.Equal(dir, plan.TargetDir);
        bed.Install(pkg);
        Assert.Equal("notes", File.ReadAllText(Path.Combine(dir, "my-notes.txt")));
        Assert.False(File.Exists(Path.Combine(dir, SetupConstants.FormerInstallMarkerName)));
        Assert.Equal("1.0.0", InstallManifest.TryRead(dir)!.Version);
        Assert.DoesNotContain("my-notes.txt", InstallManifest.TryRead(dir)!.Files);
        Assert.Equal(["DiskLens"], Directory.EnumerateFileSystemEntries(Path.Combine(bed.Root, "Programs")).Select(p => Path.GetFileName(p)).ToArray());

        // A foreign folder without the marker is still refused.
        File.Delete(Path.Combine(dir, SetupConstants.InstallManifestName));
        Assert.Equal(StringId.DirReasonForeign, Assert.Throws<SetupException>(() => TargetDirValidator.Validate(dir, bed.Env)).ReasonId);
    }

    [Fact]
    public void Half_deleted_old_folder_keeps_its_marker_and_is_removed_by_the_next_run()
    {
        // lifecycle-4: a recursive delete that hit a locked file used to remove install-manifest.json first, leaving an
        // unrecognizable folder that no later run removed.
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0", ("a.dll", "A"), ("z.dll", "Z")));
        string stale = bed.InstallDir + ".old-0123abcd";
        Directory.CreateDirectory(stale);
        foreach (string f in Directory.GetFiles(bed.InstallDir)) File.Copy(f, Path.Combine(stale, Path.GetFileName(f)));
        using (new FileStream(Path.Combine(stale, "DiskLens.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            StaleCleanup.Run(bed.InstallDir, bed.Log);
            Assert.True(Directory.Exists(stale));
            Assert.True(File.Exists(Path.Combine(stale, SetupConstants.StagingMarkerName)));
            Assert.Equal([SetupConstants.StagingMarkerName, "DiskLens.exe"],
                Directory.GetFiles(stale).Select(p => Path.GetFileName(p)).Order(StringComparer.OrdinalIgnoreCase).ToArray());
        }
        StaleCleanup.Run(bed.InstallDir, bed.Log);
        Assert.False(Directory.Exists(stale));
        Assert.True(File.Exists(Path.Combine(bed.InstallDir, "DiskLens.exe")));
    }

    [Fact]
    public void Half_deleted_old_folder_is_never_recovered_as_the_install()
    {
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0"));
        string stale = bed.InstallDir + ".old-0123abcd";
        Directory.CreateDirectory(stale);
        new InstallManifest { Version = "0.9.0", Files = ["DiskLens.exe"] }.Write(stale);
        File.WriteAllBytes(Path.Combine(stale, SetupConstants.StagingMarkerName), []);
        new UninstallEngine(bed.Ctx).Uninstall(bed.InstallDir, false);
        StaleCleanup.Run(bed.InstallDir, bed.Log);
        Assert.False(Directory.Exists(bed.InstallDir));
        Assert.False(Directory.Exists(stale));
    }

    [Fact]
    public void Elevated_setup_leaves_stale_siblings_alone()
    {
        // safety-4: the siblings can be planted by any non-elevated process; an elevated setup never deletes them.
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0"));
        string stale = bed.InstallDir + ".new-0123abcd";
        Directory.CreateDirectory(stale);
        File.WriteAllBytes(Path.Combine(stale, SetupConstants.StagingMarkerName), []);
        var elevated = new SetupContext(bed.Env, bed.Log) { Processes = bed.Processes, DiskSpace = bed.Disk, IsElevated = true };
        using (var p = SetupPackage.TryOpen(bed.Package("1.1.0"), out _)!)
        {
            var engine = new InstallEngine(elevated);
            engine.Install(p, engine.Plan(p, p.ReadManifest(), null), false, false);
        }
        Assert.True(Directory.Exists(stale));
        Assert.Equal("1.1.0", InstallManifest.TryRead(bed.InstallDir)!.Version);
        StaleCleanup.Run(bed.InstallDir, bed.Log); // the next normal run cleans up
        Assert.False(Directory.Exists(stale));
    }

    [Fact]
    public void Settings_folders_are_refused_as_install_targets()
    {
        // safety-5: "Ayarlarımı da sil" deletes these recursively.
        using var bed = new TestBed();
        foreach (string p in new[] { bed.Env.LocalSettingsDir, bed.Env.RoamingSettingsDir, Path.Combine(bed.Env.RoamingSettingsDir, "sub") })
            Assert.Equal(StringId.DirReasonSettingsFolder, Assert.Throws<SetupException>(() => TargetDirValidator.Validate(p, bed.Env)).ReasonId);
        var ex = Assert.Throws<SetupException>(() => bed.Install(bed.Package("1.0.0"), dir: bed.Env.LocalSettingsDir));
        Assert.Equal(SetupExitCode.InvalidTargetDir, ex.Code);
    }

    [Fact]
    public void Folder_created_during_a_fresh_install_is_never_moved_aside()
    {
        // safety-6: the target was Missing at validation; a folder that appeared while extracting used to be renamed
        // to .old- and deleted with everything in it.
        string? dir = null;
        using var bed = new TestBed(new SetupHooks
        {
            BeforeSwap = () =>
            {
                Directory.CreateDirectory(dir!);
                File.WriteAllText(Path.Combine(dir!, "mine.txt"), "created by another program");
            },
        });
        dir = bed.InstallDir;
        var ex = Assert.Throws<SetupException>(() => bed.Install(bed.Package("1.0.0")));
        Assert.Equal(SetupExitCode.InvalidTargetDir, ex.Code);
        Assert.Equal("created by another program", File.ReadAllText(Path.Combine(dir, "mine.txt")));
        Assert.Equal(["mine.txt"], Directory.GetFileSystemEntries(dir).Select(p => Path.GetFileName(p)).ToArray());
        Assert.Equal(["DiskLens"], Directory.EnumerateFileSystemEntries(Path.Combine(bed.Root, "Programs")).Select(p => Path.GetFileName(p)).ToArray());
        Assert.Null(bed.Registry.GetValues(SetupConstants.UninstallKeyPath));
    }

    [Fact]
    public void User_files_added_or_changed_during_an_upgrade_are_kept()
    {
        using var bed = new TestBed();
        bed.Install(bed.Package("1.0.0", ("a.dll", "A1")));
        string dir = bed.InstallDir;
        File.WriteAllText(Path.Combine(dir, "user.txt"), "old content");
        bed.NewContext(new SetupHooks
        {
            BeforeSwap = () =>
            {
                File.WriteAllText(Path.Combine(dir, "late.txt"), "added while extracting");
                File.WriteAllText(Path.Combine(dir, "user.txt"), "new content, longer than before");
                Directory.CreateDirectory(Path.Combine(dir, "late-dir"));
            },
        });
        bed.Install(bed.Package("2.0.0", ("a.dll", "A2")));
        Assert.Equal("added while extracting", File.ReadAllText(Path.Combine(dir, "late.txt")));
        Assert.Equal("new content, longer than before", File.ReadAllText(Path.Combine(dir, "user.txt")));
        Assert.True(Directory.Exists(Path.Combine(dir, "late-dir")));
        Assert.Equal("A2", File.ReadAllText(Path.Combine(dir, "a.dll")));
        Assert.Equal(["DiskLens"], Directory.EnumerateFileSystemEntries(Path.Combine(bed.Root, "Programs")).Select(p => Path.GetFileName(p)).ToArray());
    }

    [Fact]
    public void Confirm_page_size_and_the_free_space_check_use_the_same_figure()
    {
        // packaging-ux-3: the confirm page left out the 32 MB margin the check adds.
        using var bed = new TestBed(freeBytes: 1000);
        string pkg = bed.Package("1.0.0");
        var plan = bed.Plan(pkg);
        var ex = Assert.Throws<SetupException>(() => bed.Install(pkg));
        Assert.Equal(SetupExitCode.NotEnoughSpace, ex.Code);
        Assert.Equal([plan.RequiredBytes, 1000L], ex.Sizes);
        Assert.True(plan.RequiredBytes > InstallEngine.SpaceMargin);
        Assert.Contains("1000 B", ex.Describe(SetupLanguage.Turkish), StringComparison.Ordinal);
    }

    /// <summary>Snapshot of the test root (packages live outside it, so this is just the root).</summary>
    private static string WithoutPackages(TestBed bed) => bed.Snapshot();
}

internal sealed class RecordingShortcuts : IShortcutService
{
    private readonly ShellLinkShortcutService _real = new();

    public List<(string Link, string Target, string WorkingDirectory)> Created { get; } = [];

    public void Create(string linkPath, string targetPath, string workingDirectory, string iconPath, int iconIndex, string description)
    {
        Created.Add((linkPath, targetPath, workingDirectory));
        _real.Create(linkPath, targetPath, workingDirectory, iconPath, iconIndex, description);
    }

    public string? TryGetTarget(string linkPath) => _real.TryGetTarget(linkPath);
}

public sealed class TargetDirTests
{
    [Theory]
    [InlineData("", StringId.DirReasonNotAbsolute)]
    [InlineData("relative\\dir", StringId.DirReasonNotAbsolute)]
    [InlineData("\\rooted\\no-drive", StringId.DirReasonNotAbsolute)]
    [InlineData("C:relative", StringId.DirReasonNotAbsolute)]
    [InlineData("\\\\server\\share\\DiskLens", StringId.DirReasonNetwork)]
    [InlineData("\\\\?\\C:\\DiskLens", StringId.DirReasonNetwork)]
    [InlineData("C:\\", StringId.DirReasonDriveRoot)]
    [InlineData("D:\\", StringId.DirReasonDriveRoot)]
    [InlineData("C:\\a\\..", StringId.DirReasonDriveRoot)]
    [InlineData("C:\\Apps\\DiskLens.", StringId.DirReasonInvalidName)]
    [InlineData("C:\\Apps \\DiskLens", StringId.DirReasonInvalidName)] // (a trailing space of the whole input is trimmed)
    [InlineData("C:\\Apps\\CON\\DiskLens", StringId.DirReasonInvalidName)]
    [InlineData("C:\\Apps\\a*b", StringId.DirReasonInvalidName)]
    public void Invalid_targets_are_refused(string path, StringId reason)
    {
        var env = Core.Locations.SetupEnvironment.CreateReal(); // read-only use: validation never writes
        var ex = Assert.Throws<SetupException>(() => TargetDirValidator.Validate(path, env));
        Assert.Equal(SetupExitCode.InvalidTargetDir, ex.Code);
        Assert.Equal(reason, ex.ReasonId);
    }

    [Fact]
    public void System_and_user_folders_are_refused()
    {
        var env = Core.Locations.SetupEnvironment.CreateReal();
        foreach (string p in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "DiskLens"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "DiskLens"),
                     Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                     Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                     Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                     Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                 })
        {
            var ex = Assert.Throws<SetupException>(() => TargetDirValidator.Validate(p, env));
            Assert.True(ex.ReasonId is StringId.DirReasonSystemFolder, p + " → " + ex.ReasonId);
        }
    }

    [Fact]
    public void Real_default_is_user_program_files()
    {
        var env = Core.Locations.SetupEnvironment.CreateReal();
        string expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "DiskLens");
        Assert.Equal(expected, env.DefaultInstallDir, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "DiskLens.lnk"), env.StartMenuShortcut, StringComparer.OrdinalIgnoreCase);
        Assert.IsType<WindowsRegistry>(env.Registry);
    }

    [Fact]
    public void Test_root_targets()
    {
        using var bed = new TestBed();
        Assert.Equal(StringId.DirReasonOutsideTestRoot,
            Assert.Throws<SetupException>(() => TargetDirValidator.Validate(@"C:\Users\Public\DiskLensX", bed.Env)).ReasonId);
        Assert.Equal(StringId.DirReasonSystemFolder,
            Assert.Throws<SetupException>(() => TargetDirValidator.Validate(Path.Combine(bed.Root, "Programs"), bed.Env)).ReasonId);
        string file = Path.Combine(bed.Root, "afile");
        File.WriteAllText(file, "x");
        Assert.Equal(StringId.DirReasonIsFile, Assert.Throws<SetupException>(() => TargetDirValidator.Validate(file, bed.Env)).ReasonId);
        Assert.Equal(TargetDirState.Missing, TargetDirValidator.Validate(Path.Combine(bed.Root, "new"), bed.Env).State);
        string empty = bed.Temp.Sub("root\\empty");
        Assert.Equal(TargetDirState.Empty, TargetDirValidator.Validate(empty + "\\", bed.Env).State);
    }
}
