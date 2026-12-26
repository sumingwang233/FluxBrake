using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Microsoft.Win32;
using FluxBrake.Models;
using FluxBrake.Services;

namespace FluxBrake;

public partial class MainWindow : Window
{
    private readonly AppConfig _config;
    private readonly ObservableCollection<QueueItem> _queue = [];
    private readonly ObservableCollection<string> _excludedExts = [];
    private bool _isLoadingUi = true;
    private bool _isEncoding;
    private bool _isSettingsOpen;
    private CancellationTokenSource? _cts;
    private readonly Queue<string> _consoleLines = new();
    private const int MaxConsoleLines = 180;

    public MainWindow(string[] startupPaths, AppConfig? preloadedConfig = null)
    {
        InitializeComponent();

        _config = preloadedConfig ?? AppConfig.Load();
        QueueGrid.ItemsSource = _queue;
        LstExcludedExt.ItemsSource = _excludedExts;
        ConfigPathLabelSettings.Text = AppConfig.ConfigDisplayLabel;

        LoadConfigToUi();
        _isLoadingUi = false;
        UpdateNamingPreview();
        UpdateConfigSummaryPills();
        UpdateQueueStats();
        RefreshEngineStatusText();

        SourceInitialized += (_, _) =>
        {
            ThemeManager.ApplyTitleBarMode(this, !string.Equals(_config.Theme, "Light", StringComparison.OrdinalIgnoreCase));
        };

        Loaded += async (_, _) =>
        {
            await RefreshGpuBadgeAsync();
            var validArgs = startupPaths.Where(p => !p.StartsWith("--", StringComparison.Ordinal)).ToArray();
            if (validArgs.Length > 0)
                await AddInputsAsync(validArgs);
        };
    }

    private async Task RefreshGpuBadgeAsync()
    {
        var banner = await TranscodeEngine.DetectGpuBannerAsync(_config);
        var fullText = $"{banner} · {_config.ProcessPriority}";
        GpuBadgeText.Text = fullText;
        BtnEngineBadge.ToolTip = $"{fullText}\n点击打开引擎与常规设置";
        RefreshEngineStatusText();
    }

    private void RefreshEngineStatusText()
    {
        var nv = TranscodeEngine.FindNVEncC(_config);
        var fp = MediaProbeService.FindFfprobe(_config);
        var nvText = nv is not null ? $"NVEncC：已检测到（{nv}）" : "NVEncC：未检测到（可点击下方按钮下载或浏览指定）";
        var fpText = fp is not null ? $"ffprobe：已检测到（{fp}）" : "ffprobe：未检测到（可选；缺失时跳过预探测，不影响基础转码）";
        TxtEngineStatus.Text = $"{nvText}\n{fpText}";
    }

