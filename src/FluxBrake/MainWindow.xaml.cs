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
    private bool _isLoadingUi = true;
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
    private TrayIconService? _trayIcon;
    private CancellationTokenSource? _cts;
    private ProcessPauseController? _pauseCtrl;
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

        PopulateFontFamilies();
        LoadConfigToUi();
        _isLoadingUi = false;

        ThemeManager.ApplyFont(_config.FontFamily, _config.FontRendering, this);
        _trayIcon = new TrayIconService(Dispatcher, RestoreFromTray, TogglePauseFromTray, ExitFromTray);
        if (Application.Current is not null)
            Application.Current.SessionEnding += (_, _) => _forceExit = true;
        RefreshAllLocalizedUi();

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
        UpdateGpuBadgeText();
        RefreshEngineStatusText();
        RefreshReadinessAndGuide();
    }

    private void UpdateGpuBadgeText()
    {
        var banner = string.IsNullOrWhiteSpace(_lastGpuBanner)
            ? LocalizationManager.T("LocBadgeDetecting")
            : _lastGpuBanner;
        var concSuffix = _config.LocalConcurrency > 1 ? $" · ×{_config.LocalConcurrency}" : string.Empty;
        var fullText = $"{banner} · {_config.ProcessPriority}{concSuffix}";
        GpuBadgeText.Text = fullText;
        BtnEngineBadge.ToolTip = LocalizationManager.T("LocTipEngineBadge", fullText);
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
        var (macReady, macReason) = MacRemoteEngine.ValidateConfig(_config.MacRemote);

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
            ? LocalizationManager.T("LocGuideCheckMac")
            : $"{LocalizationManager.T("LocGuideCheckMac")} ({macReason})";

        // Contextual alert strip on Queue Workspace (most actionable first)
        var wasAlertVisible = SetupAlertBanner.Visibility == Visibility.Visible;
        if (_config.ExecutionMode is "remote_mac" or "dual_parallel" && !macReady)
        {
            _alertTargetSection = "mac";
            TxtAlertMessage.Text = LocalizationManager.T("LocAlertMacNotReady", macReason);
            BtnAlertPrimary.Content = LocalizationManager.T("LocAlertBtnFixMac");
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
        CmbMacConcurrency.SelectedValue = mac.Concurrency.ToString();
        ChkMacLocalCache.IsChecked = mac.UseLocalCache;
        ChkMacHwDecode.IsChecked = mac.EnableHardwareDecode;
        TxtMacExtraArgs.Text = mac.ExtraArgs;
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
        if (CmbMacConcurrency.SelectedValue is string mConcStr && int.TryParse(mConcStr, out var mConc)) mac.Concurrency = Math.Clamp(mConc, 1, 3);
        mac.UseLocalCache = ChkMacLocalCache.IsChecked == true;
        mac.EnableHardwareDecode = ChkMacHwDecode.IsChecked == true;
        mac.ExtraArgs = TxtMacExtraArgs.Text.Trim();

        try { _config.Save(); } catch { }
        UpdateNamingPreview();
        UpdateConfigSummaryPills();
        RefreshWaitingOutputPaths();
        RefreshEngineStatusText();
        UpdateGpuBadgeText();
        RefreshReadinessAndGuide();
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
        RefreshEngineStatusText();
        UpdateGpuBadgeText();
        RefreshReadinessAndGuide();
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

    private void BtnEngineBadge_Click(object sender, RoutedEventArgs e)
        => SetSettingsOpen(true, "general");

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
            _trayIcon?.UpdateState(_isEncoding, false, statusBar);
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
            if (!string.IsNullOrWhiteSpace(_activeStatusBarText))
                StatusBarText.Text = _activeStatusBarText;
            _trayIcon?.UpdateState(true, false, StatusBarText.Text);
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
        var existing = new HashSet<string>(_queue.Select(q => q.SourcePath), StringComparer.OrdinalIgnoreCase);

        int skippedInOut = 0;
        var scanned = await Task.Run(() => PathNamingService.ScanInputs(paths, _config, out skippedInOut));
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
        StatusBarText.Text = added.Count > 0
            ? LocalizationManager.T("LocMsgAddedProbing", added.Count, skipTip)
            : LocalizationManager.T("LocMsgNoneAdded", skipTip);

        if (added.Count == 0)
            return;

        await Task.Run(async () =>
        {
            foreach (var item in added)
            {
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
        StatusBarText.Text = LocalizationManager.T("LocMsgQueueReady", _queue.Count, skipTip);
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
        if (mode == "remote_mac")
        {
            var (macReady, macReason) = MacRemoteEngine.ValidateConfig(_config.MacRemote);
            if (!macReady)
            {
                MessageBox.Show(this,
                    LocalizationManager.T("LocAlertMacNotReady", macReason),
                    LocalizationManager.T("LocMsgMacConfigNotReadyTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                SetSettingsOpen(true, "mac");
                return;
            }
        }

        _cts = new CancellationTokenSource();
        _pauseCtrl = new ProcessPauseController();
        _pauseCtrl.StateChanged += () => Dispatcher.BeginInvoke(DispatcherPriority.Background, UpdateRunningPauseBanner);
        SetEncodingUiState(true);
        OverallProgressBar.Value = 0;
        OverallProgressText.Text = $"0 / {targets.Count}";

        var ok = 0;
        var skipped = 0;
        var failed = 0;
        var finished = 0;
        var total = targets.Count;
        var stoppedByInfra = false;
        var wasCanceled = false;
        var ct = _cts.Token;
        var pauseCtrl = _pauseCtrl;

        var reserveLock = new object();
        var reservedOutputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        (string FinalPath, bool ShouldSkip) ReserveOutput(QueueItem it)
        {
            lock (reserveLock)
                return PathNamingService.BuildOutputPath(it, _config, reservedOutputs);
        }

        var localWorkers = Math.Clamp(_config.LocalConcurrency, 1, 4);
        var macWorkers = Math.Clamp(_config.MacRemote.Concurrency, 1, 3);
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

        try
        {
            if (mode == "dual_parallel")
            {
                var (macReady, macReason) = MacRemoteEngine.ValidateConfig(_config.MacRemote);
                var scheduler = new DualParallelScheduler(targets);
                var macTaskCount = macReady ? Math.Min(macWorkers, total) : 0;
                var localTaskCount = Math.Min(localWorkers, total);
                var activeMacWorkers = macTaskCount;
                var macWorkerDone = macTaskCount == 0 ? 1 : 0;
                var macInfraErrors = 0;
                var macTripped = false;

                if (!macReady)
                {
                    AppendConsoleLine(LocalizationManager.T("LocMsgDualFallbackNotice", macReason));
                    SetActiveEncodingStatus(
                        localTaskCount > 1
                            ? LocalizationManager.T("LocMsgLocalRunningMulti", localTaskCount, total)
                            : LocalizationManager.T("LocMsgDualRunningLocalOnly", total),
                        LocalizationManager.T("LocMsgLocalStatusBar", LocalizationManager.T("LocMsgNodeLocal", _config.ProcessPriority)));
                }
                else
                {
                    AppendConsoleLine(LocalizationManager.T("LocMsgDualSizePolicy"));
                    SetActiveEncodingStatus(
                        (localTaskCount > 1 || macTaskCount > 1)
                            ? LocalizationManager.T("LocMsgDualRunningMulti", total, localTaskCount, macTaskCount)
                            : LocalizationManager.T("LocMsgDualRunning", total),
                        LocalizationManager.T("LocMsgDualStatusBar"));
                }

                async Task RunLocalWorkerAsync()
                {
                    while (!ct.IsCancellationRequested)
                    {
                        try { await pauseCtrl.WaitIfPausedAsync(ct); }
                        catch (OperationCanceledException) { break; }

                        if (!scheduler.TryTakeForLocal(out var item) || item is null)
                        {
                            if (Volatile.Read(ref macWorkerDone) == 1 && scheduler.IsEmpty)
                                break;
                            await Task.Delay(120, ct).ContinueWith(_ => { });
                            continue;
                        }

                        var success = await TranscodeEngine.TranscodeItemAsync(item, _config, AppendConsoleLine, ct, ReserveOutput, pauseCtrl);
                        if (item.State == QueueItemState.Skipped) Interlocked.Increment(ref skipped);
                        else if (success) Interlocked.Increment(ref ok);
                        else if (!ct.IsCancellationRequested) Interlocked.Increment(ref failed);

                        var doneNow = Interlocked.Increment(ref finished);
                        _ = Dispatcher.BeginInvoke(() =>
                        {
                            OverallProgressBar.Value = (double)doneNow / total * 100.0;
                            OverallProgressText.Text = $"{doneNow} / {total}";
                            UpdateQueueStats();
                        });
                    }
                }

                async Task RunMacWorkerAsync()
                {
                    try
                    {
                        while (!ct.IsCancellationRequested && !Volatile.Read(ref macTripped))
                        {
                            try { await pauseCtrl.WaitIfPausedAsync(ct); }
                            catch (OperationCanceledException) { break; }
                            if (!scheduler.TryTakeForMac(it => MacRemoteEngine.CanHandleSource(it, _config), out var item) || item is null)
                                break;

                            var outcome = await MacRemoteEngine.TranscodeItemAsync(item, _config, AppendConsoleLine, ct, ReserveOutput, pauseCtrl);
                            if (outcome == MacTranscodeOutcome.InfraFailed && !ct.IsCancellationRequested)
                            {
                                var errText = item.ErrorMessage;
                                MaybeLogMacBinaryHint(errText);
                                item.ProgressPercent = 0;
                                item.ErrorMessage = string.Empty;
                                item.SpeedInfo = string.Empty;
                                item.State = QueueItemState.Waiting;
                                scheduler.ReturnToLocalOnly(item);
                                AppendConsoleLine(LocalizationManager.T("LocMsgMacRequeue", item.FileName, errText));

                                var errs = Interlocked.Increment(ref macInfraErrors);
                                if (errs >= 2)
                                {
                                    Volatile.Write(ref macTripped, true);
                                    AppendConsoleLine(LocalizationManager.T("LocMsgMacCircuitBreak", errText));
                                    break;
                                }
                                continue;
                            }

                            if (outcome == MacTranscodeOutcome.Success || outcome == MacTranscodeOutcome.Skipped)
                                Interlocked.Exchange(ref macInfraErrors, 0);

                            if (outcome == MacTranscodeOutcome.Skipped) Interlocked.Increment(ref skipped);
                            else if (outcome == MacTranscodeOutcome.Success) Interlocked.Increment(ref ok);
                            else if (!ct.IsCancellationRequested)
                            {
                                MaybeLogMacBinaryHint(item.ErrorMessage);
                                Interlocked.Increment(ref failed);
                            }

                            var doneNow = Interlocked.Increment(ref finished);
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                OverallProgressBar.Value = (double)doneNow / total * 100.0;
                                OverallProgressText.Text = $"{doneNow} / {total}";
                                UpdateQueueStats();
                            });
                        }
                    }
                    finally
                    {
                        if (Interlocked.Decrement(ref activeMacWorkers) <= 0)
                            Volatile.Write(ref macWorkerDone, 1);
                    }
                }

                var workerTasks = new List<Task>();
                for (var w = 0; w < localTaskCount; w++)
                    workerTasks.Add(RunLocalWorkerAsync());
                for (var w = 0; w < macTaskCount; w++)
                    workerTasks.Add(RunMacWorkerAsync());
                await Task.WhenAll(workerTasks);

                OverallStatusText.Text = ct.IsCancellationRequested
                    ? LocalizationManager.T("LocMsgStoppedSummary", ok, skipped, failed)
                    : LocalizationManager.T("LocMsgAllDoneSummary", ok, skipped, failed);
            }
            else if (mode == "remote_mac")
            {
                var consecutiveInfra = 0;
                var macTaskCount = Math.Min(macWorkers, total);
                var nodeLabel = LocalizationManager.T("LocMsgNodeMac");

                if (macTaskCount == 1)
                {
                    for (var i = 0; i < total; i++)
                    {
                        if (ct.IsCancellationRequested) break;
                        try { await pauseCtrl.WaitIfPausedAsync(ct); }
                        catch (OperationCanceledException) { break; }
                        var item = targets[i];
                        SetActiveEncodingStatus(
                            $"[{nodeLabel}] [{i + 1}/{total}] {item.FileName}",
                            LocalizationManager.T("LocMsgLocalStatusBar", nodeLabel));

                        var outcome = await MacRemoteEngine.TranscodeItemAsync(item, _config, AppendConsoleLine, ct, ReserveOutput, pauseCtrl);
                        if (outcome == MacTranscodeOutcome.Skipped) { skipped++; consecutiveInfra = 0; }
                        else if (outcome == MacTranscodeOutcome.Success) { ok++; consecutiveInfra = 0; }
                        else if (!ct.IsCancellationRequested)
                        {
                            MaybeLogMacBinaryHint(item.ErrorMessage);
                            failed++;
                            if (outcome == MacTranscodeOutcome.InfraFailed)
                            {
                                consecutiveInfra++;
                                if (consecutiveInfra >= 3)
                                {
                                    stoppedByInfra = true;
                                    OverallProgressBar.Value = (double)(i + 1) / total * 100.0;
                                    OverallProgressText.Text = $"{i + 1} / {total}";
                                    UpdateQueueStats();
                                    break;
                                }
                            }
                            else
                            {
                                consecutiveInfra = 0;
                            }
                        }

                        OverallProgressBar.Value = (double)(i + 1) / total * 100.0;
                        OverallProgressText.Text = $"{i + 1} / {total}";
                        UpdateQueueStats();
                    }
                }
                else
                {
                    var workQueue = new ConcurrentQueue<QueueItem>(targets);
                    SetActiveEncodingStatus(
                        LocalizationManager.T("LocMsgMacRunningMulti", macTaskCount, total),
                        LocalizationManager.T("LocMsgLocalStatusBar", nodeLabel));

                    async Task RunMacPoolWorkerAsync()
                    {
                        while (!ct.IsCancellationRequested && !Volatile.Read(ref stoppedByInfra))
                        {
                            try { await pauseCtrl.WaitIfPausedAsync(ct); }
                            catch (OperationCanceledException) { break; }
                            if (!workQueue.TryDequeue(out var item))
                                break;

                            var outcome = await MacRemoteEngine.TranscodeItemAsync(item, _config, AppendConsoleLine, ct, ReserveOutput, pauseCtrl);
                            if (outcome == MacTranscodeOutcome.Skipped) { Interlocked.Increment(ref skipped); Interlocked.Exchange(ref consecutiveInfra, 0); }
                            else if (outcome == MacTranscodeOutcome.Success) { Interlocked.Increment(ref ok); Interlocked.Exchange(ref consecutiveInfra, 0); }
                            else if (!ct.IsCancellationRequested)
                            {
                                MaybeLogMacBinaryHint(item.ErrorMessage);
                                Interlocked.Increment(ref failed);
                                if (outcome == MacTranscodeOutcome.InfraFailed)
                                {
                                    if (Interlocked.Increment(ref consecutiveInfra) >= 3)
                                        Volatile.Write(ref stoppedByInfra, true);
                                }
                                else
                                {
                                    Interlocked.Exchange(ref consecutiveInfra, 0);
                                }
                            }

                            var doneNow = Interlocked.Increment(ref finished);
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                OverallProgressBar.Value = (double)doneNow / total * 100.0;
                                OverallProgressText.Text = $"{doneNow} / {total}";
                                UpdateQueueStats();
                            });
                        }
                    }

                    await Task.WhenAll(Enumerable.Range(0, macTaskCount).Select(_ => RunMacPoolWorkerAsync()));
                }

                if (stoppedByInfra)
                    OverallStatusText.Text = LocalizationManager.T("LocMsgMacStoppedInfra", ok, skipped, failed);
                else if (ct.IsCancellationRequested)
                    OverallStatusText.Text = LocalizationManager.T("LocMsgStoppedSummary", ok, skipped, failed);
                else
                    OverallStatusText.Text = LocalizationManager.T("LocMsgAllDoneSummary", ok, skipped, failed);
            }
            else
            {
                var localTaskCount = Math.Min(localWorkers, total);
                var nodeLabel = LocalizationManager.T("LocMsgNodeLocal", _config.ProcessPriority);

                if (localTaskCount == 1)
                {
                    for (var i = 0; i < total; i++)
                    {
                        if (ct.IsCancellationRequested) break;
                        try { await pauseCtrl.WaitIfPausedAsync(ct); }
                        catch (OperationCanceledException) { break; }
                        var item = targets[i];
                        SetActiveEncodingStatus(
                            $"[{nodeLabel}] [{i + 1}/{total}] {item.FileName}",
                            LocalizationManager.T("LocMsgLocalStatusBar", nodeLabel));

                        var success = await TranscodeEngine.TranscodeItemAsync(item, _config, AppendConsoleLine, ct, ReserveOutput, pauseCtrl);
                        if (item.State == QueueItemState.Skipped) skipped++;
                        else if (success) ok++;
                        else if (!ct.IsCancellationRequested) failed++;

                        OverallProgressBar.Value = (double)(i + 1) / total * 100.0;
                        OverallProgressText.Text = $"{i + 1} / {total}";
                        UpdateQueueStats();
                    }
                }
                else
                {
                    var workQueue = new ConcurrentQueue<QueueItem>(targets);
                    SetActiveEncodingStatus(
                        LocalizationManager.T("LocMsgLocalRunningMulti", localTaskCount, total),
                        LocalizationManager.T("LocMsgLocalStatusBar", nodeLabel));

                    async Task RunLocalPoolWorkerAsync()
                    {
                        while (!ct.IsCancellationRequested)
                        {
                            try { await pauseCtrl.WaitIfPausedAsync(ct); }
                            catch (OperationCanceledException) { break; }
                            if (!workQueue.TryDequeue(out var item))
                                break;

                            var success = await TranscodeEngine.TranscodeItemAsync(item, _config, AppendConsoleLine, ct, ReserveOutput, pauseCtrl);
                            if (item.State == QueueItemState.Skipped) Interlocked.Increment(ref skipped);
                            else if (success) Interlocked.Increment(ref ok);
                            else if (!ct.IsCancellationRequested) Interlocked.Increment(ref failed);

                            var doneNow = Interlocked.Increment(ref finished);
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                OverallProgressBar.Value = (double)doneNow / total * 100.0;
                                OverallProgressText.Text = $"{doneNow} / {total}";
                                UpdateQueueStats();
                            });
                        }
                    }

                    await Task.WhenAll(Enumerable.Range(0, localTaskCount).Select(_ => RunLocalPoolWorkerAsync()));
                }

                if (ct.IsCancellationRequested)
                    OverallStatusText.Text = LocalizationManager.T("LocMsgStoppedSummary", ok, skipped, failed);
                else
                    OverallStatusText.Text = LocalizationManager.T("LocMsgAllDoneSummary", ok, skipped, failed);
            }
            wasCanceled = ct.IsCancellationRequested;
        }
        finally
        {
            SetEncodingUiState(false);
            _pauseCtrl = null;
            _cts?.Dispose();
            _cts = null;
            StatusBarText.Text = LocalizationManager.T("LocStatusReady");
            UpdateQueueStats();
            FlushPersistQueueSync();
        }

        if (!wasCanceled && !stoppedByInfra && total > 0)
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

    private async void BtnTestMac_Click(object sender, RoutedEventArgs e)
    {
        SaveUiToConfig();
        BtnTestMac.IsEnabled = false;
        TxtMacTestResult.Text = LocalizationManager.T("LocMacTesting");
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
        _pauseCtrl?.ReleaseForCancel();
        _cts?.Cancel();
        SaveUiToConfig();
        FlushPersistQueueSync();
        _trayIcon?.Dispose();
        _trayIcon = null;
    }
}
