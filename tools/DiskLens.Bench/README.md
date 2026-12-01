# DiskLens.Bench: measurement and verification tools

`DiskLens.Bench` is a console tool. It measures and verifies the scan engines, the treemap library and live updating independently of the application (the "Verification" section of docs/design.md, milestones M3, M5, M8 and M10). Every result is written to stdout as a **single-line JSON object**. Numbers are always written with the invariant culture.

Two scripts in the `scripts\` folder use this tool:
- `bench-matrix.ps1`: the speed matrix.
- `live-check.ps1`: the live-update check.

## Building

```powershell
& "C:\Program Files\dotnet\dotnet.exe" build tools\DiskLens.Bench -c Release --artifacts-path artifacts\bench
$bench = "artifacts\bench\bin\DiskLens.Bench\release_win-x64\DiskLens.Bench.exe"
```

Measurements must use a **Release** build, because the Core and engine code in a Debug build is not optimized. If `-BenchExe` is not given, the scripts build the tool themselves (`-NoBuild` skips this step).

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Success. For comparisons, this means every difference is explained. |
| 1 | Unexplained difference, failed scan, or failed check. |
| 2 | Usage error (unknown option, missing path). |
| 3 | Administrator rights are required, or the MFT or USN path is not available on this volume. Only a single `{"error":...}` line is written in this case. |

## Commands

### `scan <path>`: scan time and totals

```
scan <path> [--engine dir|reference|mft|auto] [--threads N] [--repeat K] [--no-dedup] [--show-meta]
            [--compressed auto|gated|wof|never] [--dir-mode extd|both|full|find]
            [--memory] [--alloc] [--no-release]
