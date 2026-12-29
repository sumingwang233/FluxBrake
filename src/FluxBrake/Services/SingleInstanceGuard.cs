using System.Diagnostics;
using System.Threading;

namespace FluxBrake.Services;

public sealed class SingleInstanceGuard : IDisposable
{
    public const string DefaultMutexName = @"Local\FluxBrake_SingleInstance_Mutex";
    public const string DefaultActivateEventName = @"Local\FluxBrake_SingleInstance_Activate";
    public const string AllowMultiInstanceEnvVar = "FLUXBRAKE_ALLOW_MULTI_INSTANCE";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activateEvent;
    private readonly ManualResetEventSlim _stopEvent = new(false);
    private readonly Thread _listenerThread;
    private bool _disposed;

    private SingleInstanceGuard(Mutex mutex, EventWaitHandle activateEvent, Action? onActivate)
    {
        _mutex = mutex;
        _activateEvent = activateEvent;
        _listenerThread = new Thread(() =>
        {
            var handles = new WaitHandle[] { _activateEvent, _stopEvent.WaitHandle };
            while (!_stopEvent.IsSet)
            {
                try
                {
                    var signaled = WaitHandle.WaitAny(handles);
                    if (signaled == 0 && !_stopEvent.IsSet)
                        onActivate?.Invoke();
                    else
                        break;
                }
                catch
                {
                    break;
                }
            }
        })
        {
            IsBackground = true,
            Name = "FluxBrakeSingleInstanceListener"
        };
        _listenerThread.Start();
    }

    public static bool ShouldBypass(string[] args, bool isDebuggerAttached, string? envValue, bool isDebugBuild = false)
    {
        if (isDebugBuild || isDebuggerAttached)
            return true;

        if (!string.IsNullOrWhiteSpace(envValue))
        {
            var v = envValue.Trim();
            if (string.Equals(v, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(v, "true", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        foreach (var raw in args)
        {
            if (string.Equals(raw, "--selftest-features", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(raw, "--headless-batch", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(raw, "--allow-multi-instance", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static bool ShouldBypassCurrent(string[] args)
    {
#if DEBUG
        const bool isDebugBuild = true;
#else
        const bool isDebugBuild = false;
#endif
        var envVal = Environment.GetEnvironmentVariable(AllowMultiInstanceEnvVar);
        return ShouldBypass(args, Debugger.IsAttached, envVal, isDebugBuild);
    }

    public static SingleInstanceGuard? TryAcquire(
        out bool alreadyRunning,
        Action? onActivate = null,
        string? mutexName = null,
        string? activateEventName = null)
    {
        alreadyRunning = false;
        var mName = string.IsNullOrWhiteSpace(mutexName) ? DefaultMutexName : mutexName;
        var eName = string.IsNullOrWhiteSpace(activateEventName) ? DefaultActivateEventName : activateEventName;

        Mutex? mutex = null;
        try
        {
            mutex = new Mutex(initiallyOwned: true, mName, out var createdNew);
            if (!createdNew)
            {
                alreadyRunning = true;
                try
                {
                    if (EventWaitHandle.TryOpenExisting(eName, out var existingEvent))
                    {
                        using (existingEvent)
                            existingEvent.Set();
                    }
                }
                catch { }
                mutex.Dispose();
                return null;
            }

            var activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eName);
            return new SingleInstanceGuard(mutex, activateEvent, onActivate);
        }
        catch
        {
            try { mutex?.Dispose(); } catch { }
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _stopEvent.Set(); } catch { }
        try { _listenerThread.Join(300); } catch { }
        try { _activateEvent.Dispose(); } catch { }
        try { _stopEvent.Dispose(); } catch { }
        try { _mutex.ReleaseMutex(); } catch { }
        try { _mutex.Dispose(); } catch { }
    }
}