    private void LoadConfigToUi()
    {
        SyncThemeUiOnly(_config.Theme);

        CmbExecMode.SelectedValue = _config.ExecutionMode;

        CmbCodec.SelectedValue = _config.VideoCodec;
        CmbPreset.SelectedValue = _config.Preset;
        SldQvbr.Value = _config.Qvbr;
        LblQvbr.Text = _config.Qvbr.ToString("0");
        CmbDepth.SelectedValue = _config.OutputDepth.ToString();
        CmbAvSync.SelectedValue = _config.AvSync;
        ChkLimitRes.IsChecked = _config.LimitResolution;
        TxtMaxWidth.Text = _config.MaxWidth.ToString();
        TxtMaxHeight.Text = _config.MaxHeight.ToString();
        ChkAllowUpscale.IsChecked = _config.AllowUpscaling;
        ChkFastStart.IsChecked = _config.FastStart;
        ChkCopyChapters.IsChecked = _config.CopyChapters;
        ChkHwDecode.IsChecked = _config.UseHardwareDecode;
        ChkFallbackSw.IsChecked = _config.FallbackToSwDecode;
        TxtExtraArgs.Text = _config.ExtraVideoArgs;
        ChkCopyAac.IsChecked = _config.CopyAacAudio;
        TxtAudioBitrate.Text = _config.FallbackAudioBitrateKbps.ToString();
        CmbAudioMixdown.SelectedValue = _config.AudioMixdown;

        ChkAutoNaming.IsChecked = _config.AutoNaming;
        TxtOutputTemplate.Text = _config.OutputPathTemplate;
        ChkAlwaysDefaultPath.IsChecked = _config.AlwaysUseDefaultPath;
        TxtFileNameFormat.Text = _config.FileNameFormat;
        CmbConflict.SelectedValue = _config.ConflictBehavior;
        ChkTitleCase.IsChecked = _config.TitleCase;
        ChkReplaceUnderscore.IsChecked = _config.ReplaceUnderscoreWithSpace;
        ChkRemovePunctuation.IsChecked = _config.RemovePunctuation;
        CmbOutputExt.SelectedValue = _config.OutputExtension;

        TxtNvencPath.Text = _config.NvencPath;
        ChkRecursiveScan.IsChecked = _config.RecursiveScan;
        ChkSkipOutputRoot.IsChecked = _config.SkipOutputRootDuringScan;
        _excludedExts.Clear();
        foreach (var ext in _config.ExcludedExtensions)
            _excludedExts.Add(ext);
        TxtIncludedExt.Text = string.Join(", ", _config.IncludedVideoExtensions);
        CmbPriority.SelectedValue = _config.ProcessPriority;
        ChkTempWrite.IsChecked = _config.WriteTempThenRename;

        var mac = _config.MacRemote;
        TxtMacHost.Text = mac.Host;
        TxtMacPort.Text = mac.Port.ToString();
        TxtMacUser.Text = mac.Username;
        TxtMacKey.Text = mac.IdentityFile;
        TxtMacWinSrc.Text = mac.WindowsSourcePrefix;
        TxtMacSrc.Text = mac.MacSourcePrefix;
        TxtMacWinOut.Text = mac.WindowsOutputPrefix;
        TxtMacOut.Text = mac.MacOutputPrefix;
        CmbMacTool.SelectedValue = mac.Tool;
        TxtMacToolPath.Text = mac.ToolPath;
        CmbMacEncoder.SelectedValue = mac.VideoEncoder;
        CmbMacPreset.SelectedValue = mac.Preset;
        SldMacQuality.Value = mac.Quality;
        LblMacQuality.Text = mac.Quality.ToString();
        CmbMacPriority.SelectedValue = mac.ProcessPriority;
        TxtMacExtraArgs.Text = mac.ExtraArgs;
    }

