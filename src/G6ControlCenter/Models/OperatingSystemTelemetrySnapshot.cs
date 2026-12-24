namespace G6ControlCenter.Models;

public sealed record OperatingSystemStatusReading(string Value, string Detail, bool IsAvailable);

public sealed record DisplayStatusReading(
    string Resolution,
    string RefreshRate,
    string Detail,
    bool IsAvailable);

public sealed record OperatingSystemTelemetrySnapshot(
    OperatingSystemStatusReading ActivePowerPlan,
    DisplayStatusReading PrimaryDisplay);
