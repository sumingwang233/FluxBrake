using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using FluxBrake.Models;
using FluxBrake.Services;

namespace FluxBrake;

public partial class MainWindow : Window
{
    private readonly AppConfig _config;
    private readonly ObservableCollection<QueueItem> _queue = [];
    private readonly ObservableCollection<string> _excludedExts = [];
    private readonly ObservableCollection<RemoteServerNode> _remoteNodes = [];
    private bool _isLoadingUi = true;
    private bool _isLoadingNodeUi;
    private bool _queueRestored;
    private bool _isEncoding;
    private bool _isSettingsOpen;
    private bool _isDragActive;
    private string _alertTargetSection = "guide";
    private string _lastGpuBanner = string.Empty;
    private string _activeOverallStatusText = string.Empty;
    private string _activeStatusBarText = string.Empty;
    private long _nextQueueOrder;
    private bool _forceExit;
    private bool _shownTrayBalloon;
    private bool _showOverallSizeSummary;
    private TrayIconService? _trayIcon;
    private MonitorApiServer? _monitorServer;
    private CancellationTokenSource? _cts;
    private ProcessPauseController? _pauseCtrl;
    private Action? _onLiveRunConfigChanged;
    private Func<IReadOnlyList<QueueItem>, int>? _onLiveQueueItemsAdded;
    private bool _isSyncingWhenDone;
    private readonly object _consoleLock = new();
    private readonly Queue<string> _consoleLines = new();
    private volatile bool _consoleDirty;
    private readonly DispatcherTimer _consoleTimer;
    private readonly DispatcherTimer _persistTimer;
    private const int MaxConsoleLines = 180;

    public MainWindow(string[] startupPaths, AppConfig? preloadedConfig = null)
    {
        InitializeComponent();

        _config = preloadedConfig ?? AppConfig.Load();

        _consoleTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _consoleTimer.Tick += (_, _) => FlushConsoleToUi(force: false);

        _persistTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(1200)
        };
        _persistTimer.Tick += (_, _) =>
        {
            _persistTimer.Stop();
            if (!_queueRestored) return;
            if (_config.RememberQueue)
                _ = QueuePersistenceService.SaveUnfinishedAsync(_queue);
            else
                QueuePersistenceService.Clear();
        };

        QueueGrid.ItemsSource = _queue;
        LstExcludedExt.ItemsSource = _excludedExts;
        LstRemoteNodes.ItemsSource = _remoteNodes;

        PopulateFontFamilies();
        LoadConfigToUi();
        _isLoadingUi = false;

        ThemeManager.ApplyFont(_config.FontFamily, _config.FontRendering, this);
        _trayIcon = new TrayIconService(Dispatcher, RestoreFromTray, TogglePauseFromTray, ExitFromTray);
        if (Application.Current is not null)
            Application.Current.SessionEnding += (_, _) => _forceExit = true;
        RefreshAllLocalizedUi();
        RestartMonitorApiServer();

        SourceInitialized += (_, _) =>
        {
            ThemeManager.ApplyWindowBackdrop(this, !string.Equals(_config.Theme, "Light", StringComparison.OrdinalIgnoreCase), _config.BackgroundOpacity);
        };