```

**Engines (`--engine`)**
- `dir` (default): `DirScanEngine`.
- `reference`: the simple `ReferenceWalker` in Core.
- `mft`: `MftScanEngine`. It has no fallback, so an error is never hidden.
- `auto`: MFT if elevated and the volume is local NTFS (with the Dir engine as fallback), otherwise Dir.
- When not elevated, `--engine mft` only writes `{"error":"not elevated",...}` and exits with 3.

**Other options**
- `--no-dedup` (alias `--every-link`): every hard link is counted.
- `--show-meta`: creates the `[NTFS meta verisi]` node in the MFT engine.
- `--memory`: after each run, writes a structure-by-structure memory dump: one `{"kind":"memArray"}` line for every `VirtualArray`
  (`count`, `used` = count × element size, `committed`, `slack`, `usedPct`), working-set samples every 50 ms
  (`memTimeline`) and one `memSummary` line (name pool / deduplication, hard-link and reparse tables, the touched pages of
  the FRN map, the GC heap, and process counters before finalize / at the end of the scan / at report time).
- `--alloc`: `--memory` plus sampling of managed allocations by type during the scan (`memAlloc`; slows the scan down).
- `--no-release`: skips the memory-release step at the end of the scan (`ScanOptions.ReleaseMemoryAfterScan`, an aggressive full GC).

**Fields written for each run**
- General: `engine`, `requested`, `run`, `phase`, `ms` (engine + finalize), `elevated`, `fileSystem`.
- Totals: `nodes`, `entriesPerSec`, `size`, `alloc`, `files`, `dirs`. These are the totals of the requested root; the MFT engine scans the whole volume and sets `ScanRoot` to the requested folder.
- Memory and resources: `storeCommitted`, `bytesPerNode`, `hardLinkGroups`, `errors`, `peakWorkingSet`, `privateBytes`,
  `peakPrivateBytes`, `handles`, `finalizeMs`, `finalizeLockMs` / `finalizeMaxLockMs` (total / longest time finalize
  spent holding the write lock), `finalizeSlices`, `finalizeReleased` (bytes released by TrimExcess), `releaseMemoryMs`.
- When a volume root is scanned: `volumeUsed` and `allocPctOfUsed` (the M3 criterion: the root's Allocated must be within 2% of the used space).
- **Dir engine only:** `threads`, `storage`, `mode`, `onDiskOnly`, `enumMs`, `linkFixMs`, `compressedQueries`, `mountReads`, `handlesOpened`, `peakOpenHandles`, `peakHandleTickets` (parent-directory handle slots registered at the same time), `handlesLeaked` (must be 0), `staleLinkRequeries`, `linkFlips`, `linkLockMs`.
- **MFT engine only:**
  - `records` (record count), `recordsParsed`, `bytesRead`.
  - `readMs`, `readMBps` (between ReadingMft and Building), `buildMs`.
  - `usnJournalId`, `startUsn` and `usnCaptured`. These three show the USN position captured before the scan.

**Examples**
```powershell
& $bench scan "C:\Program Files" --repeat 3
& $bench scan C:\ --engine mft          # elevated
& $bench scan D:\ --engine auto
```

### `compare <path>`: folder-by-folder comparison of two engines

```
compare <path> [--engines mft,dir|dir,reference|mft,reference] [--limit N] [--threads N] [--no-dedup]
```

- The target is scanned with two engines. The two stores are matched by path under the requested root (case-insensitive ordinal). Identical spellings are matched first, so case-sensitive folders also pair up one to one.
- Default engine pair: `mft,dir` if elevated and NTFS, otherwise `dir,reference`.
- For pairs that include `reference`, every link is counted and **Allocated is not compared**, because the reference walker estimates Allocated by rounding up to the cluster size (`compareAlloc:false`).

**Lines**
- Two `{"kind":"root",...}` lines: the root totals and timings of the two engines.
- `{"kind":"diff",...}`: the first N examples of each category (`--limit`, default 20). Fields: `path`, `what`, `a`, `b`, `dSize`, `dAlloc`, `dFiles`, `detail`.
- `{"kind":"category",...}`: the count and total deltas per category.
- `{"kind":"summary",...}`:
  - Root deltas: `sizeDelta`, `allocDelta`, `filesDelta`, `dirsDelta`.
  - `differences`, `categories`, `unexplained`, `ok`.
  - `deltaCheck`: does the sum of the difference deltas equal the root delta? This way no difference can go unreported.

**Difference categories**

| Category | Description |
|---|---|
| `ads` | MFT includes alternate data streams (ADS) in Allocated. The Dir engine cannot see them. The MFT side must be larger by exactly the record's ADS allocated size (if the record cannot be read: a difference that is an exact multiple of the cluster size and does not exceed the cluster-rounded sum of the stream sizes). Any other Allocated error in a file that only has a stream (for example Zone.Identifier) does not fall into this category. |
| `hardLinkPrimary` | The primary (counted) link of the same file is in a different place. Example: the other link is outside the scanned scope. |
| `ntfsMetadata` | Synthetic nodes: `[NTFS meta verisi]` and `[Yetim dosyalar]`. |
| `staleDirEntry` | One copy is stale. Either the entry in the directory index is out of date (files open for writing), or the MFT record has not been written to disk yet (the MFT is read uncached, design 2a.8). Evidence that is independent of the engines is required: the current value of the open file **and** the entry in the directory index (FindFirstFile for size, NtQueryDirectoryFile for Allocated). For files that cannot be opened (the page file), the current MFT record is accepted only together with the index entry. The "MFT record is stale" explanation applies only to files written at most 2 minutes before the comparison started. |
| `inaccessible` | One of the engines could not read the folder. Totals are compared, but the folder is not descended into. |
| `cloudPlaceholder` | Cloud placeholders, RECALL_ON_OPEN/DATA_ACCESS folders, and cloud folders that only one engine descended into. |
| `reparse` | WOF, dedup and other reparse points, or a reparse folder that only one engine descended into. |
| `changedDuringScan` | The disk shows that the entry was created, written or deleted after the comparison started. For a path that no longer exists, the last-write time of the first existing parent folder must be at most 2 minutes before the start (NTFS updates the time of a folder when an entry is added, deleted or renamed in it). This way an entry that an engine invented or put in the wrong folder is not counted as "deleted". |
| `other` | Unexplained difference. |

If the `other` count is 0 and `deltaCheck` is true, the exit code is 0, otherwise 1.

**Examples**
```powershell
& $bench compare "C:\Program Files\dotnet" --engines dir,reference
& $bench compare C:\Windows\WinSxS --engines dir,reference --limit 5
& $bench compare D:\ --engines mft,dir          # elevated
```

### `treemap <path>`: layout and raster times, PNG

```
treemap <path> [--width 3840 --height 2160] [--mode size|alloc|count] [--shading cushion|flat]
               [--layout nested|leaves] [--theme light|dark] [--repeat K] [--png out.png]
