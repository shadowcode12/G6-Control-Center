using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace G6ControlCenter.Services;

/// <summary>
/// Registers a logon task that starts the app elevated in the tray. A scheduled task is used
/// because a Run registry entry cannot start an elevated process without a UAC prompt.
/// </summary>
public static class WindowsStartupRegistration
{
    public const string TaskName = "G6ControlCenter";
    public const string TrayArgument = "--tray";

    public static bool IsEnabled() => Run("/Query", "/TN", TaskName) == 0;

    public static bool SetEnabled(bool enabled)
    {
        if (!enabled)
            return Run("/Delete", "/TN", TaskName, "/F") == 0;

        var exePath = Environment.ProcessPath;
        // The task runs elevated, so the exe must sit where only Administrators can replace it.
        if (string.IsNullOrWhiteSpace(exePath) ||
            !IsInProtectedFolder(exePath, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)))
            return false;

        var xmlPath = BuildTaskXmlTempPath();
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var expectedXml = BuildTaskXml(exePath, identity.Name);
            SafeLocalFileGuard.SafeWriteAllTextAtomic(
                xmlPath,
                expectedXml,
                Encoding.Unicode,
                applyAdminOnlyWriteAcl: true);

            // Deny writes while schtasks reads, and verify non-reparse integrity and exact content.
            SafeLocalFileGuard.ThrowIfReparsePoint(xmlPath);
            using var locked = new FileStream(xmlPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new StreamReader(locked, Encoding.Unicode, true, 1024, leaveOpen: true);
            if (reader.ReadToEnd() != expectedXml)
                return false;
            return Run("/Create", "/TN", TaskName, "/XML", xmlPath, "/F") == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
        finally
        {
            try { SafeLocalFileGuard.SafeDeleteIfExists(xmlPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static string BuildTaskXmlTempPath(string? protectedDir = null) =>
        Path.Combine(protectedDir ?? SafeLocalFileGuard.ProtectedProgramDataDirectory, $"g6cc-task-{Guid.NewGuid():N}.xml");

    public static bool IsInProtectedFolder(string exePath, string programFiles) =>
        !string.IsNullOrWhiteSpace(programFiles) &&
        Path.GetFullPath(exePath).StartsWith(
            Path.TrimEndingDirectorySeparator(programFiles) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    // XML rather than command-line switches: the defaults would not start the task on battery.
    public static string BuildTaskXml(string exePath, string userName) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <Triggers>
            <LogonTrigger>
              <UserId>{SecurityElement.Escape(userName)}</UserId>
            </LogonTrigger>
          </Triggers>
          <Principals>
            <Principal id="Author">
              <UserId>{SecurityElement.Escape(userName)}</UserId>
              <LogonType>InteractiveToken</LogonType>
              <RunLevel>HighestAvailable</RunLevel>
            </Principal>
          </Principals>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
          </Settings>
          <Actions Context="Author">
            <Exec>
              <Command>{SecurityElement.Escape(exePath)}</Command>
              <Arguments>{TrayArgument}</Arguments>
            </Exec>
          </Actions>
        </Task>
        """;

    private static int Run(params string[] arguments)
    {
        try
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var argument in arguments)
                info.ArgumentList.Add(argument);

            using var process = Process.Start(info);
            if (process is null || !process.WaitForExit(10_000))
                return -1;
            return process.ExitCode;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return -1;
        }
    }
}
