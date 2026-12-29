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

- **运行途中动态并入新任务与底栏精简（v1.0.9 Windows）**：
  - 运行途中拖入或添加新视频自动并入当前活动队列继续自动执行，无需等旧队列结束再手动点「开始」；实时刷新总进度条比例、`已完成 / 总数` 计数与底栏任务总数，并按并发上限自动唤醒空闲槽位（含原 0 匹配的远程节点）。
  - 队列结束边界加锁原子切换，避免最后一条完成瞬间漏派发新任务。
  - 底栏右下角移除 `NVEncC` 硬件胶囊，替换为 **「队列完成后」** 快捷下拉（关机 / 显示通知 / 什么也不操作，与设置页双向同步）；底栏左下角隐藏全部状态提示文本（含双机并行编码中、浅色模式等）。
- **修复短队列双机卡死回归（v1.0.8 Windows）**：
  - 修复 `v1.0.7` 中当待转码任务数少于等于本机并发且开启远程节点（例如 `total=2, NV=4, Mac=4`）时，动态补槽 `while` 循环在 UI 主线程同步空退导致 `100%` 单核死循环与界面卡死的问题。
  - 全部 3 处动态补槽循环改为按剩余任务数一次性计算 `ComputeSpawnCount` + `for` 循环，并统一经 `Task.Run` 投递线程池执行，同时补齐取消/磁盘阈值守护及故障回流重唤醒。
- **单实例唤醒、运行中实时调整并发与优先级、防重复入队与节点匹配提示（v1.0.7 Windows）**：
  - **单实例限制（测试/开发除外）**：使用命名 `Mutex` + 激活事件防止多开重复托盘图标；再次双击启动会自动唤醒后台托盘窗口到前台（`Debug` 构建、附加调试器、`--selftest-features`、`--headless-batch`、`--allow-multi-instance` 或环境变量 `FLUXBRAKE_ALLOW_MULTI_INSTANCE=1` 自动放行多开）。
  - **运行时实时生效**：队列运行中修改本机并发数、远程节点并发数或本机进程优先级立即生效，扩缩容平滑增减工作槽位并同步更新运行中 `NVEncC64` / `ffmpeg` 进程优先级与状态栏汇总（例如 `NV×2 + Mac×2` -> `NV×4 + Mac×4`）；远程节点新派发任务自动读取最新优先级。
  - **队列重复入队修复**：修复 `AddInputsAsync` 在异步扫描前快照判重导致的并发拖入重复任务问题。
  - **节点路径未匹配提示**：当某远程节点与当前队列 0 条任务匹配路径前缀时，会在实时编码栏明确提示，避免静默空跑。
- **总体积变化汇总、磁盘安全阈值、多机自定义集群、飞牛 FPK、macOS 客户端与安卓监控端（v1.0.6）**：
  - **总体积变化**：队列完成后在总进度条旁展示所有已完成任务的总体积变化（如 `总体积 12.4 GB → 4.1 GB · -67% · 省 8.3 GB`）。
  - **目标磁盘空间安全阈值**：参照 HandBrake 在 **设置 → 输出** 新增磁盘保护开关（默认 `2 GB`，可自定义），实时显示目标盘剩余空间；启动前与转码期间每 `3` 秒巡检，低于阈值立即安全停机并弹出系统托盘告警。
  - **自定义多机集群协同**：在 **设置 → 远程节点** 支持同时管理多台 `macOS SSH`、`Linux / NAS SSH` 与 `FluxBrake API / 飞牛 FPK` 节点，按体积智能分流（大文件优先本机 NVIDIA，小文件优先远程节点），单节点故障自动熔断并将任务放回池中由其他节点接管。
  - **全平台原生包同步发布**：同步提供 **飞牛 fnOS 应用包（`.fpk`）**（统一网关面板 + VAAPI 硬编检测 / `libx265` 回退 + Worker API 端口 `19821`）、**macOS Apple Silicon 原生客户端（`.dmg`）**（SwiftUI + VideoToolbox + 监控 API）以及 **安卓实时监控管理端（`.apk`）**（多节点切换、实时队列/磁盘/总体积、一键开始/暂停/继续/停止/重试/清理与实时日志）。
