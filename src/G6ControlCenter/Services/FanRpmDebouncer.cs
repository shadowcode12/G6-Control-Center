namespace G6ControlCenter.Services;

/// <summary>
/// Debounces single/double transient 0 RPM EC hiccups so fan sparklines stay smooth.
/// Only emits 0 RPM after 3 consecutive 0 RPM samples (real spin-down or iGPU gating).
/// </summary>
public sealed class FanRpmDebouncer
{
    public const int ZeroThreshold = 3;

    private double? _lastNonZeroRpm;
    private int _consecutiveZeros;

    public double? Filter(double? rawRpm)
    {
        if (rawRpm is null)
            return null;

        if (rawRpm.Value > 0)
        {
            _consecutiveZeros = 0;
            _lastNonZeroRpm = rawRpm.Value;
            return rawRpm.Value;
        }

        _consecutiveZeros++;
        if (_consecutiveZeros < ZeroThreshold && _lastNonZeroRpm.HasValue)
            return _lastNonZeroRpm.Value;

        return 0;
    }

    public void Reset()
    {
        _lastNonZeroRpm = null;
        _consecutiveZeros = 0;
    }
}
