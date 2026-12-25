using System.IO;
using G6ControlCenter.Models;
using G6ControlCenter.Services;
using G6ControlCenter.UI;

namespace G6ControlCenter.Tests;

public sealed class DiagnosticsTests
{
    [Fact]
    public void SummaryFormatter_ProducesAStablePlainTextSnapshot()
    {
        var summary = new DiagnosticSummaryData(
            "v0.7.0 · OS-Native Controls & Audit Log",
            false,
            "12% load; 4200 MHz clock; 54°C temperature",
            "NVIDIA; 68%; 71°C",
            "82% charge; +8.0 W (+8,000 mW)",
            "1920 × 1080; 165 Hz",
            "Balanced",
            "Not detected",
            [
                new DiagnosticProviderState("WMI processor", "Available"),
                new DiagnosticProviderState("PDH processor", "Unavailable")
            ]);

        Assert.Equal(
            string.Join(Environment.NewLine,
            [
                "G6 Control Center diagnostic summary",
                "Build: v0.7.0 · OS-Native Controls & Audit Log",
                "Elevated: No",
                "CPU: 12% load; 4200 MHz clock; 54°C temperature",
                "GPU: NVIDIA; 68%; 71°C",
                "Battery: 82% charge; +8.0 W (+8,000 mW)",
                "Display: 1920 × 1080; 165 Hz",
                "Power plan: Balanced",
                "CLV0001 discovery: Not detected",
                "Provider states:",
                "  WMI processor: Available",
                "  PDH processor: Unavailable"
            ]),
            DiagnosticSummaryFormatter.Format(summary));
    }

    [Fact]
    public void LogService_ReportsMissingFilesWithoutThrowing()
    {
        var logsDirectory = Path.Combine(Path.GetTempPath(), "G6ControlCenter.Tests", Guid.NewGuid().ToString("N"));
        var service = new DiagnosticLogService(logsDirectory);

        var result = service.ReadTail(DiagnosticLogKind.Startup);

        Assert.False(result.Exists);
        Assert.Equal("startup.log", result.FileName);
        Assert.Equal("Log file has not been created yet.", result.Content);
        Assert.Equal("Not created yet.", result.Status);
    }

    [Fact]
    public void LogService_ReturnsOnlyTheConfiguredTail()
    {
        var logsDirectory = Path.Combine(Path.GetTempPath(), "G6ControlCenter.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(logsDirectory);
        try
        {
            File.WriteAllLines(Path.Combine(logsDirectory, "hardware-sensors.log"), ["first", "second", "third"]);
            var result = new DiagnosticLogService(logsDirectory, tailLineCount: 2)
                .ReadTail(DiagnosticLogKind.HardwareSensors);

            Assert.True(result.Exists);
            Assert.Equal($"second{Environment.NewLine}third", result.Content);
            Assert.Equal("Showing the last 2 line(s) · hardware-sensors.log", result.Status);
        }
        finally
        {
            File.Delete(Path.Combine(logsDirectory, "hardware-sensors.log"));
            Directory.Delete(logsDirectory);
        }
    }

    [Fact]
    public void DiagnosticsWorkspace_CanSelectTheControlAuditLog()
    {
        var logsDirectory = Path.Combine(Path.GetTempPath(), "G6ControlCenter.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(logsDirectory);
        try
        {
            File.WriteAllText(Path.Combine(logsDirectory, "control-audit.log"), "audit entry");
            var viewModel = new DiagnosticsWorkspaceViewModel(new DiagnosticLogService(logsDirectory));

            viewModel.SelectControlAuditLogCommand.Execute(null);

            Assert.Equal(DiagnosticLogKind.ControlAudit, viewModel.SelectedLog);
            Assert.True(viewModel.IsControlAuditLogSelected);
            Assert.Equal("audit entry", viewModel.LogContent);
            Assert.Contains("control-audit.log", viewModel.LogStatus, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(Path.Combine(logsDirectory, "control-audit.log"));
            Directory.Delete(logsDirectory);
        }
    }

    [Fact]
    public void DiagnosticsWorkspace_ReportsMissingDriverInventoryClearly()
    {
        var logsDirectory = Path.Combine(Path.GetTempPath(), "G6ControlCenter.Tests", Guid.NewGuid().ToString("N"));
        var viewModel = new DiagnosticsWorkspaceViewModel(new DiagnosticLogService(logsDirectory));
        viewModel.Refresh();

        Assert.Empty(viewModel.DriverInventoryFindings);
        Assert.Contains("No driver inventory loaded", viewModel.DriverInventoryStatus, StringComparison.Ordinal);
        Assert.Contains("hardware-sensors.log", viewModel.LogStatus, StringComparison.Ordinal);
    }

    [Fact]
    public void DiagnosticsWorkspace_LoadsAndDisplaysDriverInventoryFindings()
    {
        var logsDirectory = Path.Combine(Path.GetTempPath(), "G6ControlCenter.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(logsDirectory);
        try
        {
            File.WriteAllText(
                Path.Combine(logsDirectory, "driver-inventory.json"),
                """
                {
                  "schemaVersion": 1,
                  "binaries": [],
                  "bindings": [
                    {
                      "serviceName": "AcpiBridge1",
                      "imagePath": "\\SystemRoot\\System32\\drivers\\AcpiBridge1.sys",
                      "expectedBinaryName": "AcpiBridge.sys"
                    }
                  ]
                }
                """);

            var viewModel = new DiagnosticsWorkspaceViewModel(new DiagnosticLogService(logsDirectory));
            viewModel.Refresh();

            Assert.Contains(
                $"{viewModel.DriverInventoryFindings.Count} finding",
                viewModel.DriverInventoryStatus,
                StringComparison.Ordinal);
            Assert.Contains(
                viewModel.DriverInventoryFindings,
                finding => finding.Code == "binding_name_mismatch");
        }
        finally
        {
            File.Delete(Path.Combine(logsDirectory, "driver-inventory.json"));
            Directory.Delete(logsDirectory);
        }
    }
}