- **托盘后台运行、实时置顶排序、按体积双机调度与 FFmpeg 坏包救援（v1.0.5）**：新增原生 **Windows 系统托盘图标**（左键/双击恢复窗口、右键显示/暂停继续/退出），首次关闭主窗口弹窗询问 **后台运行或直接退出** 并支持记住默认偏好（可在 **设置 → 通用** 随时修改）；参照 HandBrake 在 **设置 → 通用** 新增 **队列完成后** 动作选项（什么也不做 / 发送系统通知 / 自动关机 / 睡眠 / 休眠 / 锁定电脑 / 退出程序，电源与退出类动作前带 30 秒可取消倒计时）；修复暂停后点继续时底部状态条仍停留在「已暂停」的显示问题，并移除冗余的「当前完后暂停」按钮；精简队列移除「原规格」「输出目标路径」两列及速度列错误胶囊，失败任务原视频名称标红（悬停显示完整报错）并自动 **实时置顶**，队列顺序固定为 **失败任务 → 运行中任务 → 其余任务按加入顺序排列**；进度条下方标题简化为 **「实时编码」**；重组设置菜单为 **配置指南（默认首页）/ 通用 / 预设 / 输出（含性能保护模块）/ 扫描 / 远程 Mac** 并清理冗余括号说明；在 **设置 → 输出** 新增可选开关 **任务完成后自动删除源文件**（默认关闭，仅在转码成功且输出文件存在、非空且与源路径不同时安全删除，本机与远程 Mac 均生效）；双机并行新增 **按文件体积智能分流**（大文件优先本机 NVIDIA 处理，小文件优先 Mac 快速缓存拉取）；本机 `NVEncC64` 三次容错仍遇到严重 `Error splitting the input into NAL units.` 等坏包失败时，自动调用本机 `ffmpeg`（`-fflags +discardcorrupt+genpts -err_detect ignore_err -max_error_rate 1.0` + `hevc_nvenc`/`h264_nvenc`）救援转码（Mac 软解回退亦补充 `-max_error_rate 1.0`）。
- **液态玻璃界面与流畅动效（v1.0.1）**：Windows 11 亚克力毛玻璃透底与柔和环境光晕、微动效反馈（深浅双色自适应，支持在 **设置 → 通用** 自定义背景不透明度 `35%–100%`，默认 `82%`，且不对文字父容器施加模糊以保持 ClearType 锐利）。
- **精简队列与统一设置中心**：单行清爽顶栏配备节点切换、圆形太阳/月亮深浅主题按钮与圆形齿轮设置按钮；右下角实时显示 NVEncC 与 GPU 状态，常规、新手指南、预设、命名、扫描性能与远程 Mac 全部收进左侧导航式 **设置** 面板。
- **新手引导与双机容错（v1.0.1）**：内置 **实时环境自检清单** 与 **「新手指南」** 分栏，缺少 `NVEncC64.exe` 或双机/远程 Mac 未填写共享目录映射时会在队列顶部直接提示跳转；双机并行时 Mac 不可用或路径不匹配会自动触发熔断并将任务放回本机队列继续，杜绝瞬间炸队。
- **性能流畅度优化与真暂停/继续（v1.0.4）**：控制台改为 `250 ms` 定时合并刷新且折叠时不渲染文本框、禁用 Undo 缓存；任务进度通知节流为 `200 ms` 且仅状态变化时触发徽章重算；`DataGrid` 启用固定行高（`38px`）与行列回收虚拟化，移除滚动重绘几何裁剪，`queue.json` 改为后台防抖异步落盘，彻底解决大队列滚动与展开实时输出的数秒卡顿；新增 **「暂停 / 继续」即时挂起按钮**（Windows `NtSuspendProcess` / Mac 递归进程树 `SIGSTOP`/`SIGCONT`，零 CPU/GPU 占用且保留当前进度），并将原「本条后暂停」更名为 **「当前完后暂停」**，修复并发循环未在取任务前检查的问题并显示实时倒数状态。
- **Mac 本地缓存流水线、容错重试、报错日志与队列恢复（v1.0.3）**：远程 Mac 默认先将源片暂存至本机 SSD（`/tmp/fluxbrake_cache`），在本地完成编解码与 `faststart` 后再回传并自动清理，消除无线 SMB 卡顿；`HandBrakeCLI` 开启 `--enable-hw-decoding videotoolbox`，`ffmpeg` 开启 `-hwaccel videotoolbox`、`scale_vt` 与 `-allow_sw 0 -power_efficient 0`（选 `Speed` 附带 `-prio_speed 1`），不兼容源自动回退软解；本机遇到 `Invalid NAL unit size` 等坏帧/损坏音频包时自动触发容错重试（`fflags:+discardcorrupt+genpts`、`err_detect:ignore_err`、`--audio-ignore-decode-error 100`）；新增 **退出时记住未完成队列**（仅存本机 `queue.json`，完成或清空后自动删除）与 **任务失败/报错日志记录**（默认存于程序目录 `logs\`，可在设置中自定义路径）；精简顶栏（移除重复 Logo/应用名与输出路径胶囊，将预设参数胶囊移至左上角）；「体积变化」升级为 **原/现比例条 + 百分比胶囊**，「速度 / 耗时 / 错误」升级为 **分状态微标签与悬停详情**。
- **无缝覆盖升级（v1.0.2）**：安装器自动检测已安装的旧版本（含跨用户/系统权限安装与便携目录），沿用原路径、平滑关闭运行中进程并清理临时残留，完整保留用户配置与 `bin\` 目录；新增 **本机 1–4 路 / 远程 Mac 1–3 路并发转码** 选项（线程安全队列与占位锁）；并修复浅色模式下下拉框选中高亮文字对比度问题。
- **多语言与清晰字体（v1.0.1）**：安装器自动识别系统默认语言（含简体中文、英文、日、韩、德、法、西、俄）；应用内支持 **跟随系统 / 简体中文 / English** 实时切换无需重启，默认开启 **Display + ClearType** 锐利渲染并开放系统字体自定义选择。
- **全显卡直通与五档优先级**：默认调用 `NVEncC64.exe` 执行 `--avhw` 硬解、显存缩放与 H.265/H.264 硬编；支持 Windows 五档优先级（`Idle` / `BelowNormal` / `Normal` / `AboveNormal` / `High`）及 Mac 四档优先级（`background` / `low` / `normal` / `high`）。
- **兼容回退与安全音频**：遇到硬解不兼容源自动回退软解硬编；`ffprobe` 缺失或探测失败时安全保留音轨重编，不静默丢声；先写入唯一 `.fluxtmp` 临时文件，成功后原子改名。
- **递归扫描、多盘符映射与隐私友好**：支持多层子目录拖放、排除图片/字幕及防死循环跳过输出目录；Mac 共享目录映射支持英文分号 `;` 同时配置多个盘符（如 `D:\;E:\` → `/Volumes/D;/Volumes/E`）；编码控制台仅保留在内存中，不写入硬盘日志或 SSH 明文密码。

## 架构概览

```mermaid
flowchart LR
    U["拖放文件夹 / 批量队列"] --> S["递归扫描 + 排除非视频 + 防死循环"]
    S --> Q["FluxBrake 调度队列 (含预检与熔断)"]
    Q -->|"本机 NVIDIA"| N["NVEncC64 (--avhw / 可选 5 档优先级)"]
    Q -->|"远程 macOS (SSH)"| M["HandBrakeCLI / ffmpeg (VideoToolbox)"]
    M -.->|"未就绪 / 连续异常自动回退"| N
    N --> O["唯一临时文件 -> 原子改名输出 (.mp4 / .mkv)"]
    M --> O
