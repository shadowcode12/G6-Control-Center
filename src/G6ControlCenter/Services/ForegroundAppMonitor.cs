using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace G6ControlCenter.Services;

public interface IForegroundAppMonitor : IDisposable
{
    string GetActiveProcessName();
    int GetActiveProcessId() => 0;
    bool IsProcessAlive(int pid) => false;
    bool IsProcessAliveAndBusy(int pid) => false;
    void IDisposable.Dispose() { }
}

/// <summary>
/// Event-driven foreground process monitor using SetWinEventHook(EVENT_SYSTEM_FOREGROUND).
/// Caches the active process name and PID only when the foreground window changes, eliminating
/// per-tick Process.GetProcessById overhead. Falls back cleanly to on-demand lookup if
/// the WinEvent hook cannot be registered.
/// </summary>
public sealed class Win32ForegroundAppMonitor : IForegroundAppMonitor
{
    private const uint EventSystemForeground = 0x0003;
    private const uint WinEventOutOfContext = 0x0000;
    private const uint WinEventSkipOwnProcess = 0x0002;

    private readonly WinEventDelegate _hookDelegate;
    private readonly Dictionary<int, (TimeSpan CpuTime, DateTimeOffset SampledAt)> _cpuSamples = new();
    private readonly object _sampleGate = new();
    private int _sampleOpCount;
    private nint _hookHandle;
    private string _cachedProcessName = string.Empty;
    private int _cachedPid;
    private nint _lastHwnd;
    private bool _hookInstalled;
    private bool _disposed;

    public Win32ForegroundAppMonitor()
    {
        _hookDelegate = OnWinEvent;
        TryInstallHook();
        RefreshFromHwnd(GetForegroundWindow());
    }

    public bool IsHookActive => _hookInstalled;

    public string GetActiveProcessName()
    {
        if (_hookInstalled)
            return Volatile.Read(ref _cachedProcessName);

        return ReadProcessInfoFromHwnd(GetForegroundWindow()).Name;
    }

    public int GetActiveProcessId()
    {
        if (_hookInstalled)
            return Volatile.Read(ref _cachedPid);

        return ReadProcessInfoFromHwnd(GetForegroundWindow()).Pid;
    }

    public const double BusyTotalCpuFractionThreshold = 0.10;

    public static bool IsTotalCpuBusy(double cpuDeltaMs, double wallDeltaMs, int processorCount)
    {
        if (processorCount <= 0 || wallDeltaMs <= 10 || cpuDeltaMs < 0)
            return false;

        return (cpuDeltaMs / (wallDeltaMs * processorCount)) >= BusyTotalCpuFractionThreshold;
    }

    public bool IsProcessAlive(int pid)
    {
        if (pid <= 0)
            return false;

        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            lock (_sampleGate)
                _cpuSamples.Remove(pid);
            return false;
        }
    }

    public bool IsProcessAliveAndBusy(int pid)
    {
        if (pid <= 0)
            return false;

        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited)
            {
                lock (_sampleGate)
                    _cpuSamples.Remove(pid);
                return false;
            }

            var now = DateTimeOffset.UtcNow;
            var totalCpu = process.TotalProcessorTime;
            lock (_sampleGate)
            {
                if (_cpuSamples.TryGetValue(pid, out var previous))
                {
                    var wallMs = (now - previous.SampledAt).TotalMilliseconds;
                    var cpuMs = (totalCpu - previous.CpuTime).TotalMilliseconds;
                    _cpuSamples[pid] = (totalCpu, now);
                    return IsTotalCpuBusy(cpuMs, wallMs, Environment.ProcessorCount);
                }

                _cpuSamples[pid] = (totalCpu, now);
                if (++_sampleOpCount % 32 == 0 || _cpuSamples.Count > 64)
                    PruneExitedProcessesLocked();
                return true;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            lock (_sampleGate)
                _cpuSamples.Remove(pid);
            return false;
        }
    }

    internal int TrackedSampleCount
    {
        get
        {
            lock (_sampleGate)
                return _cpuSamples.Count;
        }
    }

    internal void SeedSampleForTest(int pid, TimeSpan cpuTime, DateTimeOffset sampledAt)
    {
        lock (_sampleGate)
            _cpuSamples[pid] = (cpuTime, sampledAt);
    }

    internal int PruneExitedProcesses()
    {
        lock (_sampleGate)
            return PruneExitedProcessesLocked();
    }

    private int PruneExitedProcessesLocked()
    {
        if (_cpuSamples.Count == 0)
            return 0;

        var stale = new List<int>();
        foreach (var pid in _cpuSamples.Keys)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited)
                    stale.Add(pid);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
            {
                stale.Add(pid);
            }
        }

        foreach (var pid in stale)
            _cpuSamples.Remove(pid);

        return stale.Count;
    }

    private void TryInstallHook()
    {
        try
        {
            _hookHandle = SetWinEventHook(
                EventSystemForeground,
                EventSystemForeground,
                nint.Zero,
                _hookDelegate,
                0,
                0,
                WinEventOutOfContext | WinEventSkipOwnProcess);
            _hookInstalled = _hookHandle != nint.Zero;
        }
        catch
        {
            _hookInstalled = false;
            _hookHandle = nint.Zero;
        }
    }

    private void OnWinEvent(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint idEventThread,
        uint dwmsEventTime)
    {
        if (eventType == EventSystemForeground)
            RefreshFromHwnd(hwnd);
    }

    private void RefreshFromHwnd(nint hwnd)
    {
        if (hwnd == nint.Zero || hwnd == _lastHwnd)
            return;

        _lastHwnd = hwnd;
        var (pid, name) = ReadProcessInfoFromHwnd(hwnd);
        Volatile.Write(ref _cachedPid, pid);
        Volatile.Write(ref _cachedProcessName, name);
    }

    private static (int Pid, string Name) ReadProcessInfoFromHwnd(nint hwnd)
    {
        try
        {
            if (hwnd == nint.Zero)
                return (0, string.Empty);

            _ = GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0)
                return (0, string.Empty);

            using var process = Process.GetProcessById(checked((int)pid));
            return (checked((int)pid), process.ProcessName ?? string.Empty);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return (0, string.Empty);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_hookHandle != nint.Zero)
        {
            try { _ = UnhookWinEvent(_hookHandle); }
            catch { }
            _hookHandle = nint.Zero;
            _hookInstalled = false;
        }
    }

    private delegate void WinEventDelegate(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint idEventThread,
        uint dwmsEventTime);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(
        uint eventMin,
        uint eventMax,
        nint hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(nint hWinEventHook);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);
}
