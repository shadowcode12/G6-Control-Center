namespace G6ControlCenter.Core.Capabilities;

public enum ProviderAvailability
{
    Available,
    Sampling,
    Unsupported,
    Unavailable,
    Unverified
}

public sealed record ProviderCapability(
    string Id,
    string Name,
    ProviderAvailability Availability,
    string Detail);
