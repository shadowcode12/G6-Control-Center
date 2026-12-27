using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace G6ControlCenter.Services;

public interface IForegroundAppMonitor : IDisposable
{
    string GetActiveProcessName();
    void IDisposable.Dispose() { }
}

/// <summary>
/// Event-driven foreground process monitor using SetWinEventHook(EVENT_SYSTEM_FOREGROUND).
/// Caches the active process name only when the foreground window changes, eliminating
/// per-tick Process.GetProcessById overhead. Falls back cleanly to on-demand lookup if
/// the WinEvent hook cannot be registered.
/// </summary>
public sealed class Win32ForegroundAppMonitor : IForegroundAppMonitor
{
    private const uint EventSystemForeground = 0x0003;
    private const uint WinEventOutOfContext = 0x0000;
    private const uint WinEventSkipOwnProcess = 0x0002;

    private readonly WinEventDelegate _hookDelegate;
    private nint _hookHandle;
    private string _cachedProcessName = string.Empty;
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

        return ReadProcessNameFromHwnd(GetForegroundWindow());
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
        var name = ReadProcessNameFromHwnd(hwnd);
        Volatile.Write(ref _cachedProcessName, name);
    }

    private static string ReadProcessNameFromHwnd(nint hwnd)
    {
        try
        {
            if (hwnd == nint.Zero)
                return string.Empty;

            _ = GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0)
                return string.Empty;

            using var process = Process.GetProcessById(checked((int)pid));
            return process.ProcessName ?? string.Empty;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return string.Empty;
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
