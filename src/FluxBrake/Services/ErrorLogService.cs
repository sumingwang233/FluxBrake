using System.IO;
using System.Text;
using FluxBrake.Models;

namespace FluxBrake.Services;

public static class ErrorLogService
{
    private static readonly object FileLock = new();

    public static string DefaultLogDirectory => Path.Combine(AppContext.BaseDirectory, "logs");

    public static string FallbackLogDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FluxBrake", "logs");

    public static string GetConfiguredDirectory(AppConfig cfg)
        => string.IsNullOrWhiteSpace(cfg.ErrorLogDirectory) ? DefaultLogDirectory : cfg.ErrorLogDirectory.Trim();

    public static string? LogFailure(
        AppConfig cfg,
        QueueItem item,
        string nodeLabel,
        string errorMessage,
        IReadOnlyList<string>? tailLines = null)
    {
        if (!cfg.EnableErrorLog)
            return null;

        var preferredDir = GetConfiguredDirectory(cfg);
        var entry = BuildEntry(item, nodeLabel, errorMessage, tailLines);

        lock (FileLock)
        {
            var fileName = $"fluxbrake-errors-{DateTime.Now:yyyy-MM-dd}.log";
            if (TryAppend(preferredDir, fileName, entry, out var writtenPath))
                return writtenPath;

            // If user left default path and app lives under read-only Program Files, fall back cleanly
            if (string.IsNullOrWhiteSpace(cfg.ErrorLogDirectory) &&
                TryAppend(FallbackLogDirectory, fileName, entry, out var fallbackPath))
            {
                return fallbackPath;
            }
        }
        return null;
    }

    private static string BuildEntry(QueueItem item, string nodeLabel, string errorMessage, IReadOnlyList<string>? tailLines)
    {
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"Time:   {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Node:   {nodeLabel}");
        sb.AppendLine($"Source: {item.SourcePath}");
        if (!string.IsNullOrWhiteSpace(item.OutputPath))
            sb.AppendLine($"Output: {item.OutputPath}");
        if (!string.IsNullOrWhiteSpace(item.MediaInfoSummary))
            sb.AppendLine($"Spec:   {item.MediaInfoSummary}");
        sb.AppendLine($"Prog:   {item.ProgressPercent:0.#}%");
        sb.AppendLine($"Error:  {errorMessage}");
        if (tailLines is { Count: > 0 })
        {
            sb.AppendLine("Tail:");
            foreach (var line in tailLines)
                sb.AppendLine($"  {line}");
        }
        return sb.ToString();
    }

    private static bool TryAppend(string dir, string fileName, string content, out string? fullPath)
    {
        fullPath = null;
        try
        {
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, fileName);
            File.AppendAllText(target, content, new UTF8Encoding(false));
            fullPath = target;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string? EnsureAndGetOpenableDirectory(AppConfig cfg)
    {
        var preferred = GetConfiguredDirectory(cfg);
        try
        {
            Directory.CreateDirectory(preferred);
            return preferred;
        }
        catch
        {
            if (string.IsNullOrWhiteSpace(cfg.ErrorLogDirectory))
            {
                try
                {
                    Directory.CreateDirectory(FallbackLogDirectory);
                    return FallbackLogDirectory;
                }
                catch { }
            }
            return Directory.Exists(preferred) ? preferred : null;
        }
    }
}
