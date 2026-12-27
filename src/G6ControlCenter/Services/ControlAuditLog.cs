using System.IO;
using System.Text;

namespace G6ControlCenter.Services;

public enum ControlAction
{
    Requested,
    Applied,
    Confirmed,
    AutoReverted,
    Reverted,
    Failed
}

public sealed record ControlAuditEntry(
    DateTimeOffset Timestamp,
    string ControlType,
    ControlAction Action,
    string PreviousValue,
    string TargetValue,
    string ResultDetail);

public interface IControlAuditLog
{
    void Write(ControlAuditEntry entry);
    IReadOnlyList<string> ReadRecent(int count);
    string FilePath { get; }
}

public sealed class FileControlAuditLog : IControlAuditLog
{
    private static readonly object FileLock = new();

    public FileControlAuditLog(string? logsDirectory = null)
    {
        LogsDirectory = logsDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "G6ControlCenter",
            "Logs");
        FilePath = Path.Combine(LogsDirectory, "control-audit.log");
    }

    public string LogsDirectory { get; }
    public string FilePath { get; }

    public void Write(ControlAuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        try
        {
            Directory.CreateDirectory(LogsDirectory);
            lock (FileLock)
                File.AppendAllText(FilePath, Format(entry) + Environment.NewLine, new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A locked or unwritable log must never stop a hardware revert to safe defaults.
            System.Diagnostics.Trace.WriteLine($"Control audit log write failed: {ex.Message}");
        }
    }

    public IReadOnlyList<string> ReadRecent(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        var lines = new Queue<string>(count);
        try
        {
            lock (FileLock)
            {
                using var reader = File.OpenText(FilePath);
                string? line;
                while ((line = reader.ReadLine()) is not null)
                {
                    if (lines.Count == count)
                        lines.Dequeue();
                    lines.Enqueue(line);
                }
            }
        }
        catch (FileNotFoundException)
        {
            return [];
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }

        return lines.ToArray();
    }

    public static string Format(ControlAuditEntry entry) =>
        $"{entry.Timestamp.ToUniversalTime():O} | {Clean(entry.ControlType)} | {entry.Action} | " +
        $"{Clean(entry.PreviousValue)} -> {Clean(entry.TargetValue)} | {Clean(entry.ResultDetail)}";

    private static string Clean(string value)
    {
        var normalized = value.Replace('\r', ' ').Replace('\n', ' ').Replace('|', '/');
        return string.Join(' ', normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
