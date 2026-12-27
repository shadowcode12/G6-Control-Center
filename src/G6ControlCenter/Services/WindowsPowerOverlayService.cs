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
/// </summary>
public sealed class WindowsPowerOverlayService : IWindowsPowerOverlayService
{
    public static readonly Guid BalancedSchemeGuid = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    public static readonly Guid BestPowerEfficiencyGuid = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
    public static readonly Guid BalancedOverlayGuid = new("00000000-0000-0000-0000-000000000000");
    public static readonly Guid BestPerformanceGuid = new("ded574b5-45a0-4f42-8737-46345c09c238");

    private readonly IPowerPlanControlBackend? _powerPlanBackend;
    private readonly Func<Guid, uint> _setOverlayNative;
    private Guid? _lastAppliedOverlay;

    public WindowsPowerOverlayService(
        IPowerPlanControlBackend? powerPlanBackend = null,
        Func<Guid, uint>? setOverlayNative = null)
    {
        _powerPlanBackend = powerPlanBackend ?? new WindowsPowerPlanControlBackend();
        _setOverlayNative = setOverlayNative ?? PowerSetActiveOverlayScheme;
    }

    public Guid? LastAppliedOverlay => _lastAppliedOverlay;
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
            if (status == 0)
            {
                _lastAppliedOverlay = target;
                return true;
            }

            return false;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    [DllImport("powrprof.dll", EntryPoint = "PowerSetActiveOverlayScheme")]
    private static extern uint PowerSetActiveOverlayScheme(Guid overlaySchemeGuid);
}

public interface ISystemActivityMonitor
{
    bool IsFullscreenD3DActive();
    double GetUserIdleSeconds();
}

/// <summary>
/// Zero-allocation Win32 activity monitor:
/// - shell32.dll!SHQueryUserNotificationState (QUNS_RUNNING_D3D_FULL_SCREEN == 3)
/// - user32.dll!GetLastInputInfo (elapsed idle seconds since last keyboard/mouse input)
/// </summary>
public sealed class Win32SystemActivityMonitor : ISystemActivityMonitor
{
    private const int QunsRunningD3dFullScreen = 3;

    public bool IsFullscreenD3DActive()
    {
        try
        {
            return SHQueryUserNotificationState(out var state) == 0 && state == QunsRunningD3dFullScreen;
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

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);
}
