using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluxBrake.Services;

namespace FluxBrake.Models;

public sealed class RemoteServerNode
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Remote Node";
    public bool Enabled { get; set; } = true;
    public string NodeType { get; set; } = "mac_ssh";           // mac_ssh | linux_ssh | fluxbrake_api
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 22;
    public string Username { get; set; } = string.Empty;
    public string IdentityFile { get; set; } = string.Empty;    // Optional SSH key path; never stores passwords
    public string ApiToken { get; set; } = string.Empty;        // Optional Bearer token for fluxbrake_api
    public string Tool { get; set; } = "HandBrakeCLI";          // HandBrakeCLI | ffmpeg
    public string ToolPath { get; set; } = string.Empty;        // Empty = auto-detect
    public string VideoEncoder { get; set; } = "vt_h265_10bit"; // Mac: vt_h265_10bit | vt_h265 | vt_h264; Linux/API: auto | vaapi_hevc | qsv_hevc | nvenc_hevc | libx265 | libx264
    public int Quality { get; set; } = 60;                      // 0..100
    public string Preset { get; set; } = "quality";             // quality | speed
    public string ProcessPriority { get; set; } = "normal";     // background | low | normal | high
    public int Concurrency { get; set; } = 1;                   // 1..4
    public bool UseLocalCache { get; set; } = true;
    public bool EnableHardwareDecode { get; set; } = true;
    public string WindowsSourcePrefix { get; set; } = string.Empty;
    public string RemoteSourcePrefix { get; set; } = string.Empty;
    public string WindowsOutputPrefix { get; set; } = string.Empty;
    public string RemoteOutputPrefix { get; set; } = string.Empty;
    public string ExtraArgs { get; set; } = string.Empty;

    public void Normalize()
    {
        if (string.IsNullOrWhiteSpace(Id))
            Id = Guid.NewGuid().ToString("N")[..8];
        Name = string.IsNullOrWhiteSpace(Name) ? "Remote Node" : Name.Trim();
        NodeType = (NodeType ?? "mac_ssh").Trim().ToLowerInvariant();
        if (NodeType is not ("mac_ssh" or "linux_ssh" or "fluxbrake_api"))
            NodeType = "mac_ssh";

        Host = (Host ?? string.Empty).Trim();
        if (NodeType == "fluxbrake_api" &&
            (Host.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || Host.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
            Uri.TryCreate(Host, UriKind.Absolute, out var parsedUri))
        {
            if (!parsedUri.IsDefaultPort && parsedUri.Port is > 0 and <= 65535)
                Port = parsedUri.Port;
            Host = parsedUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
                ? $"https://{parsedUri.Host}"
                : parsedUri.Host;
        }
        Username = (Username ?? string.Empty).Trim();
        IdentityFile = (IdentityFile ?? string.Empty).Trim();
        ApiToken = (ApiToken ?? string.Empty).Trim();
        ToolPath = (ToolPath ?? string.Empty).Trim();
        WindowsSourcePrefix = (WindowsSourcePrefix ?? string.Empty).Trim();
        RemoteSourcePrefix = (RemoteSourcePrefix ?? string.Empty).Trim();
        WindowsOutputPrefix = (WindowsOutputPrefix ?? string.Empty).Trim();
        RemoteOutputPrefix = (RemoteOutputPrefix ?? string.Empty).Trim();
        ExtraArgs = (ExtraArgs ?? string.Empty).Trim();

        if (Port is <= 0 or > 65535)
            Port = NodeType == "fluxbrake_api" ? 19821 : 22;

        if (NodeType == "mac_ssh")
        {
            if (Tool is not ("HandBrakeCLI" or "ffmpeg")) Tool = "HandBrakeCLI";
            if (VideoEncoder is not ("vt_h265_10bit" or "vt_h265" or "vt_h264")) VideoEncoder = "vt_h265_10bit";
        }
        else
        {
            Tool = "ffmpeg";
            if (VideoEncoder is not ("auto" or "vaapi_hevc" or "qsv_hevc" or "nvenc_hevc" or "libx265" or "libx264"))
                VideoEncoder = "auto";
        }

        Quality = Math.Clamp(Quality, 0, 100);
        if (Preset is not ("quality" or "speed")) Preset = "quality";
        if (ProcessPriority is not ("background" or "low" or "normal" or "high")) ProcessPriority = "normal";
        Concurrency = Math.Clamp(Concurrency, 1, 4);
    }

    public MacRemoteConfig ToMacRemoteConfig() => new()
    {
        Host = Host,
        Port = Port,
        Username = Username,
        IdentityFile = IdentityFile,
        Tool = Tool is "HandBrakeCLI" or "ffmpeg" ? Tool : "HandBrakeCLI",
        ToolPath = ToolPath,
        WindowsSourcePrefix = WindowsSourcePrefix,
        MacSourcePrefix = RemoteSourcePrefix,
        WindowsOutputPrefix = WindowsOutputPrefix,
        MacOutputPrefix = RemoteOutputPrefix,
        VideoEncoder = VideoEncoder is "vt_h265_10bit" or "vt_h265" or "vt_h264" ? VideoEncoder : "vt_h265_10bit",
        Quality = Quality,
        Preset = Preset,
        ProcessPriority = ProcessPriority,
        Concurrency = Math.Clamp(Concurrency, 1, 3),
        UseLocalCache = UseLocalCache,
        EnableHardwareDecode = EnableHardwareDecode,
        ExtraArgs = ExtraArgs
    };

    public static RemoteServerNode FromMacRemoteConfig(MacRemoteConfig mac, string name = "Mac")
    {
        var node = new RemoteServerNode
        {
            Id = "mac_legacy",
            Name = name,
            Enabled = true,
            NodeType = "mac_ssh",
            Host = mac.Host,
            Port = mac.Port,
            Username = mac.Username,
            IdentityFile = mac.IdentityFile,
            Tool = mac.Tool,
            ToolPath = mac.ToolPath,
            VideoEncoder = mac.VideoEncoder,
            Quality = mac.Quality,
            Preset = mac.Preset,
            ProcessPriority = mac.ProcessPriority,
            Concurrency = mac.Concurrency,
            UseLocalCache = mac.UseLocalCache,
            EnableHardwareDecode = mac.EnableHardwareDecode,
            WindowsSourcePrefix = mac.WindowsSourcePrefix,
            RemoteSourcePrefix = mac.MacSourcePrefix,
            WindowsOutputPrefix = mac.WindowsOutputPrefix,
            RemoteOutputPrefix = mac.MacOutputPrefix,
            ExtraArgs = mac.ExtraArgs
        };
        node.Normalize();
        return node;
    }

    public static RemoteServerNode CreatePreset(string kind, string? defaultName = null)
    {
        var normKind = (kind ?? "mac_ssh").Trim().ToLowerInvariant();
        if (normKind == "fluxbrake_api")
        {
            var api = new RemoteServerNode
            {
                Name = string.IsNullOrWhiteSpace(defaultName) ? "fnOS / API" : defaultName,
                Enabled = true,
                NodeType = "fluxbrake_api",
                Port = 19821,
                Tool = "ffmpeg",
                VideoEncoder = "auto",
                Quality = 26,
                Preset = "quality",
                ProcessPriority = "normal",
                Concurrency = 1,
                UseLocalCache = true,
                EnableHardwareDecode = true
            };
            api.Normalize();
            return api;
        }
        if (normKind == "linux_ssh")
        {
            var linux = new RemoteServerNode
            {
                Name = string.IsNullOrWhiteSpace(defaultName) ? "Linux / NAS" : defaultName,
                Enabled = true,
                NodeType = "linux_ssh",
                Port = 22,
                Tool = "ffmpeg",
                VideoEncoder = "auto",
                Quality = 26,
                Preset = "quality",
                ProcessPriority = "normal",
                Concurrency = 1,
                UseLocalCache = true,
                EnableHardwareDecode = true
            };
            linux.Normalize();
            return linux;
        }
        var mac = new RemoteServerNode
        {
            Name = string.IsNullOrWhiteSpace(defaultName) ? "Mac" : defaultName,
            Enabled = true,
            NodeType = "mac_ssh",
            Port = 22,
            Tool = "HandBrakeCLI",
            VideoEncoder = "vt_h265_10bit",
            Quality = 60,
            Preset = "quality",
            ProcessPriority = "normal",
            Concurrency = 1,
            UseLocalCache = true,
            EnableHardwareDecode = true
        };
        mac.Normalize();
        return mac;
    }
}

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
    public bool EnableDiskSpaceGuard { get; set; } = true;
    public double MinFreeDiskSpaceGb { get; set; } = 2.0;

    // Built-in LAN monitor & control API (Android APK / Web dashboard)
    public bool EnableMonitorApi { get; set; } = true;
    public int MonitorApiPort { get; set; } = 19820;
    public string MonitorApiToken { get; set; } = string.Empty;

    // Remote macOS Apple Silicon settings (kept for backward compatibility)
    public MacRemoteConfig MacRemote { get; set; } = new();

    // Multi-server custom remote nodes (mac_ssh | linux_ssh | fluxbrake_api)
    public List<RemoteServerNode> RemoteNodes { get; set; } = [];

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

        MinFreeDiskSpaceGb = double.IsNaN(MinFreeDiskSpaceGb) || double.IsInfinity(MinFreeDiskSpaceGb)
            ? 2.0
            : Math.Clamp(MinFreeDiskSpaceGb, 0.1, 500.0);
        if (MonitorApiPort is < 1024 or > 65535)
            MonitorApiPort = 19820;
        MonitorApiToken = (MonitorApiToken ?? string.Empty).Trim();

        RemoteNodes ??= [];
        foreach (var node in RemoteNodes)
            node.Normalize();

        if (RemoteNodes.Count == 0 && !string.IsNullOrWhiteSpace(MacRemote.Host))
        {
            RemoteNodes.Add(RemoteServerNode.FromMacRemoteConfig(MacRemote));
        }
        else if (RemoteNodes.FirstOrDefault(n => n.Enabled && n.NodeType == "mac_ssh") is RemoteServerNode firstMac)
        {
            MacRemote = firstMac.ToMacRemoteConfig();
            MacRemote.Normalize();
        }
    }
}
