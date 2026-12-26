using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluxBrake.Services;

namespace FluxBrake.Models;

public sealed class MacRemoteConfig
{
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 22;
    public string Username { get; set; } = string.Empty;
    public string IdentityFile { get; set; } = string.Empty; // Optional SSH key path; never stores passwords
    public string Tool { get; set; } = "HandBrakeCLI";       // HandBrakeCLI | ffmpeg
    public string ToolPath { get; set; } = string.Empty;     // Empty = auto-detect
    public string WindowsSourcePrefix { get; set; } = string.Empty;
    public string MacSourcePrefix { get; set; } = string.Empty;
    public string WindowsOutputPrefix { get; set; } = string.Empty;
    public string MacOutputPrefix { get; set; } = string.Empty;
    public string VideoEncoder { get; set; } = "vt_h265_10bit"; // vt_h265_10bit | vt_h265 | vt_h264
    public int Quality { get; set; } = 60;                      // 0..100 (higher = better on Apple VideoToolbox)
    public string Preset { get; set; } = "quality";             // quality | speed
    public string ProcessPriority { get; set; } = "normal";     // background | low | normal | high
    public int Concurrency { get; set; } = 1;                   // 1..3
    public bool UseLocalCache { get; set; } = true;             // Stage source/output on Mac local SSD before/after encode
    public bool EnableHardwareDecode { get; set; } = true;      // VideoToolbox HW decode & scale_vt with SW fallback
    public string ExtraArgs { get; set; } = string.Empty;

    public void Normalize()
    {
        Host = (Host ?? string.Empty).Trim();
        Username = (Username ?? string.Empty).Trim();
        IdentityFile = (IdentityFile ?? string.Empty).Trim();
        ToolPath = (ToolPath ?? string.Empty).Trim();
        WindowsSourcePrefix = (WindowsSourcePrefix ?? string.Empty).Trim();
        MacSourcePrefix = (MacSourcePrefix ?? string.Empty).Trim();
        WindowsOutputPrefix = (WindowsOutputPrefix ?? string.Empty).Trim();
        MacOutputPrefix = (MacOutputPrefix ?? string.Empty).Trim();
        ExtraArgs = (ExtraArgs ?? string.Empty).Trim();
        if (Port is <= 0 or > 65535) Port = 22;
        if (Tool is not ("HandBrakeCLI" or "ffmpeg")) Tool = "HandBrakeCLI";
        if (VideoEncoder is not ("vt_h265_10bit" or "vt_h265" or "vt_h264")) VideoEncoder = "vt_h265_10bit";
        Quality = Math.Clamp(Quality, 0, 100);
        if (Preset is not ("quality" or "speed")) Preset = "quality";
        if (ProcessPriority is not ("background" or "low" or "normal" or "high")) ProcessPriority = "normal";
        Concurrency = Math.Clamp(Concurrency, 1, 3);
    }
}

public sealed class AppConfig
{
    public string Theme { get; set; } = "Dark";                  // Dark | Light
    public string CloseBehavior { get; set; } = "ask";           // ask | minimize_to_tray | exit
    public string QueueCompletedAction { get; set; } = "none";   // none | notify | shutdown | sleep | hibernate | lock | quit
    public int BackgroundOpacity { get; set; } = 82;             // 35..100 (Acrylic translucent below 100)
    public string Language { get; set; } = "auto";               // auto | zh-CN | en-US
    public string FontFamily { get; set; } = "auto";             // auto or installed font family name
    public string FontRendering { get; set; } = "display";       // display | ideal
    public bool HasCompletedOnboarding { get; set; } = false;
    public bool RememberQueue { get; set; } = true;              // Persist unfinished items locally across restarts
    public bool EnableErrorLog { get; set; } = true;             // Write failed/error task details to local log file
    public string ErrorLogDirectory { get; set; } = string.Empty; // Empty = <appDir>\logs
    public string ExecutionMode { get; set; } = "local_nvenc";   // local_nvenc | remote_mac | dual_parallel
    public int LocalConcurrency { get; set; } = 1;               // 1..4

