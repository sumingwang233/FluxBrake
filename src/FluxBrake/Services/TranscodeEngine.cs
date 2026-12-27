using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using FluxBrake.Models;

namespace FluxBrake.Services;

public static partial class TranscodeEngine
{
    private static readonly HashSet<string> SwOnlyDecodeCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "av1", "vp8", "wmv3", "rv40", "rv30", "msmpeg4v3", "msmpeg4v2"
    };

    [GeneratedRegex(@"\[(\s*\d+(?:\.\d+)?)%\]")]
    private static partial Regex PercentRegex();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*fps", RegexOptions.IgnoreCase)]
    private static partial Regex FpsRegex();

    [GeneratedRegex(@"remain\s+([\d:]+)", RegexOptions.IgnoreCase)]
    private static partial Regex RemainRegex();

    [GeneratedRegex(@"fps=\s*([\d.]+)", RegexOptions.IgnoreCase)]
    private static partial Regex FfmpegFpsRegex();

    [GeneratedRegex(@"time=(\d{2}):(\d{2}):(\d{2}(?:\.\d+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex FfmpegTimeRegex();

    [GeneratedRegex(@"speed=\s*([\d.]+x)", RegexOptions.IgnoreCase)]
    private static partial Regex FfmpegSpeedRegex();

    public static string? FindNVEncC(AppConfig? cfg = null)
    {
        if (!string.IsNullOrWhiteSpace(cfg?.NvencPath) && File.Exists(cfg.NvencPath))
            return cfg.NvencPath;

        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "bin", "NVEncC64.exe"),
            Path.Combine(AppConfig.DefaultEngineDir, "NVEncC64.exe")
        ];
        foreach (var c in candidates)
        {
            if (File.Exists(c))
                return c;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(dir.Trim(), "NVEncC64.exe");
                if (File.Exists(p))
                    return p;
            }
            catch { }
        }
        return null;
    }

    public static async Task<string> DetectGpuBannerAsync(AppConfig? cfg = null)
    {
        var nvencExe = FindNVEncC(cfg);
        if (nvencExe is null)
            return LocalizationManager.T("LocBadgeMissingNvenc");

        try
        {
            var ver = await RunSimpleCaptureAsync(nvencExe, ["--version"]);
            var dev = await RunSimpleCaptureAsync(nvencExe, ["--check-device"]);

            var verLine = ver.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(l => l.Contains("NVEncC", StringComparison.OrdinalIgnoreCase)) ?? "NVEncC";
            var devLine = dev.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(l => l.Contains("DeviceId", StringComparison.OrdinalIgnoreCase)) ?? string.Empty;

            var verMatch = Regex.Match(verLine, @"NVEncC.*?\d+\.\d+");
            var shortVer = verMatch.Success ? verMatch.Value.Replace("(x64)", "").Trim() : "NVEncC";

            var colonIdx = devLine.IndexOf(':');
            var gpuName = colonIdx >= 0 ? devLine[(colonIdx + 1)..].Trim() : string.Empty;
            var parenIdx = gpuName.IndexOf('(');
            if (parenIdx > 0)
                gpuName = gpuName[..parenIdx].Trim();

            return string.IsNullOrWhiteSpace(gpuName) ? shortVer : $"{shortVer} · {gpuName}";
        }
        catch
        {
            return LocalizationManager.T("LocBadgeReadyNvenc");
        }
    }

    public static (int Width, int Height)? CalculateTargetResolution(
        int srcW,
        int srcH,
        int rotation,
        int maxW,
        int maxH,
        bool allowUpscale)
    {
        if (srcW <= 0 || srcH <= 0 || maxW <= 0 || maxH <= 0)
            return null;

        var absRot = Math.Abs(rotation) % 180;
        var rotated = absRot >= 45 && absRot <= 135;
        var effW = rotated ? srcH : srcW;
        var effH = rotated ? srcW : srcH;

        if (!allowUpscale && effW <= maxW && effH <= maxH)
            return null;

        var scale = Math.Min((double)maxW / effW, (double)maxH / effH);
        if (!allowUpscale && scale >= 1.0)
            return null;

        var targetW = MakeEven((int)Math.Round(srcW * scale));
        var targetH = MakeEven((int)Math.Round(srcH * scale));

        var maxTargetW = rotated ? maxH : maxW;
        var maxTargetH = rotated ? maxW : maxH;
        if (targetW > maxTargetW) targetW = MakeEvenDown(maxTargetW);
        if (targetH > maxTargetH) targetH = MakeEvenDown(maxTargetH);
        if (targetW < 2) targetW = 2;
        if (targetH < 2) targetH = 2;

        if (targetW == srcW && targetH == srcH)
            return null;

        return (targetW, targetH);
    }

    public static List<string> BuildArguments(
        QueueItem item,
        AppConfig cfg,
        string outputFilePath,
        bool useSwDecode,
        bool forceReencodeAudio = false,
        bool tolerantMode = false)
    {
        var args = new List<string>
        {
            useSwDecode ? "--avsw" : "--avhw"
        };

        if (tolerantMode)
        {
            args.Add("--input-option");
            args.Add("fflags:+discardcorrupt+genpts");
            args.Add("--input-option");
            args.Add("err_detect:ignore_err");
            args.Add("--audio-ignore-decode-error");
            args.Add("100");
        }

        args.AddRange([
            "-i", item.SourcePath,
            "-c", cfg.VideoCodec,
            "--preset", cfg.Preset,
            "--qvbr", cfg.Qvbr.ToString("0.#", CultureInfo.InvariantCulture),
            "--output-depth", cfg.OutputDepth.ToString(CultureInfo.InvariantCulture),
            "--avsync", cfg.AvSync,
            "--colormatrix", "auto",
            "--colorprim", "auto",
            "--transfer", "auto"
        ]);

        if (cfg.LimitResolution && cfg.MaxWidth > 0 && cfg.MaxHeight > 0)
        {
            var res = CalculateTargetResolution(
                item.Width, item.Height, item.Rotation,
                cfg.MaxWidth, cfg.MaxHeight, cfg.AllowUpscaling);
            if (res.HasValue)
            {
                args.Add("--output-res");
                args.Add($"{res.Value.Width}x{res.Value.Height}");
            }
            else if (!item.ProbeSucceeded || item.Width <= 0 || item.Height <= 0)
            {
                args.Add("--output-res");
                args.Add($"{cfg.MaxWidth}x{cfg.MaxHeight},preserve_aspect_ratio=decrease");
            }
        }

        if (cfg.CopyChapters)
            args.Add("--chapter-copy");

        if (cfg.FastStart && cfg.OutputExtension.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            args.Add("-m");
            args.Add("movflags:+faststart");
        }

        if (item.AudioCount > 0)
        {
            if (!forceReencodeAudio && cfg.CopyAacAudio && item.AllAudioAac)
            {
                args.Add("--audio-copy");
            }
            else
            {
                args.Add("--audio-codec");
                args.Add(cfg.FallbackAudioCodec);
                args.Add("--audio-bitrate");
                args.Add(cfg.FallbackAudioBitrateKbps.ToString(CultureInfo.InvariantCulture));
                if (cfg.AudioMixdown == "stereo")
                {
                    args.Add("--audio-stream");
                    args.Add(":stereo");
                }
            }
        }
        else if (!item.ProbeSucceeded)
        {
            args.Add("--audio-codec");
            args.Add(cfg.FallbackAudioCodec);
            args.Add("--audio-bitrate");
            args.Add(cfg.FallbackAudioBitrateKbps.ToString(CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrWhiteSpace(cfg.ExtraVideoArgs))
            args.AddRange(SplitCommandLine(cfg.ExtraVideoArgs));

        args.Add("-o");
        args.Add(outputFilePath);
        return args;
    }

    public static List<string> BuildFfmpegNvencRescueArguments(
        QueueItem item,
        AppConfig cfg,
        string outputFilePath)
    {
        var vCodec = string.Equals(cfg.VideoCodec, "h264", StringComparison.OrdinalIgnoreCase)
            ? "h264_nvenc"
            : "hevc_nvenc";
        var isMp4 = cfg.OutputExtension.Equals(".mp4", StringComparison.OrdinalIgnoreCase);

        var args = new List<string>
        {
            "-y",
            "-hide_banner",
            "-fflags", "+discardcorrupt+genpts",
            "-err_detect", "ignore_err",
            "-i", item.SourcePath,
            "-max_error_rate", "1.0",
            "-map", "0:v:0"
        };

        if (item.AudioCount == 0 && item.ProbeSucceeded)
        {
            args.Add("-an");
        }
        else
        {
            args.AddRange([
                "-map", "0:a?",
                "-c:a", "aac",
                "-b:a", $"{cfg.FallbackAudioBitrateKbps}k"
            ]);
            if (cfg.AudioMixdown == "stereo")
                args.AddRange(["-ac", "2"]);
        }

        args.AddRange([
            "-c:v", vCodec,
            "-preset", cfg.Preset.ToLowerInvariant(),
            "-rc", "vbr",
            "-cq", cfg.Qvbr.ToString("0.#", CultureInfo.InvariantCulture),
            "-b:v", "0"
        ]);

        if (cfg.OutputDepth == 10 && !string.Equals(cfg.VideoCodec, "h264", StringComparison.OrdinalIgnoreCase))
            args.AddRange(["-profile:v", "main10", "-pix_fmt", "p010le"]);
        else
            args.AddRange(["-pix_fmt", "yuv420p"]);

        if (!string.Equals(cfg.VideoCodec, "h264", StringComparison.OrdinalIgnoreCase) && isMp4)
            args.AddRange(["-tag:v", "hvc1"]);

        if (cfg.AvSync == "vfr")
            args.AddRange(["-fps_mode", "vfr"]);
        else if (cfg.AvSync == "forcecfr")
            args.AddRange(["-fps_mode", "cfr"]);

        if (cfg.LimitResolution && cfg.MaxWidth > 0 && cfg.MaxHeight > 0)
        {
            var filter = !cfg.AllowUpscaling
                ? $"scale=w=min(iw\\,{cfg.MaxWidth}):h=min(ih\\,{cfg.MaxHeight}):force_original_aspect_ratio=decrease:force_divisible_by=2"
                : $"scale=w={cfg.MaxWidth}:h={cfg.MaxHeight}:force_original_aspect_ratio=decrease:force_divisible_by=2";
            args.AddRange(["-vf", filter]);
        }

        if (!cfg.CopyChapters)
            args.AddRange(["-map_chapters", "-1"]);

        if (cfg.FastStart && isMp4)
            args.AddRange(["-movflags", "+faststart"]);

        args.Add(outputFilePath);
        return args;
    }

    public static async Task<bool> TranscodeItemAsync(
        QueueItem item,
        AppConfig cfg,
        Action<string>? onRawLine,
        CancellationToken ct,
        Func<QueueItem, (string FinalPath, bool ShouldSkip)>? reserveOutputPath = null,
        ProcessPauseController? pauseCtrl = null)
    {
        var nvencExe = FindNVEncC(cfg);
        if (nvencExe is null)
        {
            item.ErrorMessage = LocalizationManager.T("LocMsgNvencMissing");
            item.SpeedInfo = string.Empty;
            item.State = QueueItemState.Failed;
            return false;
        }

        if (!item.IsProbed)
        {
            item.State = QueueItemState.Probing;
            await MediaProbeService.ProbeAsync(item, cfg, ct);
        }

        var (finalPath, shouldSkip) = reserveOutputPath is not null
            ? reserveOutputPath(item)
            : PathNamingService.BuildOutputPath(item, cfg);
        item.OutputPath = finalPath;
        item.ShouldSkip = shouldSkip;

        if (shouldSkip)
        {
            item.State = QueueItemState.Skipped;
            item.SpeedInfo = LocalizationManager.T("LocMsgTargetExists");
            item.ProgressPercent = 100;
            return true;
        }

        var outDir = Path.GetDirectoryName(finalPath);
        if (!string.IsNullOrWhiteSpace(outDir))
            Directory.CreateDirectory(outDir);

        var ext = cfg.OutputExtension.StartsWith('.') ? cfg.OutputExtension : "." + cfg.OutputExtension;
        var tmpToken = Guid.NewGuid().ToString("N")[..6];
        var tmpPath = cfg.WriteTempThenRename
            ? Path.Combine(outDir ?? string.Empty, $"{Path.GetFileNameWithoutExtension(finalPath)}.fluxtmp.{tmpToken}{ext}")
            : finalPath;

        var startSw = !cfg.UseHardwareDecode || (!string.IsNullOrWhiteSpace(item.VideoCodec) && SwOnlyDecodeCodecs.Contains(item.VideoCodec));
        var usedCopyAudio = item.AudioCount > 0 && cfg.CopyAacAudio && item.AllAudioAac;
        item.AssignedNode = LocalizationManager.T("LocExecLocal");
        item.ErrorMessage = string.Empty;
        item.SpeedInfo = string.Empty;
        item.ProgressPercent = 0;

        var tailLines = new Queue<string>();
        var tailLock = new object();
        void CaptureTail(string line)
        {
            if (line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("invalid", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("corrupt", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("回退", StringComparison.Ordinal) ||
                line.Contains("容错", StringComparison.Ordinal) ||
                line.Contains("Fallback", StringComparison.OrdinalIgnoreCase))
            {
                lock (tailLock)
                {
                    tailLines.Enqueue(line.Length > 260 ? line[..260] : line);
                    while (tailLines.Count > 12)
                        tailLines.Dequeue();
                }
            }
            onRawLine?.Invoke(line);
        }

        var (exitCode, lastError) = await RunNVEncCAttemptAsync(nvencExe, item, cfg, tmpPath, startSw, false, false, CaptureTail, ct, pauseCtrl);

        if (ct.IsCancellationRequested)
        {
            TryDeleteFile(cfg.WriteTempThenRename ? tmpPath : null);
            item.State = QueueItemState.Canceled;
            item.SpeedInfo = string.Empty;
            return false;
        }

        if (exitCode != 0 && !startSw && cfg.FallbackToSwDecode)
        {
            TryDeleteFile(tmpPath);
            CaptureTail(LocalizationManager.T("LocMsgSwFallback"));
            item.ProgressPercent = 0;
            (exitCode, lastError) = await RunNVEncCAttemptAsync(nvencExe, item, cfg, tmpPath, true, false, false, CaptureTail, ct, pauseCtrl);

            if (ct.IsCancellationRequested)
            {
                TryDeleteFile(cfg.WriteTempThenRename ? tmpPath : null);
                item.State = QueueItemState.Canceled;
                item.SpeedInfo = string.Empty;
                return false;
            }
        }

        if (exitCode != 0)
        {
            TryDeleteFile(tmpPath);
            CaptureTail(LocalizationManager.T(usedCopyAudio ? "LocMsgAudioFallback" : "LocMsgTolerantFallback"));
            item.ProgressPercent = 0;
            (exitCode, lastError) = await RunNVEncCAttemptAsync(nvencExe, item, cfg, tmpPath, true, usedCopyAudio, true, CaptureTail, ct, pauseCtrl);

            if (ct.IsCancellationRequested)
            {
                TryDeleteFile(cfg.WriteTempThenRename ? tmpPath : null);
                item.State = QueueItemState.Canceled;
                item.SpeedInfo = string.Empty;
                return false;
            }
        }

        if (exitCode != 0)
        {
            var ffmpegExe = MediaProbeService.FindFfmpeg(cfg);
            if (ffmpegExe is not null)
            {
                TryDeleteFile(tmpPath);
                CaptureTail(LocalizationManager.T("LocMsgFfmpegRescueFallback"));
                item.ProgressPercent = 0;
                var (ffExit, ffError) = await RunFfmpegNvencRescueAsync(ffmpegExe, item, cfg, tmpPath, CaptureTail, ct, pauseCtrl);

                if (ct.IsCancellationRequested)
                {
                    TryDeleteFile(cfg.WriteTempThenRename ? tmpPath : null);
                    item.State = QueueItemState.Canceled;
                    item.SpeedInfo = string.Empty;
                    return false;
                }

                exitCode = ffExit;
                if (!string.IsNullOrWhiteSpace(ffError))
                    lastError = ffError;
            }
        }

        if (exitCode == 0 && File.Exists(tmpPath) && new FileInfo(tmpPath).Length > 0)
        {
            if (cfg.WriteTempThenRename)
                File.Move(tmpPath, finalPath, overwrite: true);

            var outBytes = new FileInfo(finalPath).Length;
            item.OutputBytes = outBytes;
            item.ProgressPercent = 100;
            item.State = QueueItemState.Completed;
            if (item.InputBytes > 0)
            {
                var pct = (1.0 - (double)outBytes / item.InputBytes) * 100.0;
                var deltaText = pct >= 0 ? $"-{pct:0}%" : $"+{Math.Abs(pct):0}%";
                item.SizeSummary = $"{PathNamingService.FormatBytes(item.InputBytes)} -> {PathNamingService.FormatBytes(outBytes)} ({deltaText})";
            }
            else
            {
                item.SizeSummary = PathNamingService.FormatBytes(outBytes);
            }
            var (_, deleteMsg) = PathNamingService.TryDeleteSourceAfterSuccess(item.SourcePath, finalPath, cfg.DeleteSourceAfterSuccess);
            if (!string.IsNullOrWhiteSpace(deleteMsg))
                onRawLine?.Invoke(deleteMsg);
            return true;
        }

        TryDeleteFile(cfg.WriteTempThenRename ? tmpPath : null);
        item.ErrorMessage = string.IsNullOrWhiteSpace(lastError) ? $"NVEncC exit {exitCode}" : lastError;
        item.SpeedInfo = string.Empty;
        item.State = QueueItemState.Failed;
        List<string> snapshot;
        lock (tailLock) snapshot = tailLines.ToList();
        ErrorLogService.LogFailure(cfg, item, $"Local NVIDIA ({cfg.ProcessPriority})", item.ErrorMessage, snapshot);
        return false;
    }

    private static async Task<(int ExitCode, string LastError)> RunFfmpegNvencRescueAsync(
        string ffmpegExe,
        QueueItem item,
        AppConfig cfg,
        string outputPath,
        Action<string>? onRawLine,
        CancellationToken ct,
        ProcessPauseController? pauseCtrl = null)
    {
        item.State = QueueItemState.EncodingSw;
        var args = BuildFfmpegNvencRescueArguments(item, cfg, outputPath);
        var sw = Stopwatch.StartNew();

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegExe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        proc.Start();

        try { proc.PriorityClass = ParsePriority(cfg.ProcessPriority); } catch { }
        pauseCtrl?.RegisterLocalProcess(proc, item);

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        var lastError = string.Empty;
        var errLock = new object();

        void HandleLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return;
            var trimmed = line.Trim();
            var hasPct = false;
            var pct = item.ProgressPercent;
            var tm = FfmpegTimeRegex().Match(trimmed);
            if (tm.Success && item.DurationSeconds > 0)
            {
                var h = int.Parse(tm.Groups[1].Value, CultureInfo.InvariantCulture);
                var m = int.Parse(tm.Groups[2].Value, CultureInfo.InvariantCulture);
                var s = double.Parse(tm.Groups[3].Value, CultureInfo.InvariantCulture);
                var cur = h * 3600 + m * 60 + s;
                pct = cur / item.DurationSeconds * 100.0;
                hasPct = true;
            }
            var fm = FfmpegFpsRegex().Match(trimmed);
            var sm = FfmpegSpeedRegex().Match(trimmed);
            var parts = new List<string>();
            if (fm.Success) parts.Add($"{fm.Groups[1].Value} fps");
            if (sm.Success) parts.Add(sm.Groups[1].Value);
            if (hasPct || parts.Count > 0)
                item.UpdateLiveProgress(pct, parts.Count > 0 ? string.Join(" · ", parts) : null);

            if (trimmed.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("invalid", StringComparison.OrdinalIgnoreCase))
            {
                lock (errLock)
                    lastError = trimmed.Length > 180 ? trimmed[..180] : trimmed;
            }

            onRawLine?.Invoke($"[FFmpeg Rescue] {trimmed}");
        }

        try
        {
            await Task.WhenAll(
                PumpStreamLinesAsync(proc.StandardOutput, HandleLine),
                PumpStreamLinesAsync(proc.StandardError, HandleLine));
            await proc.WaitForExitAsync(CancellationToken.None);
        }
        finally
        {
            pauseCtrl?.UnregisterLocalProcess(proc);
        }
        sw.Stop();

        if (proc.ExitCode == 0 && !ct.IsCancellationRequested)
            item.UpdateLiveProgress(100, LocalizationManager.T("LocMsgLocalElapsed", sw.Elapsed.ToString(@"mm\:ss", CultureInfo.InvariantCulture)), force: true);

        return (proc.ExitCode, lastError);
    }

    private static async Task<(int ExitCode, string LastError)> RunNVEncCAttemptAsync(
        string nvencExe,
        QueueItem item,
        AppConfig cfg,
        string outputPath,
        bool useSwDecode,
        bool forceReencodeAudio,
        bool tolerantMode,
        Action<string>? onRawLine,
        CancellationToken ct,
        ProcessPauseController? pauseCtrl = null)
    {
        item.State = useSwDecode ? QueueItemState.EncodingSw : QueueItemState.EncodingHw;
        var args = BuildArguments(item, cfg, outputPath, useSwDecode, forceReencodeAudio, tolerantMode);
        var sw = Stopwatch.StartNew();

        var psi = new ProcessStartInfo
        {
            FileName = nvencExe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        proc.Start();

        try { proc.PriorityClass = ParsePriority(cfg.ProcessPriority); } catch { }
        pauseCtrl?.RegisterLocalProcess(proc, item);

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        var lastError = string.Empty;
        var errLock = new object();

        void HandleLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return;
            var trimmed = line.Trim();
            var pm = PercentRegex().Match(trimmed);
            var pct = item.ProgressPercent;
            var hasPct = pm.Success && double.TryParse(pm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out pct);

            var fm = FpsRegex().Match(trimmed);
            string? speedText = null;
            if (fm.Success)
            {
                var rm = RemainRegex().Match(trimmed);
                speedText = rm.Success
                    ? LocalizationManager.T("LocMsgRemaining", fm.Groups[1].Value, rm.Groups[1].Value)
                    : $"{fm.Groups[1].Value} fps";
            }

            if (hasPct || speedText is not null)
                item.UpdateLiveProgress(pct, speedText);

            if (trimmed.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("invalid", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("unknown option", StringComparison.OrdinalIgnoreCase))
            {
                lock (errLock)
                    lastError = trimmed.Length > 180 ? trimmed[..180] : trimmed;
            }

            onRawLine?.Invoke(trimmed);
        }

        try
        {
            await Task.WhenAll(
                PumpStreamLinesAsync(proc.StandardOutput, HandleLine),
                PumpStreamLinesAsync(proc.StandardError, HandleLine));
            await proc.WaitForExitAsync(CancellationToken.None);
        }
        finally
        {
            pauseCtrl?.UnregisterLocalProcess(proc);
        }
        sw.Stop();

        if (proc.ExitCode == 0 && !ct.IsCancellationRequested)
            item.UpdateLiveProgress(100, LocalizationManager.T("LocMsgLocalElapsed", sw.Elapsed.ToString(@"mm\:ss", CultureInfo.InvariantCulture)), force: true);

        return (proc.ExitCode, lastError);
    }

    private static async Task PumpStreamLinesAsync(StreamReader reader, Action<string> onLine)
    {
        var buffer = new char[1024];
        var sb = new StringBuilder();
        while (true)
        {
            var read = await reader.ReadAsync(buffer, 0, buffer.Length);
            if (read <= 0) break;
            for (var i = 0; i < read; i++)
            {
                var ch = buffer[i];
                if (ch is '\r' or '\n')
                {
                    if (sb.Length > 0)
                    {
                        onLine(sb.ToString());
                        sb.Clear();
                    }
                }
                else
                {
                    sb.Append(ch);
                }
            }
        }
        if (sb.Length > 0)
            onLine(sb.ToString());
    }

    private static async Task<string> RunSimpleCaptureAsync(string exe, string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi);
        if (proc is null) return string.Empty;
        var outText = await proc.StandardOutput.ReadToEndAsync();
        var errText = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return outText + "\n" + errText;
    }

    private static ProcessPriorityClass ParsePriority(string priority) => priority switch
    {
        "Idle" => ProcessPriorityClass.Idle,
        "BelowNormal" => ProcessPriorityClass.BelowNormal,
        "AboveNormal" => ProcessPriorityClass.AboveNormal,
        "High" => ProcessPriorityClass.High,
        _ => ProcessPriorityClass.Normal
    };

    private static int MakeEven(int v) => (v % 2 == 0) ? v : v - 1;
    private static int MakeEvenDown(int v) => v - (v % 2);

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static IEnumerable<string> SplitCommandLine(string commandLine)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        foreach (var ch in commandLine)
        {
            if (ch == '"') inQuotes = !inQuotes;
            else if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
            }
            else current.Append(ch);
        }
        if (current.Length > 0)
            result.Add(current.ToString());
        return result;
    }
}