        Loaded += async (_, _) =>
        {
            await RefreshGpuBadgeAsync();
            RefreshReadinessAndGuide();
            RestoreQueueFromDisk();
            var validArgs = startupPaths.Where(p => !p.StartsWith("--", StringComparison.Ordinal)).ToArray();
            if (validArgs.Length > 0)
                await AddInputsAsync(validArgs);
        };
    }

    private void PopulateFontFamilies()
    {
        var prev = _isLoadingUi;
        _isLoadingUi = true;
        CmbFontFamily.Items.Clear();

        CmbFontFamily.Items.Add(new ComboBoxItem
        {
            Content = LocalizationManager.T("LocFontAuto"),
            Tag = "auto"
        });

        var installed = Fonts.SystemFontFamilies
            .Select(f => f.Source)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Surface popular crisp UI fonts first
        string[] preferred =
        [
            "Segoe UI Variable Text",
            "Segoe UI",
            "Microsoft YaHei UI",
            "MiSans",
            "HarmonyOS Sans SC",
            "Noto Sans SC",
            "Source Han Sans SC",
            "PingFang SC",
            "DengXian",
            "Sarasa UI SC",
            "Inter"
        ];
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in preferred)
        {
            var match = installed.FirstOrDefault(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase));
            if (match is not null && added.Add(match))
            {
                CmbFontFamily.Items.Add(new ComboBoxItem
                {
                    Content = match,
                    Tag = match,
                    FontFamily = new FontFamily(match)
                });
            }
        }

        foreach (var name in installed)
        {
            if (added.Add(name))
            {
                CmbFontFamily.Items.Add(new ComboBoxItem
                {
                    Content = name,
                    Tag = name
                });
            }
        }

        CmbFontFamily.SelectedValue = _config.FontFamily;
        if (CmbFontFamily.SelectedIndex < 0)
            CmbFontFamily.SelectedIndex = 0;

        _isLoadingUi = prev;
    }

    private async Task RefreshGpuBadgeAsync()
    {
        _lastGpuBanner = await TranscodeEngine.DetectGpuBannerAsync(_config);
        RefreshEngineStatusText();
        RefreshReadinessAndGuide();
    }

    private void SyncWhenDoneBarFromConfig()
    {
        if (CmbWhenDoneBar is null)
            return;
        var prev = _isSyncingWhenDone;
        _isSyncingWhenDone = true;
        try
        {
            var act = PostQueueActionService.NormalizeAction(_config.QueueCompletedAction);
            if (act is "shutdown" or "notify" or "none")
                CmbWhenDoneBar.SelectedValue = act;
            else
                CmbWhenDoneBar.SelectedIndex = -1;
        }
        finally
        {
            _isSyncingWhenDone = prev;
        }
    }

    private void CmbWhenDoneBar_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingUi || _isSyncingWhenDone)
            return;
        if (CmbWhenDoneBar.SelectedValue is not string val)
            return;
        var normalized = PostQueueActionService.NormalizeAction(val);
        _config.QueueCompletedAction = normalized;
        var prev = _isSyncingWhenDone;
        _isSyncingWhenDone = true;
        try
        {
            CmbWhenDone.SelectedValue = normalized;
        }
        finally
        {
            _isSyncingWhenDone = prev;
        }
        try { _config.Save(); } catch { }
    }

    private void RefreshEngineStatusText()
    {
        var nv = TranscodeEngine.FindNVEncC(_config);
        var fp = MediaProbeService.FindFfprobe(_config);
        var nvText = nv is not null
            ? LocalizationManager.T("LocEngineNvencFound", nv)
            : LocalizationManager.T("LocEngineNvencMissing");
        var fpText = fp is not null
            ? LocalizationManager.T("LocEngineFfprobeFound", fp)
            : LocalizationManager.T("LocEngineFfprobeMissing");
        TxtEngineStatus.Text = $"{nvText}\n{fpText}";
    }

    private void RefreshReadinessAndGuide()
    {
        var okBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#10B981"));
        var warnBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F59E0B"));
        var muteBrush = (Brush)(Application.Current?.Resources["TextMutedBrush"] ?? Brushes.Gray);
        okBrush.Freeze();
        warnBrush.Freeze();

        var hasNvenc = TranscodeEngine.FindNVEncC(_config) is not null;
        var hasFfprobe = MediaProbeService.FindFfprobe(_config) is not null;
        var enabledNodes = RemoteNodeEngine.GetEnabledValidNodes(_config);
        var macReady = enabledNodes.Count > 0;
        var macReason = macReady
            ? string.Join(", ", enabledNodes.Select(n => n.Name))
            : LocalizationManager.T("LocAlertNodesNotReady");

        BadgeGuideNvenc.Text = LocalizationManager.T(hasNvenc ? "LocGuideCheckOk" : "LocGuideCheckMissing");
        BadgeGuideNvenc.Foreground = hasNvenc ? okBrush : warnBrush;

        BadgeGuideFfprobe.Text = LocalizationManager.T(hasFfprobe ? "LocGuideCheckOk" : "LocGuideCheckOptional");
        BadgeGuideFfprobe.Foreground = hasFfprobe ? okBrush : muteBrush;

        BadgeGuideOutput.Text = LocalizationManager.T("LocGuideCheckOk");
        BadgeGuideOutput.Foreground = okBrush;
        TxtGuideOutput.Text = LocalizationManager.T("LocGuideCheckOutput", _config.OutputPathTemplate);

        BadgeGuideMac.Text = LocalizationManager.T(macReady ? "LocGuideCheckOk" : "LocGuideCheckOptional");
        BadgeGuideMac.Foreground = macReady ? okBrush : muteBrush;
        TxtGuideMac.Text = macReady
            ? $"{LocalizationManager.T("LocGuideCheckNodes")} · {macReason}"
            : LocalizationManager.T("LocGuideCheckNodes");

        // Contextual alert strip on Queue Workspace (most actionable first)
        var wasAlertVisible = SetupAlertBanner.Visibility == Visibility.Visible;
        if (_config.ExecutionMode is "remote_mac" or "dual_parallel" && !macReady)
        {
            _alertTargetSection = "mac";
            TxtAlertMessage.Text = LocalizationManager.T("LocAlertNodesNotReady");
            BtnAlertPrimary.Content = LocalizationManager.T("LocAlertBtnFixNodes");
            BtnDismissOnboarding.Visibility = Visibility.Collapsed;
            SetupAlertBanner.Visibility = Visibility.Visible;
        }
        else if (_config.ExecutionMode is "local_nvenc" or "dual_parallel" && !hasNvenc)
        {
            _alertTargetSection = "general";
            TxtAlertMessage.Text = LocalizationManager.T("LocAlertMissingNvenc");
            BtnAlertPrimary.Content = LocalizationManager.T("LocAlertBtnFixEngine");
            BtnDismissOnboarding.Visibility = Visibility.Collapsed;
            SetupAlertBanner.Visibility = Visibility.Visible;
        }
        else if (!_config.HasCompletedOnboarding)
        {
            _alertTargetSection = "guide";
            TxtAlertMessage.Text = LocalizationManager.T("LocBannerWelcome");
            BtnAlertPrimary.Content = LocalizationManager.T("LocBannerBtnGuide");
            BtnDismissOnboarding.Visibility = Visibility.Visible;
            SetupAlertBanner.Visibility = Visibility.Visible;
        }
        else
        {
            SetupAlertBanner.Visibility = Visibility.Collapsed;
        }
        if (!wasAlertVisible && SetupAlertBanner.Visibility == Visibility.Visible)
            AnimatePanelEntrance(SetupAlertBanner, 6);
    }

    private void LoadConfigToUi()
    {
        SyncThemeUiOnly(_config.Theme);
        CmbCloseBehavior.SelectedValue = _config.CloseBehavior;
        CmbWhenDone.SelectedValue = _config.QueueCompletedAction;
        SyncWhenDoneBarFromConfig();
        SldBgOpacity.Value = _config.BackgroundOpacity;
        LblBgOpacity.Text = $"{_config.BackgroundOpacity}%";

        CmbLanguage.SelectedValue = _config.Language;
        CmbFontFamily.SelectedValue = _config.FontFamily;
        if (CmbFontFamily.SelectedIndex < 0)
            CmbFontFamily.SelectedIndex = 0;
        CmbFontRendering.SelectedValue = _config.FontRendering;

        ChkRememberQueue.IsChecked = _config.RememberQueue;
        ChkEnableErrorLog.IsChecked = _config.EnableErrorLog;
        TxtErrorLogDir.Text = _config.ErrorLogDirectory;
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
        CmbLocalConcurrency.SelectedValue = _config.LocalConcurrency.ToString();
        ChkTempWrite.IsChecked = _config.WriteTempThenRename;
        ChkDeleteSource.IsChecked = _config.DeleteSourceAfterSuccess;
        ChkDiskSpaceGuard.IsChecked = _config.EnableDiskSpaceGuard;
        TxtMinFreeDiskGb.Text = _config.MinFreeDiskSpaceGb.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

        ChkEnableMonitorApi.IsChecked = _config.EnableMonitorApi;
        TxtMonitorApiPort.Text = _config.MonitorApiPort.ToString();
        TxtMonitorApiToken.Text = _config.MonitorApiToken;

        _remoteNodes.Clear();
        foreach (var n in _config.RemoteNodes)
            _remoteNodes.Add(n);
        if (_remoteNodes.Count > 0)
        {
            LstRemoteNodes.SelectedIndex = 0;
            LoadSelectedNodeToEditor(_remoteNodes[0]);
        }
        else
        {
            LoadSelectedNodeToEditor(null);
        }
        RefreshDiskFreeLiveText();
    }

    private void SaveUiToConfig()
    {
        if (_isLoadingUi)
            return;

        if (CmbCloseBehavior.SelectedValue is string closeBeh) _config.CloseBehavior = closeBeh;
        if (CmbWhenDone.SelectedValue is string whenDone) _config.QueueCompletedAction = whenDone;
        _config.RememberQueue = ChkRememberQueue.IsChecked == true;
        _config.EnableErrorLog = ChkEnableErrorLog.IsChecked == true;
        _config.ErrorLogDirectory = TxtErrorLogDir.Text.Trim();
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
        if (CmbLocalConcurrency.SelectedValue is string lConcStr && int.TryParse(lConcStr, out var lConc)) _config.LocalConcurrency = Math.Clamp(lConc, 1, 4);
        _config.WriteTempThenRename = ChkTempWrite.IsChecked == true;
        _config.DeleteSourceAfterSuccess = ChkDeleteSource.IsChecked == true;
        _config.EnableDiskSpaceGuard = ChkDiskSpaceGuard.IsChecked == true;
        if (double.TryParse(TxtMinFreeDiskGb.Text.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var minGb))
            _config.MinFreeDiskSpaceGb = minGb;

        SaveEditorToSelectedNode();
        _config.RemoteNodes = _remoteNodes.ToList();

        try { _config.Save(); } catch { }
        UpdateNamingPreview();
        UpdateConfigSummaryPills();
        RefreshWaitingOutputPaths();
        RefreshEngineStatusText();
        SyncWhenDoneBarFromConfig();
        RefreshReadinessAndGuide();
        RefreshDiskFreeLiveText();
        if (_isEncoding)
            _onLiveRunConfigChanged?.Invoke();
    }

    private void RefreshAllLocalizedUi()
    {
        ConfigPathLabelSettings.Text = AppConfig.ConfigDisplayLabel;
        _trayIcon?.RefreshLocale();
        UpdateThemeTooltips();
        BtnToggleSettings.ToolTip = LocalizationManager.T(_isSettingsOpen ? "LocTipBackToQueue" : "LocTipSettings");
        if (CmbFontFamily.Items.Count > 0 && CmbFontFamily.Items[0] is ComboBoxItem autoItem)
            autoItem.Content = LocalizationManager.T("LocFontAuto");
        UpdateNamingPreview();
        UpdateConfigSummaryPills();
        UpdateQueueStats();
        UpdateOverallSizeSummary(_showOverallSizeSummary);
        RefreshEngineStatusText();
        SyncWhenDoneBarFromConfig();
        RefreshReadinessAndGuide();
        RefreshDiskFreeLiveText();
        foreach (var q in _queue)
            q.RefreshLocalizedStatus();
        if (!_isEncoding && _queue.Count == 0)
        {
            OverallStatusText.Text = LocalizationManager.T("LocOverallReady");
            StatusBarText.Text = LocalizationManager.T("LocStatusReady");
        }
        _trayIcon?.UpdateState(_isEncoding, _pauseCtrl?.IsInstantPaused == true, StatusBarText.Text);
    }

    private static void AnimatePanelEntrance(UIElement panel, double offsetY = 10)
    {
        if (panel.RenderTransform is not TranslateTransform tt)
        {
            tt = new TranslateTransform();
            panel.RenderTransform = tt;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        panel.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(offsetY, 0.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
    }

    private static void AnimateIconPop(UIElement icon, double startAngle)
    {
        if (icon.RenderTransform is not RotateTransform rt)
        {
            rt = new RotateTransform();
            icon.RenderTransform = rt;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        icon.BeginAnimation(OpacityProperty, new DoubleAnimation(0.35, 1.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        rt.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(startAngle, 0.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
    }

    private void SetDragHighlight(bool active)
    {
        if (_isDragActive == active) return;
        _isDragActive = active;
        if (active)
        {
            var glow = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#38BDF8"));
            glow.Freeze();
            QueueGridFrame.BorderBrush = glow;
            QueueGridFrame.BorderThickness = new Thickness(1.8);
            EmptyQueueOverlay.BorderBrush = glow;
        }
        else
        {
            QueueGridFrame.SetResourceReference(Border.BorderBrushProperty, "BorderBrushTheme");
            QueueGridFrame.BorderThickness = new Thickness(1);
            EmptyQueueOverlay.SetResourceReference(Border.BorderBrushProperty, "BannerBorderBrush");
        }
    }

    private void SetSettingsOpen(bool open, string? sectionKey = null)
    {
        var changed = _isSettingsOpen != open;
        _isSettingsOpen = open;
        QueueWorkspaceView.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        SettingsWorkspaceView.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        IconSettingsGear.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        IconSettingsBack.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        BtnToggleSettings.ToolTip = LocalizationManager.T(open ? "LocTipBackToQueue" : "LocTipSettings");
        if (changed)
        {
            AnimatePanelEntrance(open ? SettingsWorkspaceView : QueueWorkspaceView, 10);
            AnimateIconPop(open ? IconSettingsBack : IconSettingsGear, open ? -28 : 28);
        }

        if (open && !string.IsNullOrWhiteSpace(sectionKey))
        {
            switch (sectionKey)
            {
                case "general": NavGeneral.IsChecked = true; break;
                case "guide": NavGuide.IsChecked = true; break;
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
        if (SettingsPanelGeneral is null || SettingsPanelGuide is null || SettingsPanelVideo is null ||
            SettingsPanelOutput is null || SettingsPanelScan is null || SettingsPanelMac is null)
            return;

        SettingsPanelGeneral.Visibility = key == "general" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelGuide.Visibility = key == "guide" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelVideo.Visibility = key == "video" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelOutput.Visibility = key == "output" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelScan.Visibility = key == "scan" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelMac.Visibility = key == "mac" ? Visibility.Visible : Visibility.Collapsed;
        UIElement? active = key switch
        {
            "general" => SettingsPanelGeneral,
            "guide" => SettingsPanelGuide,
            "video" => SettingsPanelVideo,
            "output" => SettingsPanelOutput,
            "scan" => SettingsPanelScan,
            "mac" => SettingsPanelMac,
            _ => null
        };
        if (active is not null && SettingsWorkspaceView.Visibility == Visibility.Visible)
            AnimatePanelEntrance(active, 8);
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

    private void BtnSummaryPreset_Click(object sender, RoutedEventArgs e)
        => SetSettingsOpen(true, "video");

    private void BtnGuideJump_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string sec)
            SetSettingsOpen(true, sec);
    }

    private void BtnAlertPrimary_Click(object sender, RoutedEventArgs e)
        => SetSettingsOpen(true, _alertTargetSection);

    private void BtnDismissOnboarding_Click(object sender, RoutedEventArgs e)
    {
        _config.HasCompletedOnboarding = true;
        try { _config.Save(); } catch { }
        RefreshReadinessAndGuide();
    }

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
            BtnInstantPause.Content = LocalizationManager.T("LocBtnPauseNow");
            BtnInstantPause.ToolTip = LocalizationManager.T("LocTipPauseNow");
            BtnInstantPause.IsEnabled = true;
            BtnInstantPause.Visibility = Visibility.Visible;
            BtnStop.IsEnabled = true;
            BtnStop.Visibility = Visibility.Visible;
            _consoleTimer.Start();
            _trayIcon?.UpdateState(true, false, _activeStatusBarText);
        }
        else
        {
            _consoleTimer.Stop();
            FlushConsoleToUi(force: false);
            BtnInstantPause.Visibility = Visibility.Collapsed;
            BtnInstantPause.IsEnabled = false;
            BtnStop.IsEnabled = false;
            BtnStop.Visibility = Visibility.Collapsed;
            BtnStart.IsEnabled = true;
            BtnStart.Visibility = Visibility.Visible;
            _activeOverallStatusText = string.Empty;
            _activeStatusBarText = string.Empty;
            _trayIcon?.UpdateState(false, false, LocalizationManager.T("LocStatusReady"));
        }
    }

    private void SetActiveEncodingStatus(string overall, string statusBar)
    {
        _activeOverallStatusText = overall;
        _activeStatusBarText = statusBar;
        if (!(_pauseCtrl?.IsInstantPaused ?? false))
        {
            OverallStatusText.Text = overall;
            StatusBarText.Text = statusBar;
            _trayIcon?.UpdateState(_isEncoding, false, string.IsNullOrWhiteSpace(statusBar) ? overall : statusBar);
        }
    }

    private void UpdateRunningPauseBanner()
    {
        if (!_isEncoding || _pauseCtrl is null)
            return;

        if (_pauseCtrl.IsInstantPaused)
        {
            var active = _pauseCtrl.ActiveTotalCount;
            BtnInstantPause.Content = LocalizationManager.T("LocBtnResumeNow");
            BtnInstantPause.ToolTip = LocalizationManager.T("LocTipResumeNow");
            OverallStatusText.Text = LocalizationManager.T("LocMsgInstantPaused", active);
            StatusBarText.Text = LocalizationManager.T("LocStatusInstantPaused");
            _trayIcon?.UpdateState(true, true, StatusBarText.Text);
        }
        else
        {
            BtnInstantPause.Content = LocalizationManager.T("LocBtnPauseNow");
            BtnInstantPause.ToolTip = LocalizationManager.T("LocTipPauseNow");
            if (!string.IsNullOrWhiteSpace(_activeOverallStatusText))
                OverallStatusText.Text = _activeOverallStatusText;
            StatusBarText.Text = _activeStatusBarText;
            _trayIcon?.UpdateState(true, false, string.IsNullOrWhiteSpace(_activeStatusBarText) ? _activeOverallStatusText : _activeStatusBarText);
        }
    }

    private async void BtnInstantPause_Click(object sender, RoutedEventArgs e)
    {
        if (!_isEncoding || _pauseCtrl is null)
            return;

        BtnInstantPause.IsEnabled = false;
        try
        {
            await _pauseCtrl.SetInstantPausedAsync(!_pauseCtrl.IsInstantPaused);
            UpdateRunningPauseBanner();
        }
        finally
        {
            if (_isEncoding)
                BtnInstantPause.IsEnabled = true;
        }
    }

    public void BringToFrontFromActivation() => RestoreFromTray();

    private void RestoreFromTray()
    {
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void HideToTray()
    {
        Hide();
        if (!_shownTrayBalloon)
        {
            _shownTrayBalloon = true;
            _trayIcon?.ShowBackgroundHint(
                LocalizationManager.T("LocTrayTitle"),
                LocalizationManager.T("LocTrayHiddenHint"));
        }
    }

    private void TogglePauseFromTray()
    {
        if (!_isEncoding || _pauseCtrl is null)
            return;
        BtnInstantPause_Click(this, new RoutedEventArgs());
    }

    private void ExitFromTray()
    {
        _forceExit = true;
        Close();
    }

    private void UpdateConfigSummaryPills()
    {
        var codecText = string.Equals(_config.VideoCodec, "h264", StringComparison.OrdinalIgnoreCase) ? "H.264" : "H.265";
        var resText = _config.LimitResolution ? $"≤{_config.MaxHeight}p" : LocalizationManager.T("LocSummaryOriginalRes");
        var depthText = _config.OutputDepth == 10 ? " · 10-bit" : string.Empty;
        BtnSummaryPreset.Content = $"{codecText} · {_config.Preset} · QVBR {_config.Qvbr:0} · {resText}{depthText}";
    }

    private void ConfigControl_Changed(object sender, RoutedEventArgs e) => SaveUiToConfig();

    private void CmbLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingUi)
            return;
        if (CmbLanguage.SelectedValue is string lang)
        {
            _config.Language = lang;
            LocalizationManager.ApplyLanguage(lang);
            try { _config.Save(); } catch { }
            RefreshAllLocalizedUi();
            StatusBarText.Text = LocalizationManager.T("LocMsgLangSwitched");
        }
    }

    private void CmbFont_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingUi)
            return;
        if (CmbFontFamily.SelectedValue is string fam)
            _config.FontFamily = fam;
        if (CmbFontRendering.SelectedValue is string ren)
            _config.FontRendering = ren;
        ThemeManager.ApplyFont(_config.FontFamily, _config.FontRendering, this);
        try { _config.Save(); } catch { }
        var label = _config.FontFamily == "auto" ? LocalizationManager.T("LocFontAuto") : _config.FontFamily;
        StatusBarText.Text = LocalizationManager.T("LocMsgFontApplied", label);
    }

    private void BtnResetFont_Click(object sender, RoutedEventArgs e)
    {
        _config.FontFamily = "auto";
        _config.FontRendering = "display";
        var prev = _isLoadingUi;
        _isLoadingUi = true;
        CmbFontFamily.SelectedValue = "auto";
        CmbFontRendering.SelectedValue = "display";
        _isLoadingUi = prev;
        ThemeManager.ApplyFont(_config.FontFamily, _config.FontRendering, this);
        try { _config.Save(); } catch { }
        StatusBarText.Text = LocalizationManager.T("LocMsgFontApplied", LocalizationManager.T("LocFontAuto"));
    }

    private void SldBgOpacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var val = (int)Math.Round(e.NewValue);
        if (LblBgOpacity is not null)
            LblBgOpacity.Text = $"{val}%";
        if (_isLoadingUi)
            return;
        _config.BackgroundOpacity = Math.Clamp(val, 35, 100);
        ThemeManager.ApplyTheme(_config.Theme, this, _config.BackgroundOpacity);
        try { _config.Save(); } catch { }
    }

    private void BtnResetOpacity_Click(object sender, RoutedEventArgs e)
    {
        SldBgOpacity.Value = 82;
    }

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
        if (_isLoadingNodeUi)
            return;
        SaveUiToConfig();
    }

    private void UpdateThemeTooltips()
    {
        var isLight = string.Equals(_config.Theme, "Light", StringComparison.OrdinalIgnoreCase);
        BtnThemeToggle.ToolTip = LocalizationManager.T(isLight ? "LocTipThemeToDark" : "LocTipThemeToLight");
    }

    private void SyncThemeUiOnly(string themeName)
    {
        var isLight = string.Equals(themeName, "Light", StringComparison.OrdinalIgnoreCase);
        RbThemeLight.IsChecked = isLight;
        RbThemeDark.IsChecked = !isLight;
        IconSun.Visibility = isLight ? Visibility.Collapsed : Visibility.Visible;
        IconMoon.Visibility = isLight ? Visibility.Visible : Visibility.Collapsed;
        BtnThemeToggle.ToolTip = LocalizationManager.T(isLight ? "LocTipThemeToDark" : "LocTipThemeToLight");
    }

    private void ApplyThemeAndSyncUi(string themeName, bool save)
    {
        var isLight = string.Equals(themeName, "Light", StringComparison.OrdinalIgnoreCase);
        _config.Theme = isLight ? "Light" : "Dark";
        ThemeManager.ApplyTheme(_config.Theme, this, _config.BackgroundOpacity);

        var prevLoading = _isLoadingUi;
        _isLoadingUi = true;
        SyncThemeUiOnly(_config.Theme);
        _isLoadingUi = prevLoading;

        AnimateIconPop(isLight ? IconMoon : IconSun, isLight ? -35 : 35);
        if (save)
        {
            try { _config.Save(); } catch { }
            StatusBarText.Text = LocalizationManager.T(isLight ? "LocThemeLight" : "LocThemeDark");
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

    private void PersistQueueIfNeeded()
    {
        if (!_queueRestored)
            return;
        _persistTimer.Stop();
        _persistTimer.Start();
    }

    private void FlushPersistQueueSync()
    {
        _persistTimer.Stop();
        if (!_queueRestored)
            return;
        if (_config.RememberQueue)
            QueuePersistenceService.SaveUnfinished(_queue);
        else
            QueuePersistenceService.Clear();
    }

    private void AddQueueItem(QueueItem item)
    {
        item.QueueOrder = ++_nextQueueOrder;
        item.StateChanged += OnQueueItemStateChanged;
        _queue.Add(item);
    }

    private void OnQueueItemStateChanged(QueueItem item)
    {
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            QueueOrderingService.MoveToSortedPosition(_queue, item);
        });
    }

    private void RestoreQueueFromDisk()
    {
        _queueRestored = true;
        if (!_config.RememberQueue)
            return;

        var (restored, missing) = QueuePersistenceService.Load();
        if (restored.Count == 0 && missing == 0)
            return;

        var existing = new HashSet<string>(_queue.Select(q => q.SourcePath), StringComparer.OrdinalIgnoreCase);
        var addedCount = 0;
        foreach (var item in restored)
        {
            if (existing.Add(item.SourcePath))
            {
                AddQueueItem(item);
                addedCount++;
            }
        }

        if (addedCount > 0)
        {
            QueueOrderingService.SortInPlace(_queue);
            RefreshWaitingOutputPaths();
            UpdateQueueStats();
            var missingTip = missing > 0 ? LocalizationManager.T("LocMsgQueueRestoredMissing", missing) : string.Empty;
            StatusBarText.Text = LocalizationManager.T("LocMsgQueueRestored", addedCount, missingTip);
            OverallStatusText.Text = LocalizationManager.T("LocMsgQueueRestored", addedCount, missingTip);
        }
        else if (missing > 0)
        {
            QueuePersistenceService.Clear();
        }
    }

    private void ChkRememberQueue_Click(object sender, RoutedEventArgs e)
    {
        SaveUiToConfig();
        FlushPersistQueueSync();
    }

    private void BtnBrowseErrorLogDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = LocalizationManager.T("LocDlgErrorLogDir") };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            TxtErrorLogDir.Text = dlg.FolderName;
    }

    private void BtnOpenErrorLogDir_Click(object sender, RoutedEventArgs e)
    {
        var dir = ErrorLogService.EnsureAndGetOpenableDirectory(_config);
        if (!string.IsNullOrWhiteSpace(dir))
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        else
            StatusBarText.Text = LocalizationManager.T("LocMsgLogDirUnavailable");
    }

    private void BtnResetErrorLogDir_Click(object sender, RoutedEventArgs e)
        => TxtErrorLogDir.Text = string.Empty;

    private void BtnOpenConfigDir_Click(object sender, RoutedEventArgs e)
    {
        var dir = Path.GetDirectoryName(AppConfig.DefaultConfigPath);
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        else
            StatusBarText.Text = LocalizationManager.T("LocMsgConfigDirMissing");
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
        TxtNamingPreview.Text =
            $"{LocalizationManager.T("LocPreviewSrc")}D:\\Sample_Movies\\sub_folder\\my_demo_clip_01.mkv\n" +
            $"{LocalizationManager.T("LocPreviewOut")}{path}";
    }

    private void RefreshWaitingOutputPaths()
    {
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _queue)
        {
            if (item.State is QueueItemState.Waiting or QueueItemState.Probing)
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
            QueueStatsText.Text = LocalizationManager.T("LocStatsEmpty");
            PersistQueueIfNeeded();
            return;
        }

        var selected = _queue.Count(i => i.IsSelected);
        var done = _queue.Count(i => i.State == QueueItemState.Completed);
        var skipped = _queue.Count(i => i.State == QueueItemState.Skipped);
        var failed = _queue.Count(i => i.State == QueueItemState.Failed);
        var parts = new List<string>
        {
            LocalizationManager.T("LocStatsTotal", total),
            LocalizationManager.T("LocStatsSelected", selected)
        };
        if (done > 0) parts.Add(LocalizationManager.T("LocStatsDone", done));
        if (skipped > 0) parts.Add(LocalizationManager.T("LocStatsSkipped", skipped));
        if (failed > 0) parts.Add(LocalizationManager.T("LocStatsFailed", failed));
        QueueStatsText.Text = string.Join(" · ", parts);
        PersistQueueIfNeeded();
    }

    private async Task AddInputsAsync(IEnumerable<string> paths)
    {
        StatusBarText.Text = LocalizationManager.T("LocMsgScanning");

        int skippedInOut = 0;
        var scanned = await Task.Run(() => PathNamingService.ScanInputs(paths, _config, out skippedInOut));
        var existing = new HashSet<string>(_queue.Select(q => q.SourcePath), StringComparer.OrdinalIgnoreCase);
        var added = new List<QueueItem>();

        foreach (var item in scanned)
        {
            if (existing.Add(item.SourcePath))
            {
                AddQueueItem(item);
                added.Add(item);
            }
        }

        RefreshWaitingOutputPaths();
        UpdateQueueStats();

        var skipTip = skippedInOut > 0 ? LocalizationManager.T("LocMsgSkipInOut", skippedInOut) : string.Empty;
        var liveMerged = 0;
        if (_isEncoding && _onLiveQueueItemsAdded is not null)
        {
            var candidates = added.Where(q => q.IsSelected && q.State == QueueItemState.Waiting).ToList();
            if (candidates.Count > 0)
                liveMerged = _onLiveQueueItemsAdded(candidates);
        }

        if (!_isEncoding)
        {
            StatusBarText.Text = added.Count > 0
                ? LocalizationManager.T("LocMsgAddedProbing", added.Count, skipTip)
                : LocalizationManager.T("LocMsgNoneAdded", skipTip);
        }

        if (added.Count == 0)
            return;

        await Task.Run(async () =>
        {
            foreach (var item in added)
            {
                if (item.State != QueueItemState.Waiting || item.IsProbed)
                    continue;
                await MediaProbeService.ProbeAsync(item, _config);
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (item.State == QueueItemState.Waiting)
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
        if (!_isEncoding)
            StatusBarText.Text = LocalizationManager.T("LocMsgQueueReady", _queue.Count, skipTip);
        else if (liveMerged > 0)
            _activeStatusBarText = LocalizationManager.T("LocMsgLiveQueueMerged", liveMerged, _queue.Count);
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        SetDragHighlight(false);
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            SetSettingsOpen(false);
            await AddInputsAsync(files);
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        var canDrop = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        SetDragHighlight(canDrop);
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        SetDragHighlight(false);
    }

    private async void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = LocalizationManager.T("LocDlgSelectFolder"), Multiselect = true };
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
            Title = LocalizationManager.T("LocDlgSelectFiles"),
            Multiselect = true,
            Filter = "Video|*.mp4;*.mkv;*.mov;*.avi;*.wmv;*.flv;*.ts;*.m2ts;*.mts;*.webm;*.m4v;*.mpg;*.mpeg;*.rmvb|All|*.*"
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
        var targets = _queue.Where(q => q.IsSelected && q.State is QueueItemState.Waiting or QueueItemState.Failed or QueueItemState.Canceled).ToList();
        if (targets.Count == 0)
        {
            StatusBarText.Text = LocalizationManager.T("LocMsgNoSelected");
            return;
        }

        var mode = _config.ExecutionMode;
        var enabledNodes = RemoteNodeEngine.GetEnabledValidNodes(_config);
        if (mode == "remote_mac" && enabledNodes.Count == 0)
        {
            MessageBox.Show(this,
                LocalizationManager.T("LocAlertNodesNotReady"),
                LocalizationManager.T("LocMsgRemoteClusterNotReady"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            SetSettingsOpen(true, "mac");
            return;
        }

        // Pre-start disk space guard check
        var initialProbePath = PathNamingService.BuildOutputPath(targets[0], _config).FinalPath;
        if (string.IsNullOrWhiteSpace(initialProbePath))
            initialProbePath = PathNamingService.GetOutputRootBase(_config);
        var (spaceOk, _, freeGb, rootLabel) = DiskSpaceGuardService.CheckTargetSpace(
            initialProbePath, _config.MinFreeDiskSpaceGb, _config.EnableDiskSpaceGuard);
        if (!spaceOk)
        {
            var msg = LocalizationManager.T("LocMsgDiskLowBeforeStart", rootLabel, freeGb, _config.MinFreeDiskSpaceGb);
            OverallStatusText.Text = msg;
            StatusBarText.Text = msg;
            AppendConsoleLine(msg);
            _trayIcon?.ShowWarningNotification(
                LocalizationManager.T("LocTrayDiskLowTitle"),
                LocalizationManager.T("LocTrayDiskLowBody", rootLabel, freeGb, _config.MinFreeDiskSpaceGb));
            if (IsVisible)
                MessageBox.Show(this, msg, LocalizationManager.T("LocDlgInfoTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _cts = new CancellationTokenSource();
        _pauseCtrl = new ProcessPauseController();
        _pauseCtrl.StateChanged += () => Dispatcher.BeginInvoke(DispatcherPriority.Background, UpdateRunningPauseBanner);
        _showOverallSizeSummary = false;
        OverallSizeSummaryBorder.Visibility = Visibility.Collapsed;
        SetEncodingUiState(true);
        OverallProgressBar.Value = 0;
        OverallProgressText.Text = $"0 / {targets.Count}";

        var ok = 0;
        var skipped = 0;
        var failed = 0;
        var finished = 0;
        var total = targets.Count;
        var stoppedByInfra = false;
        var stoppedByDiskGuard = 0;
        var wasCanceled = false;
        var diskLowMsg = string.Empty;
        var ct = _cts.Token;
        var pauseCtrl = _pauseCtrl;

        void TriggerDiskLowStop(string root, double curFreeGb)
        {
            if (Interlocked.Exchange(ref stoppedByDiskGuard, 1) != 0)
                return;
            var msg = LocalizationManager.T("LocMsgDiskLowStopped", root, curFreeGb, _config.MinFreeDiskSpaceGb);
            diskLowMsg = msg;
            AppendConsoleLine(msg);
            _ = Dispatcher.BeginInvoke(() =>
            {
                OverallStatusText.Text = msg;
                StatusBarText.Text = msg;
                _trayIcon?.ShowWarningNotification(
                    LocalizationManager.T("LocTrayDiskLowTitle"),
                    LocalizationManager.T("LocTrayDiskLowBody", root, curFreeGb, _config.MinFreeDiskSpaceGb));
            });
            pauseCtrl.ReleaseForCancel();
            _cts?.Cancel();
        }

        bool EnsureDiskSpaceForPath(string? targetPath)
        {
            var checkPath = string.IsNullOrWhiteSpace(targetPath) ? initialProbePath : targetPath;
            var (okSp, _, fGb, rLbl) = DiskSpaceGuardService.CheckTargetSpace(
                checkPath, _config.MinFreeDiskSpaceGb, _config.EnableDiskSpaceGuard);
            if (!okSp)
            {
                TriggerDiskLowStop(rLbl, fGb);
                return false;
            }
            return true;
        }

        using var diskWatchCts = new CancellationTokenSource();
        var diskWatchTask = Task.Run(async () =>
        {
            while (!diskWatchCts.Token.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                await Task.Delay(3000, diskWatchCts.Token).ContinueWith(_ => { });
                if (diskWatchCts.Token.IsCancellationRequested || ct.IsCancellationRequested) break;
                if (!EnsureDiskSpaceForPath(initialProbePath)) break;
            }
        });

        var reserveLock = new object();
        var reservedOutputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        (string FinalPath, bool ShouldSkip) ReserveOutput(QueueItem it)
        {
            lock (reserveLock)
                return PathNamingService.BuildOutputPath(it, _config, reservedOutputs);
        }

        var macHintLogged = 0;

        void MaybeLogMacBinaryHint(string errText)
        {
            if (errText.Contains("HandBrakeCLI", StringComparison.OrdinalIgnoreCase) &&
                (errText.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
                 errText.Contains("No such file", StringComparison.OrdinalIgnoreCase) ||
                 errText.Contains("未找到", StringComparison.Ordinal)))
            {
                if (Interlocked.Exchange(ref macHintLogged, 1) == 0)
                    AppendConsoleLine(LocalizationManager.T("LocMsgMacBinaryHint"));
            }
        }

        var lastLocalPriority = _config.ProcessPriority;
        var workerLock = new object();
        var workerTasks = new List<Task>();
        var runLoopClosing = false;

        int ApplyLiveLocalPriorityIfChanged(bool logWhenChanged)
        {
            var curPri = _config.ProcessPriority;
            if (string.Equals(curPri, lastLocalPriority, StringComparison.Ordinal))
                return 0;
            lastLocalPriority = curPri;
            var updated = pauseCtrl.ApplyLocalPriority(TranscodeEngine.ParsePriority(curPri));
            if (logWhenChanged)
                AppendConsoleLine(LocalizationManager.T("LocMsgLivePriorityUpdated", curPri, updated));
            return updated;
        }

        void RefreshOverallProgressUi()
        {
            var doneNow = Volatile.Read(ref finished);
            var totalNow = Volatile.Read(ref total);
            _ = Dispatcher.BeginInvoke(() =>
            {
                OverallProgressBar.Value = totalNow > 0 ? Math.Min(100.0, (double)doneNow / totalNow * 100.0) : 0;
                OverallProgressText.Text = $"{doneNow} / {totalNow}";
                UpdateQueueStats();
            });
        }

        async Task AwaitAllDynamicWorkersAsync()
        {
            while (true)
            {
                Task[] pending;
                lock (workerLock)
                {
                    pending = workerTasks.Where(tk => !tk.IsCompleted).ToArray();
                    if (pending.Length == 0)
                    {
                        runLoopClosing = true;
                        _onLiveQueueItemsAdded = null;
                        _onLiveRunConfigChanged = null;
                        break;
                    }
                }
                await Task.WhenAll(pending);
            }
        }

        try
        {
            if (mode is "dual_parallel" or "remote_mac")
            {
                var useLocal = mode == "dual_parallel";
                var scheduler = new MultiNodeScheduler(targets);
                var nodeStates = enabledNodes.Select(n => new RemoteNodeRuntimeState(n)).ToList();

                foreach (var ns in nodeStates)
                {
                    var matched = targets.Count(it => RemoteNodeEngine.CanHandleSource(it, _config, ns.InitialSnapshot));
                    if (matched == 0)
                    {
                        ns.HasZeroMatchAtStart = true;
                        AppendConsoleLine(LocalizationManager.T("LocMsgNodeNoMatchedPaths", ns.InitialSnapshot.Name));
                    }
                }

                var desiredLocalWorkers = useLocal ? Math.Min(Math.Clamp(_config.LocalConcurrency, 1, 4), total) : 0;
                var activeLocalWorkers = 0;
                var aliveRemoteNodeCount = 0;
                var lastBannerSummary = string.Empty;

                RemoteServerNode ResolveLiveNode(RemoteNodeRuntimeState ns)
                    => _config.RemoteNodes.FirstOrDefault(n => string.Equals(n.Id, ns.NodeId, StringComparison.Ordinal))
                       ?? ns.InitialSnapshot;

                string BuildClusterSummary()
                {
                    var parts = new List<string>();
                    if (useLocal)
                        parts.Add($"NV×{Volatile.Read(ref desiredLocalWorkers)}");
                    foreach (var ns in nodeStates)
                    {
                        if (ns.Tripped || ns.HasZeroMatchAtStart) continue;
                        var live = ResolveLiveNode(ns);
                        if (!live.Enabled) continue;
                        parts.Add($"{live.Name}×{ns.DesiredWorkers}");
                    }
                    return parts.Count > 0 ? string.Join(" + ", parts) : $"NV×{Volatile.Read(ref desiredLocalWorkers)}";
                }

                void UpdateClusterBanner(bool logLiveChange, bool forceUiRefresh = false)
                {
                    var summary = BuildClusterSummary();
                    var totalNow = Volatile.Read(ref total);
                    var summaryChanged = !string.Equals(summary, lastBannerSummary, StringComparison.Ordinal);
                    if (!summaryChanged && logLiveChange && !forceUiRefresh)
                        return;
                    lastBannerSummary = summary;

                    if (logLiveChange && summaryChanged)
                        AppendConsoleLine(LocalizationManager.T("LocMsgLiveConfigUpdated", summary));

                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (!_isEncoding || ct.IsCancellationRequested) return;
                        if (useLocal && nodeStates.All(ns => ns.Tripped || ns.HasZeroMatchAtStart || !ResolveLiveNode(ns).Enabled))
                        {
                            var localCnt = Volatile.Read(ref desiredLocalWorkers);
                            SetActiveEncodingStatus(
                                localCnt > 1
                                    ? LocalizationManager.T("LocMsgLocalRunningMulti", localCnt, totalNow)
                                    : LocalizationManager.T("LocMsgDualRunningLocalOnly", totalNow),
                                LocalizationManager.T("LocMsgLocalStatusBar", LocalizationManager.T("LocMsgNodeLocal", _config.ProcessPriority)));
                        }
                        else if (useLocal)
                        {
                            SetActiveEncodingStatus(
                                LocalizationManager.T("LocMsgClusterRunning", totalNow, summary),
                                string.Empty);
                        }
                        else
                        {
                            SetActiveEncodingStatus(
                                LocalizationManager.T("LocMsgClusterRunning", totalNow, summary),
                                LocalizationManager.T("LocMsgLocalStatusBar", string.Join(", ", nodeStates.Select(ns => ResolveLiveNode(ns).Name))));
                        }
                    });
                }

                async Task RunLocalWorkerAsync()
                {
                    try
                    {
                        while (!ct.IsCancellationRequested)
                        {
                            try { await pauseCtrl.WaitIfPausedAsync(ct); }
                            catch (OperationCanceledException) { break; }
                            if (!EnsureDiskSpaceForPath(initialProbePath)) break;

                            lock (workerLock)
                            {
                                if (activeLocalWorkers > desiredLocalWorkers)
                                    return;
                            }

                            if (!scheduler.TryTakeForLocal(out var item) || item is null)
                            {
                                if (Volatile.Read(ref aliveRemoteNodeCount) <= 0 && scheduler.IsEmpty)
                                    break;
                                await Task.Delay(120, ct).ContinueWith(_ => { });
                                continue;
                            }

                            if (!EnsureDiskSpaceForPath(item.OutputPath))
                            {
                                scheduler.ReturnToLocalOnly(item);
                                break;
                            }

                            var success = await TranscodeEngine.TranscodeItemAsync(item, _config, AppendConsoleLine, ct, ReserveOutput, pauseCtrl);
                            if (item.State == QueueItemState.Skipped) Interlocked.Increment(ref skipped);
                            else if (success) Interlocked.Increment(ref ok);
                            else if (!ct.IsCancellationRequested) Interlocked.Increment(ref failed);

                            Interlocked.Increment(ref finished);
                            RefreshOverallProgressUi();
                        }
                    }
                    finally
                    {
                        lock (workerLock)
                        {
                            if (activeLocalWorkers > 0)
                                activeLocalWorkers--;
                        }
                    }
                }

                async Task RunSingleNodeWorkerAsync(RemoteNodeRuntimeState ns)
                {
                    try
                    {
                        while (!ct.IsCancellationRequested && !ns.Tripped)
                        {
                            try { await pauseCtrl.WaitIfPausedAsync(ct); }
                            catch (OperationCanceledException) { break; }
                            if (!EnsureDiskSpaceForPath(initialProbePath)) break;

                            var liveNode = ResolveLiveNode(ns);
                            lock (workerLock)
                            {
                                if (!liveNode.Enabled || ns.ActiveWorkers > ns.DesiredWorkers)
                                    return;
                            }

                            if (!scheduler.TryTakeForRemote(it => RemoteNodeEngine.CanHandleSource(it, _config, liveNode), out var item) || item is null)
                                break;

                            var outcome = await RemoteNodeEngine.TranscodeItemAsync(item, _config, liveNode, AppendConsoleLine, ct, ReserveOutput, pauseCtrl);
                            if (outcome == MacTranscodeOutcome.InfraFailed && !ct.IsCancellationRequested)
                            {
                                var errText = item.ErrorMessage;
                                if (liveNode.NodeType == "mac_ssh") MaybeLogMacBinaryHint(errText);
                                if (useLocal)
                                {
                                    item.ProgressPercent = 0;
                                    item.ErrorMessage = string.Empty;
                                    item.SpeedInfo = string.Empty;
                                    item.State = QueueItemState.Waiting;
                                    if (Volatile.Read(ref aliveRemoteNodeCount) > 1)
                                        scheduler.ReturnToShared(item);
                                    else
                                        scheduler.ReturnToLocalOnly(item);
                                    AppendConsoleLine(LocalizationManager.T("LocMsgNodeRequeue", liveNode.Name, item.FileName, errText));

                                    SyncClusterWorkers(isLiveUpdate: true);
                                    if (Interlocked.Increment(ref ns.InfraErrs) >= 2)
                                    {
                                        ns.Tripped = true;
                                        AppendConsoleLine(LocalizationManager.T("LocMsgNodeCircuitBreak", liveNode.Name, errText));
                                        UpdateClusterBanner(logLiveChange: false);
                                        break;
                                    }
                                    continue;
                                }

                                if (Interlocked.Increment(ref ns.InfraErrs) >= 2)
                                {
                                    ns.Tripped = true;
                                    AppendConsoleLine(LocalizationManager.T("LocMsgNodeCircuitBreak", liveNode.Name, errText));
                                    item.ProgressPercent = 0;
                                    item.ErrorMessage = string.Empty;
                                    item.SpeedInfo = string.Empty;
                                    item.State = QueueItemState.Waiting;
                                    scheduler.ReturnToShared(item);
                                    UpdateClusterBanner(logLiveChange: false);
                                    break;
                                }
                                Interlocked.Increment(ref failed);
                            }
                            else if (outcome == MacTranscodeOutcome.Skipped)
                            {
                                Interlocked.Increment(ref skipped);
                                Interlocked.Exchange(ref ns.InfraErrs, 0);
                            }
                            else if (outcome == MacTranscodeOutcome.Success)
                            {
                                Interlocked.Increment(ref ok);
                                Interlocked.Exchange(ref ns.InfraErrs, 0);
                            }
                            else if (!ct.IsCancellationRequested)
                            {
                                if (liveNode.NodeType == "mac_ssh") MaybeLogMacBinaryHint(item.ErrorMessage);
                                Interlocked.Increment(ref failed);
                            }

                            Interlocked.Increment(ref finished);
                            RefreshOverallProgressUi();
                        }
                    }
                    finally
                    {
                        lock (workerLock)
                        {
                            if (ns.ActiveWorkers > 0)
                            {
                                ns.ActiveWorkers--;
                                if (ns.ActiveWorkers == 0)
                                    aliveRemoteNodeCount = Math.Max(0, aliveRemoteNodeCount - 1);
                            }
                            if (!useLocal && aliveRemoteNodeCount <= 0 && !scheduler.IsEmpty && !ct.IsCancellationRequested)
                                stoppedByInfra = true;
                        }
                    }
                }

                void SyncClusterWorkers(bool isLiveUpdate, bool forceBannerRefresh = false)
                {
                    if (isLiveUpdate && useLocal)
                        ApplyLiveLocalPriorityIfChanged(logWhenChanged: true);

                    var anyChanged = false;
                    lock (workerLock)
                    {
                        var stop = runLoopClosing || ct.IsCancellationRequested || Volatile.Read(ref stoppedByDiskGuard) == 1;
                        if (stop)
                            return;

                        var totalNow = Volatile.Read(ref total);
                        var remainingTotal = scheduler.RemainingTotalCount;
                        var remainingShared = scheduler.RemainingSharedCount;

                        if (useLocal)
                        {
                            var nextLocal = Math.Min(Math.Clamp(_config.LocalConcurrency, 1, 4), totalNow);
                            if (nextLocal != desiredLocalWorkers)
                            {
                                desiredLocalWorkers = nextLocal;
                                anyChanged = true;
                            }
                            var localToSpawn = MultiNodeScheduler.ComputeSpawnCount(desiredLocalWorkers, activeLocalWorkers, remainingTotal, stop);
                            if (localToSpawn > 0)
                            {
                                activeLocalWorkers += localToSpawn;
                                for (var i = 0; i < localToSpawn; i++)
                                    workerTasks.Add(Task.Run(RunLocalWorkerAsync));
                            }
                        }

                        foreach (var ns in nodeStates)
                        {
                            var live = ResolveLiveNode(ns);
                            var nextNode = (ns.Tripped || ns.HasZeroMatchAtStart || !live.Enabled)
                                ? 0
                                : Math.Min(Math.Clamp(live.Concurrency, 1, 4), totalNow);
                            if (nextNode != ns.DesiredWorkers)
                            {
                                ns.DesiredWorkers = nextNode;
                                anyChanged = true;
                            }
                            var nodeToSpawn = MultiNodeScheduler.ComputeSpawnCount(ns.DesiredWorkers, ns.ActiveWorkers, remainingShared, stop);
                            if (nodeToSpawn > 0)
                            {
                                if (ns.ActiveWorkers == 0)
                                    aliveRemoteNodeCount++;
                                ns.ActiveWorkers += nodeToSpawn;
                                for (var i = 0; i < nodeToSpawn; i++)
                                    workerTasks.Add(Task.Run(() => RunSingleNodeWorkerAsync(ns)));
                            }
                        }
                    }

                    if (anyChanged || !isLiveUpdate || forceBannerRefresh)
                        UpdateClusterBanner(logLiveChange: isLiveUpdate && anyChanged, forceUiRefresh: forceBannerRefresh);
                }

                int EnqueueClusterItems(IReadOnlyList<QueueItem> newItems)
                {
                    int merged;
                    int newTotal;
                    lock (workerLock)
                    {
                        if (runLoopClosing || ct.IsCancellationRequested || Volatile.Read(ref stoppedByDiskGuard) == 1)
                            return 0;

                        merged = scheduler.EnqueueRange(newItems);
                        if (merged <= 0)
                            return 0;

                        newTotal = Interlocked.Add(ref total, merged);
                        foreach (var ns in nodeStates)
                        {
                            if (ns.HasZeroMatchAtStart && !ns.Tripped)
                            {
                                var live = ResolveLiveNode(ns);
                                if (live.Enabled && newItems.Any(it => RemoteNodeEngine.CanHandleSource(it, _config, live)))
                                    ns.HasZeroMatchAtStart = false;
                            }
                        }
                    }

                    AppendConsoleLine(LocalizationManager.T("LocMsgLiveQueueMerged", merged, newTotal));
                    RefreshOverallProgressUi();
                    SyncClusterWorkers(isLiveUpdate: true, forceBannerRefresh: true);
                    return merged;
                }

                if (useLocal && nodeStates.Count == 0)
                    AppendConsoleLine(LocalizationManager.T("LocMsgClusterFallbackLocal"));
                else if (useLocal)
                    AppendConsoleLine(LocalizationManager.T("LocMsgDualSizePolicy"));

                SyncClusterWorkers(isLiveUpdate: false);
                _onLiveRunConfigChanged = () => SyncClusterWorkers(isLiveUpdate: true);
                _onLiveQueueItemsAdded = EnqueueClusterItems;
                await AwaitAllDynamicWorkersAsync();

                if (Volatile.Read(ref stoppedByDiskGuard) == 1)
                    OverallStatusText.Text = diskLowMsg;
                else if (!useLocal && stoppedByInfra)
                    OverallStatusText.Text = LocalizationManager.T("LocMsgClusterStoppedInfra", ok, skipped, failed);
                else if (ct.IsCancellationRequested)
                    OverallStatusText.Text = LocalizationManager.T("LocMsgStoppedSummary", ok, skipped, failed);
                else
                    OverallStatusText.Text = LocalizationManager.T("LocMsgAllDoneSummary", ok, skipped, failed);
            }
            else
            {
                var workQueue = new ConcurrentQueue<QueueItem>(targets);
                var desiredLocalWorkers = Math.Min(Math.Clamp(_config.LocalConcurrency, 1, 4), total);
                var activeLocalWorkers = 0;

                void UpdateLocalBanner(bool logLiveChange)
                {
                    var cnt = Volatile.Read(ref desiredLocalWorkers);
                    var totalNow = Volatile.Read(ref total);
                    var nodeLabel = LocalizationManager.T("LocMsgNodeLocal", _config.ProcessPriority);
                    if (logLiveChange)
                        AppendConsoleLine(LocalizationManager.T("LocMsgLiveConfigUpdated", $"NV×{cnt}"));
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (!_isEncoding || ct.IsCancellationRequested) return;
                        SetActiveEncodingStatus(
                            LocalizationManager.T("LocMsgLocalRunningMulti", cnt, totalNow),
                            LocalizationManager.T("LocMsgLocalStatusBar", nodeLabel));
                    });
                }

                async Task RunLocalPoolWorkerAsync()
                {
                    try
                    {
                        while (!ct.IsCancellationRequested)
                        {
                            try { await pauseCtrl.WaitIfPausedAsync(ct); }
                            catch (OperationCanceledException) { break; }
                            if (!EnsureDiskSpaceForPath(initialProbePath)) break;

                            lock (workerLock)
                            {
                                if (activeLocalWorkers > desiredLocalWorkers)
                                    return;
                            }

                            if (!workQueue.TryDequeue(out var item))
                                break;
                            if (!EnsureDiskSpaceForPath(item.OutputPath)) break;

                            var curCnt = Volatile.Read(ref desiredLocalWorkers);
                            if (curCnt == 1)
                            {
                                var nodeLabel = LocalizationManager.T("LocMsgNodeLocal", _config.ProcessPriority);
                                var totalNow = Volatile.Read(ref total);
                                var idxShown = Math.Min(totalNow, Volatile.Read(ref finished) + 1);
                                _ = Dispatcher.BeginInvoke(() =>
                                {
                                    if (_isEncoding && !ct.IsCancellationRequested)
                                        SetActiveEncodingStatus(
                                            $"[{nodeLabel}] [{idxShown}/{totalNow}] {item.FileName}",
                                            LocalizationManager.T("LocMsgLocalStatusBar", nodeLabel));
                                });
                            }

                            var success = await TranscodeEngine.TranscodeItemAsync(item, _config, AppendConsoleLine, ct, ReserveOutput, pauseCtrl);
                            if (item.State == QueueItemState.Skipped) Interlocked.Increment(ref skipped);
                            else if (success) Interlocked.Increment(ref ok);
                            else if (!ct.IsCancellationRequested) Interlocked.Increment(ref failed);

                            Interlocked.Increment(ref finished);
                            RefreshOverallProgressUi();
                        }
                    }
                    finally
                    {
                        lock (workerLock)
                        {
                            if (activeLocalWorkers > 0)
                                activeLocalWorkers--;
                        }
                    }
                }

                void SyncLocalWorkers(bool isLiveUpdate, bool forceBannerRefresh = false)
                {
                    if (isLiveUpdate)
                        ApplyLiveLocalPriorityIfChanged(logWhenChanged: true);

                    var changed = false;
                    lock (workerLock)
                    {
                        var stop = runLoopClosing || ct.IsCancellationRequested || Volatile.Read(ref stoppedByDiskGuard) == 1;
                        if (stop)
                            return;
                        var totalNow = Volatile.Read(ref total);
                        var nextLocal = Math.Min(Math.Clamp(_config.LocalConcurrency, 1, 4), totalNow);
                        if (nextLocal != desiredLocalWorkers)
                        {
                            desiredLocalWorkers = nextLocal;
                            changed = true;
                        }
                        var toSpawn = MultiNodeScheduler.ComputeSpawnCount(desiredLocalWorkers, activeLocalWorkers, workQueue.Count, stop);
                        if (toSpawn > 0)
                        {
                            activeLocalWorkers += toSpawn;
                            for (var i = 0; i < toSpawn; i++)
                                workerTasks.Add(Task.Run(RunLocalPoolWorkerAsync));
                        }
                    }
                    if (changed || !isLiveUpdate || forceBannerRefresh)
                        UpdateLocalBanner(logLiveChange: isLiveUpdate && changed);
                }

                int EnqueueLocalItems(IReadOnlyList<QueueItem> newItems)
                {
                    int merged;
                    int newTotal;
                    lock (workerLock)
                    {
                        if (runLoopClosing || ct.IsCancellationRequested || Volatile.Read(ref stoppedByDiskGuard) == 1)
                            return 0;

                        foreach (var item in newItems)
                            workQueue.Enqueue(item);
                        merged = newItems.Count;
                        if (merged <= 0)
                            return 0;
                        newTotal = Interlocked.Add(ref total, merged);
                    }

                    AppendConsoleLine(LocalizationManager.T("LocMsgLiveQueueMerged", merged, newTotal));
                    RefreshOverallProgressUi();
                    SyncLocalWorkers(isLiveUpdate: true, forceBannerRefresh: true);
                    return merged;
                }

                SyncLocalWorkers(isLiveUpdate: false);
                _onLiveRunConfigChanged = () => SyncLocalWorkers(isLiveUpdate: true);
                _onLiveQueueItemsAdded = EnqueueLocalItems;
                await AwaitAllDynamicWorkersAsync();

                if (Volatile.Read(ref stoppedByDiskGuard) == 1)
                    OverallStatusText.Text = diskLowMsg;
                else if (ct.IsCancellationRequested)
                    OverallStatusText.Text = LocalizationManager.T("LocMsgStoppedSummary", ok, skipped, failed);
                else
                    OverallStatusText.Text = LocalizationManager.T("LocMsgAllDoneSummary", ok, skipped, failed);
            }
            wasCanceled = ct.IsCancellationRequested;
        }
        finally
        {
            diskWatchCts.Cancel();
            try { await diskWatchTask; } catch { }
            _onLiveQueueItemsAdded = null;
            _onLiveRunConfigChanged = null;
            SetEncodingUiState(false);
            _pauseCtrl = null;
            _cts?.Dispose();
            _cts = null;
            StatusBarText.Text = Volatile.Read(ref stoppedByDiskGuard) == 1 ? diskLowMsg : LocalizationManager.T("LocStatusReady");
            UpdateQueueStats();
            UpdateOverallSizeSummary(showAfterComplete: true);
            RefreshDiskFreeLiveText();
            FlushPersistQueueSync();
        }

        if (!wasCanceled && !stoppedByInfra && Volatile.Read(ref stoppedByDiskGuard) == 0 && total > 0)
            HandleQueueCompletedAction(ok, skipped, failed);
    }

    private void HandleQueueCompletedAction(int ok, int skipped, int failed)
    {
        var action = PostQueueActionService.NormalizeAction(_config.QueueCompletedAction);
        if (action == "none")
            return;

        var summary = LocalizationManager.T("LocTrayDoneBody", ok, skipped, failed);
        if (action == "notify")
        {
            _trayIcon?.ShowCompletionNotification(LocalizationManager.T("LocTrayDoneTitle"), summary);
            return;
        }

        if (!PostQueueActionService.RequiresCountdown(action))
            return;

        var actionDisplay = PostQueueActionService.GetActionDisplayName(action);
        if (!IsVisible)
            _trayIcon?.ShowCompletionNotification(LocalizationManager.T("LocTrayDoneTitle"), summary);

        var isDark = !string.Equals(_config.Theme, "Light", StringComparison.OrdinalIgnoreCase);
        var dlg = new PostQueueActionDialog(isDark, summary, actionDisplay, 30);
        if (IsVisible)
            dlg.Owner = this;

        _ = dlg.ShowDialog();
        if (!dlg.Confirmed)
        {
            var cancelMsg = LocalizationManager.T("LocMsgWhenDoneCanceled", actionDisplay);
            AppendConsoleLine(cancelMsg);
            StatusBarText.Text = cancelMsg;
            return;
        }

        AppendConsoleLine(LocalizationManager.T("LocMsgWhenDoneExec", actionDisplay));
        try
        {
            PostQueueActionService.ExecutePowerAction(action, ExitFromTray);
        }
        catch (Exception ex)
        {
            var errMsg = LocalizationManager.T("LocMsgWhenDoneFailed", actionDisplay, ex.Message);
            AppendConsoleLine(errMsg);
            StatusBarText.Text = errMsg;
        }
    }

    private void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        if (!_isEncoding || _cts is null) return;
        BtnStop.IsEnabled = false;
        BtnInstantPause.IsEnabled = false;
        StatusBarText.Text = LocalizationManager.T("LocMsgStopping");
        _pauseCtrl?.ReleaseForCancel();
        _cts.Cancel();
    }

    private void BtnClearDone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _queue.Where(q => q.State is QueueItemState.Completed or QueueItemState.Skipped).ToList())
        {
            item.StateChanged -= OnQueueItemStateChanged;
            _queue.Remove(item);
        }
        UpdateQueueStats();
        UpdateOverallSizeSummary(_showOverallSizeSummary);
    }

    private void BtnClearAll_Click(object sender, RoutedEventArgs e)
    {
        if (_isEncoding)
        {
            MessageBox.Show(this, LocalizationManager.T("LocMsgStopBeforeClear"), LocalizationManager.T("LocDlgInfoTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        foreach (var item in _queue)
            item.StateChanged -= OnQueueItemStateChanged;
        _queue.Clear();
        _showOverallSizeSummary = false;
        OverallSizeSummaryBorder.Visibility = Visibility.Collapsed;
        OverallProgressBar.Value = 0;
        OverallProgressText.Text = "0 / 0";
        OverallStatusText.Text = LocalizationManager.T("LocOverallReady");
        UpdateQueueStats();
        FlushPersistQueueSync();
    }

    private void MenuRemoveSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = QueueGrid.SelectedItems.Cast<QueueItem>()
            .Where(q => q.State is not (QueueItemState.EncodingHw or QueueItemState.EncodingSw or QueueItemState.EncodingMac or QueueItemState.Paused))
            .ToList();
        foreach (var item in selected)
        {
            item.StateChanged -= OnQueueItemStateChanged;
            _queue.Remove(item);
        }
        UpdateQueueStats();
    }

    private void MenuRetryFailed_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _queue.Where(q => q.State is QueueItemState.Failed or QueueItemState.Canceled))
        {
            item.State = QueueItemState.Waiting;
            item.ProgressPercent = 0;
            item.ErrorMessage = string.Empty;
            item.SpeedInfo = string.Empty;
        }
        RefreshWaitingOutputPaths();
        UpdateQueueStats();
    }

    private void MenuCopyErrors_Click(object sender, RoutedEventArgs e)
    {
        var errors = _queue.Where(q => q.State == QueueItemState.Failed)
            .Select(q => $"{q.FileName}: {q.ErrorMessage}")
            .ToList();
        if (errors.Count == 0)
        {
            StatusBarText.Text = LocalizationManager.T("LocMsgNoFailedErrors");
            return;
        }
        Clipboard.SetText(string.Join(Environment.NewLine, errors));
        StatusBarText.Text = LocalizationManager.T("LocMsgCopiedErrors", errors.Count);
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
        lock (_consoleLock)
        {
            _consoleLines.Enqueue(line);
            while (_consoleLines.Count > MaxConsoleLines)
                _consoleLines.Dequeue();
            _consoleDirty = true;
        }
    }

    private void FlushConsoleToUi(bool force)
    {
        if (!force && (!_consoleDirty || !ConsoleExpander.IsExpanded))
            return;

        string text;
        lock (_consoleLock)
        {
            if (!_consoleDirty && !force)
                return;
            _consoleDirty = false;
            text = string.Join(Environment.NewLine, _consoleLines);
        }

        ConsoleOutputBox.Text = text;
        if (!ConsoleOutputBox.IsKeyboardFocusWithin)
            ConsoleOutputBox.ScrollToEnd();
    }

    private void ConsoleExpander_Expanded(object sender, RoutedEventArgs e)
        => FlushConsoleToUi(force: true);

    private void PresetBalanced720p_Click(object sender, RoutedEventArgs e)
    {
        ApplyVideoPreset("hevc", "P4", 26, 8, true, 1280, 720, false, true, true, 160, "stereo");
        StatusBarText.Text = LocalizationManager.T("LocMsgPresetApplied", LocalizationManager.T("LocPresetBalanced"));
    }

    private void Preset1080p_Click(object sender, RoutedEventArgs e)
    {
        ApplyVideoPreset("hevc", "P5", 24, 10, true, 1920, 1080, false, true, true, 192, "stereo");
        StatusBarText.Text = LocalizationManager.T("LocMsgPresetApplied", LocalizationManager.T("LocPreset1080p"));
    }

    private void PresetSmall_Click(object sender, RoutedEventArgs e)
    {
        ApplyVideoPreset("hevc", "P3", 29, 8, true, 1280, 720, false, true, true, 128, "stereo");
        StatusBarText.Text = LocalizationManager.T("LocMsgPresetApplied", LocalizationManager.T("LocPresetSmall"));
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
        var dlg = new OpenFolderDialog { Title = LocalizationManager.T("LocDlgOutputRoot") };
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
            Title = LocalizationManager.T("LocDlgSelectNvenc"),
            Filter = "NVEncC|NVEncC64.exe;*.exe|All|*.*"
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

    private void UpdateOverallSizeSummary(bool showAfterComplete)
    {
        _showOverallSizeSummary = showAfterComplete;
        if (!showAfterComplete)
        {
            OverallSizeSummaryBorder.Visibility = Visibility.Collapsed;
            return;
        }

        var (hasData, _, totalIn, totalOut, saved, deltaPct, isSmaller) = PathNamingService.CalculateTotalSizeSummary(_queue);
        if (!hasData)
        {
            OverallSizeSummaryBorder.Visibility = Visibility.Collapsed;
            return;
        }

        OverallSizeSummaryText.Text = LocalizationManager.T(
            "LocOverallSizeLabel",
            PathNamingService.FormatBytes(totalIn),
            PathNamingService.FormatBytes(totalOut));
        var absPct = Math.Abs(deltaPct).ToString("0.#");
        var diffStr = PathNamingService.FormatBytes(Math.Abs(saved));
        OverallSizeDeltaText.Text = LocalizationManager.T(
            isSmaller ? "LocOverallSizeSaved" : "LocOverallSizeGrew",
            absPct,
            diffStr);

        var accent = isSmaller ? "#10B981" : "#F59E0B";
        var fg = isSmaller ? "#059669" : "#D97706";
        var bgOuter = isSmaller ? "#1A10B981" : "#1AF59E0B";
        var bgInner = isSmaller ? "#2B10B981" : "#2BF59E0B";
        OverallSizeSummaryBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(bgOuter));
        OverallSizeSummaryBorder.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(isSmaller ? "#4010B981" : "#40F59E0B"));
        OverallSizeDeltaPill.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(bgInner));
        OverallSizeDeltaText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(fg));
        _ = accent;
        OverallSizeSummaryBorder.Visibility = Visibility.Visible;
    }

    private void RefreshDiskFreeLiveText()
    {
        if (TxtDiskFreeLive is null) return;
        var probePath = PathNamingService.GetOutputRootBase(_config);
        if (DiskSpaceGuardService.TryGetFreeBytes(probePath, out var freeBytes, out var rootLabel))
        {
            var freeGb = freeBytes / (1024.0 * 1024.0 * 1024.0);
            TxtDiskFreeLive.Text = LocalizationManager.T("LocDiskFreeLive", rootLabel, freeGb.ToString("0.1"));
        }
        else
        {
            TxtDiskFreeLive.Text = string.Empty;
        }
    }

    private void MonitorApiConfig_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        _config.EnableMonitorApi = ChkEnableMonitorApi.IsChecked == true;
        if (int.TryParse(TxtMonitorApiPort.Text.Trim(), out var mp))
            _config.MonitorApiPort = mp;
        _config.MonitorApiToken = TxtMonitorApiToken.Text.Trim();
        try { _config.Save(); } catch { }
        RestartMonitorApiServer();
    }

    private void RestartMonitorApiServer()
    {
        _monitorServer?.Dispose();
        _monitorServer = null;

        if (!_config.EnableMonitorApi)
        {
            if (TxtMonitorApiUrls is not null)
                TxtMonitorApiUrls.Text = "-";
            return;
        }

        var server = new MonitorApiServer(BuildMonitorSnapshot, BuildMonitorQueue, GetConsoleTailLines, HandleMonitorControl, _config.MonitorApiToken);
        if (server.Start(_config.MonitorApiPort, out var err))
        {
            _monitorServer = server;
            var urls = MonitorApiServer.GetLanAddresses(server.Port);
            if (TxtMonitorApiUrls is not null)
                TxtMonitorApiUrls.Text = LocalizationManager.T("LocMsgMonitorStarted", string.Join(" · ", urls));
        }
        else
        {
            server.Dispose();
            if (TxtMonitorApiUrls is not null)
                TxtMonitorApiUrls.Text = LocalizationManager.T("LocMsgMonitorFailed", err);
        }
    }

    private MonitorApiSnapshot BuildMonitorSnapshot()
    {
        if (!Dispatcher.CheckAccess())
            return Dispatcher.Invoke(BuildMonitorSnapshot);

        var (_, _, totalIn, totalOut, saved, deltaPct, isSmaller) = PathNamingService.CalculateTotalSizeSummary(_queue);
        var probePath = PathNamingService.GetOutputRootBase(_config);
        DiskSpaceGuardService.TryGetFreeBytes(probePath, out var freeBytes, out var rootLabel);
        var done = _queue.Count(i => i.State is QueueItemState.Completed or QueueItemState.Skipped or QueueItemState.Failed);
        var total = _queue.Count;
        return new MonitorApiSnapshot
        {
            IsEncoding = _isEncoding,
            IsPaused = _pauseCtrl?.IsInstantPaused == true,
            ExecutionMode = _config.ExecutionMode,
            OverallPercent = OverallProgressBar.Value,
            Finished = done,
            Total = total,
            Ok = _queue.Count(i => i.State == QueueItemState.Completed),
            Skipped = _queue.Count(i => i.State == QueueItemState.Skipped),
            Failed = _queue.Count(i => i.State == QueueItemState.Failed),
            StatusText = OverallStatusText.Text,
            TotalInputBytes = totalIn,
            TotalOutputBytes = totalOut,
            SavedBytes = saved,
            SizeDeltaPercent = deltaPct,
            SizeIsSmaller = isSmaller,
            DiskFreeGb = freeBytes / (1024.0 * 1024.0 * 1024.0),
            DiskRoot = rootLabel,
            DiskThresholdGb = _config.MinFreeDiskSpaceGb,
            DiskGuardEnabled = _config.EnableDiskSpaceGuard,
            GpuBanner = _lastGpuBanner,
            ActiveNodes = _config.RemoteNodes.Where(n => n.Enabled).Select(n => n.Name).ToList(),
            Nodes = _config.RemoteNodes.Select(n => new MonitorNodeDto
            {
                Id = n.Id,
                Name = n.Name,
                Enabled = n.Enabled,
                NodeType = n.NodeType,
                Host = n.Host,
                Port = n.Port,
                Concurrency = n.Concurrency
            }).ToList()
        };
    }

    private List<MonitorQueueDto> BuildMonitorQueue()
    {
        if (!Dispatcher.CheckAccess())
            return Dispatcher.Invoke(BuildMonitorQueue);

        return _queue.Select(q => new MonitorQueueDto
        {
            Id = q.Id,
            FileName = q.FileName,
            State = q.State.ToString(),
            Status = q.Status,
            Progress = q.ProgressPercent,
            SpeedInfo = q.SpeedInfo,
            InputBytes = q.InputBytes,
            OutputBytes = q.OutputBytes,
            SizeDeltaBadge = q.SizeDeltaBadge,
            AssignedNode = q.AssignedNode,
            IsSelected = q.IsSelected,
            ErrorMessage = q.ErrorMessage
        }).ToList();
    }

    private List<string> GetConsoleTailLines(int tail)
    {
        lock (_consoleLock)
            return _consoleLines.TakeLast(tail).ToList();
    }

    private bool HandleMonitorControl(string action, string? itemId)
    {
        switch (action)
        {
            case "start":
                _ = Dispatcher.BeginInvoke(() => { if (!_isEncoding) BtnStart_Click(this, new RoutedEventArgs()); });
                return true;
            case "pause":
                _ = Dispatcher.BeginInvoke(async () =>
                {
                    if (_isEncoding && _pauseCtrl is not null && !_pauseCtrl.IsInstantPaused)
                    {
                        await _pauseCtrl.SetInstantPausedAsync(true);
                        UpdateRunningPauseBanner();
                    }
                });
                return true;
            case "resume":
                _ = Dispatcher.BeginInvoke(async () =>
                {
                    if (_isEncoding && _pauseCtrl is not null && _pauseCtrl.IsInstantPaused)
                    {
                        await _pauseCtrl.SetInstantPausedAsync(false);
                        UpdateRunningPauseBanner();
                    }
                });
                return true;
            case "stop":
                _ = Dispatcher.BeginInvoke(() => { if (_isEncoding) BtnStop_Click(this, new RoutedEventArgs()); });
                return true;
            case "retry-failed":
                _ = Dispatcher.BeginInvoke(() => MenuRetryFailed_Click(this, new RoutedEventArgs()));
                return true;
            case "clear-done":
                _ = Dispatcher.BeginInvoke(() => BtnClearDone_Click(this, new RoutedEventArgs()));
                return true;
            case "toggle-item":
                if (string.IsNullOrWhiteSpace(itemId)) return false;
                return Dispatcher.Invoke(() =>
                {
                    var found = _queue.FirstOrDefault(q => q.Id == itemId);
                    if (found is null) return false;
                    found.IsSelected = !found.IsSelected;
                    UpdateQueueStats();
                    return true;
                });
            case "remove-item":
                if (string.IsNullOrWhiteSpace(itemId)) return false;
                return Dispatcher.Invoke(() =>
                {
                    var found = _queue.FirstOrDefault(q => q.Id == itemId);
                    if (found is null || found.State is QueueItemState.EncodingHw or QueueItemState.EncodingSw or QueueItemState.EncodingMac or QueueItemState.Paused)
                        return false;
                    found.StateChanged -= OnQueueItemStateChanged;
                    _queue.Remove(found);
                    UpdateQueueStats();
                    return true;
                });
            default:
                return false;
        }
    }

    private void BtnCopyMonitorUrl_Click(object sender, RoutedEventArgs e)
    {
        var urls = MonitorApiServer.GetLanAddresses(_monitorServer?.Port ?? _config.MonitorApiPort);
        var url = urls.FirstOrDefault() ?? $"http://127.0.0.1:{_config.MonitorApiPort}";
        Clipboard.SetText(url);
        StatusBarText.Text = LocalizationManager.T("LocMsgMonitorCopied", url);
    }

    private void BtnOpenMonitorWeb_Click(object sender, RoutedEventArgs e)
    {
        var port = _monitorServer?.Port ?? _config.MonitorApiPort;
        var tokenQuery = string.IsNullOrWhiteSpace(_config.MonitorApiToken) ? string.Empty : $"?token={Uri.EscapeDataString(_config.MonitorApiToken)}";
        Process.Start(new ProcessStartInfo { FileName = $"http://127.0.0.1:{port}/{tokenQuery}", UseShellExecute = true });
    }

    private RemoteServerNode? SelectedNode => LstRemoteNodes.SelectedItem as RemoteServerNode;

    private void UpdateNodeEditorFieldVisibility(string nodeType)
    {
        var isApi = string.Equals(nodeType, "fluxbrake_api", StringComparison.OrdinalIgnoreCase);
        LblNodeUser.Visibility = isApi ? Visibility.Collapsed : Visibility.Visible;
        TxtMacUser.Visibility = isApi ? Visibility.Collapsed : Visibility.Visible;
        LblNodeKey.Visibility = isApi ? Visibility.Collapsed : Visibility.Visible;
        TxtMacKey.Visibility = isApi ? Visibility.Collapsed : Visibility.Visible;
        LblNodeToken.Visibility = isApi ? Visibility.Visible : Visibility.Collapsed;
        TxtNodeApiToken.Visibility = isApi ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LoadSelectedNodeToEditor(RemoteServerNode? node)
    {
        _isLoadingNodeUi = true;
        try
        {
            if (node is null)
            {
                TxtNodeName.Text = string.Empty;
                CmbNodeType.SelectedValue = "mac_ssh";
                ChkNodeEnabled.IsChecked = false;
                TxtMacHost.Text = string.Empty;
                TxtMacPort.Text = "22";
                TxtMacUser.Text = string.Empty;
                TxtMacKey.Text = string.Empty;
                TxtNodeApiToken.Text = string.Empty;
                TxtMacWinSrc.Text = string.Empty;
                TxtMacSrc.Text = string.Empty;
                TxtMacWinOut.Text = string.Empty;
                TxtMacOut.Text = string.Empty;
                CmbMacTool.SelectedValue = "HandBrakeCLI";
                TxtMacToolPath.Text = string.Empty;
                CmbMacEncoder.SelectedValue = "vt_h265_10bit";
                CmbMacPreset.SelectedValue = "quality";
                SldMacQuality.Value = 60;
                LblMacQuality.Text = "60";
                CmbMacPriority.SelectedValue = "normal";
                CmbMacConcurrency.SelectedValue = "1";
                ChkMacLocalCache.IsChecked = true;
                ChkMacHwDecode.IsChecked = true;
                TxtMacExtraArgs.Text = string.Empty;
                UpdateNodeEditorFieldVisibility("mac_ssh");
                return;
            }

            TxtNodeName.Text = node.Name;
            CmbNodeType.SelectedValue = node.NodeType;
            ChkNodeEnabled.IsChecked = node.Enabled;
            TxtMacHost.Text = node.Host;
            TxtMacPort.Text = node.Port.ToString();
            TxtMacUser.Text = node.Username;
            TxtMacKey.Text = node.IdentityFile;
            TxtNodeApiToken.Text = node.ApiToken;
            TxtMacWinSrc.Text = node.WindowsSourcePrefix;
            TxtMacSrc.Text = node.RemoteSourcePrefix;
            TxtMacWinOut.Text = node.WindowsOutputPrefix;
            TxtMacOut.Text = node.RemoteOutputPrefix;
            CmbMacTool.SelectedValue = node.Tool;
            TxtMacToolPath.Text = node.ToolPath;
            CmbMacEncoder.SelectedValue = node.VideoEncoder;
            CmbMacPreset.SelectedValue = node.Preset;
            SldMacQuality.Value = Math.Clamp(node.Quality, 14, 85);
            LblMacQuality.Text = node.Quality.ToString();
            CmbMacPriority.SelectedValue = node.ProcessPriority;
            CmbMacConcurrency.SelectedValue = node.Concurrency.ToString();
            ChkMacLocalCache.IsChecked = node.UseLocalCache;
            ChkMacHwDecode.IsChecked = node.EnableHardwareDecode;
            TxtMacExtraArgs.Text = node.ExtraArgs;
            UpdateNodeEditorFieldVisibility(node.NodeType);
        }
        finally
        {
            _isLoadingNodeUi = false;
        }
    }

    private void SaveEditorToSelectedNode()
    {
        if (_isLoadingNodeUi) return;
        var node = SelectedNode;
        if (node is null) return;

        node.Name = string.IsNullOrWhiteSpace(TxtNodeName.Text) ? "Remote Node" : TxtNodeName.Text.Trim();
        if (CmbNodeType.SelectedValue is string nt) node.NodeType = nt;
        node.Enabled = ChkNodeEnabled.IsChecked == true;
        node.Host = TxtMacHost.Text.Trim();
        if (int.TryParse(TxtMacPort.Text.Trim(), out var port)) node.Port = port;
        node.Username = TxtMacUser.Text.Trim();
        node.IdentityFile = TxtMacKey.Text.Trim();
        node.ApiToken = TxtNodeApiToken.Text.Trim();
        node.WindowsSourcePrefix = TxtMacWinSrc.Text.Trim();
        node.RemoteSourcePrefix = TxtMacSrc.Text.Trim();
        node.WindowsOutputPrefix = TxtMacWinOut.Text.Trim();
        node.RemoteOutputPrefix = TxtMacOut.Text.Trim();
        if (CmbMacTool.SelectedValue is string mTool) node.Tool = mTool;
        node.ToolPath = TxtMacToolPath.Text.Trim();
        if (CmbMacEncoder.SelectedValue is string mEnc) node.VideoEncoder = mEnc;
        if (CmbMacPreset.SelectedValue is string mPre) node.Preset = mPre;
        node.Quality = (int)Math.Round(SldMacQuality.Value);
        if (CmbMacPriority.SelectedValue is string mPri) node.ProcessPriority = mPri;
        if (CmbMacConcurrency.SelectedValue is string mConcStr && int.TryParse(mConcStr, out var mConc))
            node.Concurrency = Math.Clamp(mConc, 1, 4);
        node.UseLocalCache = ChkMacLocalCache.IsChecked == true;
        node.EnableHardwareDecode = ChkMacHwDecode.IsChecked == true;
        node.ExtraArgs = TxtMacExtraArgs.Text.Trim();
        node.Normalize();
        LstRemoteNodes.Items.Refresh();
    }

    private void NodeEditor_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi || _isLoadingNodeUi) return;
        if (SelectedNode is null)
        {
            var created = RemoteServerNode.CreatePreset(CmbNodeType.SelectedValue as string ?? "mac_ssh");
            _remoteNodes.Add(created);
            LstRemoteNodes.SelectedItem = created;
        }
        SaveUiToConfig();
    }

    private void CmbNodeType_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingUi || _isLoadingNodeUi) return;
        var kind = CmbNodeType.SelectedValue as string ?? "mac_ssh";
        UpdateNodeEditorFieldVisibility(kind);
        if (kind == "fluxbrake_api" && TxtMacPort.Text.Trim() == "22")
            TxtMacPort.Text = "19821";
        else if (kind != "fluxbrake_api" && TxtMacPort.Text.Trim() == "19821")
            TxtMacPort.Text = "22";
        NodeEditor_Changed(sender, e);
    }

    private void LstRemoteNodes_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingUi) return;
        LoadSelectedNodeToEditor(SelectedNode);
    }

    private void NodeListEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        if (SelectedNode is not null)
        {
            _isLoadingNodeUi = true;
            ChkNodeEnabled.IsChecked = SelectedNode.Enabled;
            _isLoadingNodeUi = false;
        }
        SaveUiToConfig();
    }

    private void AddNodeByPreset(string kind)
    {
        var node = RemoteServerNode.CreatePreset(kind);
        node.Name = $"{node.Name} {_remoteNodes.Count + 1}";
        _remoteNodes.Add(node);
        LstRemoteNodes.SelectedItem = node;
        LoadSelectedNodeToEditor(node);
        SaveUiToConfig();
    }

    private void BtnAddMacNode_Click(object sender, RoutedEventArgs e) => AddNodeByPreset("mac_ssh");
    private void BtnAddLinuxNode_Click(object sender, RoutedEventArgs e) => AddNodeByPreset("linux_ssh");
    private void BtnAddApiNode_Click(object sender, RoutedEventArgs e) => AddNodeByPreset("fluxbrake_api");

    private void BtnDeleteNode_Click(object sender, RoutedEventArgs e)
    {
        var node = SelectedNode;
        if (node is null) return;
        _remoteNodes.Remove(node);
        if (_remoteNodes.Count > 0)
        {
            LstRemoteNodes.SelectedIndex = 0;
            LoadSelectedNodeToEditor(_remoteNodes[0]);
        }
        else
        {
            LoadSelectedNodeToEditor(null);
        }
        SaveUiToConfig();
    }

    private async void BtnTestAllNodes_Click(object sender, RoutedEventArgs e)
    {
        SaveUiToConfig();
        var targets = _remoteNodes.Where(n => n.Enabled).ToList();
        if (targets.Count == 0)
        {
            TxtMacTestResult.Text = LocalizationManager.T("LocAlertNodesNotReady");
            return;
        }
        BtnTestAllNodes.IsEnabled = false;
        BtnTestMac.IsEnabled = false;
        TxtMacTestResult.Text = LocalizationManager.T("LocMacTesting");
        try
        {
            var sb = new System.Text.StringBuilder();
            foreach (var node in targets)
            {
                var res = await RemoteNodeEngine.TestConnectionAsync(node);
                sb.AppendLine($"=== {node.Name} ({node.NodeType}) ===");
                sb.AppendLine(res);
                sb.AppendLine();
            }
            TxtMacTestResult.Text = sb.ToString().TrimEnd();
        }
        finally
        {
            BtnTestAllNodes.IsEnabled = true;
            BtnTestMac.IsEnabled = true;
        }
    }

    private async void BtnTestMac_Click(object sender, RoutedEventArgs e)
    {
        SaveUiToConfig();
        BtnTestMac.IsEnabled = false;
        TxtMacTestResult.Text = LocalizationManager.T("LocMacTesting");
        try
        {
            var target = SelectedNode ?? RemoteServerNode.FromMacRemoteConfig(_config.MacRemote);
            TxtMacTestResult.Text = await RemoteNodeEngine.TestConnectionAsync(target);
        }
        finally
        {
            BtnTestMac.IsEnabled = true;
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_forceExit)
        {
            if (string.Equals(_config.CloseBehavior, "minimize_to_tray", StringComparison.OrdinalIgnoreCase))
            {
                e.Cancel = true;
                HideToTray();
                return;
            }

            if (string.Equals(_config.CloseBehavior, "ask", StringComparison.OrdinalIgnoreCase))
            {
                var isDark = !string.Equals(_config.Theme, "Light", StringComparison.OrdinalIgnoreCase);
                var dlg = new CloseConfirmDialog(isDark) { Owner = this };
                _ = dlg.ShowDialog();
                if (dlg.Choice == CloseDialogChoice.Cancel)
                {
                    e.Cancel = true;
                    return;
                }

                if (dlg.RememberChoice)
                {
                    _config.CloseBehavior = dlg.Choice == CloseDialogChoice.MinimizeToTray ? "minimize_to_tray" : "exit";
                    var prev = _isLoadingUi;
                    _isLoadingUi = true;
                    CmbCloseBehavior.SelectedValue = _config.CloseBehavior;
                    _isLoadingUi = prev;
                    try { _config.Save(); } catch { }
                }

                if (dlg.Choice == CloseDialogChoice.MinimizeToTray)
                {
                    e.Cancel = true;
                    HideToTray();
                    return;
                }
            }
        }

        _consoleTimer.Stop();
        _monitorServer?.Dispose();
        _monitorServer = null;
        _pauseCtrl?.ReleaseForCancel();
        _cts?.Cancel();
        SaveUiToConfig();
        FlushPersistQueueSync();
        _trayIcon?.Dispose();
        _trayIcon = null;
    }

    private sealed class RemoteNodeRuntimeState(RemoteServerNode initial)
    {
        public string NodeId { get; } = initial.Id;
        public RemoteServerNode InitialSnapshot { get; } = initial;
        public int DesiredWorkers;
        public int ActiveWorkers;
        public int InfraErrs;
        public volatile bool Tripped;
        public bool HasZeroMatchAtStart;
    }
}
