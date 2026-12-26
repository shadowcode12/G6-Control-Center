namespace G6ControlCenter.Models;

public sealed class FanPreset
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public bool IsBuiltIn { get; set; }
    public string Mode { get; set; } = nameof(Clv0001FanMode.Automatic);
    public int IncrementPercent { get; set; }
    public FanCurveProfile CpuCurve { get; set; } = FanCurveProfile.Default;
    public FanCurveProfile GpuCurve { get; set; } = FanCurveProfile.Default;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    public bool TryGetFanMode(out Clv0001FanMode fanMode)
    {
        if (Enum.TryParse<Clv0001FanMode>(Mode, ignoreCase: true, out fanMode) &&
            fanMode is Clv0001FanMode.Automatic or Clv0001FanMode.Maximum or Clv0001FanMode.Custom)
        {
            return true;
        }

        fanMode = Clv0001FanMode.Automatic;
        return false;
    }

    public FanPreset Clone() => new()
    {
        Id = Id,
        Name = Name,
        IsBuiltIn = IsBuiltIn,
        Mode = Mode,
        IncrementPercent = IncrementPercent,
        CpuCurve = CpuCurve,
        GpuCurve = GpuCurve,
        UpdatedUtc = UpdatedUtc
    };
}
