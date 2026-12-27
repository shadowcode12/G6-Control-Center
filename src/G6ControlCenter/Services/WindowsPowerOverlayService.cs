using System.Buffers;
using System.Runtime.InteropServices;
using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

public interface IWindowsPowerOverlayService
{
    Guid? LastAppliedOverlay { get; }
    bool ApplyOverlayForTier(AdaptiveTier tier, bool isOnBattery);
}

/// <summary>
/// Pure Win32 Windows 10/11 Power Mode Overlay service (powrprof.dll!PowerSetActiveOverlayScheme)
/// aligning Intel Thread Director (P-core / E-core scheduler) with Smart Auto tiers.
/// Checks return codes and verifies read-back overlay where supported, logging at most one warning on failure.
/// </summary>
public sealed class WindowsPowerOverlayService : IWindowsPowerOverlayService
{
    public static readonly Guid BalancedSchemeGuid = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    public static readonly Guid BestPowerEfficiencyGuid = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
    public static readonly Guid BalancedOverlayGuid = new("00000000-0000-0000-0000-000000000000");
    public static readonly Guid BestPerformanceGuid = new("ded574b5-45a0-4f42-8737-46345c09c238");

    private readonly IPowerPlanControlBackend? _powerPlanBackend;
    private readonly Func<Guid, uint> _setOverlayNative;
    private readonly Func<Guid?> _getActiveOverlayNative;
    private readonly IControlAuditLog? _auditLog;
    private Guid? _lastAppliedOverlay;
    private bool _overlayWarningLogged;

    public WindowsPowerOverlayService(
        IPowerPlanControlBackend? powerPlanBackend = null,
        Func<Guid, uint>? setOverlayNative = null,
        Func<Guid?>? getActiveOverlayNative = null,
        IControlAuditLog? auditLog = null)
    {
        _powerPlanBackend = powerPlanBackend ?? new WindowsPowerPlanControlBackend();
        _setOverlayNative = setOverlayNative ?? PowerSetActiveOverlayScheme;
        _getActiveOverlayNative = getActiveOverlayNative
            ?? (setOverlayNative is null ? TryReadActualOverlayNative : static () => null);
        _auditLog = auditLog;
    }

    public Guid? LastAppliedOverlay => _lastAppliedOverlay;
    public Guid? VerifiedOverlay { get; private set; }
    public string? LastErrorMessage { get; private set; }
    public bool DidSwitchToBalanced { get; private set; }

    public static Guid GetOverlayGuidForTier(AdaptiveTier tier, bool isOnBattery)
    {
        if (isOnBattery)
            return BestPowerEfficiencyGuid;

        return tier switch
        {
            AdaptiveTier.Study => BestPowerEfficiencyGuid,
            AdaptiveTier.Entertainment => BalancedOverlayGuid,
            AdaptiveTier.Editing => BestPerformanceGuid,
            AdaptiveTier.Gaming => BestPerformanceGuid,
            _ => BalancedOverlayGuid
        };
    }

    public bool ApplyOverlayForTier(AdaptiveTier tier, bool isOnBattery)
    {
        var switchedPlan = false;
        // Windows Power Mode Overlays only take effect when the active scheme is Balanced.
        if (_powerPlanBackend is not null)
        {
            try
            {
                var active = _powerPlanBackend.GetActivePowerPlan();
                if (active != BalancedSchemeGuid)
                {
                    _powerPlanBackend.SetActivePowerPlan(BalancedSchemeGuid);
                    switchedPlan = true;
                    _lastAppliedOverlay = null; // Force re-applying overlay after scheme change
                }
            }
            catch
            {
                // Best-effort recovery; still attempt overlay write
            }
        }
        DidSwitchToBalanced = switchedPlan;

        var target = GetOverlayGuidForTier(tier, isOnBattery);
        if (_lastAppliedOverlay == target)
            return true;

        try
        {
            var status = _setOverlayNative(target);
            if (status != 0)
            {
                RecordWarningOnce($"PowerSetActiveOverlayScheme returned status 0x{status:X8} for {tier}.");
                return false;
            }

            var actual = _getActiveOverlayNative();
            if (actual.HasValue && actual.Value != target)
            {
                VerifiedOverlay = actual.Value;
                RecordWarningOnce($"Power overlay verification mismatch: expected {target}, active {actual.Value}.");
                return false;
            }

            VerifiedOverlay = actual ?? target;
            _lastAppliedOverlay = target;
            LastErrorMessage = null;
            return true;
        }
        catch (DllNotFoundException ex)
        {
            RecordWarningOnce($"powrprof.dll unavailable for PowerSetActiveOverlayScheme: {ex.Message}");
            return false;
        }
        catch (EntryPointNotFoundException ex)
        {
            RecordWarningOnce($"PowerSetActiveOverlayScheme entry point missing on this Windows build: {ex.Message}");
            return false;
        }
    }