    // External engine overrides (empty = auto-discover)
    public string NvencPath { get; set; } = string.Empty;
    public string FfprobePath { get; set; } = string.Empty;

    // Output naming & path rules
    public bool AutoNaming { get; set; } = true;
    public string OutputPathTemplate { get; set; } = GetDefaultOutputTemplate();
    public bool AlwaysUseDefaultPath { get; set; } = true;
    public string FileNameFormat { get; set; } = "{source}";
    public bool TitleCase { get; set; } = true;
    public bool ReplaceUnderscoreWithSpace { get; set; } = true;
    public bool RemovePunctuation { get; set; } = false;
    public string ConflictBehavior { get; set; } = "append_number"; // append_number | skip | overwrite
    public string OutputExtension { get; set; } = ".mp4";           // .mp4 | .mkv

    // Recursive folder scan rules
    public bool RecursiveScan { get; set; } = true;
    public bool SkipOutputRootDuringScan { get; set; } = true;
    public List<string> ExcludedExtensions { get; set; } =
    [
        "png", "jpg", "jpeg", "srt", "ass", "ssa", "sub", "idx",
        "nfo", "txt", "json", "xml", "ini", "webp", "gif", "bmp", "lrc", "torrent"
    ];
    public List<string> IncludedVideoExtensions { get; set; } =
    [
        "mp4", "mkv", "mov", "avi", "wmv", "flv", "ts", "m2ts", "mts",
        "webm", "m4v", "mpg", "mpeg", "rmvb", "rm", "3gp", "vob", "ogv", "asf"
    ];

    // Local NVIDIA NVEncC encoding settings (balanced streaming defaults)
    public string VideoCodec { get; set; } = "hevc"; // hevc | h264
    public string Preset { get; set; } = "P4";       // P1..P7
    public double Qvbr { get; set; } = 26;           // 0..51 (lower = better quality)
    public int OutputDepth { get; set; } = 8;        // 8 | 10
    public string AvSync { get; set; } = "vfr";      // vfr | auto | forcecfr
    public bool LimitResolution { get; set; } = true;
    public int MaxWidth { get; set; } = 1280;
    public int MaxHeight { get; set; } = 720;
    public bool AllowUpscaling { get; set; } = false;
    public bool FastStart { get; set; } = true;
    public bool CopyChapters { get; set; } = true;
    public bool UseHardwareDecode { get; set; } = true;
    public bool FallbackToSwDecode { get; set; } = true;
    public string ExtraVideoArgs { get; set; } = string.Empty;

    // Audio settings
    public bool CopyAacAudio { get; set; } = true;
    public string FallbackAudioCodec { get; set; } = "aac";
    public int FallbackAudioBitrateKbps { get; set; } = 160;
    public string AudioMixdown { get; set; } = "stereo"; // stereo | source

    // Performance & safety
    public string ProcessPriority { get; set; } = "Idle"; // Idle | BelowNormal | Normal | AboveNormal | High
    public bool WriteTempThenRename { get; set; } = true;
    public bool DeleteSourceAfterSuccess { get; set; } = false;

    // Remote macOS Apple Silicon settings
    public MacRemoteConfig MacRemote { get; set; } = new();

    public static bool IsPortableMode =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.mode"));

    public static string DefaultConfigPath => IsPortableMode
        ? Path.Combine(AppContext.BaseDirectory, "config.json")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FluxBrake", "config.json");

    public static string DefaultEngineDir => IsPortableMode
        ? Path.Combine(AppContext.BaseDirectory, "bin")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FluxBrake", "bin");

    public static string ConfigDisplayLabel => IsPortableMode
        ? LocalizationManager.T("LocConfigLabelPortable")
        : LocalizationManager.T("LocConfigLabelInstalled");

