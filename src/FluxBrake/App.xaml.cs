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

        var cfg = AppConfig.Load();
        LocalizationManager.ApplyLanguage(cfg.Language);
        ThemeManager.ApplyTheme(cfg.Theme, null, cfg.BackgroundOpacity);
        ThemeManager.ApplyFont(cfg.FontFamily, cfg.FontRendering);

        var win = new MainWindow(e.Args, cfg);
        MainWindow = win;
        win.Show();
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
            "/Volumes/Videos/Output");
        if (!cmd.Contains("vt_h265_10bit") || !cmd.Contains("-q 60") || !cmd.Contains("--optimize") || !cmd.Contains("ca_aac"))
        {
            Console.WriteLine($"[FAIL] Unexpected Mac command: {cmd}");
            return 1;
        }
        Console.WriteLine("[TEST] MacRemoteEngine HandBrakeCLI command & QueueItemState OK");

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
