namespace G6ControlCenter.Models;

public sealed record RamSummary(
    double TotalMB,
    double UsedMB,
    double AvailableMB,
    double SystemCacheMB,
    double UsedPercent,
    double AvailablePercent,
    double SystemCachePercent,
    int BackgroundAppCount)
{
    public double TotalGB => TotalMB / 1024.0;
    public double InUseGB => UsedMB / 1024.0;
    public double AvailableGB => AvailableMB / 1024.0;
    public double SystemCacheGB => SystemCacheMB / 1024.0;

    public string UsedLabel => $"{InUseGB:0.0} GB ({UsedPercent:0}%)";
    public string AvailableLabel => $"{AvailableGB:0.0} GB ({AvailablePercent:0}%)";
    public string SystemCacheLabel => $"{SystemCacheGB:0.0} GB ({SystemCachePercent:0}%)";
    // Backward-compatible aliases
    public string FreeLabel => AvailableLabel;
    public string StandbyLabel => SystemCacheLabel;
}

public sealed record RamCleanResult(
    bool Succeeded,
    int TrimmedProcessCount,
    int SkippedProtectedCount,
    double FreedMB,
    string Message);

public sealed record GamingBoostResult(
    bool Succeeded,
    bool IsBoostActive,
    int AdjustedProcessCount,
    int RestoredProcessCount,
    string? PowerPlanChangedTo,
    string Message);

public sealed record CpuTuningState(
    CpuTurboBoostMode TurboBoostMode,
    int Epp,
    int MaxProcessorStatePercent,
    bool IsSupported,
    bool HasSessionOverride)
{
    public string Summary => IsSupported
        ? $"Turbo {FormatTurboMode(TurboBoostMode)} · EPP {Epp} · Max {MaxProcessorStatePercent}%"
        : "Unavailable";

    public static string FormatTurboMode(CpuTurboBoostMode mode) => mode switch
    {
        CpuTurboBoostMode.Disabled => "Disabled",
        CpuTurboBoostMode.EfficientEnabled => "Efficient Enabled",
        CpuTurboBoostMode.Aggressive => "Aggressive",
        _ => mode.ToString()
    };

    public static CpuTuningState Default { get; } = new(
        CpuTurboBoostMode.Aggressive,
        Epp: 50,
        MaxProcessorStatePercent: 100,
        IsSupported: true,
        HasSessionOverride: false);
}

public enum CpuTurboBoostMode : uint
{
    Disabled = 0,
    Aggressive = 2,
    EfficientEnabled = 3
}

public sealed record CpuTurboBoostOption(CpuTurboBoostMode Mode, string Label)
{
    public override string ToString() => Label;
}
