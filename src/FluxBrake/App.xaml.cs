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
                MessageBox.Show($"程序发生未处理异常：{args.Exception.Message}\n详情已写入 {CrashLogPath}",
                    "FluxBrake 错误", MessageBoxButton.OK, MessageBoxImage.Error);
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
        ThemeManager.ApplyTheme(cfg.Theme);

        var win = new MainWindow(e.Args, cfg);
        MainWindow = win;
        win.Show();
    }

    private static int RunFeatureSelfTest()
    {
        ThemeManager.ApplyTheme("Dark");
        ThemeManager.ApplyTheme("Light");
        ThemeManager.ApplyTheme("Dark");
        Console.WriteLine("[TEST] ThemeManager Dark/Light/Dark OK");

        var (ok1, mapped1, err1) = MacRemoteEngine.MapWindowsToMacPath(
            @"D:\Videos\Sub Folder\demo_clip.mp4",
            @"D:\Videos",
            "/Volumes/Videos");
        if (!ok1 || mapped1 != "/Volumes/Videos/Sub Folder/demo_clip.mp4")
        {
            Console.WriteLine($"[FAIL] Map1 ok={ok1} mapped={mapped1} err={err1}");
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
        Console.WriteLine($"[TEST] MacPathMap OK: {mapped1}");

        var cfg = new AppConfig();
        cfg.MacRemote.VideoEncoder = "vt_h265_10bit";
        cfg.MacRemote.Quality = 60;
        cfg.MacRemote.Preset = "quality";
        var item = new QueueItem
        {
            SourcePath = @"D:\Videos\it's [Sample]\demo.mkv",
            IsProbed = true,
            Width = 1920,
            Height = 1080,
            AudioCount = 1,
            AllAudioAac = false
        };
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
        Console.WriteLine("[TEST] MacRemoteEngine HandBrakeCLI command OK");

        var priCfg = new AppConfig { ProcessPriority = "AboveNormal" };
        priCfg.Normalize();
        if (priCfg.ProcessPriority != "AboveNormal")
        {
            Console.WriteLine($"[FAIL] AboveNormal rejected: {priCfg.ProcessPriority}");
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
        Console.WriteLine("[TEST] Priority options (Win AboveNormal/High, Mac background/high) OK");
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
        Console.WriteLine($"[INFO] OutputRootBase={PathNamingService.GetOutputRootBase(cfg)} Priority={cfg.ProcessPriority} Recursive={cfg.RecursiveScan} Portable={AppConfig.IsPortableMode}");

        var items = PathNamingService.ScanInputs(inputPaths, cfg, out var skippedInOutRoot);
        Console.WriteLine($"[INFO] Scanned={items.Count} SkippedInOutputRoot={skippedInOutRoot}");

        if (items.Count == 0)
            return 0;

        var ok = 0;
        var skipped = 0;
        var failed = 0;

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            await MediaProbeService.ProbeAsync(item, cfg);
            var success = await TranscodeEngine.TranscodeItemAsync(
                item,
                cfg,
                line =>
                {
                    if (line.Contains("avhw", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("avsw", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("encoded", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("回退", StringComparison.Ordinal) ||
                        line.Contains("error", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine($"  {line}");
                    }
                },
                CancellationToken.None);

            Console.WriteLine($"[{i + 1}/{items.Count}] Status={item.Status} Info={item.MediaInfoSummary} Size={item.SizeSummary} Out={item.OutputPath} Err={item.ErrorMessage}");

            if (item.Status == "已跳过") skipped++;
            else if (success) ok++;
            else failed++;
        }

        Console.WriteLine($"[SUMMARY] OK={ok} Skipped={skipped} Failed={failed}");
        return failed == 0 ? 0 : 1;
    }

    private static void WriteCrashDiag(Exception ex)
    {
        try { File.WriteAllText(CrashLogPath, ex.ToString(), new System.Text.UTF8Encoding(false)); } catch { }
    }
}
