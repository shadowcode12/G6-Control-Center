using System.IO;

namespace G6ControlCenter.Services;

public enum DiagnosticLogKind
{
    HardwareSensors,
    Startup,
    ControlAudit
}

public sealed record DiagnosticLogResult(string FileName, string Content, bool Exists, string Status);

public sealed class DiagnosticLogService
{
    private readonly int _tailLineCount;

    public DiagnosticLogService(string? logsDirectory = null, int tailLineCount = 200)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tailLineCount);
        LogsDirectory = logsDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "G6ControlCenter",
            "Logs");
        _tailLineCount = tailLineCount;
    }

    public string LogsDirectory { get; }

    public DiagnosticLogResult ReadTail(DiagnosticLogKind logKind)
    {
        var fileName = logKind switch
        {
            DiagnosticLogKind.HardwareSensors => "hardware-sensors.log",
            DiagnosticLogKind.Startup => "startup.log",
            DiagnosticLogKind.ControlAudit => "control-audit.log",
            _ => throw new ArgumentOutOfRangeException(nameof(logKind), logKind, "Unknown diagnostic log.")
        };
        var path = Path.Combine(LogsDirectory, fileName);

        var tail = new Queue<string>(_tailLineCount);
        try
        {
            using var reader = File.OpenText(path);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (tail.Count == _tailLineCount)
                    tail.Dequeue();
                tail.Enqueue(line);
            }
        }
        catch (FileNotFoundException)
        {
            return new DiagnosticLogResult(fileName, "Log file has not been created yet.", false, "Not created yet.");
        }
        catch (DirectoryNotFoundException)
        {
            return new DiagnosticLogResult(fileName, "Log file has not been created yet.", false, "Not created yet.");
        }

        var content = tail.Count == 0
            ? "Log file is empty."
            : string.Join(Environment.NewLine, tail);
        var status = tail.Count == 0
            ? "File exists · empty"
            : $"Showing the last {tail.Count} line(s) · {fileName}";
        return new DiagnosticLogResult(fileName, content, true, status);
    }
}