```

## 安装与使用

前往 [Releases](https://github.com/sumingwang233/FluxBrake/releases) 下载最新版本（Windows `v1.0.9`；macOS / 飞牛 fnOS / Android 沿用 `v1.0.6`）：

| 发行包 | 适用平台与说明 |
| :--- | :--- |
| `FluxBrake-1.0.9-win-x64-Setup.exe` | Windows 10/11 安装版（自包含 .NET 10，支持自动覆盖升级） |
| `FluxBrake-1.0.9-win-x64-Portable.zip` | Windows 10/11 便携版（解压即用，同目录保存 `config.json`） |
| `FluxBrake-1.0.6-macos-arm64.dmg` | macOS Apple Silicon 原生 SwiftUI 客户端（VideoToolbox 硬编 + 监控 API） |
| `FluxBrake-1.0.6-fnos-x86.fpk` | 飞牛 fnOS 原生应用包（内置静态 `ffmpeg`/`ffprobe` + 统一网关 UI + Worker API `19821`） |
| `FluxBrake-1.0.6-android.apk` | 安卓实时监控管理端（Android 8.0+，支持连接 Windows / Mac / 飞牛节点） |

两个 Windows 发行包均为 **自包含（Self-Contained）** 构建，目标电脑无需额外安装 .NET 运行时。

### 配置外部转码引擎（必需）

1. **NVEncC（本机 NVIDIA 转码必需）**：点击右上角 **齿轮图标（设置）→ 通用**，点击 **一键下载官方最新 NVEncC** 自动从 `rigaya/NVEnc` 拉取并解压；也可手动下载后点击 **浏览** 指定 `NVEncC64.exe`。
2. **ffprobe（可选，推荐）**：将 `ffprobe.exe` 放入程序同级 `bin\` 目录或加入系统 `PATH`，用于转码前自动探测分辨率、旋转角与音轨信息（缺失时会自动安全重编音轨）。

### 启用远程 macOS (Apple Silicon) 协同

1. 在 Mac 上开启：**系统设置 → 通用 → 共享 → 远程登录**，运行 `brew install handbrake`，并记下 `whoami` 输出的英文短用户名。
2. 在 Windows PowerShell 用 SSH 公钥配置免密登录（不要保留 `< >` 尖括号）。
3. 通过 SMB 把 Windows 磁盘挂载到 Mac，进入 **设置 → 远程 Mac** 点击 **测试 Mac 连接与环境**，输出里的 `VOLUMES=` 会列出 Mac 当前挂载名。
4. 即使系统层已挂载磁盘，也必须在第 2 步 **共享目录路径映射** 填入两端前缀（多盘符用 `;` 分隔，如 `D:\;E:\` → `/Volumes/D;/Volumes/E`）。

> 提示：Apple VideoToolbox 的恒定质量刻度与 Windows NVENC **方向相反**，数值越大越清晰（默认 `60`）。

## 从源码构建

需要 **.NET 10 SDK** 与 **Inno Setup 6**（脚本会在系统 `%TEMP%` 暂存构建中间产物，避免云盘/同步盘竞态冲突）：

```powershell
git clone https://github.com/sumingwang233/FluxBrake.git
cd FluxBrake
pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\build-release.ps1
```

产物将输出到 `dist\` 目录，包括安装包 `Setup.exe`、便携版 `Portable.zip` 以及 `SHA256SUMS.txt`。

## 致谢与协议

- 感谢 [rigaya/NVEnc](https://github.com/rigaya/NVEnc)、[HandBrake](https://handbrake.fr/) 与 [FFmpeg](https://ffmpeg.org/) 提供的优秀开源多媒体引擎。
- 本项目采用 [MIT License](LICENSE) 开源发布。