    private void RecordWarningOnce(string message)
    {
        LastErrorMessage = message;
        if (_overlayWarningLogged)
            return;

        _overlayWarningLogged = true;
        try
        {
            _auditLog?.Write(new ControlAuditEntry(
                DateTimeOffset.UtcNow,
                "Windows Power Overlay",
                ControlAction.Failed,
                _lastAppliedOverlay?.ToString() ?? "Unknown",
                "Overlay verify",
                $"WARNING: {message}"));
        }
        catch
        {
            // Never fail Smart Auto evaluation due to audit log write failure.
        }
    }

    private static Guid? TryReadActualOverlayNative()
    {
        try
        {
            return PowerGetActualOverlayScheme(out var actual) == 0 ? actual : null;
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
    }

    [DllImport("powrprof.dll", EntryPoint = "PowerSetActiveOverlayScheme")]
    private static extern uint PowerSetActiveOverlayScheme(Guid overlaySchemeGuid);

    [DllImport("powrprof.dll", EntryPoint = "PowerGetActualOverlayScheme")]
    private static extern uint PowerGetActualOverlayScheme(out Guid actualOverlayGuid);
}

public interface ISystemActivityMonitor
{
    bool IsFullscreenD3DActive();
    double GetUserIdleSeconds();
    bool IsBorderlessFullscreenActive() => false;
    bool IsDisplayAwakeRequested() => false;
}

/// <summary>
/// Zero-allocation Win32 activity monitor:
/// - shell32.dll!SHQueryUserNotificationState (QUNS_RUNNING_D3D_FULL_SCREEN == 3)
/// - user32.dll borderless fullscreen fallback (GetForegroundWindow + GetWindowRect vs GetMonitorInfo rcMonitor)
/// - powrprof.dll!CallNtPowerInformation(SystemExecutionState) for ES_DISPLAY_REQUIRED playback detection
/// - user32.dll!GetLastInputInfo (elapsed idle seconds since last keyboard/mouse input)
/// </summary>
public sealed class Win32SystemActivityMonitor : ISystemActivityMonitor
{
    private const int QunsRunningD3dFullScreen = 3;
    private const uint MonitorDefaultToNearest = 2;
    private const int SystemExecutionStateInfoLevel = 16;
    private const int DwmwaExtendedFrameBounds = 9;
    private const int DwmwaCloaked = 14;
    private const int GwlStyle = -16;
    public const long WsCaption = 0x00C00000L;
    public const int BoundsTolerancePx = 2;
    public const uint EsDisplayRequired = 0x00000002u;

    private static readonly string[] IgnoredShellClasses =
    [
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow"
    ];

    public static bool IsWindowCoveringMonitor(
        int winLeft, int winTop, int winRight, int winBottom,
        int monLeft, int monTop, int monRight, int monBottom,
        string? className) =>
        IsBorderlessFullscreenCandidate(
            winLeft, winTop, winRight, winBottom,
            monLeft, monTop, monRight, monBottom,
            className,
            windowStyle: 0,
            isCloaked: false);

