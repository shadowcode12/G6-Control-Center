namespace G6ControlCenter.Models;

public enum AdaptiveTier
{
    Study,
    Entertainment,
    Editing,
    Gaming
}

public sealed class SmartAutoConfig
{
    public bool AutoSwitchRefreshOnPowerChange { get; set; } = true;
    public int GamingGpuCapMHz { get; set; } = 1800;
    public List<string> CustomGameProcesses { get; set; } = [];
    public List<string> CustomEditingProcesses { get; set; } = [];
}

public sealed record AdaptiveTelemetrySnapshot(
    bool IsOnAcPower,
    double CpuLoadPercent,
    double Gpu3DLoadPercent,
    bool IsDgpuActive,
    string ForegroundProcessName,
    DateTimeOffset TimestampUtc,
    double? MaxTempC = null,
    bool IsFullscreenD3D = false,
    double UserIdleSeconds = 0,
    bool IsDisplayOff = false,
    bool IsBorderlessFullscreen = false,
    bool IsMediaOrDisplayAwake = false);

public sealed record AdaptiveTierDecision(
    AdaptiveTier Tier,
    string Reason,
    bool IsTransition,
    bool ShouldSwitchRefreshRate,
    uint? TargetRefreshRateHz,
    bool BoostFanCoolingOnly = false,
    bool IsFanCoolingTransition = false,
    AdaptiveTier? PreviousTier = null);
