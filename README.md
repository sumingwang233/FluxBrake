<p align="center">
  <img src="assets/logo.png" width="128" height="128" alt="FluxBrake Logo" />
</p>

<h1 align="center">FluxBrake</h1>

<p align="center">
  面向 Windows 的高速低占用 GPU 批量视频转码桌面端，原生支持 <strong>NVIDIA NVEncC 全显卡直通</strong> 与 <strong>远程 macOS Apple Silicon (VideoToolbox)</strong> 协同转码。
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0EA5E9" alt="Platform" />
  <img src="https://img.shields.io/badge/.NET-10.0%20WPF-10B981" alt=".NET 10" />
  <img src="https://img.shields.io/badge/License-MIT-64748B" alt="License" />
</p>

<p align="center">
  <strong>中文</strong> · <a href="README.en.md">English</a>
</p>

---

## 核心特性

- **全显卡直通低 CPU 占用**：默认调用 `NVEncC64.exe` 执行 `--avhw` 硬件解码、显存内缩放与 H.265/H.264 硬件编码，并自动以 **Idle（最低进程优先级）** 运行，尽量避免干扰游戏、渲染或本地 AI 负载。
- **兼容回退与原子写入**：遇到显卡不支持硬解的格式（如部分 AV1/VP8 源）自动回退到软解 + 显卡硬编；先写入 `.fluxtmp` 临时文件，成功后原子改名，中断不留残缺文件。
- **递归扫描与智能命名**：支持拖放包含多层子目录的文件夹，自动忽略 `png/jpg/srt/ass` 等非视频后缀，内置防死循环保护（自动跳过输出目录内部文件）。支持 `{source_folder_name}`、`{relative_dir}`、`{source_path}` 路径模板，词首字母大写、下划线换空格以及冲突附加编号/跳过/覆盖。
- **远程 macOS 协同与双机并行**：通过 SSH 公钥免密连接局域网或虚拟局域网内的 Mac，调用不受沙盒限制的 `HandBrakeCLI`（或 `ffmpeg`）发挥 Apple VideoToolbox 硬编算力；支持 **仅本机 / 仅远程 Mac / 双机并行** 三种调度模式。
- **精简队列工作台与统一设置中心**：主界面仅保留核心队列、节点切换与「开始编码」，右上角配有圆形太阳/月亮主题切换按钮，右下角实时展示 NVEncC 与 GPU 状态；浅色/深色主题、预设、命名规则、扫描性能与远程 Mac 统一整合进左侧导航式 **设置** 面板，无需重启。
- **隐私友好**：编码控制台输出仅保留在内存中显示，不写入硬盘日志文件，也不保存任何 SSH 明文密码。

## 架构概览

```mermaid
flowchart LR
    U["拖放文件夹 / 批量队列"] --> S["递归扫描 + 排除非视频 + 防死循环"]
    S --> Q["FluxBrake 调度队列"]
    Q -->|"本机 NVIDIA"| N["NVEncC64 (--avhw / Idle 优先级)"]
    Q -->|"远程 macOS (SSH)"| M["HandBrakeCLI / ffmpeg (VideoToolbox)"]
    N --> O["临时文件 -> 原子改名输出 (.mp4 / .mkv)"]
    M --> O
```

## 安装与使用

前往 [Releases](https://github.com/sumingwang233/FluxBrake/releases) 下载：

| 发行包 | 适用场景 | 配置存储位置 |
| :--- | :--- | :--- |
| `FluxBrake-1.0.0-win-x64-Setup.exe` | 标准 Windows 安装（带开始菜单与可选桌面快捷方式） | `%APPDATA%\FluxBrake\config.json` |
| `FluxBrake-1.0.0-win-x64-Portable.zip` | 解压即用便携版（含 `portable.mode` 标记） | 程序同级目录 `config.json` |

两个发行包均为 **自包含（Self-Contained）** 构建，目标电脑无需额外安装 .NET 运行时。

### 配置外部转码引擎（必需）

为保持安装包轻巧并尊重上游许可，FluxBrake 不捆绑第三方二进制：

1. **NVEncC（本机 NVIDIA 转码必需）**：打开软件点击右上角 **⚙ 设置 -> 常规与外观**，点击 **一键下载官方最新 NVEncC (x64)** 自动从 `rigaya/NVEnc` 拉取并解压；也可手动下载后点击 **浏览** 指定 `NVEncC64.exe`。
2. **ffprobe（可选，推荐）**：将 `ffprobe.exe` 放入程序同级 `bin\` 目录或加入系统 `PATH`，用于转码前自动探测分辨率、旋转角与音轨信息。

### 启用远程 macOS (Apple Silicon) 协同

1. 在 Mac 上开启：**系统设置 -> 通用 -> 共享 -> 远程登录**。
2. 在 Mac 终端安装命令行工具：`brew install handbrake`（如需备用可同时 `brew install ffmpeg`）。
3. 在 Windows 与 Mac 配置 SSH 免密公钥登录，并将待转码目录与输出目录通过 SMB 挂载到 Mac。
4. 在 FluxBrake 的 **⚙ 设置 -> 远程 Mac** 页填入 Mac IP、**英文短用户名**（Mac 终端执行 `whoami` 查看）及两端目录映射前缀，点击 **测试 Mac 连接与环境**。

> 提示：Apple VideoToolbox 的恒定质量刻度与 Windows NVENC **方向相反**，数值越大越清晰（默认 `60`）。

## 从源码构建

需要 **.NET 10 SDK** 与 **Inno Setup 6**：

```powershell
git clone https://github.com/sumingwang233/FluxBrake.git
cd FluxBrake
pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\build-release.ps1
```

产物将输出到 `dist\` 目录，包括安装包 `Setup.exe`、便携版 `Portable.zip` 以及 `SHA256SUMS.txt`。

## 致谢与协议

- 感谢 [rigaya/NVEnc](https://github.com/rigaya/NVEnc)、[HandBrake](https://handbrake.fr/) 与 [FFmpeg](https://ffmpeg.org/) 提供的优秀开源多媒体引擎。
- 本项目采用 [MIT License](LICENSE) 开源发布。
