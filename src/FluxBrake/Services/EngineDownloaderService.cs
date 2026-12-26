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
            progress?.Report((0, "正在查询 rigaya/NVEnc 最新版本..."));
            using var handler = new HttpClientHandler { UseProxy = true };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("FluxBrake/1.0");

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
                return (false, string.Empty, "未在官方 Release 中找到 x64 安装包（NVEncC_*_x64.7z）。");

            progress?.Report((5, $"正在下载 NVEncC {tag}..."));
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
                        progress?.Report((pct, $"正在下载 NVEncC {tag}：{PathNamingService.FormatBytes(downloaded)} / {PathNamingService.FormatBytes(contentLen)}"));
                    }
                }
            }

            progress?.Report((88, "正在使用系统内置 tar.exe 解压..."));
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
                return (false, string.Empty, "无法启动系统 tar.exe 解压归档。");
            var errText = await proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);

            if (proc.ExitCode != 0)
                return (false, string.Empty, $"解压失败：{errText.Trim()}");

            var exe = Directory.EnumerateFiles(targetDir, "NVEncC64.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(exe))
                return (false, string.Empty, "解压完成但未找到 NVEncC64.exe。");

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
            progress?.Report((100, $"NVEncC {tag} 已就绪"));
            return (true, finalExe, $"已成功安装 NVEncC {tag} 至 {finalExe}");
        }
        catch (OperationCanceledException)
        {
            TryDelete(archivePath);
            return (false, string.Empty, "下载已取消。");
        }
        catch (Exception ex)
        {
            TryDelete(archivePath);
            return (false, string.Empty, $"下载失败：{ex.Message}（可手动下载 NVEncC 放入 {targetDir} 后点击浏览指定）");
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
