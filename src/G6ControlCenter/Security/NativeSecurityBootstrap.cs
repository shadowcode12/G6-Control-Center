using System.Runtime.InteropServices;

namespace G6ControlCenter.Security;

/// <summary>
/// Process-level native security bootstrap and explicit HTTPS URL allowlist.
/// Must execute before any P/Invoke call loads native DLLs from System32.
/// </summary>
public static class NativeSecurityBootstrap
{
    private const uint LoadLibrarySearchSystem32 = 0x00000800;

    public const string RepositoryUrl = "https://github.com/shadowcode12/G6-Control-Center";
    public const string IssuesUrl = "https://github.com/shadowcode12/G6-Control-Center/issues";
    public const string ReleasesUrl = "https://github.com/shadowcode12/G6-Control-Center/releases";

    private static readonly object Gate = new();
    private static bool _attempted;

    public static bool IsSafeDllSearchEnforced { get; private set; }

    public static bool EnforceSafeDllSearchOrder()
    {
        lock (Gate)
        {
            if (_attempted)
                return IsSafeDllSearchEnforced;

            _attempted = true;
            try
            {
                IsSafeDllSearchEnforced = SetDefaultDllDirectories(LoadLibrarySearchSystem32);
            }
            catch (DllNotFoundException)
            {
                IsSafeDllSearchEnforced = false;
            }
            catch (EntryPointNotFoundException)
            {
                IsSafeDllSearchEnforced = false;
            }

            return IsSafeDllSearchEnforced;
        }
    }

    public static bool IsAllowedHttpsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        if (url.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch) || ch is '"' or '\'' or '\\' or '<' or '>' or '`' or '|' or ';' or '&'))
            return false;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrEmpty(uri.UserInfo))
            return false;

        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!uri.IsDefaultPort)
            return false;

        var path = uri.AbsolutePath;
        if (path.Contains("..", StringComparison.Ordinal))
            return false;

        return string.Equals(path, "/shadowcode12/G6-Control-Center", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith("/shadowcode12/G6-Control-Center/", StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDefaultDllDirectories(uint directoryFlags);
}
