using System.IO;
using System.Text;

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

        IReadOnlyList<string> tail;
        try
        {
            if (SafeLocalFileGuard.HasReparsePoint(path))
                return new DiagnosticLogResult(fileName, "Refusing to read log through a reparse point / symlink.", false, "Blocked (reparse point).");

            tail = ReadLastLinesReverse(path, _tailLineCount);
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

    /// <summary>Reads up to <paramref name="lineCount"/> trailing lines by seeking backward from EOF in 8 KB chunks.</summary>
    public static IReadOnlyList<string> ReadLastLinesReverse(string path, int lineCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lineCount);
        const int chunkSize = 8192;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length == 0)
            return [];

        var collected = new List<string>(lineCount);
        var leftover = string.Empty;
        var position = stream.Length;
        var buffer = new byte[chunkSize];
        var newlineCount = 0;

        while (position > 0 && newlineCount <= lineCount)
        {
            var readSize = (int)Math.Min(chunkSize, position);
            position -= readSize;
            stream.Seek(position, SeekOrigin.Begin);
            var read = stream.Read(buffer, 0, readSize);
            if (read <= 0)
                break;

            var chunk = Encoding.UTF8.GetString(buffer, 0, read) + leftover;
            var parts = chunk.Split('\n');
            leftover = position > 0 ? parts[0] : string.Empty;
            var startIndex = position > 0 ? 1 : 0;

            for (var i = parts.Length - 1; i >= startIndex; i--)
            {
                var line = parts[i].TrimEnd('\r');
                if (collected.Count == 0 && line.Length == 0)
                    continue;
                collected.Add(line);
                newlineCount++;
                if (collected.Count == lineCount)
                {
                    collected.Reverse();
                    return collected;
                }
            }
        }

        if (position == 0 && leftover.Length > 0 && collected.Count < lineCount)
            collected.Add(leftover.TrimEnd('\r'));

        collected.Reverse();
        return collected;
    }
}
