using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using FluxBrake.Models;

namespace FluxBrake.Services;

public sealed class ProcessPauseController
{
    [DllImport("ntdll.dll", SetLastError = false)]
    private static extern int NtSuspendProcess(IntPtr processHandle);

    [DllImport("ntdll.dll", SetLastError = false)]
    private static extern int NtResumeProcess(IntPtr processHandle);

    private readonly object _lock = new();
    private volatile bool _isInstantPaused;
    private int _activeLocalCount;
    private int _activeMacCount;
    private int _activeApiCount;
    private TaskCompletionSource _resumeTcs = CreateCompletedTcs();
    private readonly HashSet<Process> _localProcs = [];
    private readonly Dictionary<Process, (QueueItem Item, QueueItemState PrevState)> _localItems = [];
    private readonly Dictionary<string, (MacRemoteConfig Mac, QueueItem Item, QueueItemState PrevState)> _macJobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (Func<bool, Task> ToggleAsync, QueueItem Item, QueueItemState PrevState)> _apiJobs = new(StringComparer.Ordinal);

    public bool IsInstantPaused => _isInstantPaused;

    public int ActiveLocalCount => Volatile.Read(ref _activeLocalCount);
    public int ActiveMacCount => Volatile.Read(ref _activeMacCount);
    public int ActiveApiCount => Volatile.Read(ref _activeApiCount);
    public int ActiveTotalCount => ActiveLocalCount + ActiveMacCount + ActiveApiCount;

    public event Action? StateChanged;

    public Task WaitIfPausedAsync(CancellationToken ct)
    {
        Task waitTask;
        lock (_lock)
            waitTask = _resumeTcs.Task;
        return waitTask.IsCompleted ? Task.CompletedTask : waitTask.WaitAsync(ct);
    }

    public void RegisterLocalProcess(Process proc, QueueItem item)
    {
        bool suspendNow;
        lock (_lock)
        {
            if (_localProcs.Add(proc))
            {
                _localItems[proc] = (item, item.State == QueueItemState.Paused ? QueueItemState.EncodingHw : item.State);
                Interlocked.Increment(ref _activeLocalCount);
            }
            suspendNow = _isInstantPaused;
        }

        if (suspendNow)
        {
            TrySuspendLocal(proc);
            item.State = QueueItemState.Paused;
        }

        StateChanged?.Invoke();
    }

    public void UnregisterLocalProcess(Process proc)
    {
        lock (_lock)
        {
            if (_localProcs.Remove(proc))
            {
                _localItems.Remove(proc);
                var next = Interlocked.Decrement(ref _activeLocalCount);
                if (next < 0) Interlocked.Exchange(ref _activeLocalCount, 0);
            }
        }

        StateChanged?.Invoke();
    }

