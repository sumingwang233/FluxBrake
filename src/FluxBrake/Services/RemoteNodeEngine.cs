using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluxBrake.Models;

namespace FluxBrake.Services;

public static partial class RemoteNodeEngine
{
    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromMinutes(30)
    };

    private static readonly HttpClient ShortHttp = new(new SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(8)
    };

    [GeneratedRegex(@"fps=\s*([\d.]+)", RegexOptions.IgnoreCase)]
    private static partial Regex FfmpegFpsRegex();

    [GeneratedRegex(@"time=(\d{2}):(\d{2}):(\d{2}(?:\.\d+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex FfmpegTimeRegex();

    [GeneratedRegex(@"speed=\s*([\d.]+x)", RegexOptions.IgnoreCase)]
    private static partial Regex FfmpegSpeedRegex();

    public static (bool Ready, string Reason) ValidateNode(RemoteServerNode node)
    {
        node.Normalize();
        if (string.IsNullOrWhiteSpace(node.Host))
            return (false, LocalizationManager.T("LocNodeErrHostMissing"));

        if (node.NodeType == "fluxbrake_api")
        {
            if (node.Port is <= 0 or > 65535)
                return (false, LocalizationManager.T("LocNodeErrPortInvalid"));
            var hasAnyPrefix = !string.IsNullOrWhiteSpace(node.WindowsSourcePrefix) ||
                               !string.IsNullOrWhiteSpace(node.RemoteSourcePrefix) ||
                               !string.IsNullOrWhiteSpace(node.WindowsOutputPrefix) ||
                               !string.IsNullOrWhiteSpace(node.RemoteOutputPrefix);
            if (hasAnyPrefix)
            {
                if (string.IsNullOrWhiteSpace(node.WindowsSourcePrefix) ||
                    string.IsNullOrWhiteSpace(node.RemoteSourcePrefix) ||
                    string.IsNullOrWhiteSpace(node.WindowsOutputPrefix) ||
                    string.IsNullOrWhiteSpace(node.RemoteOutputPrefix))
                    return (false, LocalizationManager.T("LocMsgMacMappingMissing"));
                var (okApiSrc, _, errApiSrc) = ValidatePrefixPair(node.WindowsSourcePrefix, node.RemoteSourcePrefix);
                if (!okApiSrc) return (false, errApiSrc);
                var (okApiOut, _, errApiOut) = ValidatePrefixPair(node.WindowsOutputPrefix, node.RemoteOutputPrefix);
                if (!okApiOut) return (false, errApiOut);
            }
            return (true, string.Empty);
        }

        if (string.IsNullOrWhiteSpace(node.Username))
            return (false, LocalizationManager.T("LocNodeErrUserMissing"));

        if (string.IsNullOrWhiteSpace(node.WindowsSourcePrefix) ||
            string.IsNullOrWhiteSpace(node.RemoteSourcePrefix) ||
            string.IsNullOrWhiteSpace(node.WindowsOutputPrefix) ||
            string.IsNullOrWhiteSpace(node.RemoteOutputPrefix))
        {
            return (false, LocalizationManager.T("LocMsgMacMappingMissing"));
        }

        var (okSrc, _, errSrc) = ValidatePrefixPair(node.WindowsSourcePrefix, node.RemoteSourcePrefix);
        if (!okSrc) return (false, errSrc);
        var (okOut, _, errOut) = ValidatePrefixPair(node.WindowsOutputPrefix, node.RemoteOutputPrefix);
        if (!okOut) return (false, errOut);
        return (true, string.Empty);
    }

    private static (bool Ok, string Unused, string Error) ValidatePrefixPair(string winRaw, string remRaw)
    {
        var w = winRaw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var r = remRaw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (w.Length == 0 || w.Length != r.Length)
            return (false, string.Empty, LocalizationManager.T("LocMacMapCountMismatch"));
        return (true, string.Empty, string.Empty);
    }

    public static bool CanHandleSource(QueueItem item, AppConfig cfg, RemoteServerNode node)
    {
        var (ready, _) = ValidateNode(node);
        if (!ready) return false;

        if (node.NodeType == "fluxbrake_api")
            return true;

        var (srcOk, _, _) = MacRemoteEngine.MapWindowsToMacPath(item.SourcePath, node.WindowsSourcePrefix, node.RemoteSourcePrefix);
        if (!srcOk) return false;

        var outPreview = string.IsNullOrWhiteSpace(item.OutputPath)
            ? PathNamingService.BuildOutputPath(item, cfg).FinalPath
            : item.OutputPath;
        var (outOk, _, _) = MacRemoteEngine.MapWindowsToMacPath(outPreview, node.WindowsOutputPrefix, node.RemoteOutputPrefix);
        return outOk;
    }

    public static List<RemoteServerNode> GetEnabledValidNodes(AppConfig cfg)
    {
        var list = new List<RemoteServerNode>();
        foreach (var node in cfg.RemoteNodes)
        {
            if (node.Enabled && ValidateNode(node).Ready)
                list.Add(node);
        }
        return list;
    }

    public static async Task<string> TestConnectionAsync(RemoteServerNode node, CancellationToken ct = default)
    {
        node.Normalize();
        if (node.NodeType == "mac_ssh")
            return await MacRemoteEngine.TestConnectionAsync(node.ToMacRemoteConfig(), ct);

        if (node.NodeType == "fluxbrake_api")
            return await TestApiWorkerAsync(node, ct);

        return await TestLinuxSshAsync(node, ct);
    }

    private static async Task<string> TestApiWorkerAsync(RemoteServerNode node, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(node.Host))
            return LocalizationManager.T("LocNodeErrHostMissing");

        var configuredBase = BuildApiBaseUrl(node);
        var workerBase = ResolveWorkerApiBaseUrl(node);
        var urlsToProbe = string.Equals(configuredBase, workerBase, StringComparison.OrdinalIgnoreCase)
            ? new[] { configuredBase }
            : new[] { configuredBase, workerBase };

        var lastStatus = 0;
        var lastError = string.Empty;

        foreach (var baseUrl in urlsToProbe)
        {
            var url = $"{baseUrl}/api/v1/worker/info";
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                ApplyBearer(req, node.ApiToken);
                using var resp = await ShortHttp.SendAsync(req, ct);
                lastStatus = (int)resp.StatusCode;
                var body = await resp.Content.ReadAsStringAsync(ct);

                if (resp.IsSuccessStatusCode)
                {
                    var isJsonWorker = body.Contains("\"platform\"", StringComparison.OrdinalIgnoreCase) ||
                                       body.Contains("\"encoder\"", StringComparison.OrdinalIgnoreCase) ||
                                       body.Contains("\"hostName\"", StringComparison.OrdinalIgnoreCase);
                    if (isJsonWorker)
                    {
                        var prefixNote = !string.Equals(baseUrl, configuredBase, StringComparison.OrdinalIgnoreCase)
                            ? $"\n[fnOS] {configuredBase} -> {workerBase}"
                            : string.Empty;
                        try
                        {
                            using var doc = JsonDocument.Parse(body);
                            var root = doc.RootElement;
                            var platform = root.TryGetProperty("platform", out var pEl) ? pEl.GetString() : "unknown";
                            var ver = root.TryGetProperty("version", out var vEl) ? vEl.GetString() : "";
                            var host = root.TryGetProperty("hostName", out var hEl) ? hEl.GetString() : node.Host;
                            var enc = root.TryGetProperty("encoder", out var eEl) ? eEl.GetString() : "";
                            return LocalizationManager.T("LocNodeApiTestOk", host ?? node.Host, platform ?? "api", ver ?? "", enc ?? "") + prefixNote;
                        }
                        catch
                        {
                            return LocalizationManager.T("LocNodeApiTestOk", node.Host, "api", "", body.Length > 120 ? body[..120] : body) + prefixNote;
                        }
                    }
                    lastError = $"HTTP {(int)resp.StatusCode} non-JSON response";
                    continue;
                }

                if (resp.StatusCode == HttpStatusCode.Unauthorized)
                    return LocalizationManager.T("LocNodeApiAuthFail", baseUrl);

                lastError = $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}";
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
        }

        if (configuredBase.EndsWith(":5666", StringComparison.OrdinalIgnoreCase) || node.Port == 5666)
            return LocalizationManager.T("LocNodeFnosPortHint", workerBase, lastStatus) + (string.IsNullOrWhiteSpace(lastError) ? string.Empty : $" ({lastError})");

        return string.IsNullOrWhiteSpace(lastError)
            ? LocalizationManager.T("LocMsgMacConnFail", $"HTTP {lastStatus}")
            : LocalizationManager.T("LocMsgMacConnErr", lastError);
    }

    private static async Task<string> TestLinuxSshAsync(RemoteServerNode node, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(node.Host) || string.IsNullOrWhiteSpace(node.Username))
            return LocalizationManager.T("LocMsgMacConfigMissing");

        var sb = new StringBuilder();
        sb.Append("echo \"CPU=$(nproc 2>/dev/null || echo ?) cores $(uname -m)\"; ");
        sb.Append("echo \"OS=$(. /etc/os-release 2>/dev/null && echo \\\"$PRETTY_NAME\\\" || uname -s)\"; ");
        sb.Append("FF=''; for p in /usr/bin/ffmpeg /usr/local/bin/ffmpeg \"$(command -v ffmpeg 2>/dev/null)\"; do if [ -n \"$p\" ] && [ -x \"$p\" ]; then FF=\"$p\"; break; fi; done; echo \"FF=${FF:-MISSING}\"; ");
        sb.Append("if [ -e /dev/dri/renderD128 ]; then echo 'DRI=VAAPI_OR_QSV_PRESENT'; else echo 'DRI=NONE'; fi; ");
        sb.Append("if command -v nvidia-smi >/dev/null 2>&1; then echo 'NV=PRESENT'; else echo 'NV=NONE'; fi; ");
        foreach (var src in SplitPrefixes(node.RemoteSourcePrefix))
            sb.Append($"if [ -d {ShellQuote(src)} ]; then echo \"SRC_OK={src}\"; else echo \"SRC_MISSING={src}\"; fi; ");
        foreach (var dst in SplitPrefixes(node.RemoteOutputPrefix))
            sb.Append($"if [ -d {ShellQuote(dst)} ]; then echo \"OUT_OK={dst}\"; else echo \"OUT_MISSING={dst}\"; fi; ");

        var psi = CreateSshProcessStartInfo(node, sb.ToString(), connectTimeoutSec: 8);
        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return LocalizationManager.T("LocMsgMacNoSsh");
            var outTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            var stdout = await outTask;
            var stderr = await errTask;
            if (proc.ExitCode != 0)
                return LocalizationManager.T("LocMsgMacConnFail", string.IsNullOrWhiteSpace(stderr) ? $"exit {proc.ExitCode}" : stderr.Trim());
            return LocalizationManager.T("LocMsgMacConnOk", stdout.Trim());
        }
        catch (Exception ex)
        {
            return LocalizationManager.T("LocMsgMacConnErr", ex.Message);
        }
    }

    public static async Task<MacTranscodeOutcome> TranscodeItemAsync(
        QueueItem item,
        AppConfig cfg,
        RemoteServerNode node,
        Action<string>? onRawLine,
        CancellationToken ct,
        Func<QueueItem, (string FinalPath, bool ShouldSkip)>? reserveOutputPath = null,
        ProcessPauseController? pauseCtrl = null)
    {
        node.Normalize();
        if (node.NodeType == "mac_ssh")
        {
            var macCfg = new AppConfig
            {
                MacRemote = node.ToMacRemoteConfig(),
                VideoCodec = cfg.VideoCodec,
                Preset = cfg.Preset,
                Qvbr = cfg.Qvbr,
                OutputDepth = cfg.OutputDepth,
                AvSync = cfg.AvSync,
                LimitResolution = cfg.LimitResolution,
                MaxWidth = cfg.MaxWidth,
                MaxHeight = cfg.MaxHeight,
                AllowUpscaling = cfg.AllowUpscaling,
                FastStart = cfg.FastStart,
                CopyChapters = cfg.CopyChapters,
                CopyAacAudio = cfg.CopyAacAudio,
                FallbackAudioCodec = cfg.FallbackAudioCodec,
                FallbackAudioBitrateKbps = cfg.FallbackAudioBitrateKbps,
                AudioMixdown = cfg.AudioMixdown,
                OutputExtension = cfg.OutputExtension,
                WriteTempThenRename = cfg.WriteTempThenRename,
                DeleteSourceAfterSuccess = cfg.DeleteSourceAfterSuccess,
                EnableErrorLog = cfg.EnableErrorLog,
                ErrorLogDirectory = cfg.ErrorLogDirectory
            };
            var outcome = await MacRemoteEngine.TranscodeItemAsync(item, macCfg, onRawLine, ct, reserveOutputPath, pauseCtrl);
            if (outcome == MacTranscodeOutcome.Success)
                item.AssignedNode = node.Name;
            return outcome;
        }

        if (node.NodeType == "fluxbrake_api")
            return await TranscodeViaApiAsync(item, cfg, node, onRawLine, ct, reserveOutputPath, pauseCtrl);

        return await TranscodeViaLinuxSshAsync(item, cfg, node, onRawLine, ct, reserveOutputPath, pauseCtrl);
    }

    public static string BuildLinuxEncodeCommand(
        QueueItem item,
        AppConfig cfg,
        RemoteServerNode node,
        string remoteSrcPath,
        string remoteTmpPath,
        string remoteOutPath,
        string remoteOutDir,
        string jobToken)
    {
        var token = Regex.Replace(jobToken, @"[^a-zA-Z0-9_-]", "");
        var srcExt = Path.GetExtension(remoteSrcPath);
        if (string.IsNullOrWhiteSpace(srcExt) || srcExt.Length > 10) srcExt = ".mp4";
        var outExt = cfg.OutputExtension.StartsWith('.') ? cfg.OutputExtension : "." + cfg.OutputExtension;

        var sb = new StringBuilder();
        var pidFile = $"/tmp/fluxbrake_pids/{token}.pid";
        sb.Append($"mkdir -p {ShellQuote(remoteOutDir)} /tmp/fluxbrake_pids && ");
        sb.Append($"PID_FILE={ShellQuote(pidFile)}; CACHE_DIR=''; ");
        sb.Append("trap 'rm -f \"$PID_FILE\"; [ -n \"$CACHE_DIR\" ] && rm -rf \"$CACHE_DIR\"' EXIT INT TERM; ");

        if (string.IsNullOrWhiteSpace(node.ToolPath))
            sb.Append("BIN=''; for p in /usr/bin/ffmpeg /usr/local/bin/ffmpeg \"$(command -v ffmpeg 2>/dev/null)\"; do if [ -n \"$p\" ] && [ -x \"$p\" ]; then BIN=\"$p\"; break; fi; done; if [ -z \"$BIN\" ]; then echo 'ERROR: ffmpeg not found on remote server' >&2; exit 127; fi; ");
        else
            sb.Append($"BIN={ShellQuote(node.ToolPath)}; ");

        sb.Append($"SRC_IN={ShellQuote(remoteSrcPath)}; TMP_OUT={ShellQuote(remoteTmpPath)}; ");
        if (node.UseLocalCache)
        {
            var cacheDir = $"/tmp/fluxbrake_cache/{token}";
            sb.Append($"USE_CACHE=0; CACHE_DIR={ShellQuote(cacheDir)}; ENC_IN=\"$SRC_IN\"; ENC_OUT=\"$TMP_OUT\"; ");
            sb.Append("SRC_KB=$(du -sk \"$SRC_IN\" 2>/dev/null | awk '{print $1+0}'); ");
            sb.Append("FREE_KB=$(df -k /tmp 2>/dev/null | awk 'NR==2{print $4+0}'); ");
            sb.Append("NEED_KB=$(( SRC_KB * 2 + 524288 )); ");
            sb.Append("if [ \"$SRC_KB\" -gt 0 ] && [ \"$FREE_KB\" -gt \"$NEED_KB\" ] && mkdir -p \"$CACHE_DIR\"; then ");
            sb.Append("echo '[Cache] Staging input to remote SSD...'; ");
            sb.Append($"if cp -f \"$SRC_IN\" \"$CACHE_DIR/in{srcExt}\"; then ");
            sb.Append($"USE_CACHE=1; ENC_IN=\"$CACHE_DIR/in{srcExt}\"; ENC_OUT=\"$CACHE_DIR/out{outExt}\"; ");
            sb.Append("echo '[Cache] Encoding on local SSD...'; ");
            sb.Append("else rm -rf \"$CACHE_DIR\"; CACHE_DIR=''; fi; ");
            sb.Append("else CACHE_DIR=''; fi; ");
        }
        else
        {
            sb.Append("USE_CACHE=0; ENC_IN=\"$SRC_IN\"; ENC_OUT=\"$TMP_OUT\"; ");
        }

        var crf = (int)Math.Round(cfg.Qvbr);
        var audioFlags = (item.AudioCount == 0 && item.ProbeSucceeded)
            ? "-an"
            : (cfg.CopyAacAudio && item.AllAudioAac ? "-c:a copy" : $"-c:a aac -b:a {cfg.FallbackAudioBitrateKbps}k {(cfg.AudioMixdown == "stereo" ? "-ac 2" : string.Empty)}".Trim());
        var fastStart = (cfg.FastStart && cfg.OutputExtension.Equals(".mp4", StringComparison.OrdinalIgnoreCase)) ? "-movflags +faststart" : string.Empty;
        var extra = node.ExtraArgs;
        var priPrefix = node.ProcessPriority switch
        {
            "background" => "nice -n 15 ",
            "low" => "nice -n 10 ",
            "high" => "nice -n -5 ",
            _ => string.Empty
        };

        var targetRes = (cfg.LimitResolution && cfg.MaxWidth > 0 && cfg.MaxHeight > 0)
            ? TranscodeEngine.CalculateTargetResolution(item.Width, item.Height, item.Rotation, cfg.MaxWidth, cfg.MaxHeight, cfg.AllowUpscaling)
            : null;
        var vaapiScale = targetRes.HasValue
            ? $"-vf 'format=nv12,hwupload,scale_vaapi=w={targetRes.Value.Width}:h={targetRes.Value.Height}'"
            : "-vf 'format=nv12,hwupload'";
        var swScale = targetRes.HasValue
            ? $"-vf 'scale={targetRes.Value.Width}:{targetRes.Value.Height}'"
            : string.Empty;

        if (node.VideoEncoder == "auto")
        {
            var vaapiAutoCmd = $"{priPrefix}\"$BIN\" -y -hide_banner -vaapi_device /dev/dri/renderD128 -fflags +discardcorrupt+genpts -err_detect ignore_err -i \"$ENC_IN\" -max_error_rate 1.0 -c:v hevc_vaapi -qp {crf} {vaapiScale} {audioFlags} {fastStart} {extra} \"$ENC_OUT\"";
            var x265AutoCmd = $"{priPrefix}\"$BIN\" -y -hide_banner -fflags +discardcorrupt+genpts -err_detect ignore_err -i \"$ENC_IN\" -max_error_rate 1.0 -c:v libx265 -crf {crf} -preset {(node.Preset == "speed" ? "veryfast" : "medium")} {swScale} {audioFlags} {fastStart} {extra} \"$ENC_OUT\"";
            var fallbackScale = cfg.LimitResolution && cfg.MaxWidth > 0 && cfg.MaxHeight > 0
                ? $"-vf 'scale=w=min(iw\\,{cfg.MaxWidth}):h=min(ih\\,{cfg.MaxHeight}):force_original_aspect_ratio=decrease:force_divisible_by=2'"
                : string.Empty;
            var fbCmd = $"{priPrefix}\"$BIN\" -y -hide_banner -fflags +discardcorrupt+genpts -err_detect ignore_err -i \"$ENC_IN\" -max_error_rate 1.0 -c:v libx265 -crf {crf} -preset veryfast {fallbackScale} {audioFlags} {fastStart} \"$ENC_OUT\"";
            sb.Append($"if [ -r /dev/dri/renderD128 ]; then {{ {vaapiAutoCmd} & ENC_PID=$!; echo \"$ENC_PID\" > \"$PID_FILE\"; wait \"$ENC_PID\"; }} || {{ RC=$?; [ \"$RC\" -eq 130 ] || [ \"$RC\" -eq 143 ] && exit \"$RC\"; echo '[Linux Fallback] VAAPI unavailable, retrying with libx265...'; rm -f \"$ENC_OUT\"; {{ {fbCmd} & ENC_PID=$!; echo \"$ENC_PID\" > \"$PID_FILE\"; wait \"$ENC_PID\"; }}; }}; else {{ {x265AutoCmd} & ENC_PID=$!; echo \"$ENC_PID\" > \"$PID_FILE\"; wait \"$ENC_PID\"; }}; fi");
        }
        else
        {
            var vcodec = node.VideoEncoder switch
            {
                "vaapi_hevc" => "hevc_vaapi",
                "qsv_hevc" => "hevc_qsv",
                "nvenc_hevc" => "hevc_nvenc",
                "libx264" => "libx264",
                _ => "libx265"
            };
            var scaleFilter = vcodec == "hevc_vaapi" ? vaapiScale : swScale;
            var hwPrefix = vcodec == "hevc_vaapi" ? "-vaapi_device /dev/dri/renderD128 " : string.Empty;
            var qualityFlags = vcodec switch
            {
                "hevc_vaapi" => $"-qp {crf}",
                "hevc_qsv" => $"-global_quality {crf}",
                "hevc_nvenc" => $"-rc vbr -cq {crf} -b:v 0",
                _ => $"-crf {crf} -preset {(node.Preset == "speed" ? "veryfast" : "medium")}"
            };

            var mainCmd = $"{priPrefix}\"$BIN\" -y -hide_banner {hwPrefix}-fflags +discardcorrupt+genpts -err_detect ignore_err -i \"$ENC_IN\" -max_error_rate 1.0 -c:v {vcodec} {qualityFlags} {scaleFilter} {audioFlags} {fastStart} {extra} \"$ENC_OUT\"";
            sb.Append($"{{ {mainCmd} & ENC_PID=$!; echo \"$ENC_PID\" > \"$PID_FILE\"; wait \"$ENC_PID\"; }}");

            if (vcodec != "libx265" && vcodec != "libx264")
            {
                var fallbackScale = cfg.LimitResolution && cfg.MaxWidth > 0 && cfg.MaxHeight > 0
                    ? $"-vf 'scale=w=min(iw\\,{cfg.MaxWidth}):h=min(ih\\,{cfg.MaxHeight}):force_original_aspect_ratio=decrease:force_divisible_by=2'"
                    : string.Empty;
                var fbCmd = $"{priPrefix}\"$BIN\" -y -hide_banner -fflags +discardcorrupt+genpts -err_detect ignore_err -i \"$ENC_IN\" -max_error_rate 1.0 -c:v libx265 -crf {crf} -preset veryfast {fallbackScale} {audioFlags} {fastStart} \"$ENC_OUT\"";
                sb.Append($" || {{ RC=$?; [ \"$RC\" -eq 130 ] || [ \"$RC\" -eq 143 ] && exit \"$RC\"; echo '[Linux Fallback] HW encode unavailable, retrying with libx265...'; rm -f \"$ENC_OUT\"; {{ {fbCmd} & ENC_PID=$!; echo \"$ENC_PID\" > \"$PID_FILE\"; wait \"$ENC_PID\"; }}; }}");
            }
        }

        if (node.UseLocalCache)
            sb.Append(" && if [ \"$USE_CACHE\" = \"1\" ]; then echo '[Cache] Uploading output...'; cp -f \"$ENC_OUT\" \"$TMP_OUT\" || exit $?; fi");
        if (cfg.WriteTempThenRename && remoteTmpPath != remoteOutPath)
            sb.Append($" && mv -f {ShellQuote(remoteTmpPath)} {ShellQuote(remoteOutPath)}");

        return sb.ToString();
    }

    private static async Task<MacTranscodeOutcome> TranscodeViaLinuxSshAsync(
        QueueItem item,
        AppConfig cfg,
        RemoteServerNode node,
        Action<string>? onRawLine,
        CancellationToken ct,
        Func<QueueItem, (string FinalPath, bool ShouldSkip)>? reserveOutputPath,
        ProcessPauseController? pauseCtrl)
    {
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
        item.AssignedNode = node.Name;

        if (shouldSkip)
        {
            item.State = QueueItemState.Skipped;
            item.SpeedInfo = LocalizationManager.T("LocMsgTargetExists");
            item.ProgressPercent = 100;
            return MacTranscodeOutcome.Skipped;
        }

        var (srcOk, remSrc, srcErr) = MacRemoteEngine.MapWindowsToMacPath(item.SourcePath, node.WindowsSourcePrefix, node.RemoteSourcePrefix);
        if (!srcOk)
        {
            item.ErrorMessage = srcErr;
            item.State = QueueItemState.Failed;
            return MacTranscodeOutcome.InfraFailed;
        }
        var (outOk, remOut, outErr) = MacRemoteEngine.MapWindowsToMacPath(finalWinPath, node.WindowsOutputPrefix, node.RemoteOutputPrefix);
        if (!outOk)
        {
            item.ErrorMessage = outErr;
            item.State = QueueItemState.Failed;
            return MacTranscodeOutcome.InfraFailed;
        }

        var outDirWin = Path.GetDirectoryName(finalWinPath);
        if (!string.IsNullOrWhiteSpace(outDirWin))
        {
            try { Directory.CreateDirectory(outDirWin); } catch { }
        }

        var remOutDir = remOut.Contains('/') ? remOut[..remOut.LastIndexOf('/')] : "/";
        var ext = cfg.OutputExtension.StartsWith('.') ? cfg.OutputExtension : "." + cfg.OutputExtension;
        var token = Guid.NewGuid().ToString("N")[..8];
        var remTmp = cfg.WriteTempThenRename
            ? $"{remOutDir.TrimEnd('/')}/{Path.GetFileNameWithoutExtension(remOut)}.fluxtmp.{token}{ext}"
            : remOut;

        var cmd = BuildLinuxEncodeCommand(item, cfg, node, remSrc, remTmp, remOut, remOutDir, token);
        item.State = QueueItemState.EncodingMac;
        item.ErrorMessage = string.Empty;
        item.SpeedInfo = string.Empty;
        item.ProgressPercent = 0;

        var sw = Stopwatch.StartNew();
        using var proc = new Process { StartInfo = CreateSshProcessStartInfo(node, cmd, connectTimeoutSec: 12) };
        try { proc.Start(); }
        catch (Exception ex)
        {
            item.ErrorMessage = ex.Message;
            item.State = QueueItemState.Failed;
            return MacTranscodeOutcome.InfraFailed;
        }

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        pauseCtrl?.RegisterMacJob(token, node.ToMacRemoteConfig(), item);
        var lastErr = string.Empty;
        var errLock = new object();

        void HandleLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            var trimmed = line.Trim();
            var tm = FfmpegTimeRegex().Match(trimmed);
            var hasPct = false;
            var pct = item.ProgressPercent;
            if (tm.Success && item.DurationSeconds > 0)
            {
                var h = int.Parse(tm.Groups[1].Value, CultureInfo.InvariantCulture);
                var m = int.Parse(tm.Groups[2].Value, CultureInfo.InvariantCulture);
                var s = double.Parse(tm.Groups[3].Value, CultureInfo.InvariantCulture);
                pct = (h * 3600 + m * 60 + s) / item.DurationSeconds * 100.0;
                hasPct = true;
            }
            var fm = FfmpegFpsRegex().Match(trimmed);
            var sm = FfmpegSpeedRegex().Match(trimmed);
            var parts = new List<string>();
            if (fm.Success) parts.Add($"{fm.Groups[1].Value} fps");
            if (sm.Success) parts.Add(sm.Groups[1].Value);
            if (hasPct || parts.Count > 0)
                item.UpdateLiveProgress(pct, parts.Count > 0 ? string.Join(" · ", parts) : null);
            if (trimmed.Contains("error", StringComparison.OrdinalIgnoreCase) || trimmed.Contains("failed", StringComparison.OrdinalIgnoreCase))
            {
                lock (errLock)
                    lastErr = trimmed.Length > 180 ? trimmed[..180] : trimmed;
            }
            onRawLine?.Invoke($"[{node.Name}] {trimmed}");
        }

        try
        {
            await Task.WhenAll(PumpLinesAsync(proc.StandardOutput, HandleLine), PumpLinesAsync(proc.StandardError, HandleLine));
            await proc.WaitForExitAsync(CancellationToken.None);
        }
        finally
        {
            pauseCtrl?.UnregisterMacJob(token);
        }
        sw.Stop();

        if (ct.IsCancellationRequested)
        {
            item.State = QueueItemState.Canceled;
            item.SpeedInfo = string.Empty;
            return MacTranscodeOutcome.ItemFailed;
        }

        if (proc.ExitCode == 0)
        {
            FinishCompletedItem(item, cfg, finalWinPath, $"{node.Name} {sw.Elapsed:mm\\:ss}", onRawLine);
            return MacTranscodeOutcome.Success;
        }

        item.ErrorMessage = string.IsNullOrWhiteSpace(lastErr) ? $"SSH exit {proc.ExitCode}" : lastErr;
        item.SpeedInfo = string.Empty;
        item.State = QueueItemState.Failed;
        ErrorLogService.LogFailure(cfg, item, node.Name, item.ErrorMessage);
        return proc.ExitCode is 255 or 127 ? MacTranscodeOutcome.InfraFailed : MacTranscodeOutcome.ItemFailed;
    }

    private static async Task<MacTranscodeOutcome> TranscodeViaApiAsync(
        QueueItem item,
        AppConfig cfg,
        RemoteServerNode node,
        Action<string>? onRawLine,
        CancellationToken ct,
        Func<QueueItem, (string FinalPath, bool ShouldSkip)>? reserveOutputPath,
        ProcessPauseController? pauseCtrl)
    {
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
        item.AssignedNode = node.Name;

        if (shouldSkip)
        {
            item.State = QueueItemState.Skipped;
            item.SpeedInfo = LocalizationManager.T("LocMsgTargetExists");
            item.ProgressPercent = 100;
            return MacTranscodeOutcome.Skipped;
        }

        var outDir = Path.GetDirectoryName(finalWinPath);
        if (!string.IsNullOrWhiteSpace(outDir))
            Directory.CreateDirectory(outDir);

        var baseUrl = ResolveWorkerApiBaseUrl(node);
        var sw = Stopwatch.StartNew();
        item.State = QueueItemState.EncodingMac;
        item.ErrorMessage = string.Empty;
        item.SpeedInfo = LocalizationManager.T("LocNodeStageUpload");
        item.ProgressPercent = 0;

        string jobId;
        var isSharedMode = false;
        var hasPrefix = !string.IsNullOrWhiteSpace(node.WindowsSourcePrefix) &&
                        !string.IsNullOrWhiteSpace(node.RemoteSourcePrefix) &&
                        !string.IsNullOrWhiteSpace(node.WindowsOutputPrefix) &&
                        !string.IsNullOrWhiteSpace(node.RemoteOutputPrefix);

        string mappedSrc = string.Empty;
        string mappedOut = string.Empty;
        if (hasPrefix)
        {
            var (sOk, sPath, _) = MacRemoteEngine.MapWindowsToMacPath(item.SourcePath, node.WindowsSourcePrefix, node.RemoteSourcePrefix);
            var (oOk, oPath, _) = MacRemoteEngine.MapWindowsToMacPath(finalWinPath, node.WindowsOutputPrefix, node.RemoteOutputPrefix);
            if (sOk && oOk)
            {
                isSharedMode = true;
                mappedSrc = sPath;
                mappedOut = oPath;
            }
        }

        try
        {
            var opts = new
            {
                videoCodec = cfg.VideoCodec,
                encoder = node.VideoEncoder,
                quality = (int)Math.Round(cfg.Qvbr),
                preset = node.Preset,
                maxWidth = cfg.LimitResolution ? cfg.MaxWidth : 0,
                maxHeight = cfg.LimitResolution ? cfg.MaxHeight : 0,
                allowUpscale = cfg.AllowUpscaling,
                copyAac = cfg.CopyAacAudio,
                audioBitrateKbps = cfg.FallbackAudioBitrateKbps,
                stereo = cfg.AudioMixdown == "stereo",
                fastStart = cfg.FastStart,
                ext = cfg.OutputExtension,
                fileName = Path.GetFileName(item.SourcePath)
            };

            if (isSharedMode)
            {
                var payload = JsonSerializer.Serialize(new
                {
                    sourcePath = mappedSrc,
                    outputPath = mappedOut,
                    options = opts
                });
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v1/worker/jobs")
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                ApplyBearer(req, node.ApiToken);
                using var resp = await ShortHttp.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                    throw new HttpRequestException($"Worker submit HTTP {(int)resp.StatusCode}");
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                jobId = doc.RootElement.GetProperty("jobId").GetString() ?? throw new InvalidOperationException("Missing jobId");
            }
            else
            {
                onRawLine?.Invoke($"[{node.Name}] Uploading {item.FileName} -> {baseUrl}");
                using var form = new MultipartFormDataContent();
                form.Add(new StringContent(JsonSerializer.Serialize(opts), Encoding.UTF8, "application/json"), "options");
                await using var srcStream = File.OpenRead(item.SourcePath);
                var fileContent = new StreamContent(srcStream);
                fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                form.Add(fileContent, "file", Path.GetFileName(item.SourcePath));
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v1/worker/jobs/upload")
                {
                    Content = form
                };
                ApplyBearer(req, node.ApiToken);
                using var resp = await SharedHttp.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                    throw new HttpRequestException($"Worker upload HTTP {(int)resp.StatusCode}");
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                jobId = doc.RootElement.GetProperty("jobId").GetString() ?? throw new InvalidOperationException("Missing jobId");
            }
        }
        catch (OperationCanceledException)
        {
            item.State = QueueItemState.Canceled;
            return MacTranscodeOutcome.ItemFailed;
        }
        catch (Exception ex)
        {
            item.ErrorMessage = ex.Message;
            item.SpeedInfo = string.Empty;
            item.State = QueueItemState.Failed;
            return MacTranscodeOutcome.InfraFailed;
        }

        async Task ToggleRemotePauseAsync(bool pause)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v1/worker/jobs/{jobId}/{(pause ? "pause" : "resume")}");
                ApplyBearer(req, node.ApiToken);
                using var _ = await ShortHttp.SendAsync(req, CancellationToken.None);
            }
            catch { }
        }

        pauseCtrl?.RegisterApiJob(jobId, ToggleRemotePauseAsync, item);
        try
        {
            while (true)
            {
                if (ct.IsCancellationRequested)
                {
                    try
                    {
                        using var cancelReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v1/worker/jobs/{jobId}/cancel");
                        ApplyBearer(cancelReq, node.ApiToken);
                        using var _ = await ShortHttp.SendAsync(cancelReq, CancellationToken.None);
                    }
                    catch { }
                    item.State = QueueItemState.Canceled;
                    item.SpeedInfo = string.Empty;
                    return MacTranscodeOutcome.ItemFailed;
                }

                await Task.Delay(500, ct).ContinueWith(_ => { });
                if (ct.IsCancellationRequested) continue;

                using var pollReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/worker/jobs/{jobId}");
                ApplyBearer(pollReq, node.ApiToken);
                using var pollResp = await ShortHttp.SendAsync(pollReq, ct);
                if (!pollResp.IsSuccessStatusCode)
                    throw new HttpRequestException($"Worker poll HTTP {(int)pollResp.StatusCode}");

                using var doc = JsonDocument.Parse(await pollResp.Content.ReadAsStringAsync(ct));
                var root = doc.RootElement;
                var state = root.TryGetProperty("state", out var stEl) ? stEl.GetString() : "running";
                var progress = root.TryGetProperty("progress", out var prEl) ? prEl.GetDouble() : 0;
                var speed = root.TryGetProperty("speedInfo", out var spEl) ? (spEl.GetString() ?? string.Empty) : string.Empty;
                var err = root.TryGetProperty("error", out var erEl) ? (erEl.GetString() ?? string.Empty) : string.Empty;

                item.UpdateLiveProgress(progress, string.IsNullOrWhiteSpace(speed) ? null : speed);

                if (string.Equals(state, "completed", StringComparison.OrdinalIgnoreCase))
                {
                    if (!isSharedMode)
                    {
                        item.UpdateLiveProgress(99, LocalizationManager.T("LocMacStageOut"), force: true);
                        var tmpPath = Path.Combine(outDir ?? string.Empty, $"{Path.GetFileNameWithoutExtension(finalWinPath)}.fluxtmp.{jobId}{cfg.OutputExtension}");
                        using var dlReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/worker/jobs/{jobId}/download");
                        ApplyBearer(dlReq, node.ApiToken);
                        using var dlResp = await SharedHttp.SendAsync(dlReq, HttpCompletionOption.ResponseHeadersRead, ct);
                        if (!dlResp.IsSuccessStatusCode)
                            throw new HttpRequestException($"Worker download HTTP {(int)dlResp.StatusCode}");

                        await using (var remoteStream = await dlResp.Content.ReadAsStreamAsync(ct))
                        await using (var localOut = File.Create(tmpPath))
                            await remoteStream.CopyToAsync(localOut, ct);

                        File.Move(tmpPath, finalWinPath, overwrite: true);
                    }

                    sw.Stop();
                    FinishCompletedItem(item, cfg, finalWinPath, $"{node.Name} {sw.Elapsed:mm\\:ss}", onRawLine);
                    return MacTranscodeOutcome.Success;
                }

                if (string.Equals(state, "failed", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(state, "canceled", StringComparison.OrdinalIgnoreCase))
                {
                    item.ErrorMessage = string.IsNullOrWhiteSpace(err) ? $"Worker state {state}" : err;
                    item.SpeedInfo = string.Empty;
                    item.State = state == "canceled" ? QueueItemState.Canceled : QueueItemState.Failed;
                    if (item.State == QueueItemState.Failed)
                        ErrorLogService.LogFailure(cfg, item, node.Name, item.ErrorMessage);
                    return MacTranscodeOutcome.ItemFailed;
                }
            }
        }
        catch (OperationCanceledException)
        {
            item.State = QueueItemState.Canceled;
            item.SpeedInfo = string.Empty;
            return MacTranscodeOutcome.ItemFailed;
        }
        catch (Exception ex)
        {
            item.ErrorMessage = ex.Message;
            item.SpeedInfo = string.Empty;
            item.State = QueueItemState.Failed;
            return MacTranscodeOutcome.InfraFailed;
        }
        finally
        {
            pauseCtrl?.UnregisterApiJob(jobId);
            try
            {
                using var delReq = new HttpRequestMessage(HttpMethod.Delete, $"{baseUrl}/api/v1/worker/jobs/{jobId}");
                ApplyBearer(delReq, node.ApiToken);
                using var _ = await ShortHttp.SendAsync(delReq, CancellationToken.None);
            }
            catch { }
        }
    }

    private static void FinishCompletedItem(QueueItem item, AppConfig cfg, string finalWinPath, string speedLabel, Action<string>? onRawLine)
    {
        item.UpdateLiveProgress(100, speedLabel, force: true);
        item.State = QueueItemState.Completed;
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

        var (_, deleteMsg) = PathNamingService.TryDeleteSourceAfterSuccess(item.SourcePath, finalWinPath, cfg.DeleteSourceAfterSuccess);
        if (!string.IsNullOrWhiteSpace(deleteMsg))
            onRawLine?.Invoke(deleteMsg);
    }

    public static string BuildApiBaseUrl(RemoteServerNode node)
    {
        var raw = (node.Host ?? string.Empty).Trim();
        if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(raw, UriKind.Absolute, out var uri))
            {
                var port = uri.IsDefaultPort ? (node.Port is > 0 and <= 65535 ? node.Port : 19821) : uri.Port;
                return $"{uri.Scheme}://{uri.Host}:{port}";
            }
            return raw.TrimEnd('/');
        }
        var hostOnly = raw.TrimEnd('/');
        var fallbackPort = node.Port is > 0 and <= 65535 ? node.Port : 19821;
        return $"http://{hostOnly}:{fallbackPort}";
    }

    public static string ResolveWorkerApiBaseUrl(RemoteServerNode node)
    {
        var raw = BuildApiBaseUrl(node);
        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Port == 5666)
            return $"{uri.Scheme}://{uri.Host}:19821";
        return raw;
    }

    private static void ApplyBearer(HttpRequestMessage req, string token)
    {
        if (!string.IsNullOrWhiteSpace(token))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.TryAddWithoutValidation("X-FluxBrake-Token", token);
        }
    }

    private static string[] SplitPrefixes(string raw)
        => raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
              .Where(s => s.Length > 0)
              .ToArray();

    private static ProcessStartInfo CreateSshProcessStartInfo(RemoteServerNode node, string remoteCmd, int connectTimeoutSec)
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
        psi.ArgumentList.Add("ServerAliveInterval=30");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("ServerAliveCountMax=6");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("StrictHostKeyChecking=accept-new");
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(node.Port.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(node.IdentityFile))
        {
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(node.IdentityFile);
        }
        psi.ArgumentList.Add($"{node.Username}@{node.Host}");
        psi.ArgumentList.Add(remoteCmd);
        return psi;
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

    private static string ShellQuote(string value)
        => "'" + value.Replace("'", "'\\''") + "'";
}