    private void SaveUiToConfig()
    {
        if (_isLoadingUi)
            return;

        if (CmbExecMode.SelectedValue is string mode) _config.ExecutionMode = mode;

        if (CmbCodec.SelectedValue is string codec) _config.VideoCodec = codec;
        if (CmbPreset.SelectedValue is string preset) _config.Preset = preset;
        _config.Qvbr = Math.Round(SldQvbr.Value);
        if (CmbDepth.SelectedValue is string depthStr && int.TryParse(depthStr, out var depth)) _config.OutputDepth = depth;
        if (CmbAvSync.SelectedValue is string avsync) _config.AvSync = avsync;
        _config.LimitResolution = ChkLimitRes.IsChecked == true;
        if (int.TryParse(TxtMaxWidth.Text.Trim(), out var mw)) _config.MaxWidth = mw;
        if (int.TryParse(TxtMaxHeight.Text.Trim(), out var mh)) _config.MaxHeight = mh;
        _config.AllowUpscaling = ChkAllowUpscale.IsChecked == true;
        _config.FastStart = ChkFastStart.IsChecked == true;
        _config.CopyChapters = ChkCopyChapters.IsChecked == true;
        _config.UseHardwareDecode = ChkHwDecode.IsChecked == true;
        _config.FallbackToSwDecode = ChkFallbackSw.IsChecked == true;
        _config.ExtraVideoArgs = TxtExtraArgs.Text.Trim();
        _config.CopyAacAudio = ChkCopyAac.IsChecked == true;
        if (int.TryParse(TxtAudioBitrate.Text.Trim(), out var abr)) _config.FallbackAudioBitrateKbps = abr;
        if (CmbAudioMixdown.SelectedValue is string mix) _config.AudioMixdown = mix;

        _config.AutoNaming = ChkAutoNaming.IsChecked == true;
        _config.OutputPathTemplate = TxtOutputTemplate.Text.Trim();
        _config.AlwaysUseDefaultPath = ChkAlwaysDefaultPath.IsChecked == true;
        _config.FileNameFormat = TxtFileNameFormat.Text.Trim();
        if (CmbConflict.SelectedValue is string conflict) _config.ConflictBehavior = conflict;
        _config.TitleCase = ChkTitleCase.IsChecked == true;
        _config.ReplaceUnderscoreWithSpace = ChkReplaceUnderscore.IsChecked == true;
        _config.RemovePunctuation = ChkRemovePunctuation.IsChecked == true;
        if (CmbOutputExt.SelectedValue is string oext) _config.OutputExtension = oext;

        _config.NvencPath = TxtNvencPath.Text.Trim();
        _config.RecursiveScan = ChkRecursiveScan.IsChecked == true;
        _config.SkipOutputRootDuringScan = ChkSkipOutputRoot.IsChecked == true;
        _config.ExcludedExtensions = _excludedExts.ToList();
        _config.IncludedVideoExtensions = TxtIncludedExt.Text
            .Split([',', '，', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim().TrimStart('.').ToLowerInvariant())
            .Where(s => s.Length > 0)
            .Distinct()
            .ToList();
        if (CmbPriority.SelectedValue is string pri) _config.ProcessPriority = pri;
        _config.WriteTempThenRename = ChkTempWrite.IsChecked == true;

        var mac = _config.MacRemote;
        mac.Host = TxtMacHost.Text.Trim();
        if (int.TryParse(TxtMacPort.Text.Trim(), out var port)) mac.Port = port;
        mac.Username = TxtMacUser.Text.Trim();
        mac.IdentityFile = TxtMacKey.Text.Trim();
        mac.WindowsSourcePrefix = TxtMacWinSrc.Text.Trim();
        mac.MacSourcePrefix = TxtMacSrc.Text.Trim();
        mac.WindowsOutputPrefix = TxtMacWinOut.Text.Trim();
        mac.MacOutputPrefix = TxtMacOut.Text.Trim();
        if (CmbMacTool.SelectedValue is string mTool) mac.Tool = mTool;
        mac.ToolPath = TxtMacToolPath.Text.Trim();
        if (CmbMacEncoder.SelectedValue is string mEnc) mac.VideoEncoder = mEnc;
        if (CmbMacPreset.SelectedValue is string mPre) mac.Preset = mPre;
        mac.Quality = (int)Math.Round(SldMacQuality.Value);
        if (CmbMacPriority.SelectedValue is string mPri) mac.ProcessPriority = mPri;
        mac.ExtraArgs = TxtMacExtraArgs.Text.Trim();

        try { _config.Save(); } catch { }
        UpdateNamingPreview();
        UpdateConfigSummaryPills();
        RefreshWaitingOutputPaths();
        RefreshEngineStatusText();

        if (GpuBadgeText.Text.Contains('·'))
        {
            var idx = GpuBadgeText.Text.LastIndexOf('·');
            var updated = GpuBadgeText.Text[..idx].Trim() + $" · {_config.ProcessPriority}";
            GpuBadgeText.Text = updated;
            BtnEngineBadge.ToolTip = $"{updated}\n点击打开引擎与常规设置";
        }
    }

    private void SetSettingsOpen(bool open, string? sectionKey = null)
    {
        _isSettingsOpen = open;
        QueueWorkspaceView.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        SettingsWorkspaceView.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        BtnToggleSettings.Content = open ? "← 返回队列" : "⚙ 设置";

        if (open && !string.IsNullOrWhiteSpace(sectionKey))
        {
            switch (sectionKey)
            {
                case "general": NavGeneral.IsChecked = true; break;
                case "video": NavVideo.IsChecked = true; break;
                case "output": NavOutput.IsChecked = true; break;
                case "scan": NavScan.IsChecked = true; break;
                case "mac": NavMac.IsChecked = true; break;
            }
            ShowSettingsSection(sectionKey);
        }
    }

    private void ShowSettingsSection(string key)
    {
        if (SettingsPanelGeneral is null || SettingsPanelVideo is null ||
            SettingsPanelOutput is null || SettingsPanelScan is null || SettingsPanelMac is null)
            return;

        SettingsPanelGeneral.Visibility = key == "general" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelVideo.Visibility = key == "video" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelOutput.Visibility = key == "output" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelScan.Visibility = key == "scan" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelMac.Visibility = key == "mac" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SettingsNav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string key)
            ShowSettingsSection(key);
    }

