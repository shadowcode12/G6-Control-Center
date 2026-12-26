using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace G6ControlCenter.Services;

public interface IForegroundAppMonitor
{
    string GetActiveProcessName();
}

public sealed class Win32ForegroundAppMonitor : IForegroundAppMonitor
{
    public string GetActiveProcessName()
    {
        try
        {
            var hwnd = GetForegroundWindow();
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

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);
}
