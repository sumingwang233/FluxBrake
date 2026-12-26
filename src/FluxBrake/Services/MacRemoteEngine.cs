using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using FluxBrake.Models;

namespace FluxBrake.Services;

public enum MacTranscodeOutcome
{
    Success,
    Skipped,
    ItemFailed,
    InfraFailed
}

public static partial class MacRemoteEngine
{
    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*%.*?(?:\(([\d.]+)\s*fps)?.*?(?:ETA\s+([\dhms:]+))?", RegexOptions.IgnoreCase)]
    private static partial Regex HandBrakeProgressRegex();

    [GeneratedRegex(@"fps=\s*([\d.]+)", RegexOptions.IgnoreCase)]
    private static partial Regex FfmpegFpsRegex();

    [GeneratedRegex(@"time=(\d{2}):(\d{2}):(\d{2}(?:\.\d+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex FfmpegTimeRegex();

    [GeneratedRegex(@"speed=\s*([\d.]+x)", RegexOptions.IgnoreCase)]
    private static partial Regex FfmpegSpeedRegex();

    public static (bool Ready, string Reason) ValidateConfig(MacRemoteConfig mac)
    {
        if (string.IsNullOrWhiteSpace(mac.Host) || string.IsNullOrWhiteSpace(mac.Username))
            return (false, LocalizationManager.T("LocMsgMacConfigMissing"));

        if (string.IsNullOrWhiteSpace(mac.WindowsSourcePrefix) ||
            string.IsNullOrWhiteSpace(mac.MacSourcePrefix) ||
            string.IsNullOrWhiteSpace(mac.WindowsOutputPrefix) ||
            string.IsNullOrWhiteSpace(mac.MacOutputPrefix))
        {
            return (false, LocalizationManager.T("LocMsgMacMappingMissing"));
        }

        var winSrcs = SplitPrefixes(mac.WindowsSourcePrefix);
        var macSrcs = SplitPrefixes(mac.MacSourcePrefix);
        if (winSrcs.Length == 0 || winSrcs.Length != macSrcs.Length)
            return (false, LocalizationManager.T("LocMacMapCountMismatch"));

        var winOuts = SplitPrefixes(mac.WindowsOutputPrefix);
        var macOuts = SplitPrefixes(mac.MacOutputPrefix);
        if (winOuts.Length == 0 || winOuts.Length != macOuts.Length)
            return (false, LocalizationManager.T("LocMacMapCountMismatch"));

        return (true, string.Empty);
    }

    public static bool CanHandleSource(QueueItem item, AppConfig cfg)
    {
        var mac = cfg.MacRemote;
        var (ready, _) = ValidateConfig(mac);
        if (!ready)
            return false;

        var (srcOk, _, _) = MapWindowsToMacPath(item.SourcePath, mac.WindowsSourcePrefix, mac.MacSourcePrefix);
        if (!srcOk)
            return false;

        var outPreview = string.IsNullOrWhiteSpace(item.OutputPath)
            ? PathNamingService.BuildOutputPath(item, cfg).FinalPath
            : item.OutputPath;
        var (outOk, _, _) = MapWindowsToMacPath(outPreview, mac.WindowsOutputPrefix, mac.MacOutputPrefix);
        return outOk;
    }

    public static (bool Ok, string MacPath, string Error) MapWindowsToMacPath(
        string winPath,
        string winPrefixList,
        string macPrefixList)
    {
        if (string.IsNullOrWhiteSpace(winPrefixList) || string.IsNullOrWhiteSpace(macPrefixList))
            return (false, string.Empty, LocalizationManager.T("LocMsgMacMappingMissing"));

        var winPrefixes = SplitPrefixes(winPrefixList);
        var macPrefixes = SplitPrefixes(macPrefixList);
        if (winPrefixes.Length == 0 || winPrefixes.Length != macPrefixes.Length)
            return (false, string.Empty, LocalizationManager.T("LocMacMapCountMismatch"));

        string fullWin;
        try
        {
            fullWin = Path.GetFullPath(winPath);
        }
        catch
        {
            return (false, string.Empty, winPath);
        }

        for (var i = 0; i < winPrefixes.Length; i++)
        {
            string fullPrefix;
            try
            {
                fullPrefix = Path.GetFullPath(winPrefixes[i].TrimEnd('\\', '/'));
            }
            catch
            {
                continue;
            }

            var prefixWithSep = fullPrefix.EndsWith(Path.DirectorySeparatorChar)
                ? fullPrefix
                : fullPrefix + Path.DirectorySeparatorChar;

            if (fullWin.Equals(fullPrefix, StringComparison.OrdinalIgnoreCase) ||
                fullWin.StartsWith(prefixWithSep, StringComparison.OrdinalIgnoreCase))
            {
                var remainder = fullWin.Equals(fullPrefix, StringComparison.OrdinalIgnoreCase)
                    ? string.Empty
                    : fullWin[prefixWithSep.Length..].Replace('\\', '/').TrimStart('/');

                var cleanMacPrefix = macPrefixes[i].Replace('\\', '/').TrimEnd('/');
                if (string.IsNullOrEmpty(cleanMacPrefix))
                    cleanMacPrefix = "/";

                var mapped = string.IsNullOrEmpty(remainder)
                    ? cleanMacPrefix
                    : (cleanMacPrefix == "/" ? "/" + remainder : cleanMacPrefix + "/" + remainder);

                return (true, mapped, string.Empty);
            }
        }

        return (false, string.Empty, LocalizationManager.T("LocMsgMacPrefixMismatch", winPrefixList.Trim(), fullWin));
    }

    public static async Task<string> TestConnectionAsync(MacRemoteConfig mac, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(mac.Host) || string.IsNullOrWhiteSpace(mac.Username))
            return LocalizationManager.T("LocMsgMacConfigMissing");

        var remoteScript = new StringBuilder();
        remoteScript.Append("echo \"CPU=$(sysctl -n machdep.cpu.brand_string 2>/dev/null || uname -m)\"; ");
        remoteScript.Append("echo \"OS=$(sw_vers -productVersion 2>/dev/null || uname -s)\"; ");
        remoteScript.Append("HB=''; for p in \"$HOME/.local/bin/HandBrakeCLI\" /opt/homebrew/bin/HandBrakeCLI /usr/local/bin/HandBrakeCLI \"$(command -v HandBrakeCLI 2>/dev/null)\"; do if [ -n \"$p\" ] && [ -x \"$p\" ]; then HB=\"$p\"; break; fi; done; echo \"HB=${HB:-MISSING}\"; ");
        remoteScript.Append("FF=''; for p in /opt/homebrew/bin/ffmpeg /usr/local/bin/ffmpeg \"$(command -v ffmpeg 2>/dev/null)\"; do if [ -n \"$p\" ] && [ -x \"$p\" ]; then FF=\"$p\"; break; fi; done; echo \"FF=${FF:-MISSING}\"; ");
        remoteScript.Append("echo \"VOLUMES=$(ls -1 /Volumes 2>/dev/null | tr '\\n' ',' | sed 's/,$//')\"; ");
        foreach (var src in SplitPrefixes(mac.MacSourcePrefix))
            remoteScript.Append($"if [ -d {ShellQuote(src)} ]; then echo \"SRC_OK={src}\"; else echo \"SRC_MISSING={src}\"; fi; ");
        foreach (var dst in SplitPrefixes(mac.MacOutputPrefix))
            remoteScript.Append($"if [ -d {ShellQuote(dst)} ]; then echo \"OUT_OK={dst}\"; else echo \"OUT_MISSING={dst}\"; fi; ");

        var psi = CreateSshProcessStartInfo(mac, remoteScript.ToString(), connectTimeoutSec: 8);
        try
        {
            using var proc = Process.Start(psi);
            if (proc is null)
                return LocalizationManager.T("LocMsgMacNoSsh");

            var outTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            var stdout = await outTask;
            var stderr = await errTask;

            if (proc.ExitCode != 0)
            {
                var err = string.IsNullOrWhiteSpace(stderr) ? $"exit {proc.ExitCode}" : stderr.Trim();
                return LocalizationManager.T("LocMsgMacConnFail", err);
            }

            return LocalizationManager.T("LocMsgMacConnOk", stdout.Trim()) + "\n" + LocalizationManager.T("LocMacVolHint");
        }
        catch (Exception ex)
        {
            return LocalizationManager.T("LocMsgMacConnErr", ex.Message);
        }
    }

    public static async Task<MacTranscodeOutcome> TranscodeItemAsync(
        QueueItem item,
        AppConfig cfg,
        Action<string>? onRawLine,
        CancellationToken ct,
        Func<QueueItem, (string FinalPath, bool ShouldSkip)>? reserveOutputPath = null)
    {
        var mac = cfg.MacRemote;
        var (ready, reason) = ValidateConfig(mac);
        if (!ready)
        {
            item.State = QueueItemState.Failed;
            item.ErrorMessage = reason;
            item.SpeedInfo = ShortenError(reason);
            return MacTranscodeOutcome.InfraFailed;
        }

        if (!item.IsProbed)
        {
            item.State = QueueItemState.Probing;
            await MediaProbeService.ProbeAsync(item, cfg, ct);
        }

        var (finalWinPath, shouldSkip) = reserveOutputPath is not null
            ? reserveOutputPath(item)
            : PathNamingService.BuildOutputPath(item, cfg);
        item.OutputPath = finalWinPath;
        item.ShouldSkip = shouldSkip;

        if (shouldSkip)
        {
            item.State = QueueItemState.Skipped;
            item.SpeedInfo = LocalizationManager.T("LocMsgTargetExists");
            item.ProgressPercent = 100;
            return MacTranscodeOutcome.Skipped;
        }

        var (srcOk, macSrcPath, srcErr) = MapWindowsToMacPath(item.SourcePath, mac.WindowsSourcePrefix, mac.MacSourcePrefix);
        if (!srcOk)
        {
            item.State = QueueItemState.Failed;
            item.ErrorMessage = srcErr;
            item.SpeedInfo = ShortenError(srcErr);
            return MacTranscodeOutcome.InfraFailed;
        }

        var (outOk, macOutPath, outErr) = MapWindowsToMacPath(finalWinPath, mac.WindowsOutputPrefix, mac.MacOutputPrefix);
        if (!outOk)
        {
            item.State = QueueItemState.Failed;
            item.ErrorMessage = outErr;
            item.SpeedInfo = ShortenError(outErr);
            return MacTranscodeOutcome.InfraFailed;
        }

        var outDirWin = Path.GetDirectoryName(finalWinPath);
        if (!string.IsNullOrWhiteSpace(outDirWin))
        {
            try { Directory.CreateDirectory(outDirWin); } catch { }
        }

        var macOutDir = GetPosixDirectory(macOutPath);
        var ext = cfg.OutputExtension.StartsWith('.') ? cfg.OutputExtension : "." + cfg.OutputExtension;
        var tmpToken = Guid.NewGuid().ToString("N")[..6];
        var macTmpPath = cfg.WriteTempThenRename
            ? PosixCombine(macOutDir, $"{Path.GetFileNameWithoutExtension(macOutPath)}.fluxtmp.{tmpToken}{ext}")
            : macOutPath;

        var remoteCmd = BuildRemoteEncodeCommand(item, cfg, macSrcPath, macTmpPath, macOutPath, macOutDir);
        var sw = Stopwatch.StartNew();
        item.State = QueueItemState.EncodingMac;
        item.ErrorMessage = string.Empty;
        item.SpeedInfo = string.Empty;
        item.ProgressPercent = 0;

        var psi = CreateSshProcessStartInfo(mac, remoteCmd, connectTimeoutSec: 12);
        using var proc = new Process { StartInfo = psi };

        try
        {
            proc.Start();
        }
        catch (Exception ex)
        {
            item.State = QueueItemState.Failed;
            item.ErrorMessage = LocalizationManager.T("LocMsgMacSshStartErr", ex.Message);
            item.SpeedInfo = ShortenError(item.ErrorMessage);
            return MacTranscodeOutcome.InfraFailed;
        }

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        var lastError = string.Empty;
        var sawInfraError = false;
        var errLock = new object();

        void HandleLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return;
            var trimmed = line.Trim();

            if (mac.Tool == "HandBrakeCLI")
            {
                var hm = HandBrakeProgressRegex().Match(trimmed);
                if (hm.Success && double.TryParse(hm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
                {
                    item.ProgressPercent = Math.Clamp(pct, 0, 100);
                    var fps = hm.Groups[2].Success ? $"{hm.Groups[2].Value} fps" : string.Empty;
                    var eta = hm.Groups[3].Success ? $"ETA {hm.Groups[3].Value}" : string.Empty;
                    item.SpeedInfo = string.Join(" · ", new[] { fps, eta }.Where(s => s.Length > 0));
                }
            }
            else
            {
                var tm = FfmpegTimeRegex().Match(trimmed);
                if (tm.Success && item.DurationSeconds > 0)
                {
                    var h = int.Parse(tm.Groups[1].Value, CultureInfo.InvariantCulture);
                    var m = int.Parse(tm.Groups[2].Value, CultureInfo.InvariantCulture);
                    var s = double.Parse(tm.Groups[3].Value, CultureInfo.InvariantCulture);
                    var cur = h * 3600 + m * 60 + s;
                    item.ProgressPercent = Math.Clamp(cur / item.DurationSeconds * 100.0, 0, 100);
                }
                var fm = FfmpegFpsRegex().Match(trimmed);
                var sm = FfmpegSpeedRegex().Match(trimmed);
                var parts = new List<string>();
                if (fm.Success) parts.Add($"{fm.Groups[1].Value} fps");
                if (sm.Success) parts.Add(sm.Groups[1].Value);
                if (parts.Count > 0) item.SpeedInfo = string.Join(" · ", parts);
            }

            if (trimmed.Contains("permission denied", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("connection refused", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("connection timed out", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("no route to host", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("not found on mac", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("could not resolve hostname", StringComparison.OrdinalIgnoreCase))
            {
                lock (errLock)
                {
                    sawInfraError = true;
                    lastError = trimmed.Length > 180 ? trimmed[..180] : trimmed;
                }
            }
            else if (trimmed.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                     trimmed.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                     trimmed.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                lock (errLock)
                    lastError = trimmed.Length > 180 ? trimmed[..180] : trimmed;
            }

            onRawLine?.Invoke($"[Mac] {trimmed}");
        }

        await Task.WhenAll(
            PumpLinesAsync(proc.StandardOutput, HandleLine),
            PumpLinesAsync(proc.StandardError, HandleLine));
        await proc.WaitForExitAsync(CancellationToken.None);
        sw.Stop();

        if (ct.IsCancellationRequested)
        {
            item.State = QueueItemState.Canceled;
            item.SpeedInfo = string.Empty;
            _ = Task.Run(() => TryCleanupRemoteTempAsync(mac, macTmpPath));
            return MacTranscodeOutcome.ItemFailed;
        }

        if (proc.ExitCode == 0)
        {
            item.ProgressPercent = 100;
            item.State = QueueItemState.Completed;
            item.SpeedInfo = LocalizationManager.T("LocMsgMacElapsed", sw.Elapsed.ToString(@"mm\:ss", CultureInfo.InvariantCulture));
            try
            {
                if (File.Exists(finalWinPath))
                {
                    var outBytes = new FileInfo(finalWinPath).Length;
                    item.OutputBytes = outBytes;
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
                }
            }
            catch { }
            return MacTranscodeOutcome.Success;
        }

        item.State = QueueItemState.Failed;
        item.ErrorMessage = string.IsNullOrWhiteSpace(lastError) ? $"Mac SSH exit {proc.ExitCode}" : lastError;
        item.SpeedInfo = ShortenError(item.ErrorMessage);

        var isInfra = sawInfraError || proc.ExitCode is 255 or 127;
        return isInfra ? MacTranscodeOutcome.InfraFailed : MacTranscodeOutcome.ItemFailed;
    }

    public static string BuildRemoteEncodeCommand(
        QueueItem item,
        AppConfig cfg,
        string macSrcPath,
        string macTmpPath,
        string macOutPath,
        string macOutDir)
    {
        var mac = cfg.MacRemote;
        var sb = new StringBuilder();
        sb.Append($"mkdir -p {ShellQuote(macOutDir)} && ");

        if (mac.Tool == "HandBrakeCLI")
        {
            if (string.IsNullOrWhiteSpace(mac.ToolPath))
                sb.Append("BIN=''; for p in /opt/homebrew/bin/HandBrakeCLI /usr/local/bin/HandBrakeCLI \"$(command -v HandBrakeCLI 2>/dev/null)\"; do if [ -n \"$p\" ] && [ -x \"$p\" ]; then BIN=\"$p\"; break; fi; done; if [ -z \"$BIN\" ]; then echo 'ERROR: HandBrakeCLI not found on Mac' >&2; exit 127; fi; ");
            else
                sb.Append($"BIN={ShellQuote(mac.ToolPath)}; ");

            var format = cfg.OutputExtension.Equals(".mkv", StringComparison.OrdinalIgnoreCase) ? "av_mkv" : "av_mp4";
            var cmd = new List<string>
            {
                "\"$BIN\"",
                "-i", ShellQuote(macSrcPath),
                "-o", ShellQuote(macTmpPath),
                "-f", format,
                "-e", mac.VideoEncoder,
                "-q", mac.Quality.ToString(CultureInfo.InvariantCulture),
                "--encoder-preset", mac.Preset
            };

            if (cfg.AvSync == "vfr") cmd.Add("--vfr");
            else if (cfg.AvSync == "forcecfr") cmd.Add("--cfr");

            if (cfg.LimitResolution && cfg.MaxWidth > 0 && cfg.MaxHeight > 0)
            {
                cmd.Add("--maxWidth");
                cmd.Add(cfg.MaxWidth.ToString(CultureInfo.InvariantCulture));
                cmd.Add("--maxHeight");
                cmd.Add(cfg.MaxHeight.ToString(CultureInfo.InvariantCulture));
                cmd.Add("--keep-display-aspect");
            }

            if (cfg.FastStart && format == "av_mp4")
                cmd.Add("--optimize");

            if (item.AudioCount == 0 && item.ProbeSucceeded)
            {
                cmd.Add("--audio");
                cmd.Add("none");
            }
            else if (cfg.CopyAacAudio)
            {
                cmd.Add("--audio-copy-mask");
                cmd.Add("aac");
                cmd.Add("--aencoder");
                cmd.Add("copy:aac");
                cmd.Add("--audio-fallback");
                cmd.Add("ca_aac");
                cmd.Add("--ab");
                cmd.Add(cfg.FallbackAudioBitrateKbps.ToString(CultureInfo.InvariantCulture));
                if (cfg.AudioMixdown == "stereo")
                {
                    cmd.Add("--mixdown");
                    cmd.Add("stereo");
                }
            }
            else
            {
                cmd.Add("--aencoder");
                cmd.Add("ca_aac");
                cmd.Add("--ab");
                cmd.Add(cfg.FallbackAudioBitrateKbps.ToString(CultureInfo.InvariantCulture));
                if (cfg.AudioMixdown == "stereo")
                {
                    cmd.Add("--mixdown");
                    cmd.Add("stereo");
                }
            }

            if (!string.IsNullOrWhiteSpace(mac.ExtraArgs))
                cmd.Add(mac.ExtraArgs);

            sb.Append(WrapWithMacPriority(string.Join(' ', cmd), mac.ProcessPriority));
        }
        else
        {
            if (string.IsNullOrWhiteSpace(mac.ToolPath))
                sb.Append("BIN=''; for p in /opt/homebrew/bin/ffmpeg /usr/local/bin/ffmpeg \"$(command -v ffmpeg 2>/dev/null)\"; do if [ -n \"$p\" ] && [ -x \"$p\" ]; then BIN=\"$p\"; break; fi; done; if [ -z \"$BIN\" ]; then echo 'ERROR: ffmpeg not found on Mac' >&2; exit 127; fi; ");
            else
                sb.Append($"BIN={ShellQuote(mac.ToolPath)}; ");

            var vCodec = mac.VideoEncoder == "vt_h264" ? "h264_videotoolbox" : "hevc_videotoolbox";
            var cmd = new List<string>
            {
                "\"$BIN\"", "-y", "-hide_banner",
                "-i", ShellQuote(macSrcPath),
                "-c:v", vCodec,
                "-q:v", mac.Quality.ToString(CultureInfo.InvariantCulture)
            };

            if (mac.VideoEncoder == "vt_h265_10bit")
            {
                cmd.Add("-profile:v");
                cmd.Add("main10");
                cmd.Add("-tag:v");
                cmd.Add("hvc1");
            }
            else if (mac.VideoEncoder == "vt_h265")
            {
                cmd.Add("-tag:v");
                cmd.Add("hvc1");
            }

            if (cfg.LimitResolution && cfg.MaxWidth > 0 && cfg.MaxHeight > 0)
            {
                var res = TranscodeEngine.CalculateTargetResolution(item.Width, item.Height, item.Rotation, cfg.MaxWidth, cfg.MaxHeight, cfg.AllowUpscaling);
                if (res.HasValue)
                {
                    cmd.Add("-vf");
                    cmd.Add(ShellQuote($"scale={res.Value.Width}:{res.Value.Height}"));
                }
            }

            if (item.AudioCount == 0 && item.ProbeSucceeded)
            {
                cmd.Add("-an");
            }
            else if (cfg.CopyAacAudio && item.AllAudioAac)
            {
                cmd.Add("-c:a");
                cmd.Add("copy");
            }
            else
            {
                cmd.Add("-c:a");
                cmd.Add("aac_at");
                cmd.Add("-b:a");
                cmd.Add($"{cfg.FallbackAudioBitrateKbps}k");
                if (cfg.AudioMixdown == "stereo")
                {
                    cmd.Add("-ac");
                    cmd.Add("2");
                }
            }

            if (cfg.FastStart && cfg.OutputExtension.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                cmd.Add("-movflags");
                cmd.Add("+faststart");
            }

            if (!string.IsNullOrWhiteSpace(mac.ExtraArgs))
                cmd.Add(mac.ExtraArgs);

            cmd.Add(ShellQuote(macTmpPath));
            sb.Append(WrapWithMacPriority(string.Join(' ', cmd), mac.ProcessPriority));
        }

        if (cfg.WriteTempThenRename && macTmpPath != macOutPath)
            sb.Append($" && mv -f {ShellQuote(macTmpPath)} {ShellQuote(macOutPath)}");

        return sb.ToString();
    }

    private static string WrapWithMacPriority(string rawCmd, string priority) => priority switch
    {
        "background" => $"{{ if command -v taskpolicy >/dev/null 2>&1; then taskpolicy -b nice -n 15 {rawCmd}; else nice -n 15 {rawCmd}; fi; }}",
        "low" => $"nice -n 10 {rawCmd}",
        "high" => $"{{ if sudo -n true 2>/dev/null; then sudo -n nice -n -5 {rawCmd}; else {rawCmd}; fi; }}",
        _ => rawCmd
    };

    private static string[] SplitPrefixes(string raw)
        => raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
              .Where(s => s.Length > 0)
              .ToArray();

    private static ProcessStartInfo CreateSshProcessStartInfo(MacRemoteConfig mac, string remoteCmd, int connectTimeoutSec)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "ssh.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("BatchMode=yes");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add($"ConnectTimeout={connectTimeoutSec}");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("StrictHostKeyChecking=accept-new");
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(mac.Port.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(mac.IdentityFile))
        {
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(mac.IdentityFile);
        }
        psi.ArgumentList.Add($"{mac.Username}@{mac.Host}");
        psi.ArgumentList.Add(remoteCmd);
        return psi;
    }

    private static async Task TryCleanupRemoteTempAsync(MacRemoteConfig mac, string macTmpPath)
    {
        try
        {
            var psi = CreateSshProcessStartInfo(mac, $"rm -f {ShellQuote(macTmpPath)}", connectTimeoutSec: 5);
            using var proc = Process.Start(psi);
            if (proc is not null)
                await proc.WaitForExitAsync();
        }
        catch { }
    }

    private static async Task PumpLinesAsync(StreamReader reader, Action<string> onLine)
    {
        var buf = new char[1024];
        var sb = new StringBuilder();
        while (true)
        {
            var n = await reader.ReadAsync(buf, 0, buf.Length);
            if (n <= 0) break;
            for (var i = 0; i < n; i++)
            {
                var ch = buf[i];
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

    private static string ShortenError(string msg)
        => msg.Length <= 68 ? msg : msg[..65] + "...";

    private static string ShellQuote(string value)
        => "'" + value.Replace("'", "'\\''") + "'";

    private static string GetPosixDirectory(string posixPath)
    {
        var idx = posixPath.LastIndexOf('/');
        return idx <= 0 ? "/" : posixPath[..idx];
    }

    private static string PosixCombine(string dir, string name)
        => dir == "/" ? "/" + name : dir.TrimEnd('/') + "/" + name;
}
