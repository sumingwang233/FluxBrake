using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using FluxBrake.Models;

namespace FluxBrake.Services;

public static class EngineDownloaderService
{
    private const string LatestReleaseApi = "https://api.github.com/repos/rigaya/NVEnc/releases/latest";

    public static async Task<(bool Ok, string ExePath, string Message)> DownloadLatestNVEncCAsync(
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        var targetDir = AppConfig.DefaultEngineDir;
        Directory.CreateDirectory(targetDir);
        var archivePath = Path.Combine(targetDir, "nvencc_download.7z");

        try
        {
            progress?.Report((0, LocalizationManager.T("LocMsgDlChecking")));
            using var handler = new HttpClientHandler { UseProxy = true };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("FluxBrake/1.0.2");

            var json = await http.GetStringAsync(LatestReleaseApi, ct);
            using var doc = JsonDocument.Parse(json);
            var tag = doc.RootElement.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() : "latest";

            string? downloadUrl = null;
            long totalExpected = 0;

            if (doc.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    if (name.StartsWith("NVEncC_", StringComparison.OrdinalIgnoreCase) &&
                        name.EndsWith("_x64.7z", StringComparison.OrdinalIgnoreCase))
                    {
                        downloadUrl = asset.TryGetProperty("browser_download_url", out var uEl) ? uEl.GetString() : null;
                        totalExpected = asset.TryGetProperty("size", out var sEl) ? sEl.GetInt64() : 0;
                        break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(downloadUrl))
                return (false, string.Empty, LocalizationManager.T("LocMsgDlNoAsset"));

            progress?.Report((5, LocalizationManager.T("LocMsgDlStart", tag ?? "latest")));
            using var resp = await http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            var contentLen = resp.Content.Headers.ContentLength ?? totalExpected;
            await using (var src = await resp.Content.ReadAsStreamAsync(ct))
            await using (var dst = File.Create(archivePath))
            {
                var buffer = new byte[64 * 1024];
                long downloaded = 0;
                int read;
                while ((read = await src.ReadAsync(buffer, ct)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                    downloaded += read;
                    if (contentLen > 0)
                    {
                        var pct = 5.0 + (double)downloaded / contentLen * 80.0;
                        progress?.Report((pct, LocalizationManager.T("LocMsgDlProgress", tag ?? "latest",
                            PathNamingService.FormatBytes(downloaded), PathNamingService.FormatBytes(contentLen))));
                    }
                }
            }

            progress?.Report((88, LocalizationManager.T("LocMsgDlExtracting")));
            var psi = new ProcessStartInfo
            {
                FileName = "tar.exe",
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-xf");
            psi.ArgumentList.Add(archivePath);
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(targetDir);

            using var proc = Process.Start(psi);
            if (proc is null)
                return (false, string.Empty, LocalizationManager.T("LocMsgDlNoTar"));
            var errText = await proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);

            if (proc.ExitCode != 0)
                return (false, string.Empty, LocalizationManager.T("LocMsgDlExtractFail", errText.Trim()));

            var exe = Directory.EnumerateFiles(targetDir, "NVEncC64.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(exe))
                return (false, string.Empty, LocalizationManager.T("LocMsgDlNoExe"));

            var exeDir = Path.GetDirectoryName(exe)!;
            if (!string.Equals(Path.GetFullPath(exeDir).TrimEnd('\\'), Path.GetFullPath(targetDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                foreach (var entry in Directory.GetFileSystemEntries(exeDir))
                {
                    var dest = Path.Combine(targetDir, Path.GetFileName(entry));
                    if (File.Exists(dest)) File.Delete(dest);
                    if (Directory.Exists(dest)) Directory.Delete(dest, true);
                    if (File.Exists(entry)) File.Move(entry, dest);
                    else if (Directory.Exists(entry)) Directory.Move(entry, dest);
                }
                try { Directory.Delete(exeDir, true); } catch { }
            }

            try { File.Delete(archivePath); } catch { }
            var finalExe = Path.Combine(targetDir, "NVEncC64.exe");
            progress?.Report((100, LocalizationManager.T("LocMsgDlDoneStatus", tag ?? "latest")));
            return (true, finalExe, LocalizationManager.T("LocMsgDlDoneMsg", tag ?? "latest", finalExe));
        }
        catch (OperationCanceledException)
        {
            TryDelete(archivePath);
            return (false, string.Empty, LocalizationManager.T("LocMsgDlCanceled"));
        }
        catch (Exception ex)
        {
            TryDelete(archivePath);
            return (false, string.Empty, LocalizationManager.T("LocMsgDlFailed", ex.Message, targetDir));
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