    public static bool IsBorderlessFullscreenCandidate(
        int winLeft, int winTop, int winRight, int winBottom,
        int monLeft, int monTop, int monRight, int monBottom,
        string? className,
        long windowStyle,
        bool isCloaked)
    {
        if (isCloaked)
            return false;

        // Reject normal captioned/framed windows (e.g. maximized browsers with auto-hidden taskbar).
        if ((windowStyle & WsCaption) != 0)
            return false;

        if (!string.IsNullOrEmpty(className) &&
            IgnoredShellClasses.Contains(className, StringComparer.OrdinalIgnoreCase))
            return false;

        var monWidth = monRight - monLeft;
        var monHeight = monBottom - monTop;
        if (monWidth <= 0 || monHeight <= 0)
            return false;

        return winLeft <= monLeft + BoundsTolerancePx &&
               winTop <= monTop + BoundsTolerancePx &&
               winRight >= monRight - BoundsTolerancePx &&
               winBottom >= monBottom - BoundsTolerancePx;
    }

    public static bool HasDisplayRequiredFlag(uint executionState) =>
        (executionState & EsDisplayRequired) != 0;

    public bool IsFullscreenD3DActive()
    {
        try
        {
            return SHQueryUserNotificationState(out var state) == 0 && state == QunsRunningD3dFullScreen;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    public bool IsBorderlessFullscreenActive()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == nint.Zero || !IsWindowVisible(hwnd) || IsIconic(hwnd))
                return false;

            var cloaked = 0;
            try
            {
                _ = DwmGetWindowAttribute(hwnd, DwmwaCloaked, out cloaked, sizeof(int));
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }

            if (cloaked != 0)
                return false;

            var classBuf = ArrayPool<char>.Shared.Rent(64);
            string className;
            try
            {
                var len = GetClassName(hwnd, classBuf, 64);
                className = len > 0 ? new string(classBuf, 0, len) : string.Empty;
            }
            finally
            {
                ArrayPool<char>.Shared.Return(classBuf);
            }

            RECT winRect;
            var gotDwmBounds = false;
            try
            {
                gotDwmBounds = DwmGetWindowAttribute(hwnd, DwmwaExtendedFrameBounds, out winRect, Marshal.SizeOf<RECT>()) == 0;
            }
            catch (DllNotFoundException) { winRect = default; }
            catch (EntryPointNotFoundException) { winRect = default; }

            if (!gotDwmBounds && !GetWindowRect(hwnd, out winRect))
                return false;

            var hMonitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (hMonitor == nint.Zero)
                return false;

            var monInfo = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(hMonitor, ref monInfo))
                return false;

            var style = GetWindowLongPtr(hwnd, GwlStyle).ToInt64();
            return IsBorderlessFullscreenCandidate(
                winRect.Left, winRect.Top, winRect.Right, winRect.Bottom,
                monInfo.rcMonitor.Left, monInfo.rcMonitor.Top, monInfo.rcMonitor.Right, monInfo.rcMonitor.Bottom,
                className,
                style,
                isCloaked: false);
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    public bool IsDisplayAwakeRequested()
    {
        try
        {
            var status = CallNtPowerInformation(
                SystemExecutionStateInfoLevel,
                nint.Zero,
                0,
                out uint executionState,
                sizeof(uint));
            return status == 0 && HasDisplayRequiredFlag(executionState);
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    public double GetUserIdleSeconds()
    {
        try
        {
            var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            if (!GetLastInputInfo(ref info))
                return 0;

            var elapsedMs = unchecked((uint)Environment.TickCount - info.dwTime);
            return elapsedMs / 1000.0;
        }
        catch (DllNotFoundException) { return 0; }
        catch (EntryPointNotFoundException) { return 0; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint hWnd, [Out] char[] lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint hMonitor, ref MONITORINFO lpmi);

    [DllImport("powrprof.dll")]
    private static extern int CallNtPowerInformation(
        int informationLevel,
        nint inputBuffer,
        uint inputBufferLength,
        out uint outputBuffer,
        uint outputBufferLength);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);
}
