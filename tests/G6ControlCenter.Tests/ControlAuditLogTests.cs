using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class ControlAuditLogTests
{
    [Fact]
    public void FileAuditLog_WritesReadableUtcIsoEntriesAndReadsRecentTail()
    {
        var testDirectory = Path.Combine(Path.GetTempPath(), "G6ControlCenterTests", Guid.NewGuid().ToString("N"));
        try
        {
            var log = new FileControlAuditLog(testDirectory);
            var timestamp = new DateTimeOffset(2026, 12, 26, 1, 2, 3, TimeSpan.FromHours(5.5));
            log.Write(new ControlAuditEntry(
                timestamp,
                "Display Refresh Rate",
                ControlAction.Applied,
                "60 Hz",
                "120 Hz",
                "Applied\r\nawaiting confirmation|"));

            var line = Assert.Single(log.ReadRecent(5));
            Assert.StartsWith(timestamp.ToUniversalTime().ToString("O"), line, StringComparison.Ordinal);
            Assert.Contains("| Display Refresh Rate | Applied | 60 Hz -> 120 Hz |", line);
            Assert.Contains("Applied awaiting confirmation/", line);
            Assert.Equal(log.FilePath, Path.Combine(testDirectory, "control-audit.log"));
        }
        finally
        {
            if (Directory.Exists(testDirectory))
                Directory.Delete(testDirectory, recursive: true);
        }
    }
}
