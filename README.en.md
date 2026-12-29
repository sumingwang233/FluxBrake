<p align="center">
  <img src="assets/logo.png" width="128" height="128" alt="FluxBrake Logo" />
</p>

<h1 align="center">FluxBrake</h1>

<p align="center">
  Fast, low-CPU Windows batch video transcoder powered by <strong>NVIDIA NVEncC</strong> and optional <strong>remote macOS Apple Silicon (VideoToolbox)</strong> offloading.
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0EA5E9" alt="Platform" />
  <img src="https://img.shields.io/badge/.NET-10.0%20WPF-10B981" alt=".NET 10" />
  <img src="https://img.shields.io/badge/License-MIT-64748B" alt="License" />
</p>

<p align="center">
  <a href="README.md">中文</a> · <strong>English</strong>
</p>

---

## Features

- **Live Queue Merge & Streamlined Status Bar (v1.0.9 Windows)**:
  - Dropping or adding videos while a queue is actively running now merges newly selected items into the active queue automatically, updates the progress bar ratio, `done / total` counter, and banner total live, and wakes idle local/remote worker slots (including previously zero-match remote nodes when new paths match).
  - Atomic lock-guarded closing boundary prevents stranding items added right as the final job completes.
  - Replaced the bottom-right `NVEncC` badge with a quick **When done** dropdown (`Shut down` / `Show notification` / `Do nothing`, synced two-way with Settings), and hid all bottom-left status bar text (dual-parallel status, theme notices, etc.).
- **Fix Short-Queue Dual-Node UI Freeze Regression (v1.0.8 Windows)**:
  - Fixed the `v1.0.7` hang where having `total <= LocalConcurrency` with a remote node enabled (e.g. `total=2, NV=4, Mac=4`) caused `SyncClusterWorkers` to spin at 100% CPU on the UI thread when remote workers exited synchronously against an empty pool.
  - Replaced all 3 dynamic `while` spawn loops with bounded one-shot `ComputeSpawnCount` + `for` loops dispatched via `Task.Run`, added stop/disk-guard checks, and woke workers after failover requeues.
- **Single-Instance Activation, Live Concurrency/Priority Updates, Dedup Fix & Path-Mismatch Hint (v1.0.7 Windows)**:
  - **Single-Instance Guard (test/dev exempt)**: Named `Mutex` + activation event prevents duplicate tray icons and brings the existing background window to front on relaunch (`Debug` builds, attached debugger, `--selftest-features`, `--headless-batch`, `--allow-multi-instance`, and `FLUXBRAKE_ALLOW_MULTI_INSTANCE=1` bypass the lock).
  - **Live Concurrency & Priority Scaling**: Changing local concurrency, remote node concurrency, or local process priority mid-queue now scales worker slots smoothly up/down, updates active `NVEncC64`/`ffmpeg` process priority immediately, and refreshes the status banner (remote nodes pick up updated priority on newly dispatched jobs).
  - **Duplicate Enqueue Fix**: Fixed `AddInputsAsync` snapshot-before-await race when overlapping folder scans occur.
  - **Zero-Match Node Warning**: Logs an explicit notice whenever a remote node matches 0 queued items instead of exiting silently.
- **Total Size Summary, Disk Space Guard, Multi-Node Cluster, fnOS FPK, macOS DMG & Android APK (v1.0.6)**:
  - **Total Size Summary**: Displays combined before/after size and percentage savings beside the overall progress bar once a batch finishes.
  - **Target Disk Free-Space Guard**: Configurable minimum free space threshold (default `2 GB`) under **Settings → Output** with live free-space readout, pre-start validation, and a 3-second active watchdog that stops safely and alerts via the system tray.
  - **Custom Multi-Node Cluster**: Manage multiple `macOS SSH`, `Linux / NAS SSH`, and `FluxBrake API / fnOS FPK` nodes under **Settings → Remote Nodes** with size-aware dispatch and per-node circuit breakers.
  - **Multi-Platform Native Packages**: Ships **fnOS `.fpk`** (unified gateway Web UI + VAAPI/`libx265` fallback + Worker API `:19821`), **macOS Apple Silicon `.dmg`** (SwiftUI + VideoToolbox + Monitor API), and **Android `.apk`** (multi-host live queue monitoring, logs, and remote start/pause/resume/stop controls).
