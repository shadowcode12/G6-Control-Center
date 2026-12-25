using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using G6ControlCenter.Models;
using G6ControlCenter.Providers.WmiPdh;

namespace G6ControlCenter.Services;

public interface ISystemPowerStatusReader
{
    SystemPowerStatusData Read();
}

public interface ISystemBatteryStateReader
{
    SystemBatteryStateData Read();
}

public interface IDesignedBatteryCapacityReader
{
    DesignedCapacityReading Read();
}

public sealed class BatteryTelemetryService(
    ISystemPowerStatusReader powerStatusReader,
    ISystemBatteryStateReader batteryStateReader,
    IDesignedBatteryCapacityReader designedCapacityReader)
{
    public BatteryTelemetrySnapshot Read()
    {
        SystemPowerStatusData? powerStatus = null;
        SystemBatteryStateData? batteryState = null;
        var systemStatusFailure = string.Empty;
        var batteryStateFailure = string.Empty;

        try
        {
            powerStatus = powerStatusReader.Read();
        }
        catch (Win32Exception ex)
        {
            systemStatusFailure = $"GetSystemPowerStatus failed: {ex.Message}";
        }

        try
        {
            batteryState = batteryStateReader.Read();
        }
        catch (PowerInformationException ex)
        {
            batteryStateFailure = ex.IsAccessDenied
                ? "CallNtPowerInformation access denied."
                : $"CallNtPowerInformation failed (0x{ex.StatusCode:X8}).";
        }

        var designedCapacity = designedCapacityReader.Read();
        var noBatteryReported = batteryState?.BatteryPresent == false || powerStatus?.BatteryFlag == 128;
        var hasBatteryReading = !noBatteryReported &&
            (batteryState?.BatteryPresent == true ||
             (powerStatus is not null && powerStatus.BatteryLifePercent is <= 100));

        var chargePercent = noBatteryReported
            ? "Not exposed"
            : powerStatus is null
                ? $"N/A ({systemStatusFailure})"
                : BatteryTelemetryFormatter.FormatChargePercent(powerStatus.BatteryLifePercent);
        var powerSource = powerStatus is null
            ? $"N/A ({systemStatusFailure})"
            : BatteryTelemetryFormatter.FormatPowerSource(powerStatus.AcLineStatus);
        var saver = powerStatus is null
            ? $"N/A ({systemStatusFailure})"
            : BatteryTelemetryFormatter.FormatBatterySaver(powerStatus.BatterySaverFlag);
        var remainingTime = powerStatus is null
            ? $"N/A ({systemStatusFailure})"
            : BatteryTelemetryFormatter.FormatEstimatedTimeRemaining(powerStatus.BatteryLifeTimeSeconds);

        var stateReason = string.IsNullOrWhiteSpace(batteryStateFailure)
            ? "N/A (not exposed)"
            : $"N/A ({batteryStateFailure})";
        var fullCapacity = noBatteryReported
            ? "Not exposed"
            : BatteryTelemetryFormatter.FormatCapacity(ReadCapacity(batteryState?.MaxCapacityMWh), stateReason);
        var remainingCapacity = noBatteryReported
            ? "Not exposed"
            : BatteryTelemetryFormatter.FormatCapacity(ReadCapacity(batteryState?.RemainingCapacityMWh), stateReason);
        var chargeRateValue = ReadChargeRate(batteryState);
        var chargeRate = noBatteryReported
            ? "Not exposed"
            : chargeRateValue is null
                ? stateReason
                : BatteryTelemetryFormatter.FormatChargeRate(chargeRateValue);

        var designedText = designedCapacity.CapacityMWh is double designed
            ? BatteryTelemetryFormatter.FormatCapacity(designed)
            : designedCapacity.Detail;
        var wearText = BatteryTelemetryFormatter.FormatWearPercent(
            designedCapacity.CapacityMWh,
            ReadCapacity(batteryState?.MaxCapacityMWh));
        if (designedCapacity.CapacityMWh is null)
            wearText = "N/A (requires elevation or not exposed)";
        else if (batteryState is null || ReadCapacity(batteryState.MaxCapacityMWh) is null)
            wearText = string.IsNullOrWhiteSpace(batteryStateFailure)
                ? "N/A (full-charge capacity unavailable)"
                : $"N/A ({batteryStateFailure})";

        var failureDetails = string.Join(
            " ",
            new[] { systemStatusFailure, batteryStateFailure }.Where(value => !string.IsNullOrWhiteSpace(value)));
        var status = hasBatteryReading
            ? "Read-only Windows battery telemetry available."
            : noBatteryReported
                ? "Windows reports no present battery."
                : $"N/A ({(string.IsNullOrWhiteSpace(failureDetails) ? "Windows did not report battery presence or valid charge data." : failureDetails)})";

        return new BatteryTelemetrySnapshot(
            hasBatteryReading,
            status,
            chargePercent,
            powerSource,
            FormatChargeState(batteryState, powerStatus, noBatteryReported, batteryStateFailure),
            saver,
            remainingTime,
            fullCapacity,
            remainingCapacity,
            chargeRate,
            designedText,
            wearText,
            noBatteryReported ? null : chargeRateValue);
    }

    private static double? ReadCapacity(uint? value) =>
        value is uint capacity && capacity is > 0 and < uint.MaxValue
            ? capacity
            : null;

    private static double? ReadChargeRate(SystemBatteryStateData? state)
    {
        if (state is null || (state.Charging && state.Discharging))
            return null;

        return state.RateMilliwatts;
    }

    private static string FormatChargeState(
        SystemBatteryStateData? state,
        SystemPowerStatusData? powerStatus,
        bool noBatteryReported,
        string failure)
    {
        if (noBatteryReported)
            return "Not exposed";
        if (state?.Charging == true || (powerStatus?.BatteryFlag is byte flag && (flag & 8) != 0))
            return "Charging";
        if (state?.Discharging == true)
            return "Discharging";
        if (state is not null)
            return state.BatteryPresent ? "Present · not charging" : "Not exposed";
        return string.IsNullOrWhiteSpace(failure) ? "N/A (not reported)" : $"N/A ({failure})";
    }
}

