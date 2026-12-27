using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

public sealed record Clv0001IoctlResult(
    Clv0001ProviderStatus Status,
    string Message,
    byte[]? Payload = null)
{
    public bool Succeeded => Status == Clv0001ProviderStatus.Available;
}

public interface IClv0001FanControlChannel
{
    bool HasWriteAccess { get; }

    /// <summary>Why writes are refused on this machine, or null when the model is allowed.</summary>
    string? WriteBlockReason => null;
    Clv0001IoctlResult ReadCommand(int commandId);
    Clv0001IoctlResult SetFanMode(Clv0001FanMode mode);
    Clv0001IoctlResult SetFanIncrement(int percent);
    Clv0001IoctlResult ApplyCustomCurves(FanCurveProfile cpuCurve, FanCurveProfile gpuCurve);
}
