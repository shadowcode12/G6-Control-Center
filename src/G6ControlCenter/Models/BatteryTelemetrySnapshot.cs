namespace G6ControlCenter.Models;

public sealed record SystemPowerStatusData(
    byte AcLineStatus,
    byte BatteryFlag,
    byte BatteryLifePercent,
    int BatteryLifeTimeSeconds,
    byte BatterySaverFlag);

public sealed record SystemBatteryStateData(
    bool AcOnline,
    bool BatteryPresent,
    bool Charging,
    bool Discharging,
    uint MaxCapacityMWh,
    uint RemainingCapacityMWh,
    int RateMilliwatts);

public sealed record DesignedCapacityReading(double? CapacityMWh, string Detail);

public sealed record BatteryTelemetrySnapshot(
    bool IsAvailable,
    string StatusMessage,
    string ChargePercent,
    string PowerSource,
    string ChargeState,
    string BatterySaver,
    string EstimatedTimeRemaining,
    string FullChargeCapacity,
    string RemainingCapacity,
    string ChargeRate,
    string DesignedCapacity,
    string WearPercentage,
    double? ChargeRateMilliwatts);
