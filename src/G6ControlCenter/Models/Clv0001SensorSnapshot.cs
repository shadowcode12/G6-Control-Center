namespace G6ControlCenter.Models;

public sealed record Clv0001SensorSnapshot(
    double? CpuTempC,
    double? GpuEcTempC,
    int CpuFanRpm,
    int CpuFanDutyPercent,
    int GpuFanRpm,
    int GpuFanDutyPercent,
    ushort CpuFanRawTach,
    byte CpuFanRawDuty,
    ushort GpuFanRawTach,
    byte GpuFanRawDuty,
    ushort Fan3RawTach,
    byte Fan3RawDuty,
    ushort Fan4RawTach,
    byte Fan4RawDuty,
    DateTimeOffset SampledAt);
