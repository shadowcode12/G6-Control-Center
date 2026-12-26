using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

public static class DiagnosticSummaryFormatter
{
    public static string FormatClv0001LiveSummary(
        string cpuTemperature,
        string gpuEcTemperature,
        string cpuFanRpm,
        string cpuFanDuty,
        string gpuFanRpm,
        string gpuFanDuty) =>
        $"CPU {cpuTemperature} · GPU EC {gpuEcTemperature} · CPU Fan {cpuFanRpm} ({cpuFanDuty}) · GPU Fan {gpuFanRpm} ({gpuFanDuty})";

    public static DiagnosticSummaryData BuildDiagnosticSummary(DiagnosticSummaryData summary)
    {
        ArgumentNullException.ThrowIfNull(summary);

        const string clvProviderName = "CLV0001 Read-Only Telemetry";
        var providers = summary.Providers.ToArray();
        var clvProvider = providers.LastOrDefault(provider =>
            string.Equals(provider.Name, clvProviderName, StringComparison.Ordinal));
        if (clvProvider is null)
            return summary;

        return summary with
        {
            Providers = providers
                .Where(provider => !string.Equals(provider.Name, clvProviderName, StringComparison.Ordinal))
                .Append(clvProvider)
                .ToArray()
        };
    }

    public static string Format(DiagnosticSummaryData summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        summary = BuildDiagnosticSummary(summary);

        var lines = new List<string>
        {
            "G6 Control Center diagnostic summary",
            $"Build: {summary.BuildLabel}",
            $"Elevated: {(summary.IsElevated ? "Yes" : "No")}",
            $"CPU: {summary.Cpu}",
            $"GPU: {summary.Gpu}",
            $"Battery: {summary.Battery}",
            $"Display: {summary.Display}",
            $"Power plan: {summary.PowerPlan}",
            $"CLV0001 discovery: {summary.Clv0001Discovery}"
        };

        if (!string.IsNullOrWhiteSpace(summary.ActivePreset))
            lines.Add($"Active preset: {summary.ActivePreset}");
        if (!string.IsNullOrWhiteSpace(summary.TrayState))
            lines.Add($"Tray state: {summary.TrayState}");
        if (!string.IsNullOrWhiteSpace(summary.PresetsPath))
            lines.Add($"Presets path: {summary.PresetsPath}");
        if (!string.IsNullOrWhiteSpace(summary.KeyboardStatus))
            lines.Add($"Keyboard lighting: {summary.KeyboardStatus}");
        if (!string.IsNullOrWhiteSpace(summary.CpuPowerLimits))
            lines.Add($"CPU power limits: {summary.CpuPowerLimits}");
        if (!string.IsNullOrWhiteSpace(summary.CpuTuningStatus))
            lines.Add($"CPU tuning (powrprof): {summary.CpuTuningStatus}");
        if (!string.IsNullOrWhiteSpace(summary.GpuTuningStatus))
            lines.Add($"GPU tuning: {summary.GpuTuningStatus}");
        if (!string.IsNullOrWhiteSpace(summary.OptimizerStatus))
            lines.Add($"System Optimizer: {summary.OptimizerStatus}");
        if (!string.IsNullOrWhiteSpace(summary.SmartAutoStatus))
            lines.Add($"Smart Auto: {summary.SmartAutoStatus}");
        if (!string.IsNullOrWhiteSpace(summary.SmartAutoConfigPath))
            lines.Add($"Smart Auto config: {summary.SmartAutoConfigPath}");

        lines.Add("Provider states:");

        lines.AddRange(summary.Providers.Count == 0
            ? ["  No provider states collected."]
            : summary.Providers.Select(provider => $"  {provider.Name}: {provider.State}"));

        return string.Join(Environment.NewLine, lines);
    }
}
