namespace G6ControlCenter.Models;

public sealed record DiagnosticProviderState(string Name, string State);

public sealed record DiagnosticSummaryData(
    string BuildLabel,
    bool IsElevated,
    string Cpu,
    string Gpu,
    string Battery,
    string Display,
    string PowerPlan,
    string Clv0001Discovery,
    IReadOnlyList<DiagnosticProviderState> Providers,
    string? ActivePreset = null,
    string? TrayState = null,
    string? PresetsPath = null,
    string? KeyboardStatus = null,
    string? CpuPowerLimits = null,
    string? GpuTuningStatus = null,
    string? SmartAutoStatus = null,
    string? SmartAutoConfigPath = null,
    string? CpuTuningStatus = null,
    string? OptimizerStatus = null);
