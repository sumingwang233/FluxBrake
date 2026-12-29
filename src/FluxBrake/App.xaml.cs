using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using FluxBrake.Models;
using FluxBrake.Services;

namespace FluxBrake;

public partial class App : Application
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    private const int AttachParentProcess = -1;

    private static readonly string CrashLogPath = Path.Combine(Path.GetTempPath(), "fluxbrake_error.log");
    private SingleInstanceGuard? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var isHeadless = e.Args.Any(a =>
            string.Equals(a, "--headless-batch", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "--selftest-features", StringComparison.OrdinalIgnoreCase));

        DispatcherUnhandledException += (_, args) =>
        {
            WriteCrashDiag(args.Exception);
            if (!isHeadless)
            {
                MessageBox.Show(
                    LocalizationManager.T("LocMsgUnhandled", args.Exception.Message, CrashLogPath),
                    LocalizationManager.T("LocDlgErrorTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            args.Handled = true;
            Shutdown(1);
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                WriteCrashDiag(ex);
        };

        if (e.Args.Any(a => string.Equals(a, "--selftest-features", StringComparison.OrdinalIgnoreCase)))
        {
            if (!Console.IsOutputRedirected) AttachConsole(AttachParentProcess);
            var code = RunFeatureSelfTest();
            Console.Out.Flush(); Console.Error.Flush(); Environment.Exit(code);
            return;
        }

        var headlessIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--headless-batch", StringComparison.OrdinalIgnoreCase));
        if (headlessIdx >= 0)
        {
            if (!Console.IsOutputRedirected) AttachConsole(AttachParentProcess);
            var exitCode = Task.Run(() => RunHeadlessBatchAsync(e.Args, headlessIdx)).GetAwaiter().GetResult();
            Console.Out.Flush(); Console.Error.Flush(); Environment.Exit(exitCode);
            return;
        }

        if (!SingleInstanceGuard.ShouldBypassCurrent(e.Args))
        {
            _singleInstance = SingleInstanceGuard.TryAcquire(
                out var alreadyRunning,
                onActivate: () => Dispatcher.BeginInvoke(() => (MainWindow as MainWindow)?.BringToFrontFromActivation()));
            if (alreadyRunning)
            {
                Shutdown(0);
                return;
            }
        }

        var cfg = AppConfig.Load();
        LocalizationManager.ApplyLanguage(cfg.Language);
        ThemeManager.ApplyTheme(cfg.Theme, null, cfg.BackgroundOpacity);
        ThemeManager.ApplyFont(cfg.FontFamily, cfg.FontRendering);

        var win = new MainWindow(e.Args, cfg);
        MainWindow = win;
        win.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstance?.Dispose();
        _singleInstance = null;
        base.OnExit(e);
    }

    private static int RunFeatureSelfTest()
    {
        var parityIssues = LocalizationManager.VerifyKeyParity();
        if (parityIssues.Count > 0)
        {
            foreach (var issue in parityIssues)
                Console.WriteLine($"[FAIL] i18n parity: {issue}");
            return 1;
        }
        LocalizationManager.ApplyLanguage("en-US");
        if (LocalizationManager.T("LocBtnStart") != "Start")
        {
            Console.WriteLine("[FAIL] en-US switch failed");
            return 1;
        }
        LocalizationManager.ApplyLanguage("zh-CN");
        if (LocalizationManager.T("LocBtnStart") != "开始编码")
        {
            Console.WriteLine("[FAIL] zh-CN switch failed");
            return 1;
        }
        Console.WriteLine("[TEST] LocalizationManager key parity & live switching OK");

        ThemeManager.ApplyTheme("Dark", null, 55);
        ThemeManager.ApplyTheme("Light", null, 82);
        ThemeManager.ApplyTheme("Dark", null, 100);
        ThemeManager.ApplyFont("auto", "display");
        var opDef = new AppConfig(); opDef.Normalize();
        var opLow = new AppConfig { BackgroundOpacity = 10 }; opLow.Normalize();
        var opHigh = new AppConfig { BackgroundOpacity = 150 }; opHigh.Normalize();
        var cLow = new AppConfig { LocalConcurrency = 0 }; cLow.MacRemote.Concurrency = 0; cLow.Normalize();
        var cHigh = new AppConfig { LocalConcurrency = 9 }; cHigh.MacRemote.Concurrency = 9; cHigh.Normalize();
        if (opDef.LocalConcurrency != 1 || cLow.LocalConcurrency != 1 || cHigh.LocalConcurrency != 4 ||
            opDef.MacRemote.Concurrency != 1 || cLow.MacRemote.Concurrency != 1 || cHigh.MacRemote.Concurrency != 3)
        {
            Console.WriteLine($"[FAIL] Concurrency clamp: local={cLow.LocalConcurrency}/{cHigh.LocalConcurrency} mac={cLow.MacRemote.Concurrency}/{cHigh.MacRemote.Concurrency}");
            return 1;
        }
        if (opDef.BackgroundOpacity != 82 || opLow.BackgroundOpacity != 35 || opHigh.BackgroundOpacity != 100)
        {
            Console.WriteLine($"[FAIL] BackgroundOpacity clamp: def={opDef.BackgroundOpacity} low={opLow.BackgroundOpacity} high={opHigh.BackgroundOpacity}");
            return 1;
        }
        Console.WriteLine("[TEST] ThemeManager Dark/Light/Dark & Font OK");

        var (ok1, mapped1, err1) = MacRemoteEngine.MapWindowsToMacPath(
            @"D:\Videos\Sub Folder\demo_clip.mp4",
            @"D:\Videos",
            "/Volumes/Videos");
        if (!ok1 || mapped1 != "/Volumes/Videos/Sub Folder/demo_clip.mp4")
        {
            Console.WriteLine($"[FAIL] Map1 ok={ok1} mapped={mapped1} err={err1}");
            return 1;
        }
        var (okMulti, mappedMulti, errMulti) = MacRemoteEngine.MapWindowsToMacPath(
            @"E:\Archive\demo.mp4",
            @"D:\Videos;E:\Archive",
            "/Volumes/Videos;/Volumes/Archive");
        if (!okMulti || mappedMulti != "/Volumes/Archive/demo.mp4")
        {
            Console.WriteLine($"[FAIL] MultiMap ok={okMulti} mapped={mappedMulti} err={errMulti}");
            return 1;
        }
        var (ok2, _, _) = MacRemoteEngine.MapWindowsToMacPath(
            @"F:\Other\demo.mp4",
            @"D:\Videos",
            "/Volumes/Videos");
        if (ok2)
        {
            Console.WriteLine("[FAIL] Map2 should reject unmapped root");
            return 1;
        }
        Console.WriteLine($"[TEST] MacPathMap single & multi-root OK: {mappedMulti}");

        // Regression test for 716/722 failure bug: missing folder mapping MUST be caught by ValidateConfig
        var incompleteMac = new MacRemoteConfig { Host = "mac.local", Username = "user" };
        var (readyBad, _) = MacRemoteEngine.ValidateConfig(incompleteMac);
        if (readyBad)
        {
            Console.WriteLine("[FAIL] ValidateConfig should reject empty folder prefixes");
            return 1;
        }
        var goodMac = new MacRemoteConfig
        {
            Host = "mac.local",
            Username = "user",
            WindowsSourcePrefix = @"D:\;E:\",
            MacSourcePrefix = "/Volumes/D;/Volumes/E",
            WindowsOutputPrefix = @"D:\Out;E:\Out",
            MacOutputPrefix = "/Volumes/D/Out;/Volumes/E/Out"
        };
        var (readyGood, readyErr) = MacRemoteEngine.ValidateConfig(goodMac);
        if (!readyGood)
        {
            Console.WriteLine($"[FAIL] ValidateConfig rejected valid config: {readyErr}");
            return 1;
        }
        Console.WriteLine("[TEST] MacRemoteEngine ValidateConfig regression OK");

        var cfg = new AppConfig();
        cfg.MacRemote.VideoEncoder = "vt_h265_10bit";
        cfg.MacRemote.Quality = 60;
        cfg.MacRemote.Preset = "quality";
        var item = new QueueItem
        {
            SourcePath = @"D:\Videos\it's [Sample]\demo.mkv",
            IsProbed = true,
            ProbeSucceeded = true,
            Width = 1920,
            Height = 1080,
            AudioCount = 1,
            AllAudioAac = false
        };
        item.State = QueueItemState.Waiting;
        LocalizationManager.ApplyLanguage("en-US");
        item.RefreshLocalizedStatus();
        if (item.Status != "Waiting")
        {
            Console.WriteLine($"[FAIL] Localized QueueItem status expected 'Waiting', got '{item.Status}'");
            return 1;
        }
        LocalizationManager.ApplyLanguage("zh-CN");
        item.RefreshLocalizedStatus();

        var cmd = MacRemoteEngine.BuildRemoteEncodeCommand(
            item, cfg,
            "/Volumes/Videos/it's [Sample]/demo.mkv",
            "/Volumes/Videos/Output/demo.fluxtmp.mp4",
            "/Volumes/Videos/Output/demo.mp4",
            "/Volumes/Videos/Output",
            "tok12345");
        if (!cmd.Contains("vt_h265_10bit") || !cmd.Contains("-q 60") || !cmd.Contains("--optimize") || !cmd.Contains("ca_aac") ||
            !cmd.Contains("--enable-hw-decoding videotoolbox") || !cmd.Contains("/tmp/fluxbrake_cache/tok12345") ||
            !cmd.Contains("/tmp/fluxbrake_pids/tok12345.pid") || !cmd.Contains("wait \"$ENC_PID\"") ||
            !cmd.Contains("trap 'rm -f \"$PID_FILE\"") || !cmd.Contains("SW decode"))
        {
            Console.WriteLine($"[FAIL] Unexpected Mac HandBrakeCLI command: {cmd}");
            return 1;
        }
        // Test ffmpeg zero-copy VideoToolbox + scale_vt + prio_speed + rotation fallback
        cfg.MacRemote.Tool = "ffmpeg";
        cfg.MacRemote.Preset = "speed";
        var ffCmd = MacRemoteEngine.BuildRemoteEncodeCommand(
            item, cfg, "/Volumes/Videos/demo.mkv", "/Volumes/Videos/Output/demo.fluxtmp.mp4", "/Volumes/Videos/Output/demo.mp4", "/Volumes/Videos/Output", "ff01");
        if (!ffCmd.Contains("-hwaccel videotoolbox") || !ffCmd.Contains("videotoolbox_vld") || !ffCmd.Contains("scale_vt=") ||
            !ffCmd.Contains("-allow_sw 0") || !ffCmd.Contains("-power_efficient 0") || !ffCmd.Contains("-prio_speed 1"))
        {
            Console.WriteLine($"[FAIL] Unexpected Mac ffmpeg command: {ffCmd}");
            return 1;
        }
        var rotItem = new QueueItem { SourcePath = @"D:\Videos\rot.mov", IsProbed = true, ProbeSucceeded = true, Width = 1920, Height = 1080, Rotation = 90 };
        var rotCmd = MacRemoteEngine.BuildRemoteEncodeCommand(
            rotItem, cfg, "/Volumes/Videos/rot.mov", "/Volumes/Videos/Output/rot.fluxtmp.mp4", "/Volumes/Videos/Output/rot.mp4", "/Volumes/Videos/Output", "ff02");
        if (rotCmd.Contains("videotoolbox_vld") || !rotCmd.Contains("scale="))
        {
            Console.WriteLine($"[FAIL] Rotated video should avoid videotoolbox_vld locked surface: {rotCmd}");
            return 1;
        }
        cfg.MacRemote.Tool = "HandBrakeCLI";
        cfg.MacRemote.Preset = "quality";
        Console.WriteLine("[TEST] MacRemoteEngine local cache, HW decode, scale_vt & QueueItemState OK");

        // Test QueueItem visual properties
        var visItem = new QueueItem { SourcePath = @"D:\Videos\vis.mp4", InputBytes = 1000, OutputBytes = 400, State = QueueItemState.Completed, SpeedInfo = "01:12" };
        if (!visItem.HasSizeVisual || !visItem.SizeIsSmaller || visItem.SizeDeltaBadge != "-60%" || Math.Abs(visItem.SizeBarFraction - 0.4) > 0.01 || visItem.SpeedBadgeKind != "done")
        {
            Console.WriteLine($"[FAIL] QueueItem visuals: delta={visItem.SizeDeltaBadge} bar={visItem.SizeBarFraction} kind={visItem.SpeedBadgeKind}");
            return 1;
        }
        visItem.OutputBytes = 1200;
        if (visItem.SizeIsSmaller || visItem.SizeDeltaBadge != "+20%")
        {
            Console.WriteLine($"[FAIL] QueueItem growth visuals: smaller={visItem.SizeIsSmaller} delta={visItem.SizeDeltaBadge}");
            return 1;
        }
        visItem.State = QueueItemState.Failed;
        visItem.ErrorMessage = "codec error";
        visItem.SpeedInfo = string.Empty;
        if (!visItem.IsFailed || visItem.HasSpeedBadge || visItem.SourceNameTooltip != "codec error" || visItem.SpeedBadgeKind == "error")
        {
            Console.WriteLine($"[FAIL] QueueItem failed state mismatch: isFailed={visItem.IsFailed} hasSpeed={visItem.HasSpeedBadge} tip={visItem.SourceNameTooltip} kind={visItem.SpeedBadgeKind}");
            return 1;
        }
        visItem.State = QueueItemState.Paused;
        LocalizationManager.ApplyLanguage("zh-CN");
        visItem.RefreshLocalizedStatus();
        if (visItem.Status != "已暂停" || visItem.SpeedBadgeKind != "paused")
        {
            Console.WriteLine($"[FAIL] Paused state zh-CN: status={visItem.Status} kind={visItem.SpeedBadgeKind}");
            return 1;
        }
        LocalizationManager.ApplyLanguage("en-US");
        visItem.RefreshLocalizedStatus();
        if (visItem.Status != "Paused")
        {
            Console.WriteLine($"[FAIL] Paused state en-US: status={visItem.Status}");
            return 1;
        }
        LocalizationManager.ApplyLanguage("zh-CN");
        var thrItem = new QueueItem { SourcePath = @"D:\Videos\thr.mp4", State = QueueItemState.EncodingHw };
        var propHits = 0;
        thrItem.PropertyChanged += (_, _) => propHits++;
        thrItem.UpdateLiveProgress(10, "50 fps", force: true);
        var hitsAfterFirst = propHits;
        thrItem.UpdateLiveProgress(10.5, "51 fps", force: false);
        if (propHits != hitsAfterFirst)
        {
            Console.WriteLine($"[FAIL] UpdateLiveProgress should throttle rapid ticks: first={hitsAfterFirst} second={propHits}");
            return 1;
        }
        thrItem.UpdateLiveProgress(100, "00:12", force: true);
        if (thrItem.ProgressPercent < 99.9 || thrItem.SpeedInfo != "00:12")
        {
            Console.WriteLine($"[FAIL] UpdateLiveProgress force failed: pct={thrItem.ProgressPercent} speed={thrItem.SpeedInfo}");
            return 1;
        }
        Console.WriteLine("[TEST] QueueItem size-bar, paused badge & progress throttling OK");

        // Test QueuePersistenceService atomic roundtrip & auto-delete
        var tmpQDir = Path.Combine(Path.GetTempPath(), $"fb_qtest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpQDir);
        try
        {
            var realA = Path.Combine(tmpQDir, "a.mp4");
            var realB = Path.Combine(tmpQDir, "b.mp4");
            var missingC = Path.Combine(tmpQDir, "missing.mp4");
            var doneD = Path.Combine(tmpQDir, "done.mp4");
            File.WriteAllText(realA, "x");
            File.WriteAllText(realB, "y");
            File.WriteAllText(doneD, "z");
            var qPath = Path.Combine(tmpQDir, "queue.json");
            QueuePersistenceService.SaveUnfinished(
            [
                new QueueItem { SourcePath = realA, State = QueueItemState.EncodingMac },
                new QueueItem { SourcePath = realB, State = QueueItemState.Failed, ErrorMessage = "boom" },
                new QueueItem { SourcePath = missingC, State = QueueItemState.Paused },
                new QueueItem { SourcePath = doneD, State = QueueItemState.Completed }
            ], qPath);
            if (!File.Exists(qPath)) { Console.WriteLine("[FAIL] queue.json not written"); return 1; }
            var (loaded, missingCnt) = QueuePersistenceService.Load(qPath);
            if (loaded.Count != 2 || missingCnt != 1 || loaded[0].State != QueueItemState.Waiting || loaded[1].State != QueueItemState.Failed)
            {
                Console.WriteLine($"[FAIL] Queue restore mismatch: count={loaded.Count} missing={missingCnt} s0={loaded.FirstOrDefault()?.State}");
                return 1;
            }
            var pausedSaveItem = new QueueItem { SourcePath = realA, State = QueueItemState.Paused };
            QueuePersistenceService.SaveUnfinished([pausedSaveItem], qPath);
            var (pausedLoaded, _) = QueuePersistenceService.Load(qPath);
            if (pausedLoaded.Count != 1 || pausedLoaded[0].State != QueueItemState.Waiting)
            {
                Console.WriteLine($"[FAIL] Paused should restore as Waiting, got {pausedLoaded.FirstOrDefault()?.State}");
                return 1;
            }
            QueuePersistenceService.SaveUnfinished([new QueueItem { SourcePath = doneD, State = QueueItemState.Completed }], qPath);
            if (File.Exists(qPath)) { Console.WriteLine("[FAIL] queue.json should auto-delete when no unfinished items remain"); return 1; }
            Console.WriteLine("[TEST] QueuePersistenceService roundtrip (incl. Paused->Waiting) & auto-delete OK");
        }
        finally
        {
            try { Directory.Delete(tmpQDir, true); } catch { }
        }

        var priCfg = new AppConfig
        {
            ProcessPriority = "AboveNormal",
            Language = "en-US",
            FontFamily = "Segoe UI",
            FontRendering = "ideal",
            HasCompletedOnboarding = true
        };
        priCfg.Normalize();
        if (priCfg.ProcessPriority != "AboveNormal" || priCfg.Language != "en-US" ||
            priCfg.FontFamily != "Segoe UI" || priCfg.FontRendering != "ideal" || !priCfg.HasCompletedOnboarding)
        {
            Console.WriteLine("[FAIL] AppConfig normalization dropped valid fields");
            return 1;
        }
        priCfg.ProcessPriority = "High";
        priCfg.Normalize();
        if (priCfg.ProcessPriority != "High")
        {
            Console.WriteLine($"[FAIL] High rejected: {priCfg.ProcessPriority}");
            return 1;
        }
        cfg.MacRemote.ProcessPriority = "background";
        var bgCmd = MacRemoteEngine.BuildRemoteEncodeCommand(
            item, cfg, "/Volumes/Videos/a.mkv", "/Volumes/Videos/Out/a.fluxtmp.mp4", "/Volumes/Videos/Out/a.mp4", "/Volumes/Videos/Out");
        if (!bgCmd.Contains("taskpolicy -b nice -n 15"))
        {
            Console.WriteLine($"[FAIL] Mac background priority missing: {bgCmd}");
            return 1;
        }
        cfg.MacRemote.ProcessPriority = "high";
        var hiCmd = MacRemoteEngine.BuildRemoteEncodeCommand(
            item, cfg, "/Volumes/Videos/a.mkv", "/Volumes/Videos/Out/a.fluxtmp.mp4", "/Volumes/Videos/Out/a.mp4", "/Volumes/Videos/Out");
        if (!hiCmd.Contains("sudo -n nice -n -5"))
        {
            Console.WriteLine($"[FAIL] Mac high priority missing: {hiCmd}");
            return 1;
        }
        // Test tolerant bad-packet arguments & ErrorLogService
        var tolArgs = TranscodeEngine.BuildArguments(item, cfg, @"D:\Out\demo.mp4", useSwDecode: true, forceReencodeAudio: true, tolerantMode: true);
        if (!tolArgs.Contains("fflags:+discardcorrupt+genpts") || !tolArgs.Contains("err_detect:ignore_err") || !tolArgs.Contains("--audio-ignore-decode-error"))
        {
            Console.WriteLine($"[FAIL] Missing tolerant args: {string.Join(' ', tolArgs)}");
            return 1;
        }
        var tmpLogDir = Path.Combine(Path.GetTempPath(), $"fb_logtest_{Guid.NewGuid():N}");
        try
        {
            var logCfg = new AppConfig { EnableErrorLog = true, ErrorLogDirectory = tmpLogDir };
            var writtenLog = ErrorLogService.LogFailure(logCfg, item, "Local NVIDIA", "Invalid NAL unit size (0 > 17953).", ["line1", "line2"]);
            if (string.IsNullOrWhiteSpace(writtenLog) || !File.Exists(writtenLog) || !File.ReadAllText(writtenLog).Contains("Invalid NAL unit size"))
            {
                Console.WriteLine($"[FAIL] ErrorLogService did not write expected log: {writtenLog}");
                return 1;
            }
            var offCfg = new AppConfig { EnableErrorLog = false, ErrorLogDirectory = tmpLogDir };
            if (ErrorLogService.LogFailure(offCfg, item, "Local NVIDIA", "ignored") is not null)
            {
                Console.WriteLine("[FAIL] ErrorLogService should skip when EnableErrorLog=false");
                return 1;
            }
            Console.WriteLine("[TEST] Tolerant NAL recovery args & ErrorLogService OK");
        }
        finally
        {
            try { Directory.Delete(tmpLogDir, true); } catch { }
        }

        // Test ProcessPauseController gate & Mac recursive signal command
        var pc = new ProcessPauseController();
        if (!pc.WaitIfPausedAsync(CancellationToken.None).IsCompleted)
        {
            Console.WriteLine("[FAIL] ProcessPauseController should start unpaused");
            return 1;
        }
        pc.SetInstantPausedAsync(true).GetAwaiter().GetResult();
        var waitTask = pc.WaitIfPausedAsync(CancellationToken.None);
        if (waitTask.IsCompleted)
        {
            Console.WriteLine("[FAIL] WaitIfPausedAsync must block while paused");
            return 1;
        }
        pc.SetInstantPausedAsync(false).GetAwaiter().GetResult();
        if (!waitTask.Wait(TimeSpan.FromSeconds(2)))
        {
            Console.WriteLine("[FAIL] WaitIfPausedAsync did not unblock on resume");
            return 1;
        }
        var sigStop = ProcessPauseController.BuildMacSignalCommand("tok_99", "STOP");
        var sigCont = ProcessPauseController.BuildMacSignalCommand("tok_99", "CONT");
        if (!sigStop.Contains("/tmp/fluxbrake_pids/tok_99.pid") || !sigStop.Contains("-STOP") || !sigStop.Contains("awk -v r=") || !sigCont.Contains("-CONT"))
        {
            Console.WriteLine($"[FAIL] Unexpected Mac signal command: {sigStop}");
            return 1;
        }
        Console.WriteLine("[TEST] ProcessPauseController gate & Mac signal cmd OK");

        // Test CloseBehavior normalization
        var cbDef = new AppConfig(); cbDef.Normalize();
        var cbTray = new AppConfig { CloseBehavior = "minimize_to_tray" }; cbTray.Normalize();
        var cbExit = new AppConfig { CloseBehavior = "exit" }; cbExit.Normalize();
        var cbBad = new AppConfig { CloseBehavior = "invalid" }; cbBad.Normalize();
        if (cbDef.CloseBehavior != "ask" || cbTray.CloseBehavior != "minimize_to_tray" || cbExit.CloseBehavior != "exit" || cbBad.CloseBehavior != "ask")
        {
            Console.WriteLine($"[FAIL] CloseBehavior clamp: def={cbDef.CloseBehavior} tray={cbTray.CloseBehavior} exit={cbExit.CloseBehavior} bad={cbBad.CloseBehavior}");
            return 1;
        }
        Console.WriteLine("[TEST] AppConfig.CloseBehavior normalization OK");

        // Test QueueOrderingService live sorting (Failed -> Active -> Rest by QueueOrder)
        var qObs = new System.Collections.ObjectModel.ObservableCollection<QueueItem>();
        var qi1 = new QueueItem { SourcePath = @"D:\v\1.mp4", QueueOrder = 1, State = QueueItemState.Waiting };
        var qi2 = new QueueItem { SourcePath = @"D:\v\2.mp4", QueueOrder = 2, State = QueueItemState.Waiting };
        var qi3 = new QueueItem { SourcePath = @"D:\v\3.mp4", QueueOrder = 3, State = QueueItemState.Waiting };
        var qi4 = new QueueItem { SourcePath = @"D:\v\4.mp4", QueueOrder = 4, State = QueueItemState.Waiting };
        qObs.Add(qi1); qObs.Add(qi2); qObs.Add(qi3); qObs.Add(qi4);
        qi3.State = QueueItemState.EncodingHw; QueueOrderingService.MoveToSortedPosition(qObs, qi3);
        qi4.State = QueueItemState.Failed; QueueOrderingService.MoveToSortedPosition(qObs, qi4);
        qi2.State = QueueItemState.Completed; QueueOrderingService.MoveToSortedPosition(qObs, qi2);
        if (!ReferenceEquals(qObs[0], qi4) || !ReferenceEquals(qObs[1], qi3) || !ReferenceEquals(qObs[2], qi1) || !ReferenceEquals(qObs[3], qi2))
        {
            Console.WriteLine($"[FAIL] QueueOrderingService order: {string.Join(',', qObs.Select(x => x.FileName))}");
            return 1;
        }
        qi4.State = QueueItemState.Waiting; QueueOrderingService.MoveToSortedPosition(qObs, qi4);
        if (!ReferenceEquals(qObs[0], qi3) || !ReferenceEquals(qObs[3], qi4))
        {
            Console.WriteLine($"[FAIL] QueueOrderingService retry restore order: {string.Join(',', qObs.Select(x => x.FileName))}");
            return 1;
        }
        Console.WriteLine("[TEST] QueueOrderingService priority sorting & restore OK");

        // Test DualParallelScheduler (Local largest-first, Mac smallest-first, unmapped routed local, requeue local)
        var sSmall1 = new QueueItem { SourcePath = @"D:\v\s1.mp4", QueueOrder = 1, InputBytes = 100_000_000 };
        var sSmall2 = new QueueItem { SourcePath = @"D:\v\s2.mp4", QueueOrder = 2, InputBytes = 300_000_000 };
        var sUnmap = new QueueItem { SourcePath = @"F:\v\unmap.mp4", QueueOrder = 3, InputBytes = 50_000_000 };
        var sBig1 = new QueueItem { SourcePath = @"D:\v\b1.mp4", QueueOrder = 4, InputBytes = 2_000_000_000 };
        var sBig2 = new QueueItem { SourcePath = @"D:\v\b2.mp4", QueueOrder = 5, InputBytes = 5_000_000_000 };
        var sched = new DualParallelScheduler([sSmall1, sSmall2, sUnmap, sBig1, sBig2]);
        if (!sched.TryTakeForLocal(out var l1) || !ReferenceEquals(l1, sBig2))
        {
            Console.WriteLine($"[FAIL] DualParallelScheduler local 1st expected b2, got {l1?.FileName}");
            return 1;
        }
        if (!sched.TryTakeForMac(it => it.SourcePath.StartsWith(@"D:\", StringComparison.OrdinalIgnoreCase), out var m1) || !ReferenceEquals(m1, sSmall1))
        {
            Console.WriteLine($"[FAIL] DualParallelScheduler mac 1st expected s1 (skipping unmapped F:), got {m1?.FileName}");
            return 1;
        }
        if (!sched.TryTakeForLocal(out var l2) || !ReferenceEquals(l2, sBig1))
        {
            Console.WriteLine($"[FAIL] DualParallelScheduler local 2nd expected b1, got {l2?.FileName}");
            return 1;
        }
        if (!sched.TryTakeForMac(it => it.SourcePath.StartsWith(@"D:\", StringComparison.OrdinalIgnoreCase), out var m2) || !ReferenceEquals(m2, sSmall2))
        {
            Console.WriteLine($"[FAIL] DualParallelScheduler mac 2nd expected s2, got {m2?.FileName}");
            return 1;
        }
        sched.ReturnToLocalOnly(m2!);
        QueueItem? l3 = null;
        QueueItem? l4 = null;
        if (!sched.TryTakeForLocal(out l3) || !ReferenceEquals(l3, m2) || !sched.TryTakeForLocal(out l4) || !ReferenceEquals(l4, sUnmap) || !sched.IsEmpty)
        {
            Console.WriteLine($"[FAIL] DualParallelScheduler requeue/drain failed: l3={l3?.FileName} l4={l4?.FileName} empty={sched.IsEmpty}");
            return 1;
        }
        Console.WriteLine("[TEST] DualParallelScheduler size-aware dispatch & unmapped routing OK");

        // Test FFmpeg NVENC corrupt-NAL rescue command generation
        var rescueArgs = TranscodeEngine.BuildFfmpegNvencRescueArguments(item, cfg, @"D:\Out\demo.mp4");
        var rescueJoined = string.Join(' ', rescueArgs);
        if (!rescueJoined.Contains("-fflags +discardcorrupt+genpts") ||
            !rescueJoined.Contains("-err_detect ignore_err") ||
            !rescueJoined.Contains("-max_error_rate 1.0") ||
            !rescueJoined.Contains("hevc_nvenc") ||
            !rescueJoined.Contains("-rc vbr") ||
            !rescueJoined.Contains("-cq ") ||
            !rescueJoined.Contains("-fps_mode vfr") ||
            !rescueJoined.Contains(@"scale=w=min(iw\,1280):h=min(ih\,720):force_original_aspect_ratio=decrease:force_divisible_by=2") ||
            !rescueJoined.Contains("-movflags +faststart"))
        {
            Console.WriteLine($"[FAIL] Unexpected FFmpeg rescue args: {rescueJoined}");
            return 1;
        }
        Console.WriteLine("[TEST] TranscodeEngine FFmpeg NVENC rescue args OK");

        // Test TryDeleteSourceAfterSuccess safety checks
        if (new AppConfig().DeleteSourceAfterSuccess)
        {
            Console.WriteLine("[FAIL] DeleteSourceAfterSuccess must default to false");
            return 1;
        }
        var tmpDelDir = Path.Combine(Path.GetTempPath(), $"fb_deltest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDelDir);
        try
        {
            var srcDel = Path.Combine(tmpDelDir, "src.mp4");
            var outMissing = Path.Combine(tmpDelDir, "missing.mp4");
            var outEmpty = Path.Combine(tmpDelDir, "empty.mp4");
            var outOk = Path.Combine(tmpDelDir, "out.mp4");
            File.WriteAllText(srcDel, "source-bytes");
            File.WriteAllBytes(outEmpty, []);
            File.WriteAllText(outOk, "encoded-bytes");

            if (PathNamingService.TryDeleteSourceAfterSuccess(srcDel, outOk, enabled: false).Deleted || !File.Exists(srcDel))
            {
                Console.WriteLine("[FAIL] TryDeleteSourceAfterSuccess deleted when disabled");
                return 1;
            }
            if (PathNamingService.TryDeleteSourceAfterSuccess(srcDel, srcDel, enabled: true).Deleted || !File.Exists(srcDel))
            {
                Console.WriteLine("[FAIL] TryDeleteSourceAfterSuccess deleted same-path source");
                return 1;
            }
            if (PathNamingService.TryDeleteSourceAfterSuccess(srcDel, outMissing, enabled: true).Deleted || !File.Exists(srcDel))
            {
                Console.WriteLine("[FAIL] TryDeleteSourceAfterSuccess deleted when output missing");
                return 1;
            }
            if (PathNamingService.TryDeleteSourceAfterSuccess(srcDel, outEmpty, enabled: true).Deleted || !File.Exists(srcDel))
            {
                Console.WriteLine("[FAIL] TryDeleteSourceAfterSuccess deleted when output empty");
                return 1;
            }
            var (deletedOk, deletedMsg) = PathNamingService.TryDeleteSourceAfterSuccess(srcDel, outOk, enabled: true);
            if (!deletedOk || File.Exists(srcDel) || string.IsNullOrWhiteSpace(deletedMsg))
            {
                Console.WriteLine($"[FAIL] TryDeleteSourceAfterSuccess failed valid cleanup: deleted={deletedOk} exists={File.Exists(srcDel)} msg={deletedMsg}");
                return 1;
            }
            Console.WriteLine("[TEST] PathNamingService TryDeleteSourceAfterSuccess safety checks OK");
        }
        finally
        {
            try { Directory.Delete(tmpDelDir, true); } catch { }
        }

        // Test PostQueueActionService normalization, countdown flags, localized labels & command construction (never executes power actions)
        if (new AppConfig().QueueCompletedAction != "none")
        {
            Console.WriteLine("[FAIL] QueueCompletedAction must default to 'none'");
            return 1;
        }
        string[] validActions = ["none", "notify", "shutdown", "sleep", "hibernate", "lock", "quit"];
        foreach (var act in validActions)
        {
            if (PostQueueActionService.NormalizeAction($"  {act.ToUpperInvariant()} ") != act)
            {
                Console.WriteLine($"[FAIL] PostQueueActionService.NormalizeAction failed for {act}");
                return 1;
            }
            var expectedCountdown = act is not ("none" or "notify");
            if (PostQueueActionService.RequiresCountdown(act) != expectedCountdown)
            {
                Console.WriteLine($"[FAIL] PostQueueActionService.RequiresCountdown mismatch for {act}");
                return 1;
            }
            foreach (var lang in new[] { "zh-CN", "en-US" })
            {
                LocalizationManager.ApplyLanguage(lang);
                var disp = PostQueueActionService.GetActionDisplayName(act);
                if (string.IsNullOrWhiteSpace(disp) || disp.StartsWith("LocWhenDone", StringComparison.Ordinal))
                {
                    Console.WriteLine($"[FAIL] PostQueueActionService display name missing for {act} in {lang}: {disp}");
                    return 1;
                }
            }
        }
        LocalizationManager.ApplyLanguage("zh-CN");
        var badActCfg = new AppConfig { QueueCompletedAction = "invalid_action" };
        badActCfg.Normalize();
        if (badActCfg.QueueCompletedAction != "none")
        {
            Console.WriteLine($"[FAIL] Invalid QueueCompletedAction should normalize to 'none', got {badActCfg.QueueCompletedAction}");
            return 1;
        }
        var sdPsi = PostQueueActionService.BuildShutdownStartInfo();
        if (!string.Equals(sdPsi.FileName, "shutdown.exe", StringComparison.OrdinalIgnoreCase) ||
            !sdPsi.ArgumentList.SequenceEqual(["/s", "/t", "0"]))
        {
            Console.WriteLine($"[FAIL] Unexpected shutdown command: {sdPsi.FileName} {string.Join(' ', sdPsi.ArgumentList)}");
            return 1;
        }
        Console.WriteLine("[TEST] PostQueueActionService normalization, countdown & command OK");

        // Test Settings parenthesis audit (both zh-CN and en-US, excluding the 4 whitelisted groups)
        HashSet<string> parenAllow =
        [
            "LocEngineNvencFound",
            "LocEngineFfprobeFound",
            "LocHintPathTokens",
            "LocHintNameTokens",
            "LocLblIncludedExt"
        ];
        bool IsSettingsKey(string k) =>
            k.StartsWith("LocNav", StringComparison.Ordinal) ||
            k.StartsWith("LocSec", StringComparison.Ordinal) ||
            k.StartsWith("LocCard", StringComparison.Ordinal) ||
            k.StartsWith("LocTheme", StringComparison.Ordinal) ||
            k.StartsWith("LocClose", StringComparison.Ordinal) ||
            k.StartsWith("LocWhenDone", StringComparison.Ordinal) ||
            k.StartsWith("LocHint", StringComparison.Ordinal) ||
            k.StartsWith("LocLbl", StringComparison.Ordinal) ||
            k.StartsWith("LocLang", StringComparison.Ordinal) ||
            k.StartsWith("LocFont", StringComparison.Ordinal) ||
            k.StartsWith("LocRender", StringComparison.Ordinal) ||
            k.StartsWith("LocEngine", StringComparison.Ordinal) ||
            k.StartsWith("LocConfigLabel", StringComparison.Ordinal) ||
            k.StartsWith("LocChk", StringComparison.Ordinal) ||
            k.StartsWith("LocPrivacyNote", StringComparison.Ordinal) ||
            k.StartsWith("LocPreset", StringComparison.Ordinal) ||
            k.StartsWith("LocSync", StringComparison.Ordinal) ||
            k.StartsWith("LocMix", StringComparison.Ordinal) ||
            k.StartsWith("LocConflict", StringComparison.Ordinal) ||
            k.StartsWith("LocExt", StringComparison.Ordinal) ||
            k.StartsWith("LocPri", StringComparison.Ordinal) ||
            k.StartsWith("LocConc", StringComparison.Ordinal) ||
            k.StartsWith("LocMacConc", StringComparison.Ordinal) ||
            k.StartsWith("LocMacEnc", StringComparison.Ordinal) ||
            k.StartsWith("LocMacPre", StringComparison.Ordinal) ||
            k.StartsWith("LocMacPri", StringComparison.Ordinal) ||
            k.StartsWith("LocNoteMacScale", StringComparison.Ordinal) ||
            k.StartsWith("LocTipMacUser", StringComparison.Ordinal) ||
            k.StartsWith("LocTipErrorLogDir", StringComparison.Ordinal) ||
            k == "LocBtnDownloadNvenc" ||
            k == "LocConsoleExpander";
        foreach (var lang in new[] { "zh-CN", "en-US" })
        {
            LocalizationManager.ApplyLanguage(lang);
            foreach (var k in LocalizationManager.DefaultChineseMap.Keys)
            {
                if (!IsSettingsKey(k) || parenAllow.Contains(k) || k.StartsWith("LocGuide", StringComparison.Ordinal))
                    continue;
                var val = LocalizationManager.T(k);
                if (val.Contains('(') || val.Contains(')') || val.Contains('（') || val.Contains('）'))
                {
                    Console.WriteLine($"[FAIL] Unexpected parentheses in {lang} key '{k}': {val}");
                    return 1;
                }
            }
        }
        LocalizationManager.ApplyLanguage("zh-CN");
        Console.WriteLine("[TEST] Settings parenthesis audit (zh-CN & en-US) OK");

        // Test PathNamingService.CalculateTotalSizeSummary
        var sumItems = new[]
        {
            new QueueItem { SourcePath = @"D:\v\s1.mp4", State = QueueItemState.Completed, InputBytes = 1000, OutputBytes = 400 },
            new QueueItem { SourcePath = @"D:\v\s2.mp4", State = QueueItemState.Completed, InputBytes = 1000, OutputBytes = 600 },
            new QueueItem { SourcePath = @"D:\v\s3.mp4", State = QueueItemState.Waiting, InputBytes = 5000, OutputBytes = 0 }
        };
        var sumRes = PathNamingService.CalculateTotalSizeSummary(sumItems);
        if (!sumRes.HasData || sumRes.Count != 2 || sumRes.TotalInputBytes != 2000 || sumRes.TotalOutputBytes != 1000 || sumRes.SavedBytes != 1000 || !sumRes.IsSmaller || Math.Abs(sumRes.PercentDelta + 50.0) > 0.1)
        {
            Console.WriteLine($"[FAIL] CalculateTotalSizeSummary shrunk mismatch: count={sumRes.Count} delta={sumRes.PercentDelta}");
            return 1;
        }
        var growRes = PathNamingService.CalculateTotalSizeSummary([new QueueItem { SourcePath = @"D:\v\g.mp4", State = QueueItemState.Completed, InputBytes = 100, OutputBytes = 150 }]);
        if (!growRes.HasData || growRes.IsSmaller || Math.Abs(growRes.PercentDelta - 50.0) > 0.1)
        {
            Console.WriteLine($"[FAIL] CalculateTotalSizeSummary grew mismatch: smaller={growRes.IsSmaller} delta={growRes.PercentDelta}");
            return 1;
        }
        if (PathNamingService.CalculateTotalSizeSummary([]).HasData)
        {
            Console.WriteLine("[FAIL] CalculateTotalSizeSummary empty should have HasData=false");
            return 1;
        }
        Console.WriteLine("[TEST] PathNamingService CalculateTotalSizeSummary OK");

        // Test DiskSpaceGuardService & defaults
        var defGuardCfg = new AppConfig(); defGuardCfg.Normalize();
        if (!defGuardCfg.EnableDiskSpaceGuard || Math.Abs(defGuardCfg.MinFreeDiskSpaceGb - 2.0) > 0.001)
        {
            Console.WriteLine($"[FAIL] DiskSpaceGuard defaults unexpected: enabled={defGuardCfg.EnableDiskSpaceGuard} min={defGuardCfg.MinFreeDiskSpaceGb}");
            return 1;
        }
        var tmpRoot = Path.GetTempPath();
        var spOk = DiskSpaceGuardService.CheckTargetSpace(tmpRoot, 0.01, enabled: true);
        var spFail = DiskSpaceGuardService.CheckTargetSpace(tmpRoot, 999999.0, enabled: true);
        var spOff = DiskSpaceGuardService.CheckTargetSpace(tmpRoot, 999999.0, enabled: false);
        if (!spOk.Ok || spFail.Ok || !spOff.Ok)
        {
            Console.WriteLine($"[FAIL] DiskSpaceGuardService checks failed: ok={spOk.Ok} fail={spFail.Ok} off={spOff.Ok}");
            return 1;
        }
        Console.WriteLine("[TEST] DiskSpaceGuardService OK");

        // Test RemoteNodeEngine validation, fnOS smart URL resolution & auto VAAPI command
        var apiNode = RemoteServerNode.CreatePreset("fluxbrake_api", "Test NAS");
        apiNode.Host = "http://nas.local:5666";
        apiNode.Normalize();
        var (apiValid, apiErr) = RemoteNodeEngine.ValidateNode(apiNode);
        var apiBase = RemoteNodeEngine.BuildApiBaseUrl(apiNode);
        var apiWorker = RemoteNodeEngine.ResolveWorkerApiBaseUrl(apiNode);
        if (!apiValid || !apiBase.Contains("5666") || !apiWorker.EndsWith(":19821", StringComparison.Ordinal))
        {
            Console.WriteLine($"[FAIL] RemoteNodeEngine API node mismatch: valid={apiValid} err={apiErr} base={apiBase} worker={apiWorker}");
            return 1;
        }
        var linuxNode = RemoteServerNode.CreatePreset("linux_ssh", "Test Linux");
        linuxNode.Host = "linux.local";
        linuxNode.Username = "nas";
        linuxNode.WindowsSourcePrefix = @"D:\V";
        linuxNode.RemoteSourcePrefix = "/mnt/v";
        linuxNode.WindowsOutputPrefix = @"D:\O";
        linuxNode.RemoteOutputPrefix = "/mnt/o";
        var linuxCmd = RemoteNodeEngine.BuildLinuxEncodeCommand(item, cfg, linuxNode, "/mnt/v/a.mp4", "/mnt/o/a.tmp.mp4", "/mnt/o/a.mp4", "/mnt/o", "lnx1");
        if (!linuxCmd.Contains("hevc_vaapi") || !linuxCmd.Contains("libx265") || !linuxCmd.Contains("/dev/dri/renderD128"))
        {
            Console.WriteLine($"[FAIL] RemoteNodeEngine auto Linux cmd missing VAAPI/fallback: {linuxCmd}");
            return 1;
        }
        Console.WriteLine("[TEST] RemoteNodeEngine validation, fnOS URL & auto VAAPI cmd OK");

        // Test MultiNodeScheduler (largest local, smallest remote, failover ReturnToShared / ReturnToLocalOnly)
        var ms1 = new QueueItem { SourcePath = @"D:\v\ms1.mp4", QueueOrder = 1, InputBytes = 100 };
        var ms2 = new QueueItem { SourcePath = @"D:\v\ms2.mp4", QueueOrder = 2, InputBytes = 200 };
        var ms3 = new QueueItem { SourcePath = @"D:\v\ms3.mp4", QueueOrder = 3, InputBytes = 900 };
        var msched = new MultiNodeScheduler([ms1, ms2, ms3]);
        if (!msched.TryTakeForLocal(out var ml1) || !ReferenceEquals(ml1, ms3) ||
            !msched.TryTakeForRemote(_ => true, out var mr1) || !ReferenceEquals(mr1, ms1))
        {
            Console.WriteLine("[FAIL] MultiNodeScheduler dispatch order mismatch");
            return 1;
        }
        msched.ReturnToShared(mr1!);
        if (!msched.TryTakeForRemote(_ => true, out var mr2) || !ReferenceEquals(mr2, ms1))
        {
            Console.WriteLine("[FAIL] MultiNodeScheduler ReturnToShared failover mismatch");
            return 1;
        }
        msched.ReturnToLocalOnly(ms2);
        Console.WriteLine("[TEST] MultiNodeScheduler dispatch & failover OK");

        // Regression test: v1.0.7 UI hang when total <= LocalConcurrency with remote enabled (e.g. total=2, Local=4, Mac=4)
        if (MultiNodeScheduler.ComputeSpawnCount(2, 0, 2, false) != 2 ||
            MultiNodeScheduler.ComputeSpawnCount(2, 0, 0, false) != 0 ||
            MultiNodeScheduler.ComputeSpawnCount(4, 2, 1, false) != 1 ||
            MultiNodeScheduler.ComputeSpawnCount(2, 4, 10, false) != 0 ||
            MultiNodeScheduler.ComputeSpawnCount(4, 0, 5, true) != 0)
        {
            Console.WriteLine("[FAIL] MultiNodeScheduler.ComputeSpawnCount bounds check failed");
            return 1;
        }
        var regSched = new MultiNodeScheduler([
            new QueueItem { SourcePath = @"C:\dummy_reg_1.mp4", InputBytes = 1000, QueueOrder = 1 },
            new QueueItem { SourcePath = @"C:\dummy_reg_2.mp4", InputBytes = 2000, QueueOrder = 2 }
        ]);
        if (regSched.RemainingTotalCount != 2 || regSched.RemainingSharedCount != 2 || regSched.RemainingLocalOnlyCount != 0)
        {
            Console.WriteLine("[FAIL] MultiNodeScheduler remaining counts mismatch");
            return 1;
        }
        var simLock = new object();
        var simTasks = new List<Task>();
        var simLocalActive = 0;
        var simRemoteActive = 0;
        void SimSync()
        {
            lock (simLock)
            {
                var lSpawn = MultiNodeScheduler.ComputeSpawnCount(2, simLocalActive, regSched.RemainingTotalCount, false);
                simLocalActive += lSpawn;
                for (var i = 0; i < lSpawn; i++)
                {
                    simTasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            while (regSched.TryTakeForLocal(out var it) && it is not null)
                                await Task.Delay(15);
                        }
                        finally { lock (simLock) simLocalActive--; }
                    }));
                }
                var rSpawn = MultiNodeScheduler.ComputeSpawnCount(2, simRemoteActive, regSched.RemainingSharedCount, false);
                simRemoteActive += rSpawn;
                for (var i = 0; i < rSpawn; i++)
                {
                    simTasks.Add(Task.Run(() =>
                    {
                        try
                        {
                            while (regSched.TryTakeForRemote(_ => false, out _)) { }
                        }
                        finally { lock (simLock) simRemoteActive--; }
                    }));
                }
            }
        }
        SimSync();
        var simAll = Task.WhenAll(simTasks);
        if (!simAll.Wait(TimeSpan.FromSeconds(2)) || simTasks.Count > 4 || !regSched.IsEmpty || simLocalActive != 0 || simRemoteActive != 0)
        {
            Console.WriteLine($"[FAIL] v1.0.8 worker spawn regression failed: count={simTasks.Count} empty={regSched.IsEmpty} l={simLocalActive} r={simRemoteActive}");
            return 1;
        }
        Console.WriteLine("[TEST] MultiNodeScheduler ComputeSpawnCount & total<concurrency regression OK");

        // Test live mid-run EnqueueRange (dedups same ref, preserves size ordering, wakes idle pool)
        var liveAdd1 = new QueueItem { SourcePath = @"C:\dummy_live_1.mp4", InputBytes = 500, QueueOrder = 1 };
        var liveAdd2 = new QueueItem { SourcePath = @"C:\dummy_live_2.mp4", InputBytes = 3000, QueueOrder = 2 };
        var liveAdd3 = new QueueItem { SourcePath = @"C:\dummy_live_3.mp4", InputBytes = 1500, QueueOrder = 3 };
        var liveSched = new MultiNodeScheduler([liveAdd1]);
        if (!liveSched.TryTakeForLocal(out var liveTaken1) || !ReferenceEquals(liveTaken1, liveAdd1) || !liveSched.IsEmpty)
        {
            Console.WriteLine("[FAIL] Live merge test initial drain failed");
            return 1;
        }
        var mergedCnt = liveSched.EnqueueRange([liveAdd2, liveAdd3, liveAdd2]);
        if (mergedCnt != 2 || liveSched.RemainingSharedCount != 2 || liveSched.RemainingTotalCount != 2)
        {
            Console.WriteLine($"[FAIL] Live merge EnqueueRange expected 2 unique adds, got {mergedCnt}");
            return 1;
        }
        if (!liveSched.TryTakeForLocal(out var liveBig) || !ReferenceEquals(liveBig, liveAdd2) ||
            !liveSched.TryTakeForRemote(_ => true, out var liveSmall) || !ReferenceEquals(liveSmall, liveAdd3) ||
            !liveSched.IsEmpty)
        {
            Console.WriteLine("[FAIL] Live merge ordering mismatch");
            return 1;
        }
        LocalizationManager.ApplyLanguage("zh-CN");
        if (!string.IsNullOrEmpty(LocalizationManager.T("LocMsgDualStatusBar")))
        {
            Console.WriteLine("[FAIL] LocMsgDualStatusBar must be empty");
            return 1;
        }
        Console.WriteLine("[TEST] MultiNodeScheduler live EnqueueRange merge & status bar OK");

        // Test MonitorApiServer HTTP loopback lifecycle & auth
        var pauseCalled = false;
        using (var mSrv = new MonitorApiServer(
            () => new MonitorApiSnapshot { StatusText = "OK", Total = 1, GpuBanner = "RTX" },
            () => [new MonitorQueueDto { Id = "q1", FileName = "demo.mp4", State = "Waiting" }],
            tail => ["log-line-1"],
            (act, _) => { if (act == "pause") { pauseCalled = true; return true; } return false; },
            token: "secret-test-tok",
            loopbackOnly: true))
        {
            if (!mSrv.Start(0, out var mErr))
            {
                Console.WriteLine($"[FAIL] MonitorApiServer start failed: {mErr}");
                return 1;
            }
            using var http = new System.Net.Http.HttpClient(new System.Net.Http.SocketsHttpHandler { UseProxy = false });
            var baseU = $"http://127.0.0.1:{mSrv.Port}";
            var hResp = http.GetAsync($"{baseU}/api/v1/health").GetAwaiter().GetResult();
            var unauthResp = http.GetAsync($"{baseU}/api/v1/status").GetAwaiter().GetResult();
            using var authReq = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, $"{baseU}/api/v1/status");
            authReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "secret-test-tok");
            var authResp = http.SendAsync(authReq).GetAwaiter().GetResult();
            using var pReq = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, $"{baseU}/api/v1/control/pause");
            pReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "secret-test-tok");
            var pResp = http.SendAsync(pReq).GetAwaiter().GetResult();
            using var lReq = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, $"{baseU}/api/v1/logs?tail=5");
            lReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "secret-test-tok");
            var lResp = http.SendAsync(lReq).GetAwaiter().GetResult();
            if (!hResp.IsSuccessStatusCode || unauthResp.StatusCode != System.Net.HttpStatusCode.Unauthorized ||
                !authResp.IsSuccessStatusCode || !pResp.IsSuccessStatusCode || !lResp.IsSuccessStatusCode || !pauseCalled)
            {
                Console.WriteLine($"[FAIL] MonitorApiServer HTTP checks: h={hResp.StatusCode} unauth={unauthResp.StatusCode} auth={authResp.StatusCode} p={pResp.StatusCode} l={lResp.StatusCode} called={pauseCalled}");
                return 1;
            }
            mSrv.Stop();
        }
        Console.WriteLine("[TEST] MonitorApiServer loopback auth & control OK");

        // Test SingleInstanceGuard bypass rules & isolated mutex/activation signaling
        if (SingleInstanceGuard.ShouldBypass([], false, null, false) ||
            !SingleInstanceGuard.ShouldBypass(["--selftest-features"], false, null, false) ||
            !SingleInstanceGuard.ShouldBypass(["--headless-batch"], false, null, false) ||
            !SingleInstanceGuard.ShouldBypass(["--allow-multi-instance"], false, null, false) ||
            !SingleInstanceGuard.ShouldBypass([], true, null, false) ||
            !SingleInstanceGuard.ShouldBypass([], false, "1", false) ||
            !SingleInstanceGuard.ShouldBypass([], false, null, true))
        {
            Console.WriteLine("[FAIL] SingleInstanceGuard.ShouldBypass rules mismatch");
            return 1;
        }
        var testToken = Guid.NewGuid().ToString("N")[..8];
        var testMutex = $@"Local\FluxBrake_SelfTest_Mutex_{testToken}";
        var testEvent = $@"Local\FluxBrake_SelfTest_Event_{testToken}";
        var activated = new ManualResetEventSlim(false);
        using (var first = SingleInstanceGuard.TryAcquire(out var firstDup, () => activated.Set(), testMutex, testEvent))
        {
            if (first is null || firstDup)
            {
                Console.WriteLine("[FAIL] SingleInstanceGuard failed to acquire primary instance");
                return 1;
            }
            var second = SingleInstanceGuard.TryAcquire(out var secondDup, null, testMutex, testEvent);
            if (second is not null || !secondDup)
            {
                second?.Dispose();
                Console.WriteLine("[FAIL] SingleInstanceGuard allowed duplicate instance");
                return 1;
            }
            if (!activated.Wait(1500))
            {
                Console.WriteLine("[FAIL] SingleInstanceGuard did not signal primary activation");
                return 1;
            }
        }
        using (var third = SingleInstanceGuard.TryAcquire(out var thirdDup, null, testMutex, testEvent))
        {
            if (third is null || thirdDup)
            {
                Console.WriteLine("[FAIL] SingleInstanceGuard failed to re-acquire after dispose");
                return 1;
            }
        }
        Console.WriteLine("[TEST] SingleInstanceGuard mutex, activation & dev/test bypass OK");

        // Test live priority parsing & empty-process ApplyLocalPriority safety
        if (TranscodeEngine.ParsePriority("Idle") != System.Diagnostics.ProcessPriorityClass.Idle ||
            TranscodeEngine.ParsePriority("BelowNormal") != System.Diagnostics.ProcessPriorityClass.BelowNormal ||
            TranscodeEngine.ParsePriority("Normal") != System.Diagnostics.ProcessPriorityClass.Normal ||
            TranscodeEngine.ParsePriority("AboveNormal") != System.Diagnostics.ProcessPriorityClass.AboveNormal ||
            TranscodeEngine.ParsePriority("High") != System.Diagnostics.ProcessPriorityClass.High)
        {
            Console.WriteLine("[FAIL] TranscodeEngine.ParsePriority mapping mismatch");
            return 1;
        }
        var emptyPauseCtrl = new ProcessPauseController();
        if (emptyPauseCtrl.ApplyLocalPriority(System.Diagnostics.ProcessPriorityClass.High) != 0)
        {
            Console.WriteLine("[FAIL] ApplyLocalPriority with no running processes should return 0");
            return 1;
        }
        Console.WriteLine("[TEST] Live priority mapping & ApplyLocalPriority safety OK");

        Console.WriteLine("[TEST] Priority, language, font & onboarding options OK");
        Console.WriteLine($"[TEST] StorageMode Portable={AppConfig.IsPortableMode} ConfigPath={AppConfig.DefaultConfigPath}");
        return 0;
    }

    private static async Task<int> RunHeadlessBatchAsync(string[] args, int headlessIdx)
    {
        var inputPaths = new List<string>();
        string? configOverride = null;

        for (var i = headlessIdx + 1; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--config", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                configOverride = args[++i];
            else if (!args[i].StartsWith("--", StringComparison.Ordinal))
                inputPaths.Add(args[i]);
        }

        if (inputPaths.Count == 0)
        {
            Console.WriteLine("[ERROR] Missing input path for --headless-batch");
            return 2;
        }

        var cfg = AppConfig.Load(configOverride);
        LocalizationManager.ApplyLanguage(cfg.Language);
        var workers = Math.Clamp(cfg.LocalConcurrency, 1, 4);
        Console.WriteLine($"[INFO] Lang={LocalizationManager.CurrentLanguage} OutputRootBase={PathNamingService.GetOutputRootBase(cfg)} Priority={cfg.ProcessPriority} Concurrency={workers} Recursive={cfg.RecursiveScan} Portable={AppConfig.IsPortableMode}");

        var items = PathNamingService.ScanInputs(inputPaths, cfg, out var skippedInOutRoot);
        Console.WriteLine($"[INFO] Scanned={items.Count} SkippedInOutputRoot={skippedInOutRoot}");

        if (items.Count == 0)
            return 0;

        var ok = 0;
        var skipped = 0;
        var failed = 0;

        var workQueue = new ConcurrentQueue<(int Index, QueueItem Item)>(items.Select((it, idx) => (idx + 1, it)));
        var reserveLock = new object();
        var reservedOutputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var consoleLock = new object();

        (string FinalPath, bool ShouldSkip) ReserveOutput(QueueItem it)
        {
            lock (reserveLock)
                return PathNamingService.BuildOutputPath(it, cfg, reservedOutputs);
        }

        async Task RunWorkerAsync()
        {
            while (workQueue.TryDequeue(out var entry))
            {
                var item = entry.Item;
                await MediaProbeService.ProbeAsync(item, cfg);
                var success = await TranscodeEngine.TranscodeItemAsync(
                    item,
                    cfg,
                    line =>
                    {
                        if (line.Contains("avhw", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("avsw", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("encoded", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("Fallback", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("回退", StringComparison.Ordinal) ||
                            line.Contains("error", StringComparison.OrdinalIgnoreCase))
                        {
                            lock (consoleLock)
                                Console.WriteLine($"  [{entry.Index}] {line}");
                        }
                    },
                    CancellationToken.None,
                    ReserveOutput);

                lock (consoleLock)
                    Console.WriteLine($"[{entry.Index}/{items.Count}] State={item.State} Status={item.Status} Info={item.MediaInfoSummary} Size={item.SizeSummary} Out={item.OutputPath} Err={item.ErrorMessage}");

                if (item.State == QueueItemState.Skipped) Interlocked.Increment(ref skipped);
                else if (success) Interlocked.Increment(ref ok);
                else Interlocked.Increment(ref failed);
            }
        }

        await Task.WhenAll(Enumerable.Range(0, Math.Min(workers, items.Count)).Select(_ => RunWorkerAsync()));

        Console.WriteLine($"[SUMMARY] OK={ok} Skipped={skipped} Failed={failed}");
        return failed == 0 ? 0 : 1;
    }

    private static void WriteCrashDiag(Exception ex)
    {
        try { File.WriteAllText(CrashLogPath, ex.ToString(), new System.Text.UTF8Encoding(false)); } catch { }
    }
}