    private void BtnToggleSettings_Click(object sender, RoutedEventArgs e)
        => SetSettingsOpen(!_isSettingsOpen);

    private void BtnBackToQueue_Click(object sender, RoutedEventArgs e)
        => SetSettingsOpen(false);

    private void BtnEngineBadge_Click(object sender, RoutedEventArgs e)
        => SetSettingsOpen(true, "general");

    private void BtnSummaryPreset_Click(object sender, RoutedEventArgs e)
        => SetSettingsOpen(true, "video");

    private void BtnSummaryOutput_Click(object sender, RoutedEventArgs e)
        => SetSettingsOpen(true, "output");

    private void BtnQueueMenu_Click(object sender, RoutedEventArgs e)
    {
        if (BtnQueueMenu.ContextMenu is not null)
        {
            BtnQueueMenu.ContextMenu.PlacementTarget = BtnQueueMenu;
            BtnQueueMenu.ContextMenu.Placement = PlacementMode.Bottom;
            BtnQueueMenu.ContextMenu.IsOpen = true;
        }
    }

    private void SetEncodingUiState(bool encoding)
    {
        _isEncoding = encoding;
        if (encoding)
        {
            BtnStart.Visibility = Visibility.Collapsed;
            BtnStart.IsEnabled = false;
            BtnPauseAfter.IsChecked = false;
            BtnPauseAfter.Visibility = Visibility.Visible;
            BtnStop.IsEnabled = true;
            BtnStop.Visibility = Visibility.Visible;
        }
        else
        {
            BtnPauseAfter.Visibility = Visibility.Collapsed;
            BtnPauseAfter.IsChecked = false;
            BtnStop.IsEnabled = false;
            BtnStop.Visibility = Visibility.Collapsed;
            BtnStart.IsEnabled = true;
            BtnStart.Visibility = Visibility.Visible;
        }
    }

    private void UpdateConfigSummaryPills()
    {
        var codecText = string.Equals(_config.VideoCodec, "h264", StringComparison.OrdinalIgnoreCase) ? "H.264" : "H.265";
        var resText = _config.LimitResolution ? $"≤{_config.MaxHeight}p" : "原分辨率";
        var depthText = _config.OutputDepth == 10 ? " · 10-bit" : string.Empty;
        BtnSummaryPreset.Content = $"{codecText} · QVBR {_config.Qvbr:0} · {resText}{depthText}";

        var rawOut = string.IsNullOrWhiteSpace(_config.OutputPathTemplate) ? "同源目录" : _config.OutputPathTemplate;
        var compactOut = rawOut;
        var userVideos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (!string.IsNullOrWhiteSpace(userVideos) && compactOut.StartsWith(userVideos, StringComparison.OrdinalIgnoreCase))
            compactOut = "Videos" + compactOut[userVideos.Length..];
        SummaryOutputText.Text = $"输出：{compactOut}";
        BtnSummaryOutput.ToolTip = $"输出模板：{rawOut}\n点击修改输出路径与命名规则";
    }

    private void ConfigControl_Changed(object sender, RoutedEventArgs e) => SaveUiToConfig();

