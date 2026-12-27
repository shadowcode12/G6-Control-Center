using System.Text.RegularExpressions;

namespace G6ControlCenter.Security;

/// <summary>
/// Redacts local usernames, machine names, and user profile paths before
/// diagnostic reports are copied or exported for public support issues.
/// </summary>
public static partial class LogSanitizer
{
    public const string RedactedToken = "<REDACTED>";

    [GeneratedRegex(@"([A-Za-z]:\\Users\\)([^\\/\r\n""':]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WindowsUserPathRegex();

    [GeneratedRegex(@"([A-Za-z]:/Users/)([^\\/\r\n""':]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForwardSlashUserPathRegex();

    public static string SanitizeForPublicSupport(string? rawText)
    {
        if (string.IsNullOrEmpty(rawText))
            return string.Empty;

        var sanitized = rawText;

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
            sanitized = sanitized.Replace(userProfile, @"C:\Users\" + RedactedToken, StringComparison.OrdinalIgnoreCase);

        sanitized = WindowsUserPathRegex().Replace(sanitized, $"$1{RedactedToken}");
        sanitized = ForwardSlashUserPathRegex().Replace(sanitized, $"$1{RedactedToken}");

        var machineName = Environment.MachineName;
        if (!string.IsNullOrWhiteSpace(machineName) && machineName.Length >= 2)
            sanitized = sanitized.Replace(machineName, RedactedToken, StringComparison.OrdinalIgnoreCase);

        var userName = Environment.UserName;
        if (!string.IsNullOrWhiteSpace(userName) && userName.Length >= 3)
        {
            var userPattern = $@"\b{Regex.Escape(userName)}\b";
            sanitized = Regex.Replace(sanitized, userPattern, RedactedToken, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        return sanitized;
    }
}