```

- The target is scanned with the Dir engine. Then `DiskLens.Treemap` is used to measure the layout (`TreemapLayoutBuilder`), the raster (`TreemapRenderer`) and the label plan (`LabelPlanner`).
- The source is Bench's own struct adapter over the NodeStore (`StoreTreemapSource`).
- At a volume root, a free-space tile is also added in the Size and Allocated modes.

**Lines**
- One `treemapRun` line per run: `layoutMs`, `rasterMs` (`setupMs` + `bandMs`), `labelMs`, `totalMs`, `rects`.
- A `treemap` summary line at the end:
  - Rectangle counts: `rects`, `leaves`, `containers`, `smallItems`, `collapsed`.
  - Timings: `firstRunMs`. If `--repeat` > 1, the first run (JIT) is excluded from the statistics and `layoutMsMedian`, `rasterMsMedian`, `totalMsMin/Median/Max` are computed.
  - `vector`: whether the SIMD path was used.
- If `--png` is given, the last frame is written with the small PNG encoder inside Bench (RGB, `ZLibStream`; System.Drawing is not needed).
- Label text is not drawn; the PNG shows only tiles, header strips and shading.

**Budget:** per M5, a total of < 30 ms at 4K.

**Examples**
```powershell
& $bench treemap "C:\Program Files" --repeat 5 --png artifacts\screens\treemap-4k.png
& $bench treemap "C:\Program Files" --width 1920 --height 1080 --repeat 5 --png artifacts\screens\treemap-1080p.png
& $bench treemap D:\ --layout leaves --shading flat --mode alloc --theme dark
```

### `live-check <folder>`: end-to-end check of live updating

```
live-check <folder> [--files 10000] [--big-mb 1024] [--watcher auto|dir|usn] [--timeout 120] [--limit N] [--keep]
```

A new fixture (`livecheck-<time>-<id>`) is created under `<folder>` each time, and the following steps are performed in order:
1. **Seed content** is created and scanned with the Dir engine. The watcher is started **before** the scan (`StartEarly`).
2. A few changes are made between the scan and `Attach`. They must be captured and applied during attach.
3. The watcher is attached to the store. The rescan factory is the Dir engine.
4. The **churn workload** runs:
   - creating N files in nested folders,
   - appending,
   - renaming,
   - moving files between folders and moving a folder,
   - deleting a subtree and individual files,
   - a file of `--big-mb` size written in chunks,
   - renaming a file and a folder with a case-only change.
5. **Quiescence is awaited:** no batch may be applied for 2 s (timeout `--timeout`, default 120 s).
6. The fixture is rescanned. The live store is compared path by path:
   - kind, size, file and folder counts, exact spelling;
   - for Allocated, a difference of less than one cluster is allowed;
   - two live nodes for the same path (`duplicate`) is also a difference. For example, the old node of a moved file and an uncounted secondary link do not disturb the totals; only this check catches them.
7. `Aggregator.RecomputeAll` is used to check that the totals are consistent.

If the comparison fails and the live store is still changing, quiescence is awaited again and the comparison is repeated.

**Watcher (`--watcher`)**
- `auto` (default): `LiveUpdateService` chooses.
- `dir`: `DirectoryChangeWatcher`. Does not require elevation.
- `usn`: `UsnJournalWatcher`. Requires elevation and an active journal, otherwise the exit code is 3.

**Output**
- The first N differences: `liveDiff` lines (`--limit`, default 20).
- A `liveCheck` summary line:
  - `watcher`, `state`.
  - Events: `events`, `batches`, `operations`, `queries`, `rescans`, `overflows`.
  - Lock: `lockSlices`, `slowLockSlices`, `maxLockHoldMs`.
  - Timings: `convergenceMs` (from the end of the churn to the last batch), `quiescentAfterMs`.
  - Result: `diffCount`, `consistencyDiffs`, `ok`.
- The fixture is deleted at the end (kept with `--keep`).
- If `diffCount` and `consistencyDiffs` are 0, the exit code is 0.
- If the fixture cannot be deleted, an additional `{"kind":"cleanup","deleted":false,...}` line is written.

**Examples**
```powershell
& $bench live-check artifacts\livecheck --files 3000 --big-mb 256
& $bench live-check $env:TEMP --watcher usn          # elevated
```

### `elevated-check`: checks that need elevation

```
elevated-check [--files 2000] [--big-mb 128]
```

**When run elevated**, for C:\ and D:\ (each one that exists and is local NTFS):
- `scan --engine mft` is run,
- `compare --engines mft,dir` is run,
- then a short USN `live-check` is done under `%TEMP%` (on C:).

At the end a single `elevatedCheck` summary line is written. For each volume it contains:
- the MFT time, `readMBps`, `allocPctOfUsed` and `usnCaptured`. The MFT scan uses `--show-meta`, so `allocPctOfUsed` is the "root Allocated + meta" criterion of M3; `allocWithin2PctOfUsed` is informational and does not affect `ok` (VSS, reserved storage and ReFS block cloning change this ratio);
- the comparison categories and the `unexplained` count;
- the result of the USN live check.

**When not elevated** it prints instructions and exits with 3.

### `links <path>`: diagnostics

Lists the hard-link groups whose directory entries disagree with each other, before the re-query.

### `selftest`: check of Bench's own logic

Fast, deterministic checks that do not require elevation. Because the MFT side of `compare` can only run elevated, the classification rules (`CompareRules`) are tested here with synthetic values. The following are also checked:
- the directory index and open-file queries (in a temporary folder under `%TEMP%`, deleted afterwards),
- the "deleted after the scan" evidence (the parent folder's last-write time),
- the `live-check` path difference and the two-nodes-for-one-path check,
- the JSON writer (ASCII-only output; Turkish/Asian characters and lone surrogates are written as `\uXXXX`),
- the PNG encoder (CRC, IHDR, decoding the pixels back).

Each failed check writes a `selftestFailure` line. The last line is `{"kind":"selftest","passed":N,"failed":M,"ok":...}`; if everything passes, the exit code is 0.

```powershell
& $bench selftest
```

## Scripts

### `scripts\bench-matrix.ps1`

The speed matrix:
- **Targets:** `-Targets`. Default: `C:\Program Files`, `C:\Windows\WinSxS`, `D:\`, `C:\`. Targets that do not exist are skipped.
- **Engines:** `dir`; also `mft` if elevated.
- **Cache:** warm; also cold if `-Cold` is given.
- **Repeats:** `-Repeat`, default 5.

Every measurement runs in a separate process:
- **bench:** `DiskLens.Bench scan`. `Ms` is the in-process scan time.
- **app:** `DiskLens.exe --engine <e> --trace-timing f.json --exit-when-done <target>`.
  - `Ms` is the time from process start to the end of the scan.
  - `FirstPaintMs`, `IdleMs` and `MaxUiStallMs` are also recorded.
  - `DISKLENS_DATA_DIR` is set to a temporary folder, so settings are not touched.
  - If `-AppExe` is not given, `artifacts\app-int\publish\DiskLens.exe` is used (if it exists). `-NoApp` turns this step off.

**Warm runs:** for each target/engine/kind, an unrecorded warm-up run is done first (turned off with `-NoWarmup`).

**Cold runs**
- Before every run the script asks for the file cache to be emptied: RAMMap (elevated) → Empty → "Empty System Working Set" and "Empty Standby List", or a reboot. It then waits for Enter.
- Coldness is verified by the increase of the raw value of the `\PhysicalDisk(_Total)\Disk Read Bytes/sec` counter during the run. The counter is read via CIM, so it also works on localized Windows.
- A run that reads less than `-ColdMinMB` (default 16) is marked `ColdVerified=False`.

**Runs counted as failed** (they stay in the CSV, are left out of the summary, and the script exits with 1):
- the process exited with a non-zero code (including a process that crashed after the JSON line was written),
- the scan did not reach the `Complete` phase,
- a different engine ran instead of the requested one (the application falls back from `mft` to `dir` with only an info bar),
- a cold run read less than `-ColdMinMB` (it was served from the cache).

**Output**
- `bench-results\matrix-<time>.csv` (numbers in the invariant culture).
- A median/min/max summary table (nodes/s, peak working set, MB read from disk).

```powershell
.\scripts\bench-matrix.ps1 -Repeat 2
.\scripts\bench-matrix.ps1 -Targets 'D:\','C:\' -Repeat 5 -Cold            # elevated: mft is added too
.\scripts\bench-matrix.ps1 -AppExe artifacts\app-int\publish\DiskLens.exe
```

### `scripts\live-check.ps1`

A thin wrapper for `DiskLens.Bench live-check`. It returns Bench's exit code unchanged.
- The default watcher is the directory watcher.
- `-Usn` requires elevation; when not elevated it exits with 3.
- Defaults: `-Files 10000`, `-BigMb 1024`, `-Dir artifacts\livecheck`.

```powershell
.\scripts\live-check.ps1
.\scripts\live-check.ps1 -Files 3000 -BigMb 256
.\scripts\live-check.ps1 -Usn -Dir $env:TEMP        # elevated
```
