using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace G6ControlCenter.Services;

/// <summary>
/// Reparse-point-safe file writer and Admin-protected ProgramData storage helper.
/// Prevents symlink/junction redirection when writing logs or persistent state from an elevated process.
/// </summary>
public static class SafeLocalFileGuard
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint CreateNew = 1;
    private const uint OpenExisting = 3;
    private const uint OpenAlways = 4;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileEnd = 2;

    public static string ProtectedProgramDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "G6ControlCenter");

    public static string ProtectedStartupProfilePath =>
        Path.Combine(ProtectedProgramDataDirectory, "startup-profile.json");

    public static string ProtectedDgpuOffFlagPath =>
        Path.Combine(ProtectedProgramDataDirectory, "dgpu-off-state.flag");

    /// <summary>
    /// Creates the directory if missing and, when running elevated on Windows for ProgramData,
    /// restricts write access to Administrators and SYSTEM (Users get ReadAndExecute only).
    /// </summary>
    public static void EnsureSafeDirectory(string directoryPath, bool applyAdminOnlyWriteAcl = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        var fullDir = Path.GetFullPath(directoryPath);

        if (applyAdminOnlyWriteAcl && IsProcessElevated())
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

            security.AddAccessRule(new FileSystemAccessRule(
                systemSid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                adminsSid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                usersSid,
                FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));

            if (!Directory.Exists(fullDir))
            {
                var info = new DirectoryInfo(fullDir);
                info.Create(security);
            }
            else
            {
                ThrowIfReparsePoint(fullDir);
                new DirectoryInfo(fullDir).SetAccessControl(security);
            }
            return;
        }

        if (!Directory.Exists(fullDir))
            Directory.CreateDirectory(fullDir);

        ThrowIfReparsePoint(fullDir);
    }

    public static bool HasReparsePoint(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            var full = Path.GetFullPath(path);
            if (File.Exists(full) || Directory.Exists(full))
            {
                var attrs = File.GetAttributes(full);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    return true;
            }

            var current = Path.GetDirectoryName(full);
            while (!string.IsNullOrEmpty(current))
            {
                if (Directory.Exists(current))
                {
                    var attrs = File.GetAttributes(current);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        return true;
                }

                var parent = Path.GetDirectoryName(current);
                if (parent == current)
                    break;
                current = parent;
            }

            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Fail closed: if attributes cannot be inspected, treat path as unsafe.
            return true;
        }
    }

    public static void SafeDeleteIfExists(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        var fullPath = Path.GetFullPath(path);
        if (HasReparsePoint(fullPath))
            throw new IOException($"Refusing to delete reparse point / symbolic link path: {fullPath}");

        try
        {
            if (File.Exists(fullPath))
                File.Delete(fullPath);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    public static void ThrowIfReparsePoint(string path)
    {
        if (HasReparsePoint(path))
            throw new IOException($"Refusing to access reparse point / symbolic link path: {path}");
    }

    public static void SafeAppendAllText(string path, string content, Encoding? encoding = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath)
            ?? throw new IOException($"Invalid file path: {path}");

        EnsureSafeDirectory(dir);
        ThrowIfReparsePoint(dir);

        var bytes = (encoding ?? new UTF8Encoding(false)).GetBytes(content);
        using var handle = OpenSafeHandle(fullPath, GenericWrite, OpenAlways);
        if (!SetFilePointerEx(handle, 0, out _, FileEnd))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to seek log file to end.");

        using var stream = new FileStream(handle, FileAccess.Write, bufferSize: 4096, isAsync: false);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }

    public static void SafeWriteAllTextAtomic(
        string path,
        string content,
        Encoding? encoding = null,
        bool applyAdminOnlyWriteAcl = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath)
            ?? throw new IOException($"Invalid file path: {path}");

        EnsureSafeDirectory(dir, applyAdminOnlyWriteAcl);
        ThrowIfReparsePoint(dir);
        if (File.Exists(fullPath) && (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Refusing to overwrite reparse point: {fullPath}");

        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        var effectiveEncoding = encoding ?? new UTF8Encoding(false);
        var preamble = effectiveEncoding.GetPreamble();
        var bytes = effectiveEncoding.GetBytes(content);
        try
        {
            using (var handle = OpenSafeHandle(tempPath, GenericWrite, CreateNew))
            using (var stream = new FileStream(handle, FileAccess.Write, bufferSize: 4096, isAsync: false))
            {
                if (preamble.Length > 0)
                    stream.Write(preamble, 0, preamble.Length);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
            }

            ThrowIfReparsePoint(dir);
            ThrowIfReparsePoint(fullPath);

            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            try
            {
                SafeDeleteIfExists(tempPath);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static bool TryReadSafeText(string path, int maxBytes, out string content, out string? error)
    {
        content = string.Empty;
        error = null;
        try
        {
            var fullPath = Path.GetFullPath(path);
            if (!File.Exists(fullPath))
            {
                error = "File does not exist.";
                return false;
            }

            ThrowIfReparsePoint(fullPath);
            using var handle = OpenSafeHandle(fullPath, GenericRead, OpenExisting);
            using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 4096, isAsync: false);
            if (stream.Length > maxBytes)
            {
                var limitLabel = maxBytes >= 1024 && maxBytes % 1024 == 0
                    ? $"{maxBytes / 1024} KB"
                    : $"{maxBytes} bytes";
                error = $"File exceeds max allowed size ({limitLabel}).";
                return false;
            }

            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            content = reader.ReadToEnd();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool IsProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static SafeFileHandle OpenSafeHandle(string fullPath, uint access, uint creationDisposition)
    {
        var handle = CreateFileW(
            fullPath,
            access,
            FileShareRead,
            nint.Zero,
            creationDisposition,
            FileAttributeNormal | FileFlagOpenReparsePoint,
            nint.Zero);

        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Safe open failed for {fullPath}");

        if (!GetFileInformationByHandle(handle, out var info))
        {
            var err = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(err, $"Could not inspect file handle for {fullPath}");
        }

        if ((info.FileAttributes & FileAttributeReparsePoint) != 0)
        {
            handle.Dispose();
            throw new IOException($"Refusing to access reparse point / symbolic link: {fullPath}");
        }

        return handle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFilePointerEx(
        SafeFileHandle hFile,
        long liDistanceToMove,
        out long lpNewFilePointer,
        uint dwMoveMethod);
}