    public static string GetDefaultOutputTemplate()
    {
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrWhiteSpace(videos))
            return @"{source_path}\FluxBrake_Output";
        return Path.Combine(videos, "FluxBrake", "{source_folder_name}");
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static AppConfig Load(string? overridePath = null)
    {
        var path = string.IsNullOrWhiteSpace(overridePath) ? DefaultConfigPath : overridePath;
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
                if (cfg is not null)
                {
                    cfg.Normalize();
                    return cfg;
                }
            }
        }
        catch
        {
            // Fall back to clean defaults if config cannot be read
        }

        var fresh = new AppConfig();
        fresh.Normalize();
        if (string.IsNullOrWhiteSpace(overridePath))
        {
            try { fresh.Save(path); } catch { }
        }
        return fresh;
    }

    public void Save(string? overridePath = null)
    {
        Normalize();
        var path = string.IsNullOrWhiteSpace(overridePath) ? DefaultConfigPath : overridePath;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(path, json, new System.Text.UTF8Encoding(false));
    }

    public void Normalize()
    {
        if (Theme is not ("Dark" or "Light"))
            Theme = "Dark";
        if (CloseBehavior is not ("ask" or "minimize_to_tray" or "exit"))
            CloseBehavior = "ask";
        QueueCompletedAction = PostQueueActionService.NormalizeAction(QueueCompletedAction);
        if (Language is not ("auto" or "zh-CN" or "en-US"))
            Language = "auto";
        FontFamily = string.IsNullOrWhiteSpace(FontFamily) ? "auto" : FontFamily.Trim();
        if (FontRendering is not ("display" or "ideal"))
            FontRendering = "display";
        if (ExecutionMode is not ("local_nvenc" or "remote_mac" or "dual_parallel"))
            ExecutionMode = "local_nvenc";
        NvencPath = (NvencPath ?? string.Empty).Trim();
        FfprobePath = (FfprobePath ?? string.Empty).Trim();
        ErrorLogDirectory = (ErrorLogDirectory ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(OutputPathTemplate))
            OutputPathTemplate = GetDefaultOutputTemplate();
        if (string.IsNullOrWhiteSpace(FileNameFormat))
            FileNameFormat = "{source}";
        if (OutputExtension is not (".mp4" or ".mkv"))
            OutputExtension = OutputExtension.StartsWith('.') ? OutputExtension.ToLowerInvariant() : "." + OutputExtension.ToLowerInvariant();
        if (OutputExtension is not (".mp4" or ".mkv"))
            OutputExtension = ".mp4";
        if (ConflictBehavior is not ("append_number" or "skip" or "overwrite"))
            ConflictBehavior = "append_number";
        if (VideoCodec is not ("hevc" or "h264"))
            VideoCodec = "hevc";
        if (Preset is not ("P1" or "P2" or "P3" or "P4" or "P5" or "P6" or "P7"))
            Preset = "P4";
        Qvbr = Math.Clamp(Qvbr, 0, 51);
        if (OutputDepth is not (8 or 10))
            OutputDepth = 8;
        if (AvSync is not ("vfr" or "auto" or "forcecfr"))
            AvSync = "vfr";
        MaxWidth = Math.Max(0, MaxWidth);
        MaxHeight = Math.Max(0, MaxHeight);
        if (FallbackAudioBitrateKbps < 32)
            FallbackAudioBitrateKbps = 160;
        if (AudioMixdown is not ("stereo" or "source"))
            AudioMixdown = "stereo";
        BackgroundOpacity = Math.Clamp(BackgroundOpacity, 35, 100);
        LocalConcurrency = Math.Clamp(LocalConcurrency, 1, 4);
        if (ProcessPriority is not ("Idle" or "BelowNormal" or "Normal" or "AboveNormal" or "High"))
            ProcessPriority = "Idle";

        ExcludedExtensions = (ExcludedExtensions ?? [])
            .Select(e => e.Trim().TrimStart('.').ToLowerInvariant())
            .Where(e => e.Length > 0)
            .Distinct()
            .ToList();

        IncludedVideoExtensions = (IncludedVideoExtensions ?? [])
            .Select(e => e.Trim().TrimStart('.').ToLowerInvariant())
            .Where(e => e.Length > 0)
            .Distinct()
            .ToList();

        MacRemote ??= new MacRemoteConfig();
        MacRemote.Normalize();
    }
}