- **System Tray Background Mode, Real-Time Sorting, Size-Aware Dual Dispatch & FFmpeg NAL Rescue (v1.0.5)**: Adds a native **Windows System Tray icon** (left/double-click to restore, right-click Show / Pause-Resume / Exit) with a first-close dialog letting you choose **Run in Background** or **Exit** and save your default preference under **Settings → General**. Adds a HandBrake-style **When queue finishes** action selector under **Settings → General** (Do nothing / Send notification / Shut down / Sleep / Hibernate / Lock screen / Quit FluxBrake, with a 30-second cancelable countdown before power or quit actions). Fixes the bug where bottom status text stayed stuck on "Paused" after resuming, and removes the redundant **Pause After Current** button. Simplifies the queue (drops Source Spec and Output Path columns, removes error pills from the Speed / Time column), highlights failed filenames in red with hover error tooltips, and keeps items live-sorted (**Failed → Active → Remaining by insertion order**). Simplifies the console label to **Live Output**, reorganizes Settings to **Setup Guide (default) / General / Presets / Output (now including Performance & Safety) / Scan / Remote Mac**, and strips redundant parenthetical hints from Settings labels. Adds an optional **Automatically delete source file after success** toggle under **Settings → Output** (default off; safely deletes only when encoding succeeds and the output file exists, is non-empty, and differs from the source path, for both Local and Remote Mac). Adds **size-aware Dual Parallel scheduling** (largest files go to Local NVIDIA first; smallest files go to Remote Mac cache for faster SMB staging). When all three local `NVEncC64` passes fail on severe corrupt packets (`Error splitting the input into NAL units.`), FluxBrake automatically runs a GPU rescue pass via local `ffmpeg` (`-fflags +discardcorrupt+genpts -err_detect ignore_err -max_error_rate 1.0` + `hevc_nvenc`/`h264_nvenc`), and adds `-max_error_rate 1.0` to Mac `ffmpeg` SW fallback.
- **Liquid Glass UI & smooth motion (v1.0.1)**: Windows 11 Acrylic translucent glass backdrop with a customizable opacity slider (`35%–100%`, default `82%` under **Settings → General**), frosted panels, subtle radial ambient glows, and tactile hover/press micro-interactions (keeps ClearType typography razor sharp).
- **Clean queue workspace & unified Settings center**: Single-row header with node switcher, circular Sun/Moon theme icon, and matching circular Gear Settings icon; live NVEncC/GPU status pill anchored at the bottom right.
- **Built-in Quick Guide & Dual-Node Safeguards (v1.0.1)**: Includes a live readiness checklist, step-by-step Quick Guide, and smart top-of-queue alerts when `NVEncC64.exe` or remote Mac path mappings are missing. In Dual Parallel mode, unavailable Mac workers automatically trip a circuit breaker and re-queue items back to Local NVIDIA instead of failing the batch.
- **UI Performance Overhaul & True Pause/Resume (v1.0.4)**: Coalesces live console output on a `250 ms` background timer (zero TextBox updates while collapsed, Undo disabled), throttles queue progress updates to `200 ms` with change-only badge notifications, enables fixed `38px` row height + recycling row/column virtualization on `DataGrid` (removing `SizeChanged` geometry clipping), and debounces `queue.json` persistence asynchronously on a background thread. Adds a true **Pause / Resume** button (freezes active local `NVEncC` via `NtSuspendProcess` and remote Mac process trees via `SIGSTOP`/`SIGCONT` while preserving exact frame progress), renames **Pause After** to **Pause After Current** with live active-job status, and checks drain-pause before dequeuing in every worker loop.
- **Mac Local SSD Cache, Tolerant Recovery, Error Logs & Queue Restore (v1.0.3)**: Remote Mac jobs stage source/output on local SSD (`/tmp/fluxbrake_cache`) with space checks and automatic cleanup to eliminate SMB stalls and `faststart` double-writes. `HandBrakeCLI` enables `--enable-hw-decoding videotoolbox` and `ffmpeg` enables `-hwaccel videotoolbox`, `scale_vt`, `-allow_sw 0 -power_efficient 0` (plus `-prio_speed 1` under Speed preset), with inline software-decode fallback. Local `NVEncC` adds a tolerant retry pass (`fflags:+discardcorrupt+genpts`, `err_detect:ignore_err`, `--audio-ignore-decode-error 100`) to recover from damaged packets such as `Invalid NAL unit size`. Adds **Remember unfinished queue** (local `queue.json`, auto-deleted when done or cleared) and **Failure/Error Log Recording** (defaults to `<AppFolder>\logs`, customizable in Settings). Streamlines the header (pure `FluxBrake` title, preset pill moved top-left, duplicate logo and output pill removed). Queue **Size Change** shows a proportional bar + delta pill, and **Speed / Time / Error** shows color-coded status pills with hover tooltips.
- **Seamless In-Place Upgrades (v1.0.2)**: Setup automatically detects existing installations (including cross-hive Current-User/All-Users installs and existing portable folders), reuses the old directory without triggering a generic folder-exists warning, closes running instances cleanly, removes stale `is-*.tmp` leftovers, preserves user settings and `bin\`, adds configurable **multi-video concurrency** (Local `1–4` / Remote Mac `1–3` workers with thread-safe queue and output reservation), and fixes Light-mode dropdown selected-item text contrast.
- **Multi-language UI & Crisp Typography (v1.0.1)**: The installer auto-detects Windows display language (English, Simplified Chinese, Japanese, Korean, German, French, Spanish, Russian). Inside the app, switch live between **Follow System / 简体中文 / English**, enable **Display + ClearType** rendering by default, and pick any installed system font with live preview.
- **Full-GPU pipeline & priority controls**: Drives `NVEncC64.exe` with `--avhw`, software fallback, safe audio re-encoding if `ffprobe` is absent, unique `.fluxtmp` atomic writes, Windows priority (`Idle` / `BelowNormal` / `Normal` / `AboveNormal` / `High`), and macOS priority (`background` / `low` / `normal` / `high`).
- **Recursive scan & multi-drive Mac mapping**: Drag and drop nested folders while ignoring sidecars (`png`, `jpg`, `srt`, `ass`, etc.) and skipping the output root. Remote Mac mapping supports semicolon-separated multiple drives (e.g. `D:\;E:\` → `/Volumes/D;/Volumes/E`), and `Test Connection` lists live `/Volumes` mount names.
- **Privacy first**: Live encoder console output stays strictly in memory (never written to disk logs) and no SSH passwords are stored.

## Installation

Download Windows `v1.0.9` (macOS / fnOS / Android remain at `v1.0.6`) from [Releases](https://github.com/sumingwang233/FluxBrake/releases):

| Package | Platform & Purpose |
| :--- | :--- |
| `FluxBrake-1.0.9-win-x64-Setup.exe` | Windows 10/11 installer (self-contained .NET 10, seamless upgrade) |
| `FluxBrake-1.0.9-win-x64-Portable.zip` | Windows 10/11 portable edition (`config.json` beside `FluxBrake.exe`) |
| `FluxBrake-1.0.6-macos-arm64.dmg` | macOS Apple Silicon native SwiftUI client (VideoToolbox + Monitor API) |
| `FluxBrake-1.0.6-fnos-x86.fpk` | fnOS NAS native package (bundled static `ffmpeg`/`ffprobe` + gateway UI + Worker API `:19821`) |
| `FluxBrake-1.0.6-android.apk` | Android 8.0+ live queue monitor & controller (Windows / Mac / fnOS) |

Both Windows packages are **self-contained** (.NET runtime included).

## External Engines

Third-party binaries are intentionally not bundled:

- **NVEncC64.exe (required for local GPU encoding)**: Click the top-right **Gear icon → General** and choose **Download Latest NVEncC** to pull from `rigaya/NVEnc`, or browse to an existing binary.
- **ffprobe.exe (optional, recommended)**: Place in `bin\` or add to `PATH` to inspect resolution, rotation, and audio streams before encoding.

## Building from Source

Requires **.NET 10 SDK** and **Inno Setup 6** (intermediate build artifacts are staged under `%TEMP%` to avoid cloud/sync folder race conditions):

```powershell
git clone https://github.com/sumingwang233/FluxBrake.git
cd FluxBrake
pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\build-release.ps1
```

Outputs are generated in `dist\` (`Setup.exe`, `Portable.zip`, and `SHA256SUMS.txt`).

## License

Released under the [MIT License](LICENSE). Powered by concepts and tools from [rigaya/NVEnc](https://github.com/rigaya/NVEnc), [HandBrake](https://handbrake.fr/), and [FFmpeg](https://ffmpeg.org/).
