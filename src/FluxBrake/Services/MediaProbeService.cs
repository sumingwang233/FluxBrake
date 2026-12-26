using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using FluxBrake.Models;

namespace FluxBrake.Services;

public static class MediaProbeService
{
    public static string? FindFfprobe(AppConfig? cfg = null)
    {
        if (!string.IsNullOrWhiteSpace(cfg?.FfprobePath) && File.Exists(cfg.FfprobePath))
            return cfg.FfprobePath;

        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "bin", "ffprobe.exe"),
            Path.Combine(AppConfig.DefaultEngineDir, "ffprobe.exe")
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
                var p = Path.Combine(dir.Trim(), "ffprobe.exe");
                if (File.Exists(p))
                    return p;
            }
            catch { }
        }
        return null;
    }

    public static string? FindFfmpeg(AppConfig? cfg = null)
    {
        var ffprobe = FindFfprobe(cfg);
        if (!string.IsNullOrWhiteSpace(ffprobe))
        {
            var sibling = Path.Combine(Path.GetDirectoryName(ffprobe) ?? string.Empty, "ffmpeg.exe");
            if (File.Exists(sibling))
                return sibling;
        }

        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "bin", "ffmpeg.exe"),
            Path.Combine(AppConfig.DefaultEngineDir, "ffmpeg.exe")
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
                var p = Path.Combine(dir.Trim(), "ffmpeg.exe");
                if (File.Exists(p))
                    return p;
            }
            catch { }
        }
        return null;
    }

    public static async Task ProbeAsync(QueueItem item, AppConfig? cfg = null, CancellationToken ct = default)
    {
        var ffprobe = FindFfprobe(cfg);
        if (ffprobe is null)
        {
            item.MediaInfoSummary = LocalizationManager.T("LocProbeNoFfprobe");
            item.ProbeSucceeded = false;
            item.IsProbed = true;
            return;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffprobe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            psi.ArgumentList.Add("-v");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-show_entries");
            psi.ArgumentList.Add("format=duration:stream=index,codec_type,codec_name,width,height,channels:stream_disposition=attached_pic:stream_side_data=rotation");
            psi.ArgumentList.Add("-of");
            psi.ArgumentList.Add("json");
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(item.SourcePath);

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                item.MediaInfoSummary = LocalizationManager.T("LocProbeSkipped");
                item.ProbeSucceeded = false;
                item.IsProbed = true;
                return;
            }

            var outTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            var json = await outTask;
            _ = await errTask;

            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(json))
            {
                item.MediaInfoSummary = LocalizationManager.T("LocProbeFailed");
                item.ProbeSucceeded = false;
                item.IsProbed = true;
                return;
            }

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("format", out var fmt) &&
                fmt.TryGetProperty("duration", out var durEl) &&
                double.TryParse(durEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dur))
            {
                item.DurationSeconds = dur;
            }

            var audioCodecs = new List<string>();
            var foundVideo = false;

            if (doc.RootElement.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var stream in streams.EnumerateArray())
                {
                    var type = stream.TryGetProperty("codec_type", out var tEl) ? tEl.GetString() : null;
                    if (type == "video" && !foundVideo)
                    {
                        var isAttachedPic = stream.TryGetProperty("disposition", out var disp) &&
                                            disp.TryGetProperty("attached_pic", out var apEl) &&
                                            apEl.ValueKind == JsonValueKind.Number &&
                                            apEl.GetInt32() == 1;
                        if (isAttachedPic)
                            continue;

                        foundVideo = true;
                        item.VideoCodec = stream.TryGetProperty("codec_name", out var vcEl) ? (vcEl.GetString() ?? string.Empty).ToLowerInvariant() : string.Empty;
                        item.Width = stream.TryGetProperty("width", out var wEl) && wEl.ValueKind == JsonValueKind.Number ? wEl.GetInt32() : 0;
                        item.Height = stream.TryGetProperty("height", out var hEl) && hEl.ValueKind == JsonValueKind.Number ? hEl.GetInt32() : 0;
                        item.Rotation = ExtractRotation(stream);
                    }
                    else if (type == "audio")
                    {
                        var ac = stream.TryGetProperty("codec_name", out var acEl) ? (acEl.GetString() ?? string.Empty).ToLowerInvariant() : string.Empty;
                        if (!string.IsNullOrWhiteSpace(ac))
                            audioCodecs.Add(ac);
                    }
                }
            }

            item.AudioCount = audioCodecs.Count;
            item.AllAudioAac = audioCodecs.Count > 0 && audioCodecs.All(c => c == "aac");

            var parts = new List<string>();
            if (item.Width > 0 && item.Height > 0)
                parts.Add($"{item.Width}x{item.Height}");
            if (!string.IsNullOrWhiteSpace(item.VideoCodec))
                parts.Add(item.VideoCodec.ToUpperInvariant());
            if (audioCodecs.Count == 0)
                parts.Add(LocalizationManager.T("LocProbeNoAudio"));
            else
                parts.Add(string.Join("/", audioCodecs.Distinct().Select(c => c.ToUpperInvariant())));

            item.MediaInfoSummary = parts.Count > 0 ? string.Join(" · ", parts) : LocalizationManager.T("LocProbeUnknown");
            item.ProbeSucceeded = true;
            item.IsProbed = true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            item.MediaInfoSummary = LocalizationManager.T("LocProbeSkipped");
            item.ProbeSucceeded = false;
            item.IsProbed = true;
        }
    }

    private static int ExtractRotation(JsonElement stream)
    {
        if (!stream.TryGetProperty("side_data_list", out var sdList) || sdList.ValueKind != JsonValueKind.Array)
            return 0;

        foreach (var sd in sdList.EnumerateArray())
        {
            if (sd.TryGetProperty("rotation", out var rEl))
            {
                if (rEl.ValueKind == JsonValueKind.Number && rEl.TryGetDouble(out var d))
                    return (int)Math.Round(d);
                if (rEl.ValueKind == JsonValueKind.String &&
                    double.TryParse(rEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ds))
                    return (int)Math.Round(ds);
            }
        }
        return 0;
    }
}
