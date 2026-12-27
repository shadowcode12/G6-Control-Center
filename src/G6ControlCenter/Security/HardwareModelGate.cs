using Microsoft.Win32;

namespace G6ControlCenter.Security;

/// <summary>
/// Allows CLV0001 hardware writes only on laptop model and BIOS combinations that have been
/// verified on real hardware. Anything else, including unreadable identity, stays read-only.
/// </summary>
public static class HardwareModelGate
{
    private const string BiosKey = @"HARDWARE\DESCRIPTION\System\BIOS";

    private static readonly (string Manufacturer, string Model, string Bios)[] Verified =
    [
        ("Gigabyte", "G6 KF", "FD12")
    ];

    /// <summary>Returns null when writes are allowed, otherwise the reason they are blocked.</summary>
    public static string? GetBlockReason(string? manufacturer, string? model, string? bios)
    {
        foreach (var entry in Verified)
        {
            if (Matches(manufacturer, entry.Manufacturer) &&
                Matches(model, entry.Model) &&
                Matches(bios, entry.Bios))
                return null;
        }

        return $"Read-only: hardware control is not verified on {Describe(manufacturer)} {Describe(model)} (BIOS {Describe(bios)}).";
    }

    public static string? GetBlockReasonForThisMachine()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(BiosKey);
            return GetBlockReason(
                key?.GetValue("SystemManufacturer") as string,
                key?.GetValue("SystemProductName") as string,
                key?.GetValue("BIOSVersion") as string);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            return GetBlockReason(null, null, null);
        }
    }

    private static bool Matches(string? actual, string expected) =>
        string.Equals(actual?.Trim(), expected, StringComparison.OrdinalIgnoreCase);

    private static string Describe(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "unknown" : value.Trim();
}
