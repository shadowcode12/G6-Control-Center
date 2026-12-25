using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

public static class DiagnosticSummaryFormatter
{
    public static string Format(DiagnosticSummaryData summary)
    {
        ArgumentNullException.ThrowIfNull(summary);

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
            $"CLV0001 discovery: {summary.Clv0001Discovery}",
            "Provider states:"
        };

        lines.AddRange(summary.Providers.Count == 0
            ? ["  No provider states collected."]
            : summary.Providers.Select(provider => $"  {provider.Name}: {provider.State}"));

        return string.Join(Environment.NewLine, lines);
    }
}