    public int ApplyLocalPriority(ProcessPriorityClass priorityClass)
    {
        List<Process> snapshot;
        lock (_lock)
            snapshot = [.. _localProcs];

        var updated = 0;
        foreach (var proc in snapshot)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.PriorityClass = priorityClass;
                    updated++;
                }
            }
            catch { }
        }
        return updated;
    }

    public void RegisterMacJob(string jobToken, MacRemoteConfig mac, QueueItem item)
    {
        bool pauseNow;
        lock (_lock)
        {
            if (!_macJobs.ContainsKey(jobToken))
                Interlocked.Increment(ref _activeMacCount);
            _macJobs[jobToken] = (mac, item, item.State == QueueItemState.Paused ? QueueItemState.EncodingMac : item.State);
            pauseNow = _isInstantPaused;
        }

        if (pauseNow)
        {
            item.State = QueueItemState.Paused;
            _ = Task.Run(() => SendMacSignalAsync(mac, jobToken, "STOP"));
        }

        StateChanged?.Invoke();
    }

    public void UnregisterMacJob(string jobToken)
    {
        lock (_lock)
        {
            if (_macJobs.Remove(jobToken))
            {
                var next = Interlocked.Decrement(ref _activeMacCount);
                if (next < 0) Interlocked.Exchange(ref _activeMacCount, 0);
            }
        }

        StateChanged?.Invoke();
    }

    public void RegisterApiJob(string jobToken, Func<bool, Task> togglePauseAsync, QueueItem item)
    {
        bool pauseNow;
        lock (_lock)
        {
            if (!_apiJobs.ContainsKey(jobToken))
                Interlocked.Increment(ref _activeApiCount);
            _apiJobs[jobToken] = (togglePauseAsync, item, item.State == QueueItemState.Paused ? QueueItemState.EncodingMac : item.State);
            pauseNow = _isInstantPaused;
        }

        if (pauseNow)
        {
            item.State = QueueItemState.Paused;
            _ = Task.Run(() => togglePauseAsync(true));
        }

        StateChanged?.Invoke();
    }

    public void UnregisterApiJob(string jobToken)
    {
        lock (_lock)
        {
            if (_apiJobs.Remove(jobToken))
            {
                var next = Interlocked.Decrement(ref _activeApiCount);
                if (next < 0) Interlocked.Exchange(ref _activeApiCount, 0);
            }
        }

        StateChanged?.Invoke();
    }

    public async Task SetInstantPausedAsync(bool pause)
    {
        List<(Process Proc, QueueItem Item, QueueItemState PrevState)> localSnap;
        List<(string Token, MacRemoteConfig Mac, QueueItem Item, QueueItemState PrevState)> macSnap;
        List<(string Token, Func<bool, Task> ToggleAsync, QueueItem Item, QueueItemState PrevState)> apiSnap;

        lock (_lock)
        {
            if (_isInstantPaused == pause)
                return;

            _isInstantPaused = pause;
            if (pause)
            {
                if (_resumeTcs.Task.IsCompleted)
                    _resumeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            else
            {
                _resumeTcs.TrySetResult();
                _resumeTcs = CreateCompletedTcs();
            }

            localSnap = _localItems
                .Select(kv =>
                {
                    var prev = pause && kv.Value.Item.State != QueueItemState.Paused
                        ? kv.Value.Item.State
                        : kv.Value.PrevState;
                    if (pause)
                        _localItems[kv.Key] = (kv.Value.Item, prev);
                    return (kv.Key, kv.Value.Item, prev);
                })
                .ToList();

            macSnap = _macJobs
                .Select(kv =>
                {
                    var prev = pause && kv.Value.Item.State != QueueItemState.Paused
                        ? kv.Value.Item.State
                        : kv.Value.PrevState;
                    if (pause)
                        _macJobs[kv.Key] = (kv.Value.Mac, kv.Value.Item, prev);
                    return (kv.Key, kv.Value.Mac, kv.Value.Item, prev);
                })
                .ToList();

            apiSnap = _apiJobs
                .Select(kv =>
                {
                    var prev = pause && kv.Value.Item.State != QueueItemState.Paused
                        ? kv.Value.Item.State
                        : kv.Value.PrevState;
                    if (pause)
                        _apiJobs[kv.Key] = (kv.Value.ToggleAsync, kv.Value.Item, prev);
                    return (kv.Key, kv.Value.ToggleAsync, kv.Value.Item, prev);
                })
                .ToList();
        }

        foreach (var (proc, item, prevState) in localSnap)
        {
            if (pause)
            {
                TrySuspendLocal(proc);
                if (item.State is QueueItemState.EncodingHw or QueueItemState.EncodingSw or QueueItemState.Probing)
                    item.State = QueueItemState.Paused;
            }
            else
            {
                TryResumeLocal(proc);
                if (item.State == QueueItemState.Paused)
                    item.State = prevState;
            }
        }

        if (macSnap.Count > 0)
        {
            var sig = pause ? "STOP" : "CONT";
            foreach (var (_, _, item, prevState) in macSnap)
            {
                if (pause && item.State == QueueItemState.EncodingMac)
                    item.State = QueueItemState.Paused;
                else if (!pause && item.State == QueueItemState.Paused)
                    item.State = prevState;
            }

            try
            {
                await Task.WhenAll(macSnap.Select(j => SendMacSignalAsync(j.Mac, j.Token, sig)));
            }
            catch { }
        }

        if (apiSnap.Count > 0)
        {
            foreach (var (_, _, item, prevState) in apiSnap)
            {
                if (pause && item.State == QueueItemState.EncodingMac)
                    item.State = QueueItemState.Paused;
                else if (!pause && item.State == QueueItemState.Paused)
                    item.State = prevState;
            }
            try
            {
                await Task.WhenAll(apiSnap.Select(j => j.ToggleAsync(pause)));
            }
            catch { }
        }

        StateChanged?.Invoke();
    }

    public void ReleaseForCancel()
    {
        List<Process> localSnap;
        List<(string Token, MacRemoteConfig Mac)> macSnap;
        List<Func<bool, Task>> apiSnap;

        lock (_lock)
        {
            _isInstantPaused = false;
            _resumeTcs.TrySetResult();
            _resumeTcs = CreateCompletedTcs();
            localSnap = _localProcs.ToList();
            macSnap = _macJobs.Select(kv => (kv.Key, kv.Value.Mac)).ToList();
            apiSnap = _apiJobs.Select(kv => kv.Value.ToggleAsync).ToList();
        }

        foreach (var proc in localSnap)
            TryResumeLocal(proc);

        foreach (var (token, mac) in macSnap)
            _ = Task.Run(() => SendMacSignalAsync(mac, token, "CONT"));

        foreach (var toggle in apiSnap)
            _ = Task.Run(() => toggle(false));

        StateChanged?.Invoke();
    }

    internal static string BuildMacSignalCommand(string jobToken, string signal)
    {
        var token = Regex.Replace(jobToken ?? string.Empty, @"[^a-zA-Z0-9_-]", "");
        var sig = string.Equals(signal, "STOP", StringComparison.OrdinalIgnoreCase) ? "STOP" : "CONT";
        var pidFile = $"/tmp/fluxbrake_pids/{token}.pid";
        return $"PF={ShellQuote(pidFile)}; if [ -f \"$PF\" ]; then P=$(cat \"$PF\" 2>/dev/null); if [ -n \"$P\" ]; then US=0; sudo -n true 2>/dev/null && US=1; (ps -eo pid=,ppid= 2>/dev/null || ps -axo pid=,ppid=) | awk -v r=\"$P\" '{{pp[$1]=$2}} END{{q[1]=r;h=1;t=1;while(h<=t){{x=q[h++];print x;for(i in pp)if(pp[i]==x)q[++t]=i}}}}' | while read -r X; do [ -n \"$X\" ] || continue; if [ \"$US\" = 1 ]; then sudo -n kill -{sig} \"$X\" 2>/dev/null; else kill -{sig} \"$X\" 2>/dev/null; fi; done; fi; fi";
    }

    private static async Task SendMacSignalAsync(MacRemoteConfig mac, string jobToken, string signal)
    {
        if (string.IsNullOrWhiteSpace(mac.Host) || string.IsNullOrWhiteSpace(mac.Username) || string.IsNullOrWhiteSpace(jobToken))
            return;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "ssh.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add("BatchMode=yes");
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add("ConnectTimeout=6");
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add("StrictHostKeyChecking=accept-new");
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add(mac.Port.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrWhiteSpace(mac.IdentityFile))
            {
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(mac.IdentityFile);
            }
            psi.ArgumentList.Add($"{mac.Username}@{mac.Host}");
            psi.ArgumentList.Add(BuildMacSignalCommand(jobToken, signal));

            using var proc = Process.Start(psi);
            if (proc is not null)
                await proc.WaitForExitAsync();
        }
        catch { }
    }

    private static void TrySuspendLocal(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                _ = NtSuspendProcess(proc.Handle);
        }
        catch { }
    }

    private static void TryResumeLocal(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                _ = NtResumeProcess(proc.Handle);
        }
        catch { }
    }

    private static TaskCompletionSource CreateCompletedTcs()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }

    private static string ShellQuote(string value)
        => "'" + value.Replace("'", "'\\''") + "'";
}
