using System.Diagnostics;
using System.Runtime.InteropServices;
using WinForms = System.Windows.Forms;

namespace FluxBrake.Services;

public static class PostQueueActionService
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();

    public static string NormalizeAction(string? raw)
    {
        var key = (raw ?? string.Empty).Trim().ToLowerInvariant();
        return key switch
        {
            "notify" => "notify",
            "shutdown" => "shutdown",
            "sleep" => "sleep",
            "hibernate" => "hibernate",
            "lock" => "lock",
            "quit" => "quit",
            _ => "none"
        };
    }

    public static bool RequiresCountdown(string action) => NormalizeAction(action) switch
    {
        "shutdown" or "sleep" or "hibernate" or "lock" or "quit" => true,
        _ => false
    };

    public static string GetActionDisplayName(string action) => NormalizeAction(action) switch
    {
        "notify" => LocalizationManager.T("LocWhenDoneNotify"),
        "shutdown" => LocalizationManager.T("LocWhenDoneShutdown"),
        "sleep" => LocalizationManager.T("LocWhenDoneSleep"),
        "hibernate" => LocalizationManager.T("LocWhenDoneHibernate"),
        "lock" => LocalizationManager.T("LocWhenDoneLock"),
        "quit" => LocalizationManager.T("LocWhenDoneQuit"),
        _ => LocalizationManager.T("LocWhenDoneNone")
    };

    public static ProcessStartInfo BuildShutdownStartInfo()
    {
        var psi = new ProcessStartInfo
        {
            FileName = "shutdown.exe",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("/s");
        psi.ArgumentList.Add("/t");
        psi.ArgumentList.Add("0");
        return psi;
    }

    public static void ExecutePowerAction(string action, Action onQuit)
    {
        switch (NormalizeAction(action))
        {
            case "shutdown":
                Process.Start(BuildShutdownStartInfo());
                break;
            case "sleep":
                WinForms.Application.SetSuspendState(WinForms.PowerState.Suspend, force: false, disableWakeEvent: false);
                break;
            case "hibernate":
                WinForms.Application.SetSuspendState(WinForms.PowerState.Hibernate, force: false, disableWakeEvent: false);
                break;
            case "lock":
                _ = LockWorkStation();
                break;
            case "quit":
                onQuit();
                break;
        }
    }
}
