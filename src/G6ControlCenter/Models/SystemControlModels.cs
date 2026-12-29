namespace G6ControlCenter.Models;

public enum BatteryChargeMode : byte
{
    FullCapacity = 0,
    Balanced = 1,
    Custom = 2
}

public sealed record FlexiChargerState(
    bool IsEnabled,
    byte StartPercent,
    byte StopPercent,
    IReadOnlyList<byte> SupportedStartPercents,
    IReadOnlyList<byte> SupportedStopPercents);

public sealed record BatteryThresholdOption(int Value)
{
    public string Label => $"{Value}%";
    public override string ToString() => Label;
}

public sealed record BatteryChargeModeState(
    byte CurrentMode,
    byte SupportedModesMask,
    string ModeName,
    byte? StartPercent = null,
    byte? StopPercent = null,
    bool? IsFlexiChargerEnabled = null,
    IReadOnlyList<byte>? SupportedStartPercents = null,
    IReadOnlyList<byte>? SupportedStopPercents = null)
{
    public bool SupportsMode(byte mode) =>
        mode <= 3 && (SupportedModesMask & (1 << mode)) != 0;

    public string SupportedModesSummary
    {
        get
        {
            if (SupportedStartPercents is { Count: > 0 } starts && SupportedStopPercents is { Count: > 0 } stops)
                return $"FlexiCharger · Start: {string.Join(", ", starts)}% · Stop: {string.Join(", ", stops)}%";

            var names = new List<string>();
            for (byte mode = 0; mode <= 3; mode++)
            {
                if (SupportsMode(mode))
                    names.Add(FormatModeName(mode));
            }

            return names.Count == 0
                ? $"Raw mask 0x{SupportedModesMask:X2}"
                : string.Join(" · ", names);
        }
    }

    public static string FormatModeName(byte mode) => mode switch
    {
        0 => "Full Capacity",
        1 => "Balanced",
        2 => "Custom (FlexiCharger)",
        3 => "Express / Mode 3",
        _ => $"Mode 0x{mode:X2}"
    };
}

public sealed record OemPowerModeOption(byte Index, string Name)
{
    public override string ToString() => Name;
}

public sealed record OemPowerModeState(
    byte CurrentModeIndex,
    byte ModeCount,
    string CurrentModeName,
    IReadOnlyList<OemPowerModeOption> SupportedModes)
{
    public static string FormatModeName(byte index) => index switch
    {
        0 => "Quiet",
        1 => "Power Saving",
        2 => "Entertainment",
        3 => "Performance",
        _ => $"Mode {index}"
    };
}

public sealed record SystemControlOperationResult(bool Succeeded, string Message);

public enum KeyboardBrightnessLevel : byte
{
    Off = 0x00,
    Percent25 = 0x2F,
    Percent50 = 0x5F,
    Percent75 = 0x8F,
    Percent100 = 0xBF
}

public enum KeyboardEffectMode
{
    Static,
    Breathing,
    SpectrumCycle,
    ThermalReactive
}

public enum KeyboardEffectSpeed
{
    Slow,
    Medium,
    Fast
}

public sealed record KeyboardEffectModeOption(KeyboardEffectMode Mode, string Label)
{
    public override string ToString() => Label;
}

public sealed record KeyboardEffectSpeedOption(KeyboardEffectSpeed Speed, string Label)
{
    public override string ToString() => Label;
}

public enum MasterProfileKind
{
    Study,
    Entertainment,
    Editing,
    Gaming,
    SilentStudy = Study,
    Balanced = Entertainment
}

public sealed record MasterProfileResult(
    MasterProfileKind Profile,
    IReadOnlyList<string> Applied,
    IReadOnlyList<string> Skipped)
{
    public string Summary
    {
        get
        {
            var profileName = Profile switch
            {
                MasterProfileKind.Study => "Study",
                MasterProfileKind.Entertainment => "Entertainment",
                MasterProfileKind.Editing => "Editing",
                MasterProfileKind.Gaming => "Gaming",
                _ => Profile.ToString()
            };
            var parts = new List<string> { profileName };
            if (Applied.Count > 0)
                parts.Add($"Applied: {string.Join(", ", Applied)}");
            if (Skipped.Count > 0)
                parts.Add($"Skipped (locked): {string.Join(", ", Skipped)}");
            return string.Join(" · ", parts);
        }
    }
}

public readonly record struct RgbColor(byte R, byte G, byte B)
{
    public string Hex => $"#{R:X2}{G:X2}{B:X2}";
}

public enum KeyboardLightingEffect
{
    Static,
    Breathing,
    ColorCycle,
    Wave,
    Flash,
    Random
}

public sealed record KeyboardLightingEffectOption(KeyboardLightingEffect Effect, string Label)
{
    public override string ToString() => Label;
}

public sealed record KeyboardColorSwatch(string Name, byte R, byte G, byte B, bool IsSelected = false)
{
    public string Hex => $"#{R:X2}{G:X2}{B:X2}";
}

public sealed record KeyboardSleepTimerOption(string Label, int Seconds)
{
    public override string ToString() => Label;
}

public sealed record KeyboardLightingState(
    KeyboardBrightnessLevel Brightness,
    byte R,
    byte G,
    byte B,
    bool AllZones,
    int SleepTimerSeconds,
    bool BootEffectEnabled,
    KeyboardLightingEffect Effect = KeyboardLightingEffect.Static,
    string ColorName = "Pure White")
{
    public string HexColor => $"#{R:X2}{G:X2}{B:X2}";

    public string BrightnessLabel => Brightness switch
    {
        KeyboardBrightnessLevel.Off => "Off (0%)",
        KeyboardBrightnessLevel.Percent25 => "25%",
        KeyboardBrightnessLevel.Percent50 => "50%",
        KeyboardBrightnessLevel.Percent75 => "75%",
        KeyboardBrightnessLevel.Percent100 => "100%",
        _ => $"0x{(byte)Brightness:X2}"
    };

    public string EffectLabel => Effect switch
    {
        KeyboardLightingEffect.Static => "Static",
        KeyboardLightingEffect.Breathing => "Breathing",
        KeyboardLightingEffect.ColorCycle => "Color Cycle",
        KeyboardLightingEffect.Wave => "Wave",
        KeyboardLightingEffect.Flash => "Flash",
        KeyboardLightingEffect.Random => "Random",
        _ => Effect.ToString()
    };

    public string SleepTimerLabel => SleepTimerSeconds switch
    {
        0 => "Off",
        30 => "30s",
        60 => "1 min",
        180 => "3 min",
        300 => "5 min",
        _ => $"{SleepTimerSeconds}s"
    };

    public static KeyboardLightingState Default { get; } = new(
        KeyboardBrightnessLevel.Percent50,
        0xFF, 0xFF, 0xFF,
        AllZones: true,
        SleepTimerSeconds: 0,
        BootEffectEnabled: true,
        Effect: KeyboardLightingEffect.Static,
        ColorName: "Pure White");
}

public sealed record CpuPowerLimitsState(
    int Pl1Watts,
    int Pl2Watts,
    int Pl4Watts,
    bool IsEcDefault,
    bool HasSessionOverride)
{
    public string Summary => IsEcDefault
        ? "EC Default (auto)"
        : $"PL1 {Pl1Watts}W / PL2 {Pl2Watts}W / PL4 {Pl4Watts}W";

    public static CpuPowerLimitsState EcDefault { get; } = new(
        Pl1Watts: 45,
        Pl2Watts: 65,
        Pl4Watts: 95,
        IsEcDefault: true,
        HasSessionOverride: false);
}
