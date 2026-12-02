# DiskLens — detailed design

> This document is the detailed design of DiskLens. The corrections from the two reviews below **take precedence** over the original text; if there is a conflict, the corrections win.

# DiskLens v1: implementation plan

## 0. Environment facts checked during planning
- `D:\Projects` does not exist yet. M0 creates `D:\Projects\DiskLens`.
- `dotnet` on PATH resolves first to `C:\Program Files (x86)\dotnet\dotnet.exe`. That is an x86 host with **no SDKs**, so `dotnet --list-sdks` prints nothing.
- The x64 host `C:\Program Files\dotnet\dotnet.exe` has SDKs 10.0.401 and 11.0.100, plus WindowsDesktop runtimes 10.0.10, 10.0.12 and 10.0.15.
- Consequences:
  - All scripts must call the x64 host explicitly, or the PATH order must be fixed.
  - The app is x64-only. The apphost finds the x64 runtime through `HKLM\SOFTWARE\dotnet\Setup\InstalledVersions\x64`.

## 1. Solution and project layout

```
D:\Projects\DiskLens\
  global.json              {"sdk":{"version":"10.0.401","rollForward":"latestFeature"}}
  Directory.Build.props    shared settings
  Directory.Packages.props central versions: xunit.v3, xunit.runner.visualstudio, Microsoft.NET.Test.Sdk
  DiskLens.slnx
  build.ps1                build | test | publish, using "C:\Program Files\dotnet\dotnet.exe"
  scripts\bench-matrix.ps1 runs the speed matrix and writes CSV
  src\DiskLens.Core\       model, interop, scan engines, live updates, stats (no UI references)
  src\DiskLens.Treemap\    UI-agnostic layout and rasterizer (no references to Core or WinForms)
  src\DiskLens.App\        WinForms executable
  tools\DiskLens.Bench\    console benchmark and verification CLI
  tests\DiskLens.Tests\    xUnit (references Core and Treemap; App only for localization tests)
```

**Directory.Build.props**
```xml
<TargetFramework>net10.0-windows</TargetFramework>
<Platforms>x64</Platforms><PlatformTarget>x64</PlatformTarget><RuntimeIdentifier>win-x64</RuntimeIdentifier>
<Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings><LangVersion>latest</LangVersion>
<AllowUnsafeBlocks>true</AllowUnsafeBlocks><AnalysisLevel>latest-recommended</AnalysisLevel>
<WarningsAsErrors>CA1304;CA1305;CA1307;CA1309;CA1310</WarningsAsErrors> <!-- Turkish-İ safety -->
<TieredPGO>true</TieredPGO>
```

**DiskLens.App.csproj**
```xml
<OutputType>WinExe</OutputType><UseWindowsForms>true</UseWindowsForms>
<SelfContained>false</SelfContained><PublishReadyToRun>true</PublishReadyToRun>
<ApplicationManifest>app.manifest</ApplicationManifest>
<ApplicationHighDpiMode>PerMonitorV2</ApplicationHighDpiMode>
<NoWarn>$(NoWarn);WFAC010;WFO5001</NoWarn> <!-- DPI in manifest; experimental SetColorMode -->
<ServerGarbageCollection>false</ServerGarbageCollection><ConcurrentGarbageCollection>true</ConcurrentGarbageCollection>
<SatelliteResourceLanguages>en</SatelliteResourceLanguages>
```

**Other build settings**
- Core gets `[module: SkipLocalsInit]` and `[assembly: DisableRuntimeMarshalling]`.
- All P/Invoke uses `[LibraryImport]` with blittable signatures. Hot paths pass handles as `nint`; `SafeHandle` is used only at long-lived edges.
- Publish is a framework-dependent folder: `publish -c Release -r win-x64`. Single-file is optional later; code always uses `Environment.ProcessPath`, never `Assembly.Location`.

**app.manifest**
- `requestedExecutionLevel level="asInvoker"`.
- `<dpiAwareness>PerMonitorV2</dpiAwareness>` plus `<dpiAware>true/pm</dpiAware>`.
- `<longPathAware>true</longPathAware>`.
- supportedOS Win10/11 `{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}`.
- A Common-Controls v6 dependency.

**DiskLens.Core** (key files)
- `Interop/`
  - `NtDll.cs`: NtOpenFile, NtQueryDirectoryFileEx, NtQueryDirectoryFile, NtQueryInformationFile, NtClose, RtlNtStatusToDosError, RtlSetProcessPlaceholderCompatibilityMode.
  - `Kernel32.cs`: CreateFileW, DeviceIoControl, ReadFile, VirtualAlloc/VirtualFree, GetVolumeInformationW, GetVolumePathNameW, GetVolumeNameForVolumeMountPointW, GetDiskFreeSpaceW/ExW, GetDriveTypeW, OpenFileById, GetFileInformationByHandleEx, ReadDirectoryChangesExW, CancelIoEx, CancelSynchronousIo, GetFinalPathNameByHandleW.
  - `AdvApi32.cs`: OpenProcessToken, LookupPrivilegeValueW, AdjustTokenPrivileges.
  - `NtStructs.cs`, `IoCtl.cs` (FSCTL codes), `NtStatus.cs`, `FileAttr.cs`.
- `Memory/`: `VirtualArray<T>`, `AlignedBuffer`.
- `Model/`: `NodeStore`, `DirTable`, `NameStore`, `ChildPool`, `ExtensionTable`, `NodeFlags`, `Aggregator`, `StoreLock`, `FrnMap`, `HardLinkIndex`, `PathBuilder`, `PathResolver`.
- `Scanning/`: `IScanEngine`, `ScanRequest`, `ScanSession`, `ScanProgress`, `ScanError`, `EngineSelector`, `VolumeInspector`, `StorageProbe`, `Privileges`.
- `Scanning/Dir/`: `DirScanEngine`, `ScanWorker`, `WorkStealingDeque<T>`, `WorkScheduler`, `DirEnumerator` (fallback chain), `DirHandleTable`, `CompressedSizeQuery`.
- `Scanning/Mft/`: `MftScanEngine`, `MftVolumeReader`, `RunListDecoder`, `MftFixup`, `MftRecordParser` (pure span code), `MftParseState`, `MftTreeBuilder`.
- `Live/`: `ILiveWatcher`, `UsnJournalWatcher`, `UsnRecordParser`, `DirectoryChangeWatcher`, `ChangeBatch`, `LiveUpdateApplier`, `SubtreeRescanner`.
- `Stats/`: `ExtensionStats`, `TopFiles`, `NameSearch`.
- `Format/`: `SizeFormatter`, `AttributeFormatter`.

**DiskLens.Treemap**
- `ITreemapSource`, `TreemapOptions`, `TmRect`, `TreemapLayout`, `Squarifier`, `NestedLayoutBuilder`, `LayoutCache`, `CushionRenderer` (Vector256 path plus scalar path), `FlatRenderer`, `PixelTarget` (BGRA pointer plus u32 ID buffer), `ColorMap`, `HitTester`, `TreemapFrame`, `RenderJobRunner` (single-flight).

**DiskLens.App** (all forms built in code, no designer)
- Entry: `Program.cs`, `CommandLine.cs`.
- Main window: `MainForm.cs`, `MainToolbar.cs`, `BreadcrumbBar.cs`, `StatusBarController.cs`.
- `Controls/`: `VirtualTreeGrid`, `RowList`, `TreeGridColumns`, `TreeGridModel`, `VirtualGrid` (flat grid), `TreemapControl`, `DibSection`, `ThemedTabControl`.
- `Views/`: `ExtensionStatsView`, `TopFilesView`, `ErrorListForm`, `OptionsForm`, `AboutForm`.
- `Services/`: `ScanController`, `SelectionService`, `NavigationHistory`, `ShellActions`, `ShellIntegration`, `ElevationService`, `IconCache`, `SettingsService` (+ `SettingsJsonContext`), `ThemeManager` (+ `Palette`), `Loc`.
- `Localization/en.json`, `Localization/tr.json` (embedded resources).

**DiskLens.Bench**
- Commands: `scan`, `compare`, `treemap`, `mft-dump`, `purge-standby` (elevated, user-invoked).
- Output is JSON lines.

**DiskLens.Tests**
- See §10.
- Fixtures: `MftRecordBuilder`, `TempTreeFixture`.

## 2. Core data model

### 2.1 Storage primitive: `VirtualArray<T> where T : unmanaged`
- At construction, `VirtualAlloc(MEM_RESERVE)` reserves address space for `MaxCount` elements. The default node cap is 2^28; reserving costs nothing on x64.
- Pages are committed with `MEM_COMMIT` in 2 MB steps (up to 64 MB steps as it grows) under a lock inside `EnsureCommitted(uint end)`.
- The base pointer never changes. As a result:
  - there is no LOH or GC involvement and no copy-on-grow;
  - readers get plain `ref T this[uint i]`;
  - whole child blocks come back as `Span<T>` with no chunk arithmetic.
- This is the "chunked" requirement implemented as commit-chunks over a fixed reservation.
- `Dispose` calls `VirtualFree(MEM_RELEASE)`.
- A store is freed only after every `StoreLease` is released (UI swap plus background jobs).

### 2.2 Node arrays (`NodeStore`, index = `NodeId : uint`, root = 0, `NoNode = 0xFFFFFFFF`)

| Array | Type | Meaning |
|---|---|---|
| Parent | u32 | parent NodeId |
| NameOff / NameLen | u32 / u16 | UTF-16 slice in `NameStore`. Bit 15 of NameLen is reserved for "Latin-1 packed". |
| ExtId | u16 | `ExtensionTable` id. 0 = no extension; 0xFFFF = overflow. |
| Attr | u32 | raw FILE_ATTRIBUTE_* |
| Flags | u16 | `NodeFlags` |
| DirId | u32 | index into `DirTable`, or NoNode for files |
| Size / Alloc | i64 / i64 | the file's own logical and allocated size (a directory's own: 0 or index allocation) |
| MTime | i64 | FILETIME (last write) |

`NodeFlags`:

| Flag | Value | Flag | Value |
|---|---|---|---|
| IsDir | 0x1 | Sparse | 0x40 |
| Inaccessible | 0x2 | CloudPlaceholder | 0x80 |
| Reparse | 0x4 | Offline | 0x100 |
| MountPoint | 0x8 | HasAds | 0x200 |
| HardLinkSecondary | 0x10 | Wof | 0x400 |
| Compressed | 0x20 | Deleted (tombstone) | 0x800 |
| Partial (cancelled/unscanned) | 0x1000 | Resident | 0x2000 |
| Synthetic (meta/orphans/free) | 0x4000 | **Valid** (written last) | 0x8000 |

Side tables:
- `Dictionary<uint, uint> ReparseTags`
- `HardLinkIndex` (FileId → link nodes, holding only ids with more than one link)
- `AdsInfo` (node → ADS logical bytes and count; MFT engine only)

### 2.3 `DirTable` (index = DirId)
Fields: `Node u32`, `Frn u64` (NTFS, else 0), `ChildStart u32`, `ChildCount u32`, `ChildCap u32`, `TotSize i64`, `TotAlloc i64`, `Files u32`, `Dirs u32`, `Errors u32`, `LatestMTime i64`, `Pending i32`. About 64 B.

- `Files` counts unique files only; hard-link secondaries are excluded.
- `LatestMTime` is the recursive maximum over files, which is the "Last Modified" value shown for a folder.

