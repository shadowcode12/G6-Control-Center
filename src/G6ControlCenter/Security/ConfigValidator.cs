using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using G6ControlCenter.Models;
using G6ControlCenter.Services;

namespace G6ControlCenter.Security;

/// <summary>
/// Hardens JSON configuration loading against oversized files, deep nesting,
/// command-injection-like process strings, and tampered hardware bounds.
/// </summary>
public static partial class ConfigValidator
{
    public const long MaxConfigFileBytes = 256 * 1024;
    public const int MaxJsonDepth = 8;
    public const int MaxProcessNameLength = 64;

    [GeneratedRegex("^[A-Za-z0-9._ -]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProcessNamePattern();

    public static JsonSerializerOptions CreateSafeJsonOptions() => new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        MaxDepth = MaxJsonDepth
    };

    public static bool TryReadSafeJsonText(string path, out string json, out string? error)
    {
        json = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(path))
        {
            error = "Config path is empty.";
            return false;
        }

        var info = new FileInfo(path);
        if (!info.Exists)
        {
            error = "Config file does not exist.";
            return false;
        }

        if (info.Length > MaxConfigFileBytes)
        {
            error = $"Config file exceeds maximum allowed size of {MaxConfigFileBytes / 1024} KB ({info.Length} bytes).";
            return false;
        }

        json = File.ReadAllText(path);
        return true;
    }

    public static async Task<(bool Success, string Json, string? Error)> TryReadSafeJsonTextAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return (false, string.Empty, "Config path is empty.");

        var info = new FileInfo(path);
        if (!info.Exists)
            return (false, string.Empty, "Config file does not exist.");

        if (info.Length > MaxConfigFileBytes)
            return (false, string.Empty, $"Config file exceeds maximum allowed size of {MaxConfigFileBytes / 1024} KB ({info.Length} bytes).");

        var json = await File.ReadAllTextAsync(path);
        return (true, json, null);
    }

    public static bool IsValidProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        var trimmed = name.Trim();
        if (trimmed.Length is 0 or > MaxProcessNameLength)
            return false;

        if (trimmed.Contains("..", StringComparison.Ordinal))
            return false;

        return ProcessNamePattern().IsMatch(trimmed);
    }

    public static List<string> SanitizeProcessList(IEnumerable<string>? rawList, out int rejectedCount)
    {
        rejectedCount = 0;
        var result = new List<string>();
        if (rawList is null)
            return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawList)
        {
            if (!IsValidProcessName(raw))
            {
                rejectedCount++;
                continue;
            }

            var cleaned = raw.Trim();
            if (seen.Add(cleaned))
                result.Add(cleaned);
        }

        return result;
    }

    public static (int Pl1Watts, int Pl2Watts, int Pl4Watts) ClampCpuPowerLimits(
        int pl1Watts,
        int pl2Watts,
        int pl4Watts,
        out bool wasClamped)
    {
        var safePl1 = Math.Clamp(pl1Watts, Clv0001CpuPowerPacketBuilder.MinPl1Watts, Clv0001CpuPowerPacketBuilder.MaxPl1Watts);
        var safePl2 = Math.Clamp(pl2Watts, safePl1, Clv0001CpuPowerPacketBuilder.MaxPl2Watts);
        var safePl4 = Math.Clamp(pl4Watts, safePl2, Clv0001CpuPowerPacketBuilder.MaxPl4Watts);
        wasClamped = safePl1 != pl1Watts || safePl2 != pl2Watts || safePl4 != pl4Watts;
        return (safePl1, safePl2, safePl4);
    }

    public static (int StartPercent, int StopPercent) ClampBatteryThresholds(
        int startPercent,
        int stopPercent,
        out bool wasClamped)
    {
        var minStop = Clv0001SystemControlPacketBuilder.MinBatteryStartPercent +
                      Clv0001SystemControlPacketBuilder.MinBatteryThresholdGap;
        var safeStop = Math.Clamp(stopPercent, minStop, Clv0001SystemControlPacketBuilder.MaxBatteryStopPercent);
        var safeStart = Math.Clamp(
            startPercent,
            Clv0001SystemControlPacketBuilder.MinBatteryStartPercent,
            safeStop - Clv0001SystemControlPacketBuilder.MinBatteryThresholdGap);
        wasClamped = safeStart != startPercent || safeStop != stopPercent;
        return (safeStart, safeStop);
    }

    public static int ClampGpuClockCap(int maxClockLockMHz, out bool wasClamped)
    {
        if (maxClockLockMHz == 0)
        {
            wasClamped = false;
            return 0;
        }

        if (maxClockLockMHz < 0)
        {
            wasClamped = true;
            return 0;
        }

        var safe = Math.Clamp(
            maxClockLockMHz,
            NvmlGpuTuningService.MinClockLockMHz,
            NvmlGpuTuningService.MaxClockLockMHz);
        wasClamped = safe != maxClockLockMHz;
        return safe;
    }

    public static FanCurveProfile ClampFanCurve(
        FanCurveProfile? curve,
        FanCurveProfile? anchor,
        out bool wasClamped)
    {
        var safeAnchor = anchor is not null && Clv0001FanControlPacketBuilder.ValidateCurve(anchor, out _)
            ? anchor
            : FanCurveProfile.Default;

        if (curve is null)
        {
            wasClamped = true;
            return safeAnchor;
        }

        var t0 = anchor is not null ? safeAnchor.T0 : Math.Clamp(curve.T0, 1, 95);
        var d0 = anchor is not null ? safeAnchor.D0 : Math.Clamp(curve.D0, 0, 100);
        if (t0 > 75)
            t0 = safeAnchor.T0;

        var t1 = Math.Clamp(curve.T1, t0 + 5, 85);
        var t2 = Math.Clamp(curve.T2, t1 + 5, 90);
        const int t3 = 100;

        var d1 = Math.Clamp(curve.D1, Math.Max(25, d0), 100);
        var d2 = Math.Clamp(curve.D2, Math.Max(40, d1), 100);
        const int d3 = 100;

        var clamped = new FanCurveProfile(t0, d0, t1, d1, t2, d2, t3, d3);
        if (!Clv0001FanControlPacketBuilder.ValidateCurve(clamped, out _))
        {
            wasClamped = true;
            return safeAnchor;
        }

        wasClamped = clamped != curve;
        return clamped;
    }

    public static void LogConfigWarning(IControlAuditLog? auditLog, string configName, string detail)
    {
        if (auditLog is null)
            return;

        try
        {
            auditLog.Write(new ControlAuditEntry(
                DateTimeOffset.UtcNow,
                $"Config security ({configName})",
                ControlAction.Reverted,
                "Loaded config",
                "Safe bounded value",
                $"WARNING: {detail}"));
        }
        catch
        {
            // Audit failure must never prevent safe fallback config loading.
        }
    }
}
