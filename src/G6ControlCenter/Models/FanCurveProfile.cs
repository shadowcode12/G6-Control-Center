namespace G6ControlCenter.Models;

public enum Clv0001FanMode
{
    Automatic = 0,
    Maximum = 1,
    Custom = 6
}

public sealed record FanCurveProfile(
    int T0,
    int D0,
    int T1,
    int D1,
    int T2,
    int D2,
    int T3 = 100,
    int D3 = 100)
{
    public static FanCurveProfile Default { get; } = new(45, 28, 60, 50, 80, 66);
}

public sealed record Clv0001FactoryFanTable(
    int FanCount,
    FanCurveProfile CpuFan,
    FanCurveProfile GpuFan)
{
    public string Summary =>
        $"CPU {Format(CpuFan)} · GPU {Format(GpuFan)} · {FanCount} fans";

    private static string Format(FanCurveProfile curve) =>
        $"{curve.T0}°C/{curve.D0}% → {curve.T1}°C/{curve.D1}% → " +
        $"{curve.T2}°C/{curve.D2}% → {curve.T3}°C/{curve.D3}%";
}
