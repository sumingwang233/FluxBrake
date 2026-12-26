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

- **Full-GPU pipeline & low CPU impact**: Drives `NVEncC64.exe` with `--avhw` hardware decode, GPU scaling, and H.265/H.264 NVENC at **Idle** process priority by default so games and local AI workloads stay responsive.
- **Safe fallback & atomic writes**: Automatically falls back to software decode + GPU encode for unsupported input codecs; encodes to `.fluxtmp` first and renames atomically on success.
- **Recursive scan & smart naming**: Drag and drop nested folders while ignoring images/subtitles (`png`, `jpg`, `srt`, `ass`, etc.). Supports `{source_folder_name}`, `{relative_dir}`, and `{source_path}` path tokens, title-casing, underscore-to-space, conflict numbering/skip/overwrite, and an automatic loop guard that skips files inside the output root.
- **Remote macOS offloading & dual-node parallelism**: Connects over key-based SSH to invoke `HandBrakeCLI` (or `ffmpeg`) with Apple VideoToolbox acceleration, supporting **Local NVIDIA / Remote Mac / Dual Parallel** queue modes.
- **Clean queue workspace & unified Settings center**: Keeps the main window focused on the queue, node selector, and primary Start button, with a circular sun/moon theme toggle beside Settings and the live NVEncC/GPU status pill anchored at the bottom right. Appearance, presets, naming, scan performance, config path, and remote Mac options live neatly under a sidebar **Settings** view.
- **Privacy first**: Console encoding output stays strictly in memory (never written to disk logs) and no SSH passwords are stored.

## Installation

Download from [Releases](https://github.com/sumingwang233/FluxBrake/releases):

| Package | Use Case | Config Location |
| :--- | :--- | :--- |
| `FluxBrake-1.0.0-win-x64-Setup.exe` | Standard Windows installer with Start Menu & optional desktop shortcut | `%APPDATA%\FluxBrake\config.json` |
| `FluxBrake-1.0.0-win-x64-Portable.zip` | Extract-and-run portable edition (`portable.mode`) | `config.json` beside `FluxBrake.exe` |

Both packages are **self-contained** (.NET runtime included).

## External Engines

Third-party binaries are intentionally not bundled:

- **NVEncC64.exe (required for local GPU encoding)**: Open **⚙ Settings → General & Appearance** and click **Download latest NVEncC (x64)** to pull from `rigaya/NVEnc` and extract automatically with Windows built-in `tar.exe`, or browse to an existing binary.
- **ffprobe.exe (optional, recommended)**: Place in `bin\` or add to `PATH` to inspect resolution, rotation, and audio streams before encoding.

## Building from Source

Requires **.NET 10 SDK** and **Inno Setup 6**:

```powershell
git clone https://github.com/sumingwang233/FluxBrake.git
cd FluxBrake
pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\build-release.ps1
```

Outputs are generated in `dist\` (`Setup.exe`, `Portable.zip`, and `SHA256SUMS.txt`).

## License

Released under the [MIT License](LICENSE). Powered by concepts and tools from [rigaya/NVEnc](https://github.com/rigaya/NVEnc), [HandBrake](https://handbrake.fr/), and [FFmpeg](https://ffmpeg.org/).