public sealed class PowerInformationException(int statusCode)
    : Exception($"CallNtPowerInformation failed (NTSTATUS 0x{statusCode:X8}).")
{
    public int StatusCode { get; } = statusCode;
    public bool IsAccessDenied => unchecked((uint)StatusCode) == 0xC0000022;
}

public sealed class WindowsSystemPowerStatusReader : ISystemPowerStatusReader
{
    public SystemPowerStatusData Read()
    {
        if (!GetSystemPowerStatus(out var status))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        return new SystemPowerStatusData(
            status.AcLineStatus,
            status.BatteryFlag,
            status.BatteryLifePercent,
            status.BatteryLifeTime,
            status.SystemStatusFlag);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus systemPowerStatus);
}

public sealed class WindowsSystemBatteryStateReader : ISystemBatteryStateReader
{
    private const int SystemBatteryStateLevel = 5;

    public SystemBatteryStateData Read()
    {
        var size = (uint)Marshal.SizeOf<SystemBatteryState>();
        var status = CallNtPowerInformation(SystemBatteryStateLevel, IntPtr.Zero, 0, out var state, size);
        if (status != 0)
            throw new PowerInformationException(status);

        return new SystemBatteryStateData(
            state.AcOnline != 0,
            state.BatteryPresent != 0,
            state.Charging != 0,
            state.Discharging != 0,
            state.MaxCapacity,
            state.RemainingCapacity,
            // SYSTEM_BATTERY_STATE documents Rate as a signed LONG despite its DWORD declaration.
            unchecked((int)state.Rate));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemBatteryState
    {
        public byte AcOnline;
        public byte BatteryPresent;
        public byte Charging;
        public byte Discharging;
        public byte Spare0;
        public byte Spare1;
        public byte Spare2;
        public byte Spare3;
        public uint MaxCapacity;
        public uint RemainingCapacity;
        public uint Rate;
        public uint EstimatedTime;
        public uint DefaultAlert1;
        public uint DefaultAlert2;
    }

    [DllImport("powrprof.dll")]
    private static extern int CallNtPowerInformation(
        int informationLevel,
        IntPtr inputBuffer,
        uint inputBufferLength,
        out SystemBatteryState outputBuffer,
        uint outputBufferLength);
}

public sealed class WmiDesignedBatteryCapacityReader(IWmiQueryExecutor wmi) : IDesignedBatteryCapacityReader
{
    private const string RootWmi = @"ROOT\WMI";
    private const string MissingDetail = "N/A (requires elevation or not exposed)";

    public DesignedCapacityReading Read()
    {
        try
        {
            var rows = wmi.Query(RootWmi, "SELECT DesignedCapacity FROM BatteryStaticData");
            var capacities = new List<double>();
            foreach (var row in rows)
            {
                if (row.TryGetValue("DesignedCapacity", out var value) &&
                    TryReadPositiveCapacity(value, out var capacity))
                {
                    capacities.Add(capacity);
                }
            }

            return capacities.Count == 0
                ? new DesignedCapacityReading(null, MissingDetail)
                : new DesignedCapacityReading(capacities.Sum(), "ROOT\\WMI BatteryStaticData.DesignedCapacity");
        }
        catch (UnauthorizedAccessException)
        {
            return new DesignedCapacityReading(null, MissingDetail);
        }
        catch (WmiQueryException ex) when (ex.IsAccessDenied || ex.IsUnsupported)
        {
            return new DesignedCapacityReading(null, MissingDetail);
        }
        catch (WmiQueryException ex)
        {
            return new DesignedCapacityReading(null, $"N/A (BatteryStaticData query failed: {ex.Message})");
        }
    }

    private static bool TryReadPositiveCapacity(object? raw, out double capacity)
    {
        try
        {
            capacity = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
            return double.IsFinite(capacity) && capacity > 0;
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            capacity = 0;
            return false;
        }
    }
}
