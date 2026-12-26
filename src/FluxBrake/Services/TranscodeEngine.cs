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
            return "未检测到 NVEncC（可在设置页下载）";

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
            return "NVEncC 已就绪";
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

    public static List<string> BuildArguments(QueueItem item, AppConfig cfg, string outputFilePath, bool useSwDecode)
    {
        var args = new List<string>
        {
            useSwDecode ? "--avsw" : "--avhw",
            "-i", item.SourcePath,
            "-c", cfg.VideoCodec,
            "--preset", cfg.Preset,
            "--qvbr", cfg.Qvbr.ToString("0.#", CultureInfo.InvariantCulture),
            "--output-depth", cfg.OutputDepth.ToString(CultureInfo.InvariantCulture),
            "--avsync", cfg.AvSync,
            "--colormatrix", "auto",
            "--colorprim", "auto",
            "--transfer", "auto"
        };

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
            else if (!item.IsProbed || item.Width <= 0 || item.Height <= 0)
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
            if (cfg.CopyAacAudio && item.AllAudioAac)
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
        else if (!item.IsProbed)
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

    public static async Task<bool> TranscodeItemAsync(
        QueueItem item,
        AppConfig cfg,
        Action<string>? onRawLine,
        CancellationToken ct)
    {
        var nvencExe = FindNVEncC(cfg);
        if (nvencExe is null)
        {
            item.Status = "失败";
            item.ErrorMessage = "未找到 NVEncC64.exe，请在「设置 -> 常规与外观」下载或浏览指定。";
            return false;
        }

        if (!item.IsProbed)
        {
            item.Status = "探测中";
            await MediaProbeService.ProbeAsync(item, cfg, ct);
        }

        var (finalPath, shouldSkip) = PathNamingService.BuildOutputPath(item, cfg);
        item.OutputPath = finalPath;
        item.ShouldSkip = shouldSkip;

        if (shouldSkip)
        {
            item.Status = "已跳过";
            item.SpeedInfo = "目标已存在";
            item.ProgressPercent = 100;
            return true;
        }

        var outDir = Path.GetDirectoryName(finalPath);
        if (!string.IsNullOrWhiteSpace(outDir))
            Directory.CreateDirectory(outDir);

        var ext = cfg.OutputExtension.StartsWith('.') ? cfg.OutputExtension : "." + cfg.OutputExtension;
        var tmpPath = cfg.WriteTempThenRename
            ? Path.Combine(outDir ?? string.Empty, Path.GetFileNameWithoutExtension(finalPath) + ".fluxtmp" + ext)
            : finalPath;

        var startSw = !cfg.UseHardwareDecode || (!string.IsNullOrWhiteSpace(item.VideoCodec) && SwOnlyDecodeCodecs.Contains(item.VideoCodec));
        item.ErrorMessage = string.Empty;
        item.ProgressPercent = 0;

        var (exitCode, lastError) = await RunNVEncCAttemptAsync(nvencExe, item, cfg, tmpPath, startSw, onRawLine, ct);

        if (ct.IsCancellationRequested)
        {
            TryDeleteFile(cfg.WriteTempThenRename ? tmpPath : null);
            item.Status = "已取消";
            item.SpeedInfo = string.Empty;
            return false;
        }

        if (exitCode != 0 && !startSw && cfg.FallbackToSwDecode)
        {
            TryDeleteFile(tmpPath);
            onRawLine?.Invoke("[回退] 硬件解码未兼容当前源，自动改用软解 + 显卡硬编重试...");
            item.ProgressPercent = 0;
            (exitCode, lastError) = await RunNVEncCAttemptAsync(nvencExe, item, cfg, tmpPath, true, onRawLine, ct);

            if (ct.IsCancellationRequested)
            {
                TryDeleteFile(cfg.WriteTempThenRename ? tmpPath : null);
                item.Status = "已取消";
                item.SpeedInfo = string.Empty;
                return false;
            }
        }

        if (exitCode == 0 && File.Exists(tmpPath) && new FileInfo(tmpPath).Length > 0)
        {
            if (cfg.WriteTempThenRename)
                File.Move(tmpPath, finalPath, overwrite: true);

            var outBytes = new FileInfo(finalPath).Length;
            item.OutputBytes = outBytes;
            item.ProgressPercent = 100;
            item.Status = "已完成";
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
            return true;
        }

        TryDeleteFile(cfg.WriteTempThenRename ? tmpPath : null);
        item.Status = "失败";
        item.ErrorMessage = string.IsNullOrWhiteSpace(lastError) ? $"NVEncC 退出码 {exitCode}" : lastError;
        item.SpeedInfo = string.Empty;
        return false;
    }

    private static async Task<(int ExitCode, string LastError)> RunNVEncCAttemptAsync(
        string nvencExe,
        QueueItem item,
        AppConfig cfg,
        string outputPath,
        bool useSwDecode,
        Action<string>? onRawLine,
        CancellationToken ct)
    {
        item.Status = useSwDecode ? "软解硬编中" : "硬解硬编中";
        var args = BuildArguments(item, cfg, outputPath, useSwDecode);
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
            if (pm.Success && double.TryParse(pm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
                item.ProgressPercent = Math.Clamp(pct, 0, 100);

            var fm = FpsRegex().Match(trimmed);
            var rm = RemainRegex().Match(trimmed);
            if (fm.Success)
            {
                item.SpeedInfo = rm.Success
                    ? $"{fm.Groups[1].Value} fps · 剩余 {rm.Groups[1].Value}"
                    : $"{fm.Groups[1].Value} fps";
            }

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

        await Task.WhenAll(
            PumpStreamLinesAsync(proc.StandardOutput, HandleLine),
            PumpStreamLinesAsync(proc.StandardError, HandleLine));
        await proc.WaitForExitAsync(CancellationToken.None);
        sw.Stop();

        if (proc.ExitCode == 0 && !ct.IsCancellationRequested)
            item.SpeedInfo = $"耗时 {sw.Elapsed:mm\\:ss}";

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
