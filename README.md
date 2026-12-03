# DiskLens

<img src="assets/logo/disklens-256.png" alt="DiskLens logo" width="96" height="96">

A fast, memory-efficient disk space analyzer for Windows with a treemap view.

[Türkçe README](README.tr.md)

[![License: PolyForm Noncommercial 1.0.0](https://img.shields.io/badge/license-PolyForm%20Noncommercial%201.0.0-blue)](LICENSE)
[![Platform: Windows x64](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D4?logo=windows&logoColor=white)](#installer)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)](global.json)
[![Version 1.1.1](https://img.shields.io/badge/version-1.1.1-brightgreen)](Directory.Build.props)
[![Buy Me a Coffee](https://img.shields.io/badge/Buy%20Me%20a%20Coffee-meko57-FFDD00?logo=buymeacoffee&logoColor=black)](https://buymeacoffee.com/meko57)

<p align="center">
  <img src="docs/screenshots/en-light.png" alt="DiskLens scanning a sample folder: folder tree, treemap and file type statistics (light theme)" width="49%">
  <img src="docs/screenshots/en-dark.png" alt="DiskLens with the dark theme, showing the largest files of a sample folder" width="49%">
</p>

<sub>Screenshots show a sample folder made of empty placeholder files, not real data.</sub>

- **Fast scanning:** When run as administrator it reads the NTFS MFT directly. In normal mode it uses a parallel, work-stealing scan built on `NtQueryDirectoryFileEx` (FileIdExtd).
- **Compact memory:** a struct-of-arrays node store (~100 bytes per node, in unmanaged virtual memory outside the GC heap).
- **Live updates:** uses the USN journal (administrator) or `ReadDirectoryChangesW`.
- **Treemap:** squarified layout with SIMD cushion shading.
- **File type statistics and Top-N largest files**, plus an Explorer right-click verb.
- **Delete from the app:** right-click a file or folder to send it to the Recycle Bin, or permanently delete it (Shift+Delete), with a confirmation and safety rules.
- **UI languages:** Turkish, English, Spanish, French, Simplified Chinese, Hindi and Brazilian Portuguese (machine-translated; corrections welcome). The first start follows the Windows display language (English if your language is not available); change it any time in the settings.

## Building

The `dotnet` on your PATH may be an x86 install without an SDK. The build script always uses `C:\Program Files\dotnet\dotnet.exe`. The .NET SDK version is pinned in `global.json` (.NET 10).

```powershell
.\build.ps1 build
.\build.ps1 test
.\build.ps1 run
.\build.ps1 publish
```

Tests that need administrator rights (MFT, USN) run from an elevated PowerShell:

```powershell
.\build.ps1 test -Admin
```

The whole administrator verification (the admin tests plus the Bench `elevated-check`: MFT scans of C:\ and D:\, MFT vs. Dir comparison, USN live check) runs with one command. Logs go to `artifacts\admin-check\`:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\admin-check.ps1
```

## Installer

A single-file installer is built so DiskLens can be installed on other computers:

```powershell
.\build.ps1 installer
```

- The output is `dist\DiskLensSetup.exe`, with its SHA-256 digest in `dist\DiskLensSetup.exe.sha256`. The script installs and uninstalls the installer in a temporary test folder as a smoke test. Packaging is deterministic: the same application files and the same installer core always produce a byte-identical file. A rebuild can still change the compiler output, so the SHA-256 may differ from build to build.
- The installer stub is compiled with NativeAOT, so the build machine needs the **Desktop development with C++** workload of Visual Studio or the Build Tools. The target machine does not.
- The target machine does not need .NET installed (the runtime is inside the file), and no administrator rights are needed.
- x64 Windows 10 and 11. On ARM64 Windows 11 it runs through x64 emulation.
- It installs to `%LOCALAPPDATA%\Programs\DiskLens`, for the current user only. A Start menu shortcut is added, and optionally a desktop shortcut. A shortcut of the same name that belongs to you (for example one pointing at a portable copy) is left alone. Settings are kept in `%APPDATA%\DiskLens`.
- **Do not run the installer as administrator.** If it is started elevated, DiskLens is installed for that administrator account. The installer tells you so and asks for confirmation, and in that case DiskLens is not launched automatically after setup.
- To update, run the installer of the new version. It uses the same install location and keeps your settings. If a program is running from the install folder (for example a command prompt opened inside it), the installer says so. Close that program and press **Retry**.
- To uninstall, use **Settings > Apps > Installed apps > DiskLens > Uninstall** (or run `Uninstall.exe` from the install folder). If "Also delete my settings" is ticked, settings are removed too. Files you put into the install folder are not deleted. The folder stays with those files and the next install reuses it.
- Silent use: `DiskLensSetup.exe /S [--dir <folder>] [--no-desktop-shortcut] [--launch]` and `Uninstall.exe /S [--remove-settings]`. `Uninstall.exe` returns when it is finished and reports the real result as its exit code, so an install can run right after an uninstall. Exit codes: 0 success, 1 error, 2 cancelled, 3 DiskLens is running (or the install folder is in use by another program), 4 corrupt installer file, 5 not enough disk space, 6 invalid folder, 7 another setup is running, 8 downgrade refused, 9 invalid command line, 10 not installed. The log file is `%TEMP%\DiskLensSetup.log`.

> **SmartScreen warning:** The file is not code-signed, so Windows may show "Windows protected your PC" the first time you open it. Click **More info**, then **Run anyway**. You can verify the file is intact by comparing the output of `Get-FileHash DiskLensSetup.exe -Algorithm SHA256` with the digest in the `.sha256` file.
>
> **Code signing:** To sign it, sign the final packed file, `dist\DiskLensSetup.exe` (`signtool sign ...`). The installer recognizes a signed file. Do not sign the installer core before packing: the packer rejects a signed core. Regenerate the `.sha256` file after signing.
>
> **DLL planting defence:** The installer is usually run from the Downloads folder. It does not load DLLs from its own folder (for example a fake `kernel32.dll` or `bcrypt.dll` dropped next to it). All system DLLs are loaded from System32 only. This is checked by an end-to-end test.

## Project layout

| Folder | Contents |
|---|---|
| `src/DiskLens.Core` | Data model (NodeStore), Win32/NT interop, scan contracts, statistics, formatting, reference scanner |
| `src/DiskLens.Engines.Dir` | Parallel directory scan engine |
| `src/DiskLens.Engines.Mft` | NTFS MFT reader engine |
| `src/DiskLens.Live` | USN / ReadDirectoryChanges live updates |
| `src/DiskLens.Treemap` | UI-independent treemap layout and rasterizer |
| `src/DiskLens.App` | WinForms application (`DiskLens.exe`) |
| `src/DiskLens.Setup.Core` | Installer engine: payload format and verification, install/update/uninstall, registry, shortcuts |
| `src/DiskLens.Setup` | `DiskLensSetup.exe` / `Uninstall.exe` (TaskDialog UI, a single native file via NativeAOT) |
| `tools/DiskLens.Bench` | Benchmark and verification CLI |
| `tools/DiskLens.Pack` | Packer that compresses the app folder and appends it to the installer |
| `docs/` | `design.md` (detailed design) |
| `assets/logo/` | Logo: `disklens.svg` (48 px and up), `disklens-small.svg` (16–40 px), generated `DiskLens.ico` and `disklens-256.png`. After a logo change they are regenerated with `scripts\make-icon.ps1` (requires Microsoft Edge) |

## Status

Version 1.1.1. The administrator-only paths (MFT scan, USN live updates) are covered by `scripts\admin-check.ps1`, which must be run from an elevated shell. The installer has not yet been verified on a clean PC without .NET, on Windows 10, or on ARM64.

## License

DiskLens is **source-available, not open source**. It is licensed under the [PolyForm Noncommercial License 1.0.0](https://polyformproject.org/licenses/noncommercial/1.0.0) plus additional terms, all in [LICENSE](LICENSE):

- **No commercial use.** Personal, hobby, research, educational and charitable use is allowed.
- **Source code protection.** No relicensing; license and copyright notices must stay in every copy.
- **Name and copyright notice** must be kept, and modified versions must say they are modified.
- **Modified versions must be shared openly:** if you distribute a modified version, you must publish its complete source under the same license.

## Support

If DiskLens is useful to you, you can support its development: [buymeacoffee.com/meko57](https://buymeacoffee.com/meko57).