    private void SldQvbr_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LblQvbr is not null)
            LblQvbr.Text = Math.Round(e.NewValue).ToString("0");
        SaveUiToConfig();
    }

    private void SldMacQuality_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LblMacQuality is not null)
            LblMacQuality.Text = Math.Round(e.NewValue).ToString("0");
        SaveUiToConfig();
    }

    private void SyncThemeUiOnly(string themeName)
    {
        var isLight = string.Equals(themeName, "Light", StringComparison.OrdinalIgnoreCase);
        RbThemeLight.IsChecked = isLight;
        RbThemeDark.IsChecked = !isLight;
        IconSun.Visibility = isLight ? Visibility.Collapsed : Visibility.Visible;
        IconMoon.Visibility = isLight ? Visibility.Visible : Visibility.Collapsed;
        BtnThemeToggle.ToolTip = isLight ? "切换为深色模式" : "切换为浅色模式";
    }

    private void ApplyThemeAndSyncUi(string themeName, bool save)
    {
        var isLight = string.Equals(themeName, "Light", StringComparison.OrdinalIgnoreCase);
        _config.Theme = isLight ? "Light" : "Dark";
        ThemeManager.ApplyTheme(_config.Theme, this);

        var prevLoading = _isLoadingUi;
        _isLoadingUi = true;
        SyncThemeUiOnly(_config.Theme);
        _isLoadingUi = prevLoading;

        if (save)
        {
            try { _config.Save(); } catch { }
            StatusBarText.Text = isLight ? "已切换为浅色模式" : "已切换为深色模式";
        }
    }

    private void BtnThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        var next = string.Equals(_config.Theme, "Light", StringComparison.OrdinalIgnoreCase) ? "Dark" : "Light";
        ApplyThemeAndSyncUi(next, save: true);
    }

    private void RbTheme_Checked(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi)
            return;
        if (sender is RadioButton rb && rb.Tag is string themeName)
            ApplyThemeAndSyncUi(themeName, save: true);
    }

    private void BtnOpenConfigDir_Click(object sender, RoutedEventArgs e)
    {
        var dir = Path.GetDirectoryName(AppConfig.DefaultConfigPath);
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        else
            StatusBarText.Text = "配置目录尚未生成";
    }

    private void UpdateNamingPreview()
    {
        var sample = new QueueItem
        {
            SourcePath = @"D:\Sample_Movies\sub_folder\my_demo_clip_01.mkv",
            DroppedRoot = @"D:\Sample_Movies",
            ParentFolderName = "sub_folder",
            RelativeDir = @"Sample_Movies\sub_folder",
            Width = 1920,
            Height = 1080
        };
        var (path, _) = PathNamingService.BuildOutputPath(sample, _config);
        TxtNamingPreview.Text = $"源：D:\\Sample_Movies\\sub_folder\\my_demo_clip_01.mkv\n出：{path}";
    }

    private void RefreshWaitingOutputPaths()
    {
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _queue)
        {
            if (item.Status is "等待中" or "探测中")
            {
                var (outPath, skip) = PathNamingService.BuildOutputPath(item, _config, reserved);
                item.OutputPath = outPath;
                item.ShouldSkip = skip;
            }
        }
    }

    private void UpdateQueueStats()
    {
        var total = _queue.Count;
        EmptyQueueOverlay.Visibility = total == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (total == 0)
        {
            QueueStatsText.Text = "共 0 项";
            return;
        }

        var selected = _queue.Count(i => i.IsSelected);
        var done = _queue.Count(i => i.Status == "已完成");
        var skipped = _queue.Count(i => i.Status == "已跳过");
        var failed = _queue.Count(i => i.Status == "失败");
        var parts = new List<string> { $"共 {total} 项", $"已选 {selected}" };
        if (done > 0) parts.Add($"完成 {done}");
        if (skipped > 0) parts.Add($"跳过 {skipped}");
        if (failed > 0) parts.Add($"失败 {failed}");
        QueueStatsText.Text = string.Join(" · ", parts);
    }

    private async Task AddInputsAsync(IEnumerable<string> paths)
    {
        StatusBarText.Text = "正在递归扫描目录...";
        var existing = new HashSet<string>(_queue.Select(q => q.SourcePath), StringComparer.OrdinalIgnoreCase);

        int skippedInOut = 0;
        var scanned = await Task.Run(() => PathNamingService.ScanInputs(paths, _config, out skippedInOut));
        var added = new List<QueueItem>();

        foreach (var item in scanned)
        {
            if (existing.Add(item.SourcePath))
            {
                _queue.Add(item);
                added.Add(item);
            }
        }

        RefreshWaitingOutputPaths();
        UpdateQueueStats();

        var skipTip = skippedInOut > 0 ? $"（已自动跳过输出目录内 {skippedInOut} 个文件）" : string.Empty;
        StatusBarText.Text = added.Count > 0
            ? $"新增 {added.Count} 个视频{skipTip}，正在探测规格..."
            : $"未发现新的匹配视频{skipTip}";

        if (added.Count == 0)
            return;

        await Task.Run(async () =>
        {
            foreach (var item in added)
            {
                await MediaProbeService.ProbeAsync(item, _config);
                Dispatcher.Invoke(() =>
                {
                    if (item.Status == "等待中")
                    {
                        var (outPath, skip) = PathNamingService.BuildOutputPath(item, _config);
                        item.OutputPath = outPath;
                        item.ShouldSkip = skip;
                    }
                });
            }
        });

        RefreshWaitingOutputPaths();
        UpdateQueueStats();
        StatusBarText.Text = $"就绪：共 {_queue.Count} 个任务{skipTip}";
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            SetSettingsOpen(false);
            await AddInputsAsync(files);
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择要递归扫描的视频文件夹", Multiselect = true };
        if (dlg.ShowDialog(this) == true && dlg.FolderNames.Length > 0)
        {
            SetSettingsOpen(false);
            await AddInputsAsync(dlg.FolderNames);
        }
    }

    private async void BtnOpenFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择视频文件",
            Multiselect = true,
            Filter = "视频文件|*.mp4;*.mkv;*.mov;*.avi;*.wmv;*.flv;*.ts;*.m2ts;*.webm;*.m4v;*.mpg;*.mpeg;*.rmvb|所有文件|*.*"
        };
        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
        {
            SetSettingsOpen(false);
            await AddInputsAsync(dlg.FileNames);
        }
    }

    private async void BtnStart_Click(object sender, RoutedEventArgs e)
    {
        if (_isEncoding) return;

        SaveUiToConfig();
        SetSettingsOpen(false);
        var targets = _queue.Where(q => q.IsSelected && q.Status is "等待中" or "失败" or "已取消").ToList();
        if (targets.Count == 0)
        {
            StatusBarText.Text = "队列中没有待处理的选中视频";
            return;
        }

        _cts = new CancellationTokenSource();
        SetEncodingUiState(true);
        OverallProgressBar.Value = 0;
        OverallProgressText.Text = $"0 / {targets.Count}";

        var ok = 0;
        var skipped = 0;
        var failed = 0;
        var finished = 0;
        var total = targets.Count;
        var mode = _config.ExecutionMode;
        var ct = _cts.Token;

        try
        {
            if (mode == "dual_parallel")
            {
                var workQueue = new ConcurrentQueue<QueueItem>(targets);
                OverallStatusText.Text = $"双机并行中：本机 NVIDIA + 远程 Mac（共 {total} 项）";
                StatusBarText.Text = "双机并行编码中...";

                async Task RunWorkerAsync(bool isMac)
                {
                    while (!ct.IsCancellationRequested && workQueue.TryDequeue(out var item))
                    {
                        var success = isMac
                            ? await MacRemoteEngine.TranscodeItemAsync(item, _config, AppendConsoleLine, ct)
                            : await TranscodeEngine.TranscodeItemAsync(item, _config, AppendConsoleLine, ct);

                        if (item.Status == "已跳过") Interlocked.Increment(ref skipped);
                        else if (success) Interlocked.Increment(ref ok);
                        else if (!ct.IsCancellationRequested) Interlocked.Increment(ref failed);

                        var doneNow = Interlocked.Increment(ref finished);
                        Dispatcher.Invoke(() =>
                        {
                            OverallProgressBar.Value = (double)doneNow / total * 100.0;
                            OverallProgressText.Text = $"{doneNow} / {total}";
                            UpdateQueueStats();
                        });

                        if (BtnPauseAfter.IsChecked == true)
                            break;
                    }
                }

                await Task.WhenAll(RunWorkerAsync(false), RunWorkerAsync(true));
                OverallStatusText.Text = ct.IsCancellationRequested
                    ? $"已停止：完成 {ok}，跳过 {skipped}，失败 {failed}"
                    : (BtnPauseAfter.IsChecked == true
                        ? $"已按要求暂停：完成 {ok}，跳过 {skipped}，失败 {failed}"
                        : $"全部完成：成功 {ok}，跳过 {skipped}，失败 {failed}");
            }
            else
            {
                var useMac = mode == "remote_mac";
                for (var i = 0; i < total; i++)
                {
                    if (ct.IsCancellationRequested) break;
                    var item = targets[i];
                    var nodeLabel = useMac ? "远程 Mac" : $"本机 {_config.ProcessPriority}";
                    OverallStatusText.Text = $"[{nodeLabel}] 处理中 [{i + 1}/{total}]：{item.FileName}";
                    StatusBarText.Text = $"运行中（{nodeLabel}）";

                    var success = useMac
                        ? await MacRemoteEngine.TranscodeItemAsync(item, _config, AppendConsoleLine, ct)
                        : await TranscodeEngine.TranscodeItemAsync(item, _config, AppendConsoleLine, ct);

                    if (item.Status == "已跳过") skipped++;
                    else if (success) ok++;
                    else if (!ct.IsCancellationRequested) failed++;

                    OverallProgressBar.Value = (double)(i + 1) / total * 100.0;
                    OverallProgressText.Text = $"{i + 1} / {total}";
                    UpdateQueueStats();

                    if (BtnPauseAfter.IsChecked == true && i + 1 < total)
                    {
                        OverallStatusText.Text = $"已按要求暂停：已完成 {ok}，跳过 {skipped}，失败 {failed}";
                        break;
                    }
                }

                if (ct.IsCancellationRequested)
                    OverallStatusText.Text = $"已停止：完成 {ok}，跳过 {skipped}，失败 {failed}";
                else if (BtnPauseAfter.IsChecked != true)
                    OverallStatusText.Text = $"全部完成：成功 {ok}，跳过 {skipped}，失败 {failed}";
            }
        }
        finally
        {
            SetEncodingUiState(false);
            _cts?.Dispose();
            _cts = null;
            StatusBarText.Text = "就绪";
            UpdateQueueStats();
        }
    }

    private void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        if (!_isEncoding || _cts is null) return;
        BtnStop.IsEnabled = false;
        StatusBarText.Text = "正在终止当前编码进程并清理临时文件...";
        _cts.Cancel();
    }

    private void BtnClearDone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _queue.Where(q => q.Status is "已完成" or "已跳过").ToList())
            _queue.Remove(item);
        UpdateQueueStats();
    }

    private void BtnClearAll_Click(object sender, RoutedEventArgs e)
    {
        if (_isEncoding)
        {
            MessageBox.Show(this, "请先停止当前编码任务再清空队列。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _queue.Clear();
        OverallProgressBar.Value = 0;
        OverallProgressText.Text = "0 / 0";
        OverallStatusText.Text = "就绪：拖入视频或文件夹即可开始";
        UpdateQueueStats();
    }

    private void MenuRemoveSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = QueueGrid.SelectedItems.Cast<QueueItem>()
            .Where(q => q.Status is not ("硬解硬编中" or "软解硬编中" or "Mac 编码中"))
            .ToList();
        foreach (var item in selected)
            _queue.Remove(item);
        UpdateQueueStats();
    }

    private void MenuRetryFailed_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _queue.Where(q => q.Status is "失败" or "已取消"))
        {
            item.Status = "等待中";
            item.ProgressPercent = 0;
            item.ErrorMessage = string.Empty;
        }
        RefreshWaitingOutputPaths();
        UpdateQueueStats();
    }

    private void MenuOpenOutputDir_Click(object sender, RoutedEventArgs e)
    {
        if (QueueGrid.SelectedItem is QueueItem item && !string.IsNullOrWhiteSpace(item.OutputPath))
        {
            var dir = Path.GetDirectoryName(item.OutputPath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
                return;
            }
        }
        var root = PathNamingService.GetOutputRootBase(_config);
        if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
            Process.Start(new ProcessStartInfo { FileName = root, UseShellExecute = true });
    }

    private void AppendConsoleLine(string line)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _consoleLines.Enqueue(line);
            while (_consoleLines.Count > MaxConsoleLines)
                _consoleLines.Dequeue();
            ConsoleOutputBox.Text = string.Join(Environment.NewLine, _consoleLines);
            ConsoleOutputBox.ScrollToEnd();
        });
    }

    private void PresetBalanced720p_Click(object sender, RoutedEventArgs e)
    {
        ApplyVideoPreset("hevc", "P4", 26, 8, true, 1280, 720, false, true, true, 160, "stereo");
        StatusBarText.Text = "已应用：均衡 720p (推荐)";
    }

    private void Preset1080p_Click(object sender, RoutedEventArgs e)
    {
        ApplyVideoPreset("hevc", "P5", 24, 10, true, 1920, 1080, false, true, true, 192, "stereo");
        StatusBarText.Text = "已应用：1080p 高清 (10-bit QVBR 24)";
    }

    private void PresetSmall_Click(object sender, RoutedEventArgs e)
    {
        ApplyVideoPreset("hevc", "P3", 29, 8, true, 1280, 720, false, true, true, 128, "stereo");
        StatusBarText.Text = "已应用：极速小体积 720p (QVBR 29)";
    }

    private void ApplyVideoPreset(string codec, string preset, double qvbr, int depth, bool limitRes, int maxW, int maxH, bool upscale, bool fastStart, bool copyAac, int audioBitrate, string mixdown)
    {
        _isLoadingUi = true;
        CmbCodec.SelectedValue = codec;
        CmbPreset.SelectedValue = preset;
        SldQvbr.Value = qvbr;
        LblQvbr.Text = qvbr.ToString("0");
        CmbDepth.SelectedValue = depth.ToString();
        ChkLimitRes.IsChecked = limitRes;
        TxtMaxWidth.Text = maxW.ToString();
        TxtMaxHeight.Text = maxH.ToString();
        ChkAllowUpscale.IsChecked = upscale;
        ChkFastStart.IsChecked = fastStart;
        ChkCopyAac.IsChecked = copyAac;
        TxtAudioBitrate.Text = audioBitrate.ToString();
        CmbAudioMixdown.SelectedValue = mixdown;
        _isLoadingUi = false;
        SaveUiToConfig();
    }

    private void BtnBrowseOutputRoot_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择输出根文件夹" };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            TxtOutputTemplate.Text = Path.Combine(dlg.FolderName, "{source_folder_name}");
    }

    private void InsertPathToken_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Content is string token)
        {
            var cur = TxtOutputTemplate.Text;
            if (cur.Length > 0 && !cur.EndsWith('\\') && !cur.EndsWith('/'))
                cur += @"\";
            TxtOutputTemplate.Text = cur + token;
        }
    }

    private void BtnResetFileFormat_Click(object sender, RoutedEventArgs e)
        => TxtFileNameFormat.Text = "{source}";

    private void InsertNameToken_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Content is string token)
            TxtFileNameFormat.Text += token;
    }

    private async void BtnBrowseNvenc_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择 NVEncC64.exe",
            Filter = "NVEncC 可执行文件|NVEncC64.exe;*.exe|所有文件|*.*"
        };
        if (dlg.ShowDialog(this) == true)
        {
            TxtNvencPath.Text = dlg.FileName;
            await RefreshGpuBadgeAsync();
        }
    }

    private async void BtnDownloadNvenc_Click(object sender, RoutedEventArgs e)
    {
        BtnDownloadNvenc.IsEnabled = false;
        EngineDownloadBar.Visibility = Visibility.Visible;
        EngineDownloadBar.Value = 0;

        var progress = new Progress<(double Percent, string Status)>(p =>
        {
            EngineDownloadBar.Value = p.Percent;
            TxtEngineDownloadMsg.Text = p.Status;
        });

        try
        {
            var (ok, exePath, msg) = await EngineDownloaderService.DownloadLatestNVEncCAsync(progress);
            TxtEngineDownloadMsg.Text = msg;
            if (ok && !string.IsNullOrWhiteSpace(exePath))
            {
                TxtNvencPath.Text = exePath;
                SaveUiToConfig();
                await RefreshGpuBadgeAsync();
            }
        }
        finally
        {
            BtnDownloadNvenc.IsEnabled = true;
        }
    }

    private void BtnAddExt_Click(object sender, RoutedEventArgs e) => AddExcludedExtension();

    private void TxtNewExt_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            AddExcludedExtension();
            e.Handled = true;
        }
    }

    private void AddExcludedExtension()
    {
        var ext = TxtNewExt.Text.Trim().TrimStart('.').ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(ext)) return;
        if (!_excludedExts.Contains(ext))
        {
            _excludedExts.Add(ext);
            SaveUiToConfig();
        }
        TxtNewExt.Clear();
    }

    private void BtnRemoveExt_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string ext)
        {
            _excludedExts.Remove(ext);
            SaveUiToConfig();
        }
    }

    private async void BtnTestMac_Click(object sender, RoutedEventArgs e)
    {
        SaveUiToConfig();
        BtnTestMac.IsEnabled = false;
        TxtMacTestResult.Text = "正在通过 SSH 连接并探测 Mac 环境...";
        try
        {
            TxtMacTestResult.Text = await MacRemoteEngine.TestConnectionAsync(_config.MacRemote);
        }
        finally
        {
            BtnTestMac.IsEnabled = true;
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _cts?.Cancel();
        SaveUiToConfig();
    }
}