### 2.4 `ChildPool : VirtualArray<uint>`
- Each directory owns one contiguous block `[ChildStart, ChildStart + ChildCount)`.
- During a scan, a block is reserved once per directory with `Interlocked.Add(ref _cursor, n)` and written in one go.
- Live growth: when `ChildCount == ChildCap`, the block is relocated to the pool tail with `cap = max(4, 2·count)`. The old block is counted in `WastedSlots`. When waste exceeds 25%, `CompactUnderWriteLock()` rebuilds the pool.
- After finalize, blocks are sorted by size, descending.

### 2.5 `NameStore : VirtualArray<char>`
- Each thread bumps through 32K-char reservations it obtains from a global `Interlocked.Add`.
- Names are copied straight from NT buffers (`new ReadOnlySpan<char>(p, len)`), so the scan allocates zero `string` objects.

### 2.6 `ExtensionTable`
- The extension is the text after the last `.`, provided the dot is not at position 0 and the length is at most 15 characters. Otherwise it is id 0.
- Folding: ASCII fast path, or `char.ToLowerInvariant` per character. Never culture-aware: `"INI".ToLower(tr-TR)` gives `"ını"`.
- Global table: `Dictionary<string, ushort>` behind a lock, read through `GetAlternateLookup<ReadOnlySpan<char>>()`.
- Each worker has a cache in front of it, so a hit takes no lock.

### 2.7 Threading model
1. **Scan writers are lock-free and append-only.** A worker that finishes directory D, which has n entries, does the following:
   1. Reserves `first = Interlocked.Add(ref NodeCount, n) - n`, plus the child-pool block and the name chars.
   2. Calls `EnsureCommitted`.
   3. Writes every node field, with **Flags (including Valid) written last** via `Volatile.Write`.
   4. Fills the child block.
   5. Writes `ChildStart`, then `Volatile.Write(ref ChildCount[D], n)` as the release.
   
   Readers do `Volatile.Read(ChildCount)` (acquire), then read the block. Linear passes (stats, top-N, search) skip nodes without `Valid`.
2. **Progress propagates per directory, never per file.** D's local sums (bytes, allocated, files, subdirs, errors) climb the ancestor chain with `Interlocked.Add` on every ancestor, so the cost is O(depth) per directory.
   - Interlocked has overloads for `long` and `uint`.
   - `LatestMTime` uses a CAS-max loop and **stops early** at the first ancestor whose value is already ≥ the new one. This is safe because whichever earlier propagation set that value also carries it upward.
   - The UI reads totals with plain aligned 64-bit reads, which are atomic on x64.
   - Expected cost on C: is about 300k dirs × 10 levels × 4 adds. Root contention is mitigated by putting each field in its own array.
   - **Fallback if profiling shows root contention:** each thread keeps a delta cache for the top 2 levels and flushes it every 1k directories.
3. **Completion tracking.** `Pending[D] = subdirs + 1`. When it reaches 0, D is marked complete and its parent's `Pending` is decremented, cascading upward. The UI uses this to show an "incomplete" spinner glyph.
4. **`StoreLock`** (a `ReaderWriterLockSlim`):
   - Every reader takes the read lock: UI paint, layout jobs, stats.
   - Scan writers never take it.
   - **Finalize** takes the write lock (about 50–150 ms). It resolves hard-link primaries, sorts child blocks by size, builds the extension stats, and sets `Phase = Complete`.
   - **Live batches** take the write lock for under 1 ms each.
5. Each mutation bumps `StoreVersion` (long), and the UI compares versions.

### 2.8 Memory estimate
Per node: 46 B fixed + 2·L (names) + 4 (child slot) + 64·d (dirs) + 4 (FrnMap on NTFS).

- With L ≈ 20 and d ≈ 0.12, that is **about 102 B/node**.
- C: at 2.5M nodes ≈ 255 MB. 10M nodes ≈ 1.0 GB.
- Transient extra during an MFT build: about 40 B × record count, freed afterwards.
- An optional later step packs names as Latin-1 to reach about 82 B/node. Names containing ğ, ı, ş, İ, Ş or Ğ (all above U+00FF) stay UTF-16.

## 3. Scanner engines

