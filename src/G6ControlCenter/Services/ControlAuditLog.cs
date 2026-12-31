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
    private const long MaxLogFileBytes = 5 * 1024 * 1024;
    private const int MaxBackupFiles = 2;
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
            lock (FileLock)
            {
                SafeLocalFileGuard.EnsureSafeDirectory(LogsDirectory);
                RotateIfNeededLocked();
                SafeLocalFileGuard.SafeAppendAllText(
                    FilePath,
                    Format(entry) + Environment.NewLine,
                    new UTF8Encoding(false));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // A locked, symlinked, or unwritable log must never stop a hardware revert to safe defaults.
            System.Diagnostics.Trace.WriteLine($"Control audit log write failed: {ex.Message}");
        }
    }

    public IReadOnlyList<string> ReadRecent(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        try
        {
            lock (FileLock)
            {
                if (!File.Exists(FilePath) || SafeLocalFileGuard.HasReparsePoint(FilePath))
                    return [];

                return DiagnosticLogService.ReadLastLinesReverse(FilePath, count);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private void RotateIfNeededLocked()
    {
        if (SafeLocalFileGuard.HasReparsePoint(LogsDirectory) ||
            !File.Exists(FilePath) ||
            SafeLocalFileGuard.HasReparsePoint(FilePath))
            return;

        var info = new FileInfo(FilePath);
        if (info.Length < MaxLogFileBytes)
            return;

        for (var i = MaxBackupFiles; i >= 1; i--)
        {
            var src = i == 1 ? FilePath : $"{FilePath}.{i - 1}";
            var dst = $"{FilePath}.{i}";
            if (!File.Exists(src) || SafeLocalFileGuard.HasReparsePoint(src))
                continue;
            if (SafeLocalFileGuard.HasReparsePoint(dst))
                continue;

            File.Move(src, dst, overwrite: true);
        }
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
