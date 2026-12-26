using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluxBrake.Models;

namespace FluxBrake.Services;

public static class QueuePersistenceService
{
    private sealed class PersistedQueueItem
    {
        public string SourcePath { get; set; } = string.Empty;
        public string OutputPath { get; set; } = string.Empty;
        public bool IsSelected { get; set; } = true;
        public string ParentFolderName { get; set; } = string.Empty;
        public string DroppedRoot { get; set; } = string.Empty;
        public string RelativeDir { get; set; } = string.Empty;
        public long InputBytes { get; set; }
        public QueueItemState State { get; set; } = QueueItemState.Waiting;
        public string ErrorMessage { get; set; } = string.Empty;
        public bool IsProbed { get; set; }
        public bool ProbeSucceeded { get; set; }
        public string VideoCodec { get; set; } = string.Empty;
        public int Width { get; set; }
        public int Height { get; set; }
        public int Rotation { get; set; }
        public int AudioCount { get; set; }
        public bool AllAudioAac { get; set; }
        public double DurationSeconds { get; set; }
        public string MediaInfoSummary { get; set; } = string.Empty;
    }

    private sealed class PersistedQueueDocument
    {
        public int SchemaVersion { get; set; } = 1;
        public DateTime SavedAtUtc { get; set; } = DateTime.UtcNow;
        public List<PersistedQueueItem> Items { get; set; } = [];
    }

    private static readonly object FileLock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string DefaultQueuePath => AppConfig.IsPortableMode
        ? Path.Combine(AppContext.BaseDirectory, "queue.json")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FluxBrake", "queue.json");

    public static void SaveUnfinished(IEnumerable<QueueItem> items, string? overridePath = null)
    {
        var path = string.IsNullOrWhiteSpace(overridePath) ? DefaultQueuePath : overridePath;
        var unfinished = SnapshotUnfinished(items);
        WriteUnfinishedSnapshot(unfinished, path);
    }

    public static Task SaveUnfinishedAsync(IEnumerable<QueueItem> items, string? overridePath = null)
    {
        var path = string.IsNullOrWhiteSpace(overridePath) ? DefaultQueuePath : overridePath;
        var unfinished = SnapshotUnfinished(items);
        return Task.Run(() => WriteUnfinishedSnapshot(unfinished, path));
    }

    private static List<PersistedQueueItem> SnapshotUnfinished(IEnumerable<QueueItem> items)
        => items
            .Where(q => q.State is not (QueueItemState.Completed or QueueItemState.Skipped))
            .Where(q => !string.IsNullOrWhiteSpace(q.SourcePath))
            .Select(q => new PersistedQueueItem
            {
                SourcePath = q.SourcePath,
                OutputPath = q.OutputPath,
                IsSelected = q.IsSelected,
                ParentFolderName = q.ParentFolderName,
                DroppedRoot = q.DroppedRoot,
                RelativeDir = q.RelativeDir,
                InputBytes = q.InputBytes,
                State = NormalizeStateForSave(q.State),
                ErrorMessage = q.ErrorMessage,
                IsProbed = q.IsProbed,
                ProbeSucceeded = q.ProbeSucceeded,
                VideoCodec = q.VideoCodec,
                Width = q.Width,
                Height = q.Height,
                Rotation = q.Rotation,
                AudioCount = q.AudioCount,
                AllAudioAac = q.AllAudioAac,
                DurationSeconds = q.DurationSeconds,
                MediaInfoSummary = q.MediaInfoSummary
            })
            .ToList();

    private static void WriteUnfinishedSnapshot(List<PersistedQueueItem> unfinished, string path)
    {
        lock (FileLock)
        {
            if (unfinished.Count == 0)
            {
                TryDeleteFile(path);
                return;
            }

            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);

                var doc = new PersistedQueueDocument
                {
                    SchemaVersion = 1,
                    SavedAtUtc = DateTime.UtcNow,
                    Items = unfinished
                };
                var json = JsonSerializer.Serialize(doc, JsonOptions);
                var tmpPath = path + ".tmp";
                File.WriteAllText(tmpPath, json, new UTF8Encoding(false));
                File.Move(tmpPath, path, overwrite: true);
            }
            catch
            {
                // Non-fatal: never crash UI or encoding if disk is read-only
            }
        }
    }

    public static (List<QueueItem> Items, int MissingCount) Load(string? overridePath = null)
    {
        var path = string.IsNullOrWhiteSpace(overridePath) ? DefaultQueuePath : overridePath;
        var result = new List<QueueItem>();
        var missing = 0;

        lock (FileLock)
        {
            if (!File.Exists(path))
                return (result, 0);

            try
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                var doc = JsonSerializer.Deserialize<PersistedQueueDocument>(json, JsonOptions);
                if (doc?.Items is null || doc.Items.Count == 0)
                    return (result, 0);

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in doc.Items)
                {
                    if (string.IsNullOrWhiteSpace(entry.SourcePath) || !seen.Add(entry.SourcePath))
                        continue;

                    if (entry.State is QueueItemState.Completed or QueueItemState.Skipped)
                        continue;

                    if (!File.Exists(entry.SourcePath))
                    {
                        missing++;
                        continue;
                    }

                    var item = new QueueItem
                    {
                        SourcePath = entry.SourcePath,
                        OutputPath = entry.OutputPath ?? string.Empty,
                        IsSelected = entry.IsSelected,
                        ParentFolderName = entry.ParentFolderName ?? string.Empty,
                        DroppedRoot = entry.DroppedRoot ?? string.Empty,
                        RelativeDir = entry.RelativeDir ?? string.Empty,
                        InputBytes = entry.InputBytes,
                        IsProbed = entry.IsProbed,
                        ProbeSucceeded = entry.ProbeSucceeded,
                        VideoCodec = entry.VideoCodec ?? string.Empty,
                        Width = entry.Width,
                        Height = entry.Height,
                        Rotation = entry.Rotation,
                        AudioCount = entry.AudioCount,
                        AllAudioAac = entry.AllAudioAac,
                        DurationSeconds = entry.DurationSeconds,
                        ErrorMessage = entry.ErrorMessage ?? string.Empty,
                        State = NormalizeStateForRestore(entry.State),
                        ProgressPercent = 0,
                        SpeedInfo = string.Empty
                    };

                    if (!string.IsNullOrWhiteSpace(entry.MediaInfoSummary))
                        item.MediaInfoSummary = entry.MediaInfoSummary;
                    item.RefreshLocalizedStatus();
                    result.Add(item);
                }
            }
            catch
            {
                // Corrupt or unreadable queue file is ignored safely
            }
        }

        return (result, missing);
    }

    public static void Clear(string? overridePath = null)
    {
        var path = string.IsNullOrWhiteSpace(overridePath) ? DefaultQueuePath : overridePath;
        lock (FileLock)
            TryDeleteFile(path);
    }

    private static QueueItemState NormalizeStateForSave(QueueItemState state) => state switch
    {
        QueueItemState.Probing or
        QueueItemState.EncodingHw or
        QueueItemState.EncodingSw or
        QueueItemState.EncodingMac or
        QueueItemState.Paused => QueueItemState.Waiting,
        _ => state
    };

    private static QueueItemState NormalizeStateForRestore(QueueItemState state) => state switch
    {
        QueueItemState.Failed => QueueItemState.Failed,
        QueueItemState.Canceled => QueueItemState.Canceled,
        _ => QueueItemState.Waiting
    };

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            var tmpPath = path + ".tmp";
            if (File.Exists(tmpPath))
                File.Delete(tmpPath);
        }
        catch { }
    }
}