Interface:
```csharp
Task RunAsync(ScanRequest, NodeStore, IScanProgress, CancellationToken)
```
- `ScanRequest`: RootPath, normalized to `\\?\` form; Options (ThreadCount 0=auto, SkipUnpopulatedCloudDirs, CountHardLinksOnce, ShowNtfsMetadata, IncludeDirIndexAlloc).
- At process start, `Program.Main` calls `RtlSetProcessPlaceholderCompatibilityMode(2 /*PHCM_EXPOSE_PLACEHOLDERS*/)`.
- When `Environment.IsPrivilegedProcess` is true, `Privileges.Enable("SeBackupPrivilege")` is called.

### 3a. `MftScanEngine` (elevated, local NTFS)
1. **Volume.**
   - `GetVolumePathNameW` gives the root. `GetVolumeNameForVolumeMountPointW` gives `\\?\Volume{GUID}\`. `GetVolumeInformationW` gives the FS name, flags and serial.
   - Required: NTFS, `GetDriveTypeW` is FIXED or REMOVABLE, and the process is elevated.
2. **Capture the journal position first.**
   - Call `FSCTL_QUERY_USN_JOURNAL (0x900F4)` and save `UsnJournalID` and `NextUsn`, before any MFT read.
   - Live mode later replays from this point, which repairs the "not a snapshot" problem.
3. **Open the volume.**
   - `CreateFileW(@"\\.\C:")`. For mounted volumes without a letter, use `\\?\Volume{GUID}` with no trailing slash.
   - Parameters: `GENERIC_READ`, share RWD, `OPEN_EXISTING`, `FILE_FLAG_NO_BUFFERING`.
4. **Volume data.** `FSCTL_GET_NTFS_VOLUME_DATA (0x90064)` returns `NTFS_VOLUME_DATA_BUFFER`: BytesPerSector, BytesPerCluster, BytesPerFileRecordSegment (1024 or 4096), MftStartLcn, MftValidDataLength. Then `RecordCount = MftValidDataLength / RecordSize`.
5. **Run list.**
   - Read record 0 at `MftStartLcn × BytesPerCluster`, aligned to the cluster size.
   - Apply fixups. Find the unnamed non-resident `$DATA` (0x80) and decode its mapping pairs with `RunListDecoder`: header byte = (offset size << 4) | length size; LCN deltas are signed; a zero offset size marks a sparse run.
   - If record 0 carries `$ATTRIBUTE_LIST` (a very fragmented MFT), fetch the extension records it lists through `FSCTL_GET_NTFS_FILE_RECORD (0x90068)`. Check that the returned FRN is the one requested, because the call returns the nearest in-use record at or below it.
   - Fallback: `FSCTL_GET_RETRIEVAL_POINTERS (0x90073)` on `X:\$MFT`, opened with `FILE_READ_ATTRIBUTES` and `BACKUP_SEMANTICS`.
   - Clip the extents to MftValidDataLength.
6. **I/O.**
   - Split the extents into 8 MB chunks `(volumeOffset, length, firstRecordNo)`, with cluster and sector alignment guaranteed.
   - 2 reader threads issue synchronous `RandomAccess.Read` calls into a ring of 8 buffers from `NativeMemory.AlignedAlloc(8 MB, 4096)`. That gives queue depth 2 × 8 MB, and NVMe splits each request internally.
   - Filled buffers go to `Environment.ProcessorCount − 1` parser threads through a bounded `Channel<Chunk>`.
   - Parsing does not depend on order, because the record number is `firstRecordNo + i`.
7. **Phase-1 parse (`MftRecordParser`, span code over a record).**
   - **Header checks.**
     - Signature `FILE` (0x454C4946). `BAAD` or zero is skipped.
     - **Fixup:** `UsaOffset` u16 at 0x04 and `UsaCount` u16 at 0x06. For each of the `UsaCount − 1` sectors, the u16 at `i·512 − 2` must equal `usa[0]`; replace it with `usa[i]`. A mismatch means a torn read: queue the record for re-read through `FSCTL_GET_NTFS_FILE_RECORD`.
     - Further fields: `SequenceNumber` @0x10, `LinkCount` @0x12, `FirstAttr` @0x14, `Flags` @0x16 (1 = in use, 2 = directory, 8 = view index, which is treated as a file), `BytesInUse` @0x18, `BaseRecord` @0x20 (48-bit).
     - Records not in use are skipped.
   - **Attribute walk.** `Type` u32 (0xFFFFFFFF = end), `Length` u32, `NonResident` u8 @+8, `NameLen` @+9, `NameOff` @+0xA, `Flags` @+0xC (0x00FF compressed, 0x4000 encrypted, 0x8000 sparse). Bounds-check every `Length` against `BytesInUse`; a zero length ends the walk.
   - **0x10 `$STANDARD_INFORMATION`:** LastWrite @+8, FileAttributes @+32. Add 0x10 to the attributes when the record is a directory.
   - **0x20 `$ATTRIBUTE_LIST`:** ignored. The sequential pass sees the extension records anyway, through their `BaseRecord`.
   - **0x30 `$FILE_NAME`:**
     - Fields: ParentRef u64 @0 (48-bit record plus 16-bit sequence), NameLen u8 @0x40, Namespace @0x41, Name @0x42.
     - Every name with namespace ≠ 2 (DOS) is kept as one **link**. Its stale size copies are ignored.
   - **0x80 `$DATA`:**
     - Unnamed and resident: `Size = ValueLength` @+0x10, `Alloc = 0`, set Resident.
     - Unnamed and non-resident: **only the instance with `LowestVcn` (@+0x10) == 0.** `DataSize` @+0x30; `Alloc = (CompressionUnit @+0x22 ≠ 0 || sparse or compressed flag) ? CompressedSize @+0x40 : AllocatedSize @+0x28`.
     - Named streams are ADS: set HasAds; ADS allocation is added to `Alloc` and ADS logical bytes go to `AdsInfo`. `WofCompressedData` falls under this rule.
     - `$BadClus:$Bad` (record 8) is skipped.
   - **0xC0 `$REPARSE_POINT`:** the tag is the u32 at value+0. Tag 0x80000017 sets Wof; cloud tags `0x9000xxxx` set CloudPlaceholder; tag 0xA0000003 with a `\??\Volume{` target sets MountPoint.
   - **0xA0 `$INDEX_ALLOCATION` ($I30):** its AllocatedSize becomes the directory's own Alloc, but only if `IncludeDirIndexAlloc` is on (default off).
   - **Output.** Each base record writes its own slots in `MftParseState`, struct-of-arrays indexed by record number: Flags, Attr, MTime, Size, Alloc, LinkCount, Seq. Threads never collide because record numbers are unique. Links go to thread-local lists (`rec, parentRec, parentSeq, nameOff, nameLen`) with names in a thread-local char buffer.
   - **Extension records** (`BaseRecord ≠ 0`) emit links under the base record number, plus `ExtContribution` entries for `$DATA` instances with `LowestVcn == 0` and for ADS. These are applied serially in phase 1b; they are rare, about 0.1–1% of records.
8. **Tree build (`MftTreeBuilder`).**
   - **Nodes and FrnMap.**
     - A prefix sum over the per-thread link counts assigns NodeIds.
     - `FrnMap : VirtualArray<uint>[RecordCount]` maps a record to the node of its **primary link**.
     - Primary rule, deterministic and shared with the directory engine: the link with the minimum `(parentFrn, ordinal name)`. The other links get HardLinkSecondary and their size is excluded from totals.
   - **Parent resolution.** `parent = FrnMap[parentRec]`, provided the parent record is in use, is a directory, and its Seq equals parentSeq. Otherwise the link goes under a synthetic `[Yetim dosyalar]` node. Record 5 is the root and is named `"C:\"`.
   - **NTFS metafiles** are the root children named `$…` plus everything under `$Extend`. They move under a synthetic `[NTFS meta verisi]` node when `ShowNtfsMetadata` is on; otherwise they are dropped.
   - **Child blocks by counting sort.** Count per parent dir (Interlocked), take the exclusive prefix to get `ChildStart`, then scatter with `Interlocked.Increment(cursor[d])`.
   - **Totals.** A BFS from the root gives the level order. Levels are processed in reverse with `Parallel.For`, each summing its own files plus the children's totals. The result is exact with no Interlocked. Nodes the BFS never reaches (corrupt cycles) go to orphans.
   - The store is published to the UI only after the build. During the 2–4 s scan the UI shows record and MB/s progress.
9. **Sub-folder targets.**
   - Scan the whole MFT, build the full volume store, and set `ScanRoot` to the target, found by a `PathResolver` walk that is case-insensitive and ordinal.
   - Navigating up to the parent is then instant, and later scans of other folders on the same volume re-root the existing live store at no cost.
   - Junction targets are resolved first with `GetFinalPathNameByHandleW`.
   - Subtree compaction into a smaller store is a post-v1 option.
10. **Mount points and other volumes.** These are not descended. A MountPoint node shows `→ E: (Volume{…})` with a "Bu birimi tara" action.
11. **Failure handling.** Any exception or validation failure (bad signature rate above 1%, run-list error) falls back automatically to `DirScanEngine`, with a status-bar note.

### 3b. `DirScanEngine` (default; non-admin; NTFS, ReFS, exFAT, FAT, SMB)

**Root handle.** `CreateFileW(@"\\?\" + path, FILE_LIST_DIRECTORY|SYNCHRONIZE, share RWD, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS)`.

**Child opens are relative to the parent handle.**
```
NtOpenFile(out h, FILE_LIST_DIRECTORY|SYNCHRONIZE,
   OBJECT_ATTRIBUTES{RootDirectory=parentHandle, ObjectName=childName, Attributes=0 /* exact case; supports case-sensitive dirs */},
   out iosb, FILE_SHARE_READ|WRITE|DELETE,
   FILE_DIRECTORY_FILE|FILE_SYNCHRONOUS_IO_NONALERT|FILE_OPEN_FOR_BACKUP_INTENT|FILE_OPEN_REPARSE_POINT)
```

**Parent handle lifetime (`DirHandleTable`).**
- Handles are indexed by DirId with a refcount equal to the number of subdirs.
- Each child decrements the count after its `NtOpenFile`; at zero the parent handle is closed with `NtClose`.
- LIFO local work keeps the number of open handles around depth × threads.

**Enumeration.**
- `NtQueryDirectoryFileEx(h, 0, 0, 0, &iosb, buf, 65536, 60 /*FileIdExtdDirectoryInformation*/, 0, null)`, looped until `STATUS_NO_MORE_FILES (0x80000006)`.
- Entry layout: `NextEntryOffset` @0, `LastWriteTime` @0x18, `EndOfFile` @0x28, `AllocationSize` @0x30, `FileAttributes` @0x38, `FileNameLength` @0x3C (bytes), `ReparsePointTag` @0x44, `FileId` (128-bit) @0x48, `FileName` @0x58.
- `STATUS_INVALID_INFO_CLASS (0xC0000003)`, `STATUS_INVALID_PARAMETER` or `STATUS_NOT_SUPPORTED` trigger the fallback chain. The working choice is cached per volume serial:
  1. class 37 FileIdBothDirectoryInformation (64-bit FileId);
  2. class 2 FileFullDirectoryInformation (no id, so no hard-link dedup);
  3. path-based `FindFirstFileExW(FindExInfoBasic, FIND_FIRST_EX_LARGE_FETCH)`, also used if relative opens fail on an odd redirector.
- Buffers are 64 KB per thread, from `AlignedBuffer`.

**Per-entry rules.**
- Skip `.` and `..`.
- Directory with a reparse attribute:
  - **descend only if `!IsNameSurrogate(tag)`** (`tag & 0x20000000 == 0`). Cloud (`0x9000xxxx`) and ProjFS folders are real and get descended.
  - Mount points (0xA0000003) and symlinks (0xA000000C) are not followed. Only for MOUNT_POINT tags (a few dozen), `FSCTL_GET_REPARSE_POINT (0x900A8)` reads the target for the label.
- A directory with `FILE_ATTRIBUTE_RECALL_ON_OPEN (0x40000)` is not descended when `SkipUnpopulatedCloudDirs` is on (the default), because populating it fetches from the network.
- Files with RECALL_ON_DATA_ACCESS (0x400000), OFFLINE or a cloud tag are **never opened**; their sizes come from enumeration only.
- **Allocated corrections:**
  - On NTFS, if `0 < Alloc < ClusterSize`, the file is resident and Alloc becomes 0.
  - If the file is COMPRESSED or SPARSE, or WOF-tagged, and is not a placeholder: `NtOpenFile` relative, with `FILE_READ_ATTRIBUTES` (and without OPEN_REPARSE_POINT for WOF, so the WOF filter answers), then `NtQueryInformationFile(class 28 FileCompressionInformation)` gives `CompressedFileSize`, which becomes Alloc.
  - These extra opens happen only when the volume flags include `FILE_FILE_COMPRESSION` or the file has a WOF tag.

**Hard links.**
- Class 60 carries no link count, so every non-directory entry is de-duplicated on volumes with `FILE_SUPPORTS_HARD_LINKS`.
- **NTFS** (FileId high 64 bits = 0, so the low 64 bits are the FRN): a `VirtualArray<ulong>` bitmap indexed by record number, set with `Interlocked.Or`. That is about 512 KB for 4M records and exact. `FrnMap[rec] = node` is written for the first link seen.
- **ReFS:** 256 lock-striped open-addressing `UInt128` sets.
- A repeat sighting marks the node HardLinkSecondary and records it in `HardLinkIndex` (FileId → nodes, with the first node taken from FrnMap).
- At finalize, the shared minimum `(parent dir Frn, name)` rule is applied, using `DirTable.Frn`, and totals are fixed with delta propagation. This affects tens of thousands of nodes at most (WinSxS).

**Scheduling.**
- `WorkScheduler` runs N dedicated `Thread`s (background, BelowNormal priority, named `DL-Scan-i`).
- Each thread owns a Chase-Lev `WorkStealingDeque<DirWork{uint DirId}>`: owner push and pop LIFO, thieves steal FIFO with CAS.
- Idle threads spin briefly, then wait on `SemaphoreSlim`.
- Termination: a global `_outstanding` counter. At zero, all waiters are released.

**Thread count (`StorageProbe`).**
- `IOCTL_STORAGE_QUERY_PROPERTY (0x2D1400)` is sent on `\\.\C:` opened with **access 0**, which needs no admin.
  - `StorageDeviceSeekPenaltyProperty (7)` gives `IncursSeekPenalty`.
  - `StorageAdapterProperty` gives `BusType`.
- Rules:

| Storage | Threads |
|---|---|
| SSD / NVMe | `min(2 × logical, 32)`, which is 24 on the 7600 |
| HDD | 2 |
| USB HDD | 1 |
| DRIVE_REMOTE | 16 |
| unknown | logical cores |

- Options can override this, including a "Tek iş parçacığı" (single-thread) setting.

**Errors.**
- A failed open of a child directory is recorded on the child node: Inaccessible flag, `ScanError{Node, NtStatus}` in a `ConcurrentQueue`, and an `Errors` increment up the ancestors.
- Expected statuses: ACCESS_DENIED 0xC0000022, OBJECT_NAME_NOT_FOUND (raced delete), SHARING_VIOLATION, DELETE_PENDING, NOT_A_DIRECTORY, device errors.
- Messages come from `RtlNtStatusToDosError` plus `FormatMessage`, which the OS localizes.

**Cancellation.**
- The token is checked per work item and between `NtQueryDirectoryFileEx` calls.
- On cancel, every worker thread gets `CancelSynchronousIo`; handles are duplicated at worker start for this. That breaks SMB hangs.
- Directories never scanned get Partial. The data stays visible.

### 3c. Engine selection and the restart flow

**`EngineSelector.Choose`**
1. `--engine` or the setting is forced: use it. If MFT is impossible, fall back with an info bar.
2. NTFS, local, elevated, and the target is the volume root or depth 1 (`C:\Users`, `D:\Projects`): **MFT**.
3. A live MFT store for that volume already exists: **re-root**, no scan at all.
4. Otherwise: **Dir**.

**Not elevated on local NTFS, target is a root:** a non-modal info bar offers "Yönetici olarak yeniden başlat (hızlı MFT taraması)" and "Bir daha gösterme".

**Recommendation for v1: a simple restart, not a helper process.**
- `ElevationService.RestartElevated(path)`:
  1. Save settings.
  2. `Process.Start(new ProcessStartInfo(Environment.ProcessPath, $"\"{path}\" --engine auto --restarted"){UseShellExecute=true, Verb="runas"})`.
  3. On success, `Application.Exit()`. If the user cancels UAC, `Win32Exception` 1223 is thrown and the app stays as it is.
- Window placement is restored from settings.
- An elevated helper (`DiskLens.ScanHost`) with a shared section is deferred to v2. `VirtualArray` keeps its backing behind an interface so it can later sit on a section object.

## 4. Live updates (`LiveUpdateService`)
- **Choice of watcher:**
  - `UsnJournalWatcher` when the process is elevated, the volume is NTFS, a journal is active, and the store has a FrnMap (MFT engine, or the directory engine on NTFS).
  - `DirectoryChangeWatcher` otherwise.
- **Startup timing:** both start **before** the scan. USN records its start position; RDCW queues events. Pending events are replayed after finalize, and applying them is idempotent.

### USN journal
- **Reading.**
  - A dedicated thread issues `FSCTL_READ_USN_JOURNAL (0x900BB)` with `READ_USN_JOURNAL_DATA_V1{StartUsn, ReasonMask, ReturnOnlyOnClose=0, Timeout=0, BytesToWaitFor=1, UsnJournalID, MinMajor=2, MaxMajor=3}`. This blocks until data arrives.
  - The handle is opened OVERLAPPED so `CancelIoEx` can stop it.
  - Output: the next USN (8 bytes), then records.
    - V2: FRN u64 @8, Parent @16, Usn @24, Reason @40, Attr @52, NameLen @56, NameOff @58.
    - V3: 128-bit ids; Reason @56, Attr @68, NameLen @72, NameOff @74.
- **ReasonMask:** DATA_OVERWRITE|EXTEND|TRUNCATION (0x7), NAMED_DATA_* (0x70), FILE_CREATE 0x100, FILE_DELETE 0x200, RENAME_OLD 0x1000, RENAME_NEW 0x2000, BASIC_INFO 0x8000, HARD_LINK_CHANGE 0x10000, COMPRESSION 0x20000, REPARSE 0x100000, STREAM 0x200000, CLOSE 0x80000000.
- **Coalescing:** a 250 ms `ChangeBatch` holds `Dictionary<ulong frn, Pending{reasons, name, parentFrn, attrs}>`, applied in USN order:
  - **Create:** a new node under `FrnMap[parent]`, ignored if the parent is outside the store. A new directory starts empty.
  - **Delete:** subtract from ancestors once (at the deleted node), tombstone the node or subtree, remove it from the parent's child block.
  - **Rename / move (RENAME_NEW):** detach (subtract along the old chain), attach (add along the new chain), append the new name.
    - Moved outside the root: handled as a delete.
    - Moved in from outside: a create; a directory moved in gets `SubtreeRescanner`.
  - **Size, compression, stream or hard-link change:**
    - Re-query once per FRN per batch, limited to once per second for files being written continuously.
    - Primary path: `FSCTL_GET_NTFS_FILE_RECORD` plus the `MftRecordParser`. It opens no file, causes no sharing violations, triggers no hydration, and gives exact ADS and TotalAllocated.
    - Fallback: `OpenFileById(FILE_ID_DESCRIPTOR{Type=0}, FILE_READ_ATTRIBUTES, BACKUP_SEMANTICS|OPEN_REPARSE_POINT)` plus `GetFileInformationByHandleEx(FileStandardInfo / FileBasicInfo / FileCompressionInfo)`.
  - **BASIC_INFO:** update Attr and MTime.
- **Journal loss:** `ERROR_JOURNAL_ENTRY_DELETED (1181)`, a changed journal ID, or `ERROR_JOURNAL_DELETE_IN_PROGRESS (1178)` mark the store stale. An info bar offers a rescan.
- **Never call `FSCTL_CREATE_USN_JOURNAL`**, because it is a system change.

### ReadDirectoryChangesExW
- The root is opened with `FILE_LIST_DIRECTORY`, `BACKUP_SEMANTICS|OVERLAPPED` and bound to a `ThreadPoolBoundHandle`.
- The call is re-issued right after each completion.
- Buffer: 512 KB locally, 64 KB on network shares.
- Parameters: `bWatchSubtree=TRUE`, filter `FILE_NAME|DIR_NAME|SIZE|LAST_WRITE|ATTRIBUTES`, class `ReadDirectoryNotifyExtendedInformation (2)`.
- `FILE_NOTIFY_EXTENDED_INFORMATION` carries FileSize, AllocatedLength, attributes, FileId and ParentFileId, so no size re-query is needed.
- Where Ex is unsupported (SMB), fall back to `ReadDirectoryChangesW` and re-query with `GetFileAttributesExW`, which reads metadata only and does not hydrate.
- Actions 1–5 resolve the path relative to the root through `PathResolver`. It walks `\`-separated parts with an OrdinalIgnoreCase match, and builds a lazy per-directory `Dictionary` when a directory has more than 32 children (invalidated by the directory's version).
- **Overflow** (`ERROR_NOTIFY_ENUM_DIR` 1022, or 0 bytes returned):
  - rescan the "hot set", meaning directories that received events in the last 5 s, with `SubtreeRescanner`;
  - more than 3 overflows in 10 s mark the store stale.
- **`SubtreeRescanner`** runs the directory engine into a temporary store, then, under the write lock, tombstones the old subtree, grafts the new nodes in by copying, and propagates the total deltas.

### Applying to the UI
- `LiveUpdateApplier` applies each batch under the write lock, bumps `StoreVersion`, and posts one coalesced `StoreChanged(version, affectedDirs)` through `SynchronizationContext.Post`.
- **Tree:** the visible row list is rebuilt (thousands of rows, under 1 ms). Selection and the top-row anchor are kept by NodeId. A selected node that is now Deleted moves the selection to its parent.
- **Treemap:** relayout happens only when a structural change touches a visible rect, or when the accumulated weight change exceeds 1% of the layout root, at most once per second. Otherwise the old layout stays.
- Frames are always composed off-screen and swapped atomically, so there is never a clear-to-background flash.
- **LatestMTime on delete:** the affected ancestor chain is recomputed from its children.

## 5. Treemap library (`DiskLens.Treemap`)
- **Source.**
  - `TreemapLayoutBuilder<TSrc> where TSrc : struct, ITreemapSource` (devirtualized).
  - Methods: `int GetChildren(uint n, Span<uint>)`, `long Weight(uint n)` (Size, Alloc or FileCount by mode; Percent mode uses Size), `bool IsContainer`, `ushort ColorKey` (ExtId).
  - The App supplies `NodeStoreTreemapSource`.
- **Output.** `TreemapLayout` is a pooled `TmRect[]`, where `TmRect{float X, Y, W, H; uint Node; int Parent; ushort Depth; byte Kind /*Leaf, Container, SmallItems, FreeSpace*/; byte Flags; float S1x, S2x, S1y, S2y}`, plus `Dictionary<uint, int> NodeToRect` and a label list.
- **Squarified (Bruls, Huizing, van Wijk).**
  1. Take the children with weight > 0, sorted descending. After finalize the child blocks are already sorted; an O(k) check confirms it, otherwise sort the copy.
  2. Scale each child's area to its share of the rect: `area_i = w_i · A / W`.
  3. Fill rows along the shorter side while `worst(row + c) ≤ worst(row)`, where `worst = max(s²·rmax/(w²·…))` in its standard form, computed in double.
  4. When a row is full, lay it out and shrink the rect.
- **Culling.** Because the order is descending, the first child with area < `MinTilePx²` (default 3 px, scaled for DPI) ends the loop. All remaining children merge into one `SmallItems` tile ("N küçük öğe"), placed last.
- **Nesting.**
  - When a container rect is at least 40×24 px, "Show hierarchy" is on and the style is Nested, it gets a header strip (font height + 2 px, DPI-scaled, drawn only when H ≥ 3× header) and padding of `max(1, 3 − depth/2)` px.
  - Containers below the threshold render as leaves with the folder color. This is the "lazy depth" rule.
  - An optional MaxDepth setting caps nesting.
  - The rect count is bounded by about pixels / MinTile²; typically 50–200k rects at 4K.
- **Cushion coefficients.** Accumulated at each level: `s1 += 4h(x2+x1)/(x2−x1)` and `s2 −= 4h/(x2−x1)` for each axis, with `h = H·F^depth`. Defaults are H = 0.38 and F = 0.91.
- **`LayoutCache`.** Keyed by `(root, mode, size, optionsHash)` and checked against `StoreVersion`. An LRU of 8 keeps back and forward instant.
- **Rasterizer (`CushionRenderer`).**
  - The image is split into 64-row bands, and leaves are bucketed per band. `Parallel.For` runs over the bands.
  - Per leaf row, 8 pixels at a time with `Vector256<float>`:
    - `nx = −(2·s2x·(x + 0.5) + s1x)`, `ny` per row, `nz = 1`.
    - `I = Ia + Is·max(0, (nx·Lx + ny·Ly + Lz) · rsqrt(nx² + ny² + 1))`, with L = normalize(−1, −1, 10), Ia = 0.15, Is = 0.85.
    - RGB = base × I, converted to int32 and packed into `0x00RRGGBB`, written straight into the DIB rows.
    - The same span fills the `uint[] id` buffer with the rect index.
  - A scalar path is used when `!Vector256.IsHardwareAccelerated` and doubles as the test oracle.
  - **Flat mode:** a solid fill plus a 1 px darker edge.
  - Header strips use a fill that depends on depth.
- **`ColorMap`.**
  - The top 12 extensions by weight under the current root get the distinct hues of a fixed qualitative palette, with separate light and dark variants.
  - The rest map by category: video, audio, image, archive, executable/library, document, code, disk-image/database.
  - Everything else is neutral gray.
  - Special colors: folder-leaf slate, SmallItems dark gray with a hatch, FreeSpace light hatch with "Boş alan".
- **Free-space tile.** Shown when the scan root is a volume root, the option is on, and the mode is Size or Allocated. It is a pseudo child with weight = `TotalNumberOfFreeBytes`.
- **Hit testing and overlay.**
  - Hit test: `id[y·W + x]` gives the rect and then the node, in O(1).
  - Hover and selection draw outlines. A culled node outlines its nearest ancestor that has a rect.
  - Extension highlight (from the Dosya Türleri tab) dims non-matching leaves with a second pass over the leaves, without relayout.
- **`RenderJobRunner`.** Single-flight on a background thread: a new request cancels the old one. It produces a `TreemapFrame` (back DIB, ID buffer, layout) that the UI swaps in. During a resize, the old frame is stretched with `StretchBlt` until the new one arrives (50 ms debounce).
- **Targets at 3840×2160 on the 7600:**

| Stage | Budget |
|---|---|
| Layout (200k rects) | ≤ 10 ms |
| Cushion raster | ≤ 8 ms |
| Labels and legend | ≤ 5 ms |
| Blit | ≤ 2 ms |
| **Total** | **< 30 ms** |

  At 1080p the total is under 8 ms. The "Level of detail" option is unnecessary.

## 6. WinForms UI
- **Startup.** `Program.Main`:
  1. Fix the arguments (§7).
  2. Set PHCM.
  3. `ApplicationConfiguration.Initialize()`.
  4. `ThemeManager.Apply` (`Application.SetColorMode`).
  5. `Loc.Load`, then show `MainForm`.
  
  Targets: first paint under 300 ms with R2R, and no heavy static initializers.
- **Toolbar (`MainToolbar`, ToolStrip).**
  - Glyphs are drawn at runtime per DPI from "Segoe Fluent Icons", or "Segoe MDL2 Assets" on Windows 10.
  - Items:
    - drive dropdown: label, free/total, FS; filled on a background thread because `DriveInfo.IsReady` can block;
    - Klasör seç (`FolderBrowserDialog`);
    - Tara, Durdur, Yenile, and "Seçili klasörü yenile";
    - Mode: Boyut / Ayrılan / Dosya sayısı / Yüzde;
    - Unit: Otomatik, B, KB, MB, GB, TB, plus decimals 0–3;
    - Genişlet (1–6, Tümü);
    - search box;
    - shield button "Yönetici olarak yeniden başlat" (shield via `SHGetStockIconInfo(SIID_SHIELD)`), hidden when elevated;
    - Dil (Türkçe / English), Tema (Açık / Koyu / Sistem), Seçenekler.
  - A second row holds Geri, İleri and Üst, then the `BreadcrumbBar` (owner-drawn, clickable segments).
- **Body.**
  - `SplitContainer`: left is `VirtualTreeGrid`; right (or bottom, per setting) is a `ThemedTabControl`.
  - Tabs:
    - **Ağaç Harita**: `TreemapControl`.
    - **Dosya Türleri**: `VirtualGrid` with swatch, Uzantı, Tür (`SHGetFileInfo(".ext", SHGFI_USEFILEATTRIBUTES|SHGFI_TYPENAME)`, which touches no disk), Boyut, Ayrılan, %, Dosya. Scoped to the focus folder. A click highlights that extension in the treemap.
    - **En Büyük Dosyalar**: N = 1000 (setting). Columns Ad, Boyut, Ayrılan, Değiştirilme, Yol. A double-click reveals the file in the tree.
  - Stats and Top-N computation:
    - Over the whole store: a linear parallel pass with per-thread arrays or min-heaps (10M nodes in about 30 ms).
    - Over a subfolder: a DFS.
    - Runs off the UI thread with a 300 ms debounce, and only while its tab is visible.
- **`VirtualTreeGrid`.**
  - A custom `Control` with `OptimizedDoubleBuffer | AllPaintingInWmPaint | UserPaint | Selectable`.
  - Native scroll bars come from `CreateParams` (WS_VSCROLL/WS_HSCROLL) with `SetScrollInfo`. Dark mode uses `SetWindowTheme(Handle, "DarkMode_Explorer", null)`.
  - **`RowList`:** a growable `uint[]` row array (NodeId, or `0x80000000 | DirId` for the `[N dosya]` pseudo row) plus a `byte[]` depth array.
    - Expand inserts the sorted children: column sort by the active column, with a per-directory sort cache keyed by StoreVersion.
    - Collapse removes the following rows that are deeper.
    - Expand-to-level N rebuilds from the root. "Tümü" warns above 2M rows.
    - The "Dosyaları ağaçta göster" option inlines files; by default they are grouped.
  - **Columns** (`TreeGridColumns`; header click sorts, drag resizes, right-click picks columns, reset is available):
    - Ad: expander, system icon, gradient bar showing the share of the parent;
    - Boyut, Ayrılan, % Üst (with an in-cell bar), Dosyalar, Klasörler;
    - Son Değişiklik (recursive);
    - Öznitelikler `RHSDACPTOLEZ`;
    - Uzantı, Bağlantı sayısı, Tam Yol;
    - Sahip: optional, lazy, visible rows only, through a background `GetSecurityInfo` queue with a cache.
  - **Painting:**
    - only visible rows (40–80);
    - `TextRenderer.DrawText` with per-DPI cached fonts;
    - numbers right-aligned;
    - `SizeFormatter` uses the culture of the chosen language (tr-TR: `1.234.567`, `1,5 GB`; 1024-based);
    - items at or above 15% of the scan total are bold; compressed items are blue; secondary hard links are gray italic;
    - an "incomplete" glyph shows while `Pending > 0`.
  - **Icons:** `IconCache` is per ExtId, using `SHGetFileInfo(SHGFI_USEFILEATTRIBUTES|SHGFI_SYSICONINDEX|SHGFI_SMALLICON)` and drawn with `ImageList_Draw` from the system image list. It never extracts icons per file.
  - **Keyboard:**
    - arrow keys, PgUp/PgDn, Home/End;
    - Left collapses or goes to the parent, Right expands or goes to the first child;
    - `*` expands the subtree, `+`/`-` expand and collapse;
    - Enter drills the treemap;
    - F5 refreshes, Ctrl+F searches, F3 goes to the next match;
    - Ctrl+C copies the path, Del sends to the Recycle Bin, Shift+Del deletes permanently, Alt+Enter opens Properties;
    - type-ahead works on visible rows.
  - Multi-select: Ctrl and Shift, stored as a `HashSet<uint>`.
- **Search (`NameSearch`).** A parallel OrdinalIgnoreCase substring scan over the name pool, about 30 ms for 3M names. Results are kept as a match list; revealing a match expands its ancestors.
- **Item actions (`ShellActions`, own ContextMenuStrip).**
  - Aç: `ShellExecute "open"`.
  - Explorer'da göster: `ILCreateFromPathW` plus `SHOpenFolderAndSelectItems`.
  - Yolu kopyala.
  - Sil (Del, Geri Dönüşüm Kutusuna taşır):
    1. Our own confirmation: "N öğe (X GB) taşınsın mı?".
    2. `IFileOperation` (`[GeneratedComInterface]`, CLSID `3ad05575-8857-4850-9277-11b85bdb8e09`) with `FOF_ALLOWUNDO | FOFX_RECYCLEONDELETE | FOF_NOCONFIRMATION | FOF_WANTNUKEWARNING`, so an item too large for the bin is never permanently deleted silently.
    3. Fallback: `SHFileOperationW(FO_DELETE, FOF_ALLOWUNDO)`.
    4. Apply the removal locally if no live watcher is running.
  - Kalıcı olarak sil… (Shift+Del): the same refusals and store update as "Sil", a confirmation that says "Bu işlem geri alınamaz.", then `SHFileOperationW(FO_DELETE, FOF_NOCONFIRMATION)` without `FOF_ALLOWUNDO` (the shell still reports per-item errors).
  - Özellikler: `SHObjectProperties(hwnd, SHOP_FILEPATH, path, null)`.
  - Bu klasörü tara, Ağaç haritada yakınlaştır.
- **Selection and navigation.**
  - `SelectionService` is the single source of truth and raises `SelectionChanged(node, source)`.
  - Tree to treemap: the treemap root follows the selected folder (option on by default) and outlines the node.
  - Treemap to tree: reveal and select the node.
  - Double-click in the treemap drills down.
  - `NavigationHistory` drives Back, Forward and Up, and the breadcrumb.
- **Progressive refresh.**
  - During a scan, a 200 ms `Forms.Timer` invalidates visible rows and the status bar. The treemap relayouts once per second on its background job.
  - All heavy work runs off the UI thread with cancellation, and results come back through `BeginInvoke`.
  - A debug heartbeat (Ctrl+Shift+D) shows the maximum UI-thread stall. The acceptance limit is 50 ms.
- **Status bar.** Fields:
  - state: `Taranıyor… 1.234.567 öğe · 245.000/sn · 00:03` or `Tamamlandı 2,8 sn`;
  - `Boş: 412 GB / 931 GB`;
  - `Dosya 1.501.234 · Klasör 210.000`;
  - `Küme 4.096 bayt (NTFS)`;
  - `Motor: MFT|Dizin`;
  - `Canlı: USN|İzleyici|Kapalı`;
  - a `⚠ 12 hata` link that opens `ErrorListForm`.
- **`ErrorListForm`.** A virtual ListView with Yol, Hata and Kod columns, plus Kopyala and "Yönetici olarak yeniden başlat" buttons.
- **`OptionsForm`.** Four tabs:
  - **Genel:** language, theme, Explorer menu checkbox, "Her zaman yönetici olarak başlat" (relaunches at startup).
  - **Tarama:** engine, thread count, skip unpopulated cloud folders, count hard links once, show NTFS metadata, count directory index allocation, live updates.
  - **Görünüm:** files in tree, size bars, bold for 15%, compressed in blue, times in dates, decimals.
  - **Ağaç harita:** position, style (Yastık / İç içe / Düz, i.e. Cushion / Nested / Flat), headers, labels, legend, single files, free-space tile, minimum tile size.
- **Theme (`ThemeManager`).**
  - A `Palette` record for Light and Dark: Back, Surface, Text, TextDim, Accent, Sel, SelInactive, Grid, BarFrom, BarTo, Header.
  - Custom controls paint from the palette.
  - Standard controls use `Application.SetColorMode`, which is experimental (WFO5001) and isolated here.
  - The title bar uses `DwmSetWindowAttribute(DWMWA_USE_IMMERSIVE_DARK_MODE = 20)`.
  - ToolStrips get a custom `ToolStripProfessionalRenderer` color table.
  - The System setting reads `HKCU\…\Themes\Personalize\AppsUseLightTheme` and listens to `SystemEvents.UserPreferenceChanged`.
- **DPI.**
  - Forms use `AutoScaleMode.Dpi`.
  - Custom controls take every metric from `DeviceDpi` and `LogicalToDeviceUnits`, and in `OnDpiChangedAfterParent` rebuild fonts, row height, glyphs and the treemap pixel size.
  - Test at 100, 150 and 200%, and while moving between monitors.

## 7. Explorer context menu (`ShellIntegration`, per-user, no admin)
For each `K` in `Directory`, `Directory\Background` and `Drive`:
```
HKCU\Software\Classes\K\shell\DiskLens
    (Default) = "DiskLens ile tara"   (text in the current UI language; re-registered when the language changes)
    Icon      = "<exe>",0
HKCU\Software\Classes\K\shell\DiskLens\command
    (Default) = "<exe>" "%V"
```
- Toggled from Options. Disabling calls `DeleteSubKeyTree(…, false)`.
- At startup, if the option is on and the registered exe path differs from `Environment.ProcessPath`, the entry is rewritten.
- **Pitfall:** for a drive, `"%V"` expands to `"C:\"`, which `CommandLineToArgvW` parses as `C:"`. `CommandLine.Normalize` turns `^[A-Za-z]:"?$` back into `X:\` and trims stray quotes.
- On Windows 11 the entry sits under "Daha fazla seçenek göster" (Shift+F10). The modern menu (MSIX plus IExplorerCommand) is out of scope.

## 8. Localization, settings, command line
- **Localization: a lightweight embedded table, not resx.**
  - `enum S` lists every key.
  - `Localization/en.json` (neutral) and `tr.json` are embedded resources, parsed with System.Text.Json source generation into `string[]` indexed by `(int)S`.
  - `Loc.T(S.Scan)` falls back to English for a missing key.
  - `Loc.Changed` triggers `ApplyStrings()` on each form, so the language switches at runtime.
  - Why not resx: there are no satellite DLL loads, no dependency on the designer or code generator (CLI builds would not regenerate the code), and switching is simple.
  - A test checks that both files cover every enum value.
  - Number and date formatting use the chosen culture (tr-TR or en-US). Comparisons are always Ordinal or Invariant, enforced by the CA rules set as errors.
  - Turkish is the default when `CurrentUICulture.TwoLetterISOLanguageName == "tr"` or no setting exists.
- **Settings.**
  - `AppSettings` is a record serialized with `SettingsJsonContext` (source generation) to `%APPDATA%\DiskLens\settings.json`.
  - Saves are atomic: write a temp file, then `File.Move(overwrite: true)`.
  - Portable mode: when `DiskLens.portable` or `settings.json` sits next to the exe, that folder is used.
  - Fields:
    - language, theme, window bounds and state;
    - splitter positions, treemap position;
    - columns (id, width, visible, order), sort;
    - mode, unit, decimals;
    - engine, threads;
    - cloud, hard-link, ADS, metadata and directory-index options;
    - files in tree, live updates, context menu;
    - treemap style and flags, minimum tile;
    - Recent paths (10), admin hint, TopN.
- **Command line:** `DiskLens.exe [path] [--engine auto|mft|dir] [--threads N] [--lang tr|en|es|fr|zh|hi|pt] [--no-live] [--restarted]`.
  - A small hand-written parser, with the drive-quote fix.
  - A path starts a scan immediately.
  - `--engine mft` when not elevated offers the restart.

## 9. Size semantics

| Case | Size (logical) | Allocated | MFT engine source | Dir engine source |
|---|---|---|---|---|
| Normal file | EOF | cluster-rounded allocation | `$DATA` DataSize / AllocatedSize (LowestVcn=0) | EndOfFile / AllocationSize (class 60) |
| Resident (tiny) | value length | **0** (stored in the MFT record) | resident ValueLength, flag Resident | Alloc < ClusterSize on NTFS → 0 |
| NTFS compressed | EOF | real on-disk size | `CompressedSize` @+0x40 | FileCompressionInformation (class 28) via relative open |
| Sparse | EOF | allocated clusters | `CompressedSize` (sparse flag) | class 28, same as above |
| WOF / CompactOS | original EOF | backing `WofCompressedData` size | unnamed sparse `$DATA` + ADS rule | open without OPEN_REPARSE_POINT → class 28 (WOF filter answers) |
| Dehydrated cloud | cloud EOF (counted) | local allocation (≈0) | metadata only | enumeration only, **never opened** |
| Hard links (n>1) | counted once at the primary (minimum `(parentFrn, name)`) | once | multiple `$FILE_NAME` | FRN bitmap / ReFS id set + finalize rule |
| ADS | excluded (Explorer semantics) | **included** | named `$DATA` | not enumerated (documented gap; MFT is the reference) |
| Directory own | 0 | 0, or $I30 index allocation (option) | `$INDEX_ALLOCATION` | 0 |
| Junction / symlink / mount point | 0, not followed | 0 | reparse tag | tag in the entry; descend only if not a name surrogate |
| NTFS metafiles | under `[NTFS meta verisi]`, `$BadClus:$Bad` ignored | `$UsnJrnl:$J` sparse alloc | records 0–15, `$Extend` | not visible |

- **Totals:**
  - Size = Σ primary logical sizes.
  - Allocated = Σ allocation (+ADS).
  - Files = number of unique files.
- **"Count each link" option:** matches Explorer.
- **Volume summary:** `Used = Total − Free` (GetDiskFreeSpaceExW). "Hesaplanmayan" = Used − root Allocated covers metadata, inaccessible folders, VSS storage and reserved storage.
- **Stale directory-entry sizes:** in the dir engine, sizes from the directory index can be out of date (files open for writing). This is a known limitation; the MFT engine is the truth.

## 10. Milestones and verification

| # | Milestone | Verified by |
|---|---|---|
| M0 | Skeleton: global.json, props, slnx, empty `MainForm`, build.ps1 using the x64 host | build and test green; window opens; publish R2R ok |
| M1 | Interop, `VirtualArray`, NodeStore, DirTable, NameStore, ChildPool, ExtensionTable, Aggregator | concurrency stress tests; 10M synthetic nodes inserted in under 1 s at about 100 B/node |
| M2 | `DirScanEngine` and `Bench scan` | totals equal a reference walker (`Directory.EnumerateFileSystemEntries`, AttributesToSkip=0) on a fixture and on D:\ |
| M3 | MFT parser with synthetic tests, then `MftScanEngine`, then `Bench compare` | diff report MFT vs Dir on C: and D:, with every difference explained by category |
| M4 | UI core: tree grid, toolbar, status bar, progressive scan, stop, refresh, error list | scan of C: with no UI stall over 50 ms |
| M5 | Treemap library, control, selection sync, `Bench treemap` | 4K under 30 ms; vector raster equals scalar |
| M6 | Dosya Türleri and En Büyük Dosyalar | results match a brute-force LINQ pass in tests |
| M7 | Shell actions, context menu, command line, admin restart | manual: Explorer verb on folder, background and drive; recycle and undo |
| M8 | Live updates: USN, RDCW, subtree rescan | after scripted create, delete, rename and move, totals equal a full recompute |
| M9 | TR/EN, themes, DPI, Options, settings persistence | checklist at 100/150/200%; language switch at runtime |
| M10 | Performance and memory pass; publish zip | benchmark matrix CSV meets the targets |

**Speed measurement**
- `scripts\bench-matrix.ps1` runs `Bench scan <C:\|D:\> --engine mft|dir --repeat 5 --json`. Each run reports wall time to finalize, entries/s, peak working set and private bytes.
- **Cold runs** follow `Bench purge-standby` (elevated, run by the user: `NtSetSystemInformation(SystemMemoryListInformation, MemoryPurgeStandbyList)`) or a reboot. **Warm runs** are back-to-back.
- Matrix: {C:, D:} × {cold, warm} × {elevated MFT, elevated Dir, non-elevated Dir}.
- Targets:
  - C: with MFT: ≤ 3 s cold.
  - Non-elevated Dir on NVMe: warm target to be set from the M0 baseline measurements.
  - Memory: ≤ 120 B/node.

**Correctness cross-checks**
1. `Bench compare`: the MFT store and the Dir store on the same volume, joined by path.
   - Per-directory differences are classified: ADS, hard-link primary location, metafiles, stale directory-entry size, inaccessible in Dir.
   - Volume Σ Size must match apart from those classes.
2. Explorer Properties on `D:\Projects` and `C:\Program Files`, with "count each link" and ADS excluded, so the results should match exactly.
3. MFT root Allocated + meta + unattributed vs `GetDiskFreeSpaceExW` used space: within 2%.
4. **Integration fixture** (`TempTreeFixture` builds it under `%TEMP%`; the Dir engine must report the exact expected values):
   - files of known sizes;
   - a sparse file (FSCTL_SET_SPARSE plus SetEndOfFile);
   - an LZNT1-compressed file (FSCTL_SET_COMPRESSION);
   - hard links (CreateHardLinkW);
   - an ADS (`file:s`);
   - a junction (FSCTL_SET_REPARSE_POINT);
   - a path over 260 characters;
   - names `çğıöşü İI.txt`.

**Unit tests**
- `SquarifierTests`: area sums equal the rect area within 1e-3; no overlaps; worst aspect ratio is bounded; zero weights; SmallItems merging.
- `NestedLayoutTests`: header and padding geometry; lazy depth.
- `CushionRendererTests`: golden hash at 256×256; vector path equals scalar path within ±1 per channel.
- `NodeStoreConcurrencyTests`: 12 writers plus a reader checking "published ⇒ valid" and totals that only grow.
- `AggregatorTests`: Interlocked totals equal the bottom-up recompute.
- `MftRecordParserTests` (records built with `MftRecordBuilder`):
  - fixups and torn-fixup detection;
  - resident and non-resident `$DATA`; compressed with CompressedSize; sparse;
  - ADS and WofCompressedData;
  - Win32 + DOS pair; POSIX hard links;
  - extension record with a `LowestVcn > 0` segment;
  - `$ATTRIBUTE_LIST`;
  - `$BadClus`;
  - 4096-byte records;
  - fuzzing with random bytes that must never throw or overrun.
- `RunListDecoderTests`: negative deltas, sparse runs, 1–8 byte fields.
- `UsnRecordParserTests` (V2 and V3).
- `LiveApplierTests`: create, delete, move and resize equal a full recompute.
- `SizeFormatterTests` (tr and en), `CommandLineTests` (`"C:\"` quoting), `LocalizationTests` (key coverage).

**UI smoke checklist**
- Scan the fixture.
- Expand to level 3; sort by each column.
- Treemap click selects in the tree, and the reverse.
- Drill down, back, up.
- Delete to the Recycle Bin and undo.
- Dark and light; TR and EN.
- 150% DPI and moving between monitors.
- Elevated restart keeps the path.
- Live update shows a new 1 GB file within 1 s.

## 11. Risks and mitigations
- **x86 `dotnet` first on PATH.** `build.ps1` pins `C:\Program Files\dotnet\dotnet.exe`. The fix is documented in the README; the app is x64-only.
- **NuGet access** is needed only for the test packages. Core, Treemap and App have no package dependencies.
- **MFT edge cases** (4K records, `$ATTRIBUTE_LIST` on `$MFT`, corruption, BitLocker unlocked is fine). Defenses: strict bounds checks, fuzz tests, re-reading torn records, and automatic fallback to the Dir engine.
- **The MFT is read live, not as a snapshot.** Mitigated by capturing the USN before reading and replaying it afterwards.
- **Cloud hydration and network listing.** The app never opens placeholders, uses PHCM_EXPOSE, and skips RECALL_ON_OPEN folders. `SL_RETURN_ON_DISK_ENTRIES_ONLY` (0x8) should be tested as a further guard.
- **Interlocked contention at the root.** Profile it first; the fallback is a per-thread delta cache for the top levels.
- **Handle leaks** in the relative-open refcounting. `Bench` reports the process handle count; tests assert it is zero at the end.
- **Redirectors that reject relative opens or class 60.** A per-volume fallback chain that ends at `FindFirstFileExW`.
- **Many WOF or compressed files** (CompactOS) cost an extra open each. Measure it; an option can fall back to AllocationSize.
- **The elevated whole-process restart.** Effects: mapped drives are invisible elevated (EnableLinkedConnections), and UIPI blocks drag-and-drop from Explorer (not in v1). The helper process is planned for v2 behind the `VirtualArray` backing abstraction.
- **Experimental WinForms dark-mode API (WFO5001).** It is isolated in `ThemeManager`, with manual palette painting as the fallback.
- **Turkish-İ casing bugs.** CA1304/1305/1307/1309/1310 are errors; Ordinal comparison everywhere; invariant lowercasing for extensions.
- **RDCW overflow on busy volumes.** 512 KB buffers, hot-set rescans, and a stale indicator.
- **Memory on 10M+ node volumes.** Reservation is cheap; Latin-1 name packing is an optional step to about 82 B/node; a full store for sub-folder MFT scans can be compacted later.
- **Startup regressions.** R2R, JSON source generation, no reflection-heavy initialization; first paint is measured in CI-like runs of the benchmark script.

### Critical files for implementation
- D:\Projects\DiskLens\src\DiskLens.Core\Model\NodeStore.cs (with `VirtualArray.cs`, `DirTable.cs`, `ChildPool.cs`, `Aggregator.cs`)
- D:\Projects\DiskLens\src\DiskLens.Core\Scanning\Dir\DirScanEngine.cs (with `WorkScheduler.cs`, `DirEnumerator.cs`)
- D:\Projects\DiskLens\src\DiskLens.Core\Scanning\Mft\MftRecordParser.cs (with `MftVolumeReader.cs`, `MftTreeBuilder.cs`)
- D:\Projects\DiskLens\src\DiskLens.Treemap\CushionRenderer.cs (with `Squarifier.cs`, `NestedLayoutBuilder.cs`)
- D:\Projects\DiskLens\src\DiskLens.App\Controls\VirtualTreeGrid.cs (with `TreemapControl.cs`, `Services\ScanController.cs`)
- Reference data: C:\Users\ALPEMI~1\AppData\Local\Temp\claude\de0a6fcbb258fd4c\3e4cba47-87b3-48be-9df7-b3c7e95759ad\tasks\ws310aue2.output

---

## Eleştiri: ntfs-dotnet

## DiskLens v1 plan review: Windows/NTFS/.NET correctness and performance

### BLOCKER

**1. Linear passes can touch uncommitted pages and kill the process.**
- **Problem:** §2.7 bumps `NodeCount` with `Interlocked.Add` *before* `EnsureCommitted`. Stats, top-N and search scan `0..NodeCount` during the scan and only skip non-Valid nodes. Reading a reserved page that is not yet committed is an access violation, which .NET cannot catch, so the process dies.
- **Fix:**
  - Give each `VirtualArray` a volatile `CommittedCount`. Linear readers clamp to `min(NodeCount, CommittedCount of every array they touch)`.
  - Treat a failed `VirtualAlloc(MEM_COMMIT)` (commit limit) as a scan error, not a null dereference.
  - Add a Debug bounds assert in the indexer.

**2. The elevated restart breaks on drive roots, which is the main MFT use case.**
- **Problem:** `$"\"{path}\" --engine auto --restarted"` with `C:\` produces `"C:\" --engine…`. The argv parser reads `\"` as a literal quote, so one argument swallows the rest of the line: `C:" --engine auto --restarted`. `CommandLine.Normalize`'s regex `^[A-Za-z]:"?$` does not match this.
- **Fix:**
  - Build the arguments with `ProcessStartInfo.ArgumentList`, or double any backslashes that come before the closing quote.
  - Add `CommandLineTests` for `C:\` and `D:\a b\` combined with other flags.

### MAJOR

**3. A raw MFT read returns the on-disk state, not the cached state.**
- **Problem:** `NO_BUFFERING` reads on the volume bypass the cache manager. NTFS caches `$MFT` and writes dirty records back lazily. Records changed shortly *before* the `NextUsn` capture can be stale or missing, and replaying from `NextUsn` will not repair them.
- **Basis:** reasoned from how the cache manager works. An OSR thread confirms that NTFS caches the MFT through the cache manager. I have not tested it.
- **Fix:**
  - Start the replay earlier: from the first record with `TimeStamp ≥ scanStart − 60 s`, or from `max(FirstUsn, NextUsn − 8 MB)`.
  - Re-query every touched FRN through `FSCTL_GET_NTFS_FILE_RECORD`, which is served from the cache. The idempotent apply makes over-replay safe.

**4. The fixup state of `FSCTL_GET_NTFS_FILE_RECORD` output is undocumented.**
- **Problem:** If NTFS returns its in-memory copy with fixups already applied, running `MftFixup` again flags every record as torn. The torn-record re-read loop then never ends, and live re-queries fail.
- **Fix:**
  - `MftRecordParser.Parse(span, FixupMode.Apply|AlreadyApplied|Detect)`. Detect applies fixups only when every sector tail equals `usa[0]`.
  - Cap re-reads at one per record.
  - Add an M3 test on live 1K-record and 4K-record volumes.

**5. USN journal semantics** (confirmed in the Microsoft "Change Journal Records" doc)

| | Problem | Fix |
|---|---|---|
| a | Once a reason bit is set, repeated changes of the same kind write no new record until the file is closed. A file being written (a 1 GB copy) gives one early DATA_EXTEND, then silence, so the "re-query once per second" path never fires. | Keep an "open-hot" set of FRNs whose last record lacked CLOSE. Poll them with `FSCTL_GET_NTFS_FILE_RECORD` every second until CLOSE arrives. |
| b | Reasons accumulate, so FILE_CREATE shows up again on every later record until close. | Create must be an upsert: if `FrnMap` already holds the node with the same Seq, update it. If CREATE and DELETE land in one batch, drop both. |
| c | `MftParseState.Seq` is freed after the build, so record reuse cannot be detected. | Keep `u16 Seq[record]` permanently (2 B per record). |
| d | Renaming or removing a *secondary* hard link (HARD_LINK_CHANGE, RENAME_*) cannot be found through `FrnMap`. | Resolve the link by `(parentFrn, name)` through `HardLinkIndex`. |
| e | `ERROR_JOURNAL_NOT_ACTIVE` (1179) is not handled, and `StartUsn` is never checked against `FirstUsn`. An OVERLAPPED handle with a NULL `lpOverlapped` in `DeviceIoControl` is invalid. | Handle 1179 and check `StartUsn ≥ FirstUsn` before each read. Either pass a real OVERLAPPED and wait on it, or open the handle synchronously; `CancelIoEx` works with both. |

**6. ReadDirectoryChangesExW assumptions are wrong** (verified against Microsoft docs)
- **Ex is NTFS-only.** The docs say Ex "is currently supported only for the NTFS file system" and fails with `ERROR_INVALID_FUNCTION`.
  - ReFS (Dev Drive), exFAT, FAT and SMB all need plain `ReadDirectoryChangesW` plus a re-query, not just SMB.
  - Fall back on `ERROR_INVALID_FUNCTION` or `ERROR_INVALID_PARAMETER`.
  - Allow `UsnJournalWatcher` on elevated ReFS, which has a journal with V3 records.
- **Short names and 64-bit ids.** `FILE_NOTIFY_EXTENDED_INFORMATION` may return the 8.3 short name ("unspecified which one"). `FileId` and `ParentFileId` are 64-bit `LARGE_INTEGER`.
  - Resolve by FileId through `FrnMap` first, then `GetLongPathNameW`, then `PathResolver`.
- **SIZE and LAST_WRITE fire late.** They are detected only "when the cache is sufficiently flushed", so the "1 GB within 1 s" smoke test will be flaky when not elevated. Relax that criterion.
- **Zero bytes is not always an overflow.** It can also mean the buffer was too large for the system to allocate. If the first completions all return 0, retry with 64 KB before declaring overflow.
- **Replay.** Re-query the file rather than applying the notification's sizes, so fresher scan values are not overwritten.

**7. Open handles block Safely Remove, chkdsk /f and format.**
- **Problem:** The USN volume handle, the RDCW root handle and the scan's directory handles make `FSCTL_LOCK_VOLUME` fail.
- **Fix:**
  - Call `RegisterDeviceNotification(DBT_DEVTYP_HANDLE)` per volume, using a hidden message window on the UI thread.
  - On `DBT_DEVICEQUERYREMOVE`, close every handle on that volume and mark Live as Kapalı (off).
  - On `DBT_DEVICEQUERYREMOVEFAILED`, re-open them.

**8. `StoreLock` (ReaderWriterLockSlim) can stall or deadlock the UI.**
- **Problems:**
  - Finalize holds the write lock for 50–150 ms, which is over the 50 ms UI stall budget.
  - The lock prefers writers. A live batch waiting behind a 30 ms Top-N, stats or layout reader blocks every UI paint for that long.
  - With the default NoRecursion policy, nested `EnterReadLock` calls in paint helpers throw.
  - `Parallel.For` workers that take the read lock while a writer waits deadlock against the job thread that already holds it.
- **Fix:**
  - The UI uses `TryEnterReadLock(0)` and shows the cached frame or rows when it misses.
  - Jobs take the lock once at the top level; inner code never locks.
  - Finalize sorts into a fresh `ChildPool` region without the lock, then swaps the pointers and version under the write lock in under 1 ms.
  - Long readers work in slices and release the lock between them.

**9. Data race in the directory engine's hard-link detection.**
- **Problem:** `Interlocked.Or` sets the bit, then `FrnMap[rec] = node` is written separately. A second thread that sees the bit already set can read `FrnMap` before it is written. It reads 0, which is the root, and records the wrong first node in `HardLinkIndex`. The finalize delta then subtracts from the wrong ancestor chain.
- **Fix:**
  - Claim the slot with a single `Interlocked.CompareExchange(ref FrnMap[rec], node+1, 0)`, so zeroed memory means empty.
  - Index by `FileId & 0xFFFFFFFFFFFF`, which masks out the sequence number.

**10. MFT reads on one synchronous handle run at queue depth 1.**
- **Problem:** A synchronous file object serializes I/O per handle (from memory). Two reader threads on one volume handle therefore never overlap.
- **Fix:** Open the volume with `FILE_FLAG_OVERLAPPED` and keep 2–4 reads in flight (`RandomAccess.ReadAsync` on an async handle), or give each reader thread its own handle.

### MINOR

**11. MFT parser hardening**
- `TotalAllocated` at +0x40 exists only in the compressed/sparse header form. Require `(Flags & 0x80FF) != 0` and `MappingPairsOffset ≥ 0x48`.
- Take ADS sizes only from the `LowestVcn == 0` instance.
- When `BytesPerCluster` is smaller than the record size, a record can straddle two MFT extents. Gather across the runs or re-fetch the record.
- Compute the stride as `RecordSize / (UsaCount − 1)` and bounds-check the USA.
- Record 5's parent is itself; break that self-loop.
- Make `FSCTL_GET_RETRIEVAL_POINTERS` on `X:\$MFT` the primary source of extents (the OS resolves `$ATTRIBUTE_LIST`). Keep the record-0 decode as a cross-check.

**12. LinkCount.** `LinkCount` at 0x12 also counts the DOS-name `$FILE_NAME` (from memory), so the "Bağlantı sayısı" (link count) column would show 2 for ordinary files. Count the non-DOS links that were kept instead.

**13. Cloud tag mask.** `0x9000xxxx` also matches ProjFS (`0x9000001C`) and WCI (`0x90001018`). Use `(tag & 0xFFFF0FFF) == 0x9000001A`.

**14. Enumeration status handling**
- Treat `STATUS_NO_SUCH_FILE` (0xC000000F) as the end of the listing. It is returned for empty directories that have no `.` or `..` entries: volume roots, FAT, FUSE drivers (from memory).
- Treat SUCCESS with `Information == 0` as the end, so the loop cannot spin.
- Add `STATUS_NOT_IMPLEMENTED` and `STATUS_INVALID_DEVICE_REQUEST` to the fallback triggers.
- Key the fallback cache by volume GUID or UNC share root, not by serial.
- Pass `SL_RETURN_ON_DISK_ENTRIES_ONLY` (0x8) by default. Per the docs it makes virtualization filters pass the request through and return on-disk entries only.

**15. Gate for the compressed/sparse correction is wrong.**
- **Problem:** Sparse files on NTFS volumes with clusters over 4 KB (no `FILE_FILE_COMPRESSION`) and on ReFS are never corrected.
- **Fix:**
  - Use the gate `(COMPRESSED && FILE_FILE_COMPRESSION) || (SPARSE && FILE_SUPPORTS_SPARSE_FILES) || WOF`.
  - In M2, measure whether the class-60 `AllocationSize` already equals the class-28 value. I believe NTFS stores TotalAllocated in the directory entry (unverified). If it does, only WOF files need the extra open.
  - Add a WOF file (`compact /c /exe:xpress4k`) to `TempTreeFixture`.

**16. Stale hard-link sizes.** The directory-entry sizes of hard links are stale for every link except the one last used. When two sightings of the same FileId report different EOF or Alloc, re-query once.

**17. ReadyToRun and hot loops.**
- **Problem:** R2R code has no on-stack replacement. A loop that runs once for the whole scan (a worker's main loop, a raster kernel) stays in baseline R2R code for its entire run.
- **Fix:** Put hot loops in methods that are called many times (per directory, per chunk, per band), or mark them `[MethodImpl(AggressiveOptimization)]`.

**18. LOH churn.**
- **Problem:** Each frame allocates a new `uint[W*H]` ID buffer (33 MB at 4K) and a 200k-entry `NodeToRect` dictionary. These are LOH allocations at 1 Hz during scans, which trigger gen2 collections.
- **Fix:** Put ID buffers in native memory or a two-slot pool. Replace `NodeToRect` with a pooled open-addressing table.

**19. DirTable layout contradiction.**
- **Problem:** §2.3 describes DirTable as a 64 B array of structs, but §2.7 assumes one array per field. With structs, every root-chain add hits one cache line. With per-field arrays, low DirIds still share lines (false sharing).
- **Fix:** Use per-field arrays and pad the first 64 entries.

**20. Paths.**
- Normalize every target with `GetFinalPathNameByHandleW(VOLUME_NAME_GUID)`. This covers SUBST drives (`\\.\X:` on a SUBST drive is not a volume), mounted folders and junctions.
- Use the `\\?\UNC\` form for shares.
- Strip `\\?\` before calling shell APIs (`ILCreateFromPathW`, `SHOpenFolderAndSelectItems`, `ShellExecute`, `IFileOperation` items).

**21. Benchmark validity.**
- **Problem:** Purging only the standby list leaves the active system-cache working set in place, so "cold" runs are warm.
- **Fix:**
  - Run `MemoryEmptyWorkingSets` (2), then `MemoryFlushModifiedList` (3), then `MemoryPurgeStandbyList` (4), via `SystemMemoryListInformation` (80) after enabling `SeProfileSingleProcessPrivilege` (from memory).
  - The M2 reference walker `Directory.EnumerateFileSystemEntries` skips reparse-point folders such as OneDrive and reports EOF only. Compare logical size only, with every hard link counted (as Explorer does).

**22. ReFS / Dev Drive.** With block cloning, the sum of Allocated exceeds used space. Detect `FILE_SUPPORTS_BLOCK_REFCOUNTING`, document it, and leave such volumes out of cross-check #3.

Sources:
- [ReadDirectoryChangesExW](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-readdirectorychangesexw)
- [FILE_NOTIFY_EXTENDED_INFORMATION](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ns-winnt-file_notify_extended_information)
- [FSCTL_GET_NTFS_FILE_RECORD](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-fsctl_get_ntfs_file_record)
- [NtQueryDirectoryFileEx](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntifs/nf-ntifs-ntquerydirectoryfileex)
- [Change Journal Records](https://learn.microsoft.com/en-us/windows/win32/fileio/change-journal-records)
- [OSR: MFT cached via the cache manager](https://community.osr.com/discussion/comment/297756)

---

## Eleştiri: ux-scope

# DiskLens v1 plan review: UX, scope and verifiability

## BLOCKER

1. **Elevated restart breaks for drive roots, which is the main way into the MFT engine.**
   - **Problem.** §3c builds the arguments as `$"\"{path}\" --engine auto --restarted"`. For `C:\` that gives `"C:\" --engine auto --restarted`. Under CommandLineToArgvW rules, `\"` is a literal quote and quoted mode continues. So argv[1] becomes `C:" --engine auto --restarted` and the flags are lost. `CommandLine.Normalize`'s `^[A-Za-z]:"?$` does not match it. Any path ending in `\` has the same problem.
   - **Fix.**
     - Build the arguments with `ProcessStartInfo.ArgumentList` (it escapes for you) and put the flags before the path.
     - Generalise Normalize to handle "ends with `"`".
     - Add `CommandLineTests` that round-trip `C:\`, `D:\Projects\`, `\\?\Volume{…}\` and paths with spaces through a real child process (`DiskLens.exe --echo-args`).

2. **Tree and treemap sync, as written, feeds back into itself.**
   - **Problem.** "Treemap root follows the selected folder" plus "treemap click → select in tree" means one click on a tile selects it in the tree, and the tree selection then re-roots the treemap. Every click becomes a drill-down and the map jumps.
   - **Fix.** Write the state machine into §6:
     - `TreemapRoot` and `Selection` are separate states.
     - A tree selection re-roots only when source = Tree and the folder is outside the current root.
     - A single click on a tile selects and outlines it; nothing else.
     - Double-click or Enter drills down and pushes history.
     - Back, Forward, Up and the breadcrumb change `TreemapRoot` only.
     - Arrow-key moves in the tree never push history.
     - Clicking a SmallItems tile selects its parent. The free-space tile cannot be selected.
     - Add `SelectionServiceTests` with fake views.

## MAJOR

3. **Treemap interactions are not fully specified.**
   - **Problem.** There is no hover tooltip anywhere, in the treemap or the tree. The legend's content and position, the rules for drawing labels, the treemap's right-click menu and the mouse back/forward buttons are all undefined.
   - **Fix.** Specify:
     - Treemap tooltip after about 400 ms: path, Size, Allocated, % of parent, Files, Last Modified, type. For SmallItems: "N küçük öğe · X GB".
     - Tree tooltip only on truncated cells.
     - Legend as an overlay strip with the 12 hues plus the categories and their sizes. Clicking an entry gives the same highlight as Dosya Türleri.
     - A label is drawn only if the rect is at least text width + 4 px and font height + 2 px. Text colour follows the tile's brightness; cap the label count.
     - The treemap uses the same `ContextMenuStrip` as the tree.
     - XButton1 and XButton2 map to Back and Forward.
     - Hover and selection outlines are drawn over the cached frame, with no re-render.

4. **The Dosya Türleri highlight cannot be seen.**
   - **Problem.** Dosya Türleri and Ağaç Harita are tabs of the same `ThemedTabControl`. Clicking an extension highlights a treemap that is hidden behind the other tab.
   - **Fix.**
     - Put the treemap in its own pane, with a separate bottom tab strip for {Dosya Türleri, En Büyük Dosyalar}. Alternatively, make the extension list the legend panel inside the treemap pane.
     - Define "focus folder" as `TreemapRoot`.

5. **Finalize stalls the UI just as the scan ends.**
   - **Problem.**
     - UI paint takes the read lock, and Finalize holds the write lock for 50–150 ms. At 10M nodes it will likely be longer: it sorts all child blocks, applies the hard-link fix and builds the extension stats.
     - The UI thread blocks, which breaks the M4 limit of 50 ms.
     - The same applies to `CompactUnderWriteLock` and bursts of live batches.
   - **Fix.**
     - Paint calls `TryEnterReadLock(0)`. If that fails, it shows the last back buffer with "Sonlandırılıyor…" and repaints on `StoreChanged`.
     - Finalize builds its sorted blocks and stats outside the lock and swaps them in under a write lock of at most 5 ms.
     - Add a finalize of 10M synthetic nodes to the stall test.

6. **The speed measurement is not end to end and comes too late.**
   - **Problem.**
     - DiskLens is timed through `Bench` (engine only, no UI or startup), which says nothing about the time a user waits from launch to a finished scan.
     - The targets are fixed before any baseline exists, so they are unproven.
   - **Fix.**
     - Move the baseline to M0: time DiskLens elevated and non-elevated on C: and D:. Derive the targets from those numbers.
     - Time the app end to end: DiskLens gets `--trace-timing out.json --exit-when-done`. It records process start, first paint, scan complete and UI idle.
     - Record the median of 5 runs plus min and max.

7. **Localization, DPI and theming are left until M9.**
   - **Problem.** Every string, owner-drawn metric and colour written in M4–M8 would have to be reworked, and Turkish is the default language.
   - **Fix.**
     - M4 delivers `Loc` (with tr and en entries for every new key), `ThemeManager` and `Palette`, and DPI-derived metrics.
     - From M4 on, every milestone's "Verified by" includes TR+EN, light+dark, and screenshots at 100/150/200%.
     - M9 shrinks to Options and settings polish.

8. **Single-instance behaviour is undefined, and that undermines the "re-root at no cost" promise.**
   - **Problem.**
     - Every Explorer "DiskLens ile tara" starts a new non-elevated process. Each one runs a full Dir scan, uses another 250 MB or more, starts another watcher, and races on `settings.json`.
     - The re-root in §3a.9 only works inside one process.
   - **Fix.**
     - Make the app single-instance per user, through the named pipe `DiskLens-<SID>`. A second process forwards its argv and exits. The running instance then re-roots or starts a scan.
     - The running instance may be elevated, so the pipe needs a DACL granting the user's SID and a Medium mandatory label (`S:(ML;;NW;;;ME)`). The client calls `AllowSetForegroundWindow(serverPid)`. (From memory: without the label, the integrity no-write-up rule blocks a medium client.)
     - Offer "Yeni pencerede aç" as an option.
     - Test: use the Explorer verb while an elevated instance is running. Expected: no new process and no rescan, and the path is selected within 200 ms.

9. **There is no crash-safety layer.**
   - **Problem.**
     - An exception on any dedicated `Thread` kills the process: scan workers, the USN reader, MFT readers and parsers, render jobs.
     - What happens when `EnsureCommitted` fails is not defined.
     - A corrupt `settings.json` is not handled.
   - **Fix.**
     - Wrap each thread's entry point in try/catch that calls `ScanSession.Fault(ex)`. That stops the scan or falls back, and says so in the status bar.
     - Set `Application.SetUnhandledExceptionMode(CatchException)` and handle `ThreadException`, `AppDomain.UnhandledException` and `UnobservedTaskException`. Each writes `%LOCALAPPDATA%\DiskLens\crash\*.txt` and shows a dialog with a Kopyala button.
     - A failed commit throws `InsufficientMemoryException`, which ends the scan with Partial.
     - A corrupt settings file is renamed to `settings.bad.json` and defaults are used.
     - Add a `--inject-fault scan|usn|render` test switch.

10. **The M2 reference walker cannot prove what M2 claims.**
    - **Problem.**
      - `Directory.EnumerateFileSystemEntries` exposes no AllocationSize and counts every hard link.
      - Its behaviour at junctions has to be pinned explicitly.
      - D:\ changes between the two scans (build output).
    - **Fix.**
      - Reference walker:
        - `FileSystemEnumerable` with a `ShouldRecursePredicate` that rejects ReparsePoint;
        - `GetCompressedFileSizeW` plus cluster rounding for Allocated;
        - de-duplication by FileId through `GetFileInformationByHandle`.
      - Require exact equality only on `TempTreeFixture`. On D:, diff per directory with a tolerance, on a quiet tree.
      - Tag tests that need admin (MFT, USN, SeBackup) with `[Trait("Requires","Admin")]` and add `build.ps1 test -Admin`.

11. **The M8 check compares the store with itself.**
    - **Problem.** "Totals equal a full recompute" only shows the aggregator is consistent, not that the store matches the disk.
    - **Fix.**
      - `scripts\live-check.ps1` churns 10k files plus a 1 GB file in a fixture and waits until no batch has arrived for 2 s.
      - `Bench compare --live-dump X --fresh <root>` must then report an empty path diff.
      - Run it once with USN and once with RDCW.

## MINOR

12. **No start screen.** Nothing says what appears when the app starts without a path. Add drive cards with label, used/free bar, FS, Recent (the 10 paths already in settings), and a shield "Hızlı tarama" button per NTFS drive, so the elevation choice comes before a slow scan rather than after it.

13. **The dark-mode note is out of date.** `Application.SetColorMode` is no longer experimental in .NET 10 ([what's new in WinForms for .NET 10](https://learn.microsoft.com/en-us/dotnet/desktop/winforms/whats-new/net100)). Remove `WFO5001` from NoWarn and from the risk list. For the custom controls' native scroll bars, use `SetStyle(ControlStyles.ApplyThemingImplicitly, true)` inside the `CreateParams` override instead of calling `SetWindowTheme` by hand.

14. **Scrolling breaks past 65,535 rows.** `WM_VSCROLL` carries only 16 bits of thumb position ([WM_VSCROLL docs](https://learn.microsoft.com/en-us/windows/win32/controls/wm-vscroll)). For thumb tracking, use `GetScrollInfo(SIF_TRACKPOS)`.

15. **Re-sorting during a scan makes rows jump.** Cap re-sorting of expanded folders at 1 Hz and keep the anchor row fixed. Build "Tümü" expansion off the UI thread. Patch `RowList` per affected folder instead of rebuilding it when 2M rows are present.

16. **Over-engineering to cut from v1:**
    - the `IFileOperation` path: keep only `SHFileOperationW` with `FOF_ALLOWUNDO|FOF_WANTNUKEWARNING`;
    - the ReFS striped `UInt128` sets (on ReFS, count every link);
    - the Owner column;
    - `Bench mft-dump`;
    - `purge-standby`: use RAMMap's "Empty System Working Set" plus "Empty Standby List" or a reboot. From memory, purging the standby list alone leaves metadata in the system working set. Check that a run was cold through the PhysicalDisk read-bytes counter;
    - portable mode.
    
    Also replace the three-way style setting (Yastık / İç içe / Düz, i.e. Cushion / Nested / Flat) with two independent switches, shading {Cushion, Flat} and layout {Nested, Leaves only}.

17. **Shell APIs fail on paths of 260 characters or more.** `SHOpenFolderAndSelectItems`, `SHObjectProperties` and `ShellExecute` cannot take them. Disable those items or show an error, and add the fixture's long path to the UI smoke test.

18. **Add an explicit "Not in v1" list** so the scope can be reviewed: filters and exclusions, drag and drop, NTFS compress, New Folder, update check, touch mode.

19. **The 300 ms first-paint target is never measured.** Use the `--trace-timing` switch from item 6, 10 runs, in `bench-matrix.ps1`.

20. **"Should match Explorer Properties exactly" is fragile.** Record the deltas and state what Explorer counts instead.

21. **Some semantics are undefined.**
    - What Mode changes: the bar metric, the treemap weight, the default sort.
    - The scope of totals and statistics after an MFT re-root: it should be `ScanRoot`, not the whole volume.

22. **`VirtualTreeGrid` has no UI Automation provider.** Override `CreateAccessibilityInstance` to expose rows. That helps Narrator and makes automated UI smoke tests possible.

Sources:
- [WM_VSCROLL message, Microsoft Learn](https://learn.microsoft.com/en-us/windows/win32/controls/wm-vscroll)
- [What's new in WinForms for .NET 10](https://learn.microsoft.com/en-us/dotnet/desktop/winforms/whats-new/net100)
- [ProcessStartInfo.ArgumentList](https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.processstartinfo.argumentlist?view=net-10.0)
- [Application.SetColorMode](https://dotnet.territoriali.olinfo.it/en-us/dotnet/api/system.windows.forms.application.setcolormode)
