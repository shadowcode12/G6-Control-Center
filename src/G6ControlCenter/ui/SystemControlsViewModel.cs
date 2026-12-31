using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using G6ControlCenter.Infrastructure;
using G6ControlCenter.Models;
using G6ControlCenter.Services;

namespace G6ControlCenter.UI;

public enum BatteryLimitProfile
{
    Full100,
    DeskCap80,
    CustomFlexi
}

public sealed class SystemControlsViewModel : ObservableObject, IDisposable
{
    private readonly IBatteryChargeControlService _batteryService;
    private readonly IOemPowerModeService _powerModeService;
    private readonly IDisplayRefreshService _displayRefreshService;
    private readonly IKeyboardLightingService? _keyboardService;
    private readonly ICpuPowerTuningService? _cpuPowerService;
    private readonly IWindowsCpuTuningService? _cpuTuningService;
    private readonly IKeyboardLightingEngine? _lightingEngine;
    private readonly Func<double?> _thermalTempProvider;
    private readonly Func<bool> _isCpuPowerUnlocked;
    private readonly Func<bool> _isBatteryUnlocked;
    private readonly Func<bool> _isKeyboardUnlocked;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    private BatteryLimitProfile _selectedBatteryProfile = BatteryLimitProfile.DeskCap80;
    private int _startThresholdPercent = 70;
    private int _stopThresholdPercent = 80;
    private bool _syncingBatteryOptions;
    private bool _isThresholdValid = true;
    private string _thresholdValidationMessage = "Valid thresholds · Start 70% / Stop 80% (gap 10%).";
    private string _batteryControlStatus = "Read-only query pending (cmd 4 / 0x1E).";
    private string _oemPowerModeStatus = "Read-only query pending (cmd 4 / 0x36).";
    private OemPowerModeOption? _selectedOemPowerMode;
    private IReadOnlyList<uint> _supportedRefreshRates = [];
    private uint? _currentRefreshRate;
    private string _quickRefreshStatus = "Display refresh switcher ready.";

    private byte _keyboardRed = 0xFF;
    private byte _keyboardGreen = 0xFF;
    private byte _keyboardBlue = 0xFF;
    private string _selectedColorName = "Pure White";
    private string _customHexInput = "#FFFFFF";
    private string _customHexError = string.Empty;
    private bool _keyboardAllZones = true;
    private bool _keyboardBootEffectEnabled = true;
    private KeyboardBrightnessLevel _selectedKeyboardBrightness = KeyboardBrightnessLevel.Percent50;
    private KeyboardLightingEffect _selectedKeyboardEffect = KeyboardLightingEffect.Static;
    private KeyboardEffectMode _activeKeyboardEffectMode = KeyboardEffectMode.Static;
    private KeyboardEffectSpeed _selectedKeyboardEffectSpeed = KeyboardEffectSpeed.Medium;
    private bool _pauseKeyboardEffectsOnBattery;
    private bool _lastIsOnBattery;
    private KeyboardSleepTimerOption _selectedKeyboardSleepTimer;
    private string _keyboardStatus = "Static · Pure White (#FFFFFF) · 50% brightness · Sleep Timer Off (unlock Keyboard Control to apply).";

    private int _cpuPl1Watts = 45;
    private int _cpuPl2Watts = 65;
    private int _cpuPl4Watts = 95;
    private string? _activeCpuPowerPreset;
    private bool _isCpuPowerValid = true;
    private string _cpuPowerValidationMessage = "Valid envelope · PL1 45W / PL2 65W / PL4 95W.";
    private string _cpuPowerStatus = "Active: EC Default (Firmware Managed · 45W / 65W / 95W baseline)";

    private CpuTurboBoostMode _cpuTurboBoostMode = CpuTurboBoostMode.Aggressive;
    private CpuTurboBoostOption? _selectedCpuTurboBoostOption;
    private int _cpuEpp = WindowsCpuTuningService.DefaultEpp;
    private int _cpuMaxProcessorStatePercent = WindowsCpuTuningService.DefaultMaxProcessorState;
    private string _cpuTuningStatus = "Windows CPU tuning ready (unlock CPU Power to apply).";

    public event EventHandler? ManualChangeOccurred;
    public event EventHandler<byte>? OemPowerModeApplied;

    public SystemControlsViewModel(
        IBatteryChargeControlService batteryService,
        IOemPowerModeService powerModeService,
        IDisplayRefreshService displayRefreshService,
        Func<bool> isUnlocked,
        IKeyboardLightingService? keyboardService = null,
        ICpuPowerTuningService? cpuPowerService = null,
        Func<bool>? isBatteryUnlocked = null,
        Func<bool>? isKeyboardUnlocked = null,
        IKeyboardLightingEngine? lightingEngine = null,
        Func<double?>? thermalTempProvider = null,
        IWindowsCpuTuningService? cpuTuningService = null)
    {
        _batteryService = batteryService ?? throw new ArgumentNullException(nameof(batteryService));
        _powerModeService = powerModeService ?? throw new ArgumentNullException(nameof(powerModeService));
        _displayRefreshService = displayRefreshService ?? throw new ArgumentNullException(nameof(displayRefreshService));
        _isCpuPowerUnlocked = isUnlocked ?? throw new ArgumentNullException(nameof(isUnlocked));
        _isBatteryUnlocked = isBatteryUnlocked ?? isUnlocked;
        _isKeyboardUnlocked = isKeyboardUnlocked ?? isUnlocked;
        _keyboardService = keyboardService;
        _cpuPowerService = cpuPowerService;
        _cpuTuningService = cpuTuningService;
        _lightingEngine = lightingEngine;
        _thermalTempProvider = thermalTempProvider ?? (() => null);

        _batteryService.StateChanged += OnServiceStateChanged;
        _powerModeService.StateChanged += OnServiceStateChanged;
        if (_keyboardService is not null)
            _keyboardService.StateChanged += OnServiceStateChanged;
        if (_cpuPowerService is not null)
            _cpuPowerService.StateChanged += OnServiceStateChanged;
        if (_cpuTuningService is not null)
            _cpuTuningService.StateChanged += OnServiceStateChanged;

        KeyboardColorSwatches = new ObservableCollection<KeyboardColorSwatch>(BuildDefaultSwatches());

        KeyboardLightingEffects =
        [
            new KeyboardLightingEffectOption(KeyboardLightingEffect.Static, "Static"),
            new KeyboardLightingEffectOption(KeyboardLightingEffect.Breathing, "Breathing"),
            new KeyboardLightingEffectOption(KeyboardLightingEffect.ColorCycle, "Color Cycle"),
            new KeyboardLightingEffectOption(KeyboardLightingEffect.Wave, "Wave"),
            new KeyboardLightingEffectOption(KeyboardLightingEffect.Flash, "Flash"),
            new KeyboardLightingEffectOption(KeyboardLightingEffect.Random, "Random")
        ];

        KeyboardEffectModes =
        [
            new KeyboardEffectModeOption(KeyboardEffectMode.Static, "Static"),
            new KeyboardEffectModeOption(KeyboardEffectMode.Breathing, "Breathing"),
            new KeyboardEffectModeOption(KeyboardEffectMode.SpectrumCycle, "Spectrum Cycle"),
            new KeyboardEffectModeOption(KeyboardEffectMode.ThermalReactive, "Thermal Reactive")
        ];

        KeyboardEffectSpeeds =
        [
            new KeyboardEffectSpeedOption(KeyboardEffectSpeed.Slow, "Slow"),
            new KeyboardEffectSpeedOption(KeyboardEffectSpeed.Medium, "Medium"),
            new KeyboardEffectSpeedOption(KeyboardEffectSpeed.Fast, "Fast")
        ];

        KeyboardSleepTimerOptions =
        [
            new KeyboardSleepTimerOption("Off", 0),
            new KeyboardSleepTimerOption("30s", 30),
            new KeyboardSleepTimerOption("1 min", 60),
            new KeyboardSleepTimerOption("3 min", 180),
            new KeyboardSleepTimerOption("5 min", 300)
        ];
        _selectedKeyboardSleepTimer = KeyboardSleepTimerOptions[0];

        OemPowerModes = [];
        SupportedStartPercents = new ObservableCollection<int>(Clv0001SystemControlPacketBuilder.DefaultSupportedStartPercents.Select(b => (int)b));
        SupportedStopPercents = new ObservableCollection<int>(Clv0001SystemControlPacketBuilder.DefaultSupportedStopPercents.Select(b => (int)b));
        SupportedStartOptions = new ObservableCollection<BatteryThresholdOption>(SupportedStartPercents.Select(v => new BatteryThresholdOption(v)));
        SupportedStopOptions = new ObservableCollection<BatteryThresholdOption>(SupportedStopPercents.Select(v => new BatteryThresholdOption(v)));
        RefreshBatteryModeCommand = new RelayCommand(_ => _ = RefreshBatteryModeAsync(), _ => true);
        SelectFullModeCommand = new RelayCommand(_ => SelectBatteryProfile(BatteryLimitProfile.Full100), _ => true);
        SelectDeskCapCommand = new RelayCommand(_ => SelectBatteryProfile(BatteryLimitProfile.DeskCap80), _ => true);
        SelectCustomFlexiCommand = new RelayCommand(_ => SelectBatteryProfile(BatteryLimitProfile.CustomFlexi), _ => true);
        ApplyBatteryLimitCommand = new RelayCommand(_ => _ = ApplyBatteryLimitAsync(), _ => true);
        ResetBatteryDefaultCommand = new RelayCommand(_ => _ = ResetBatteryDefaultAsync(), _ => true);

        RefreshOemPowerModeCommand = new RelayCommand(_ => _ = RefreshOemPowerModeAsync(), _ => true);
        ApplyOemPowerModeCommand = new RelayCommand(_ => _ = ApplyOemPowerModeAsync(), _ => true);

        RefreshDisplayRatesCommand = new RelayCommand(_ => RefreshDisplayRates(), _ => true);
        ToggleRefreshRateCommand = new RelayCommand(_ => _ = ToggleRefreshRateAsync(), _ => true);
        SwitchRefreshRateCommand = new RelayCommand(param =>
        {
            if (param is uint rate)
                _ = SwitchRefreshRateAsync(rate);
            else if (param is string text && uint.TryParse(text, out var parsed))
                _ = SwitchRefreshRateAsync(parsed);
        }, _ => true);

        SetKeyboardBrightnessCommand = new RelayCommand(param =>
        {
            if (param is KeyboardBrightnessLevel level)
                _ = SetKeyboardBrightnessAsync(level);
            else if (param is string text && Enum.TryParse<KeyboardBrightnessLevel>(text, ignoreCase: true, out var parsed))
                _ = SetKeyboardBrightnessAsync(parsed);
        }, _ => true);
        SelectKeyboardSwatchCommand = new RelayCommand(param =>
        {
            if (param is KeyboardColorSwatch swatch)
                _ = SelectAndApplySwatchAsync(swatch);
        }, _ => true);
        ApplyKeyboardEffectCommand = new RelayCommand(param =>
        {
            if (param is KeyboardLightingEffect effect)
                _ = ApplyKeyboardEffectAsync(effect);
            else if (param is KeyboardLightingEffectOption option)
                _ = ApplyKeyboardEffectAsync(option.Effect);
            else if (param is string text && Enum.TryParse<KeyboardLightingEffect>(text, ignoreCase: true, out var parsed))
                _ = ApplyKeyboardEffectAsync(parsed);
        }, _ => true);
        SetKeyboardEffectModeCommand = new RelayCommand(param =>
        {
            if (param is KeyboardEffectMode mode)
                _ = SetKeyboardEffectModeAsync(mode);
            else if (param is KeyboardEffectModeOption option)
                _ = SetKeyboardEffectModeAsync(option.Mode);
            else if (param is string text && Enum.TryParse<KeyboardEffectMode>(text, ignoreCase: true, out var parsed))
                _ = SetKeyboardEffectModeAsync(parsed);
        }, _ => true);
        SetKeyboardEffectSpeedCommand = new RelayCommand(param =>
        {
            if (param is KeyboardEffectSpeed speed)
                SetKeyboardEffectSpeed(speed);
            else if (param is KeyboardEffectSpeedOption option)
                SetKeyboardEffectSpeed(option.Speed);
            else if (param is string text && Enum.TryParse<KeyboardEffectSpeed>(text, ignoreCase: true, out var parsed))
                SetKeyboardEffectSpeed(parsed);
        }, _ => true);
        ApplyKeyboardColorCommand = new RelayCommand(_ => _ = ApplyKeyboardColorAsync(), _ => true);
        ApplyCustomColorCommand = new RelayCommand(_ => _ = ApplyCustomHexColorAsync(), _ => true);
        ApplyKeyboardSleepTimerCommand = new RelayCommand(_ => _ = ApplyKeyboardSleepTimerAsync(), _ => true);
        ToggleKeyboardBootEffectCommand = new RelayCommand(_ => _ = ApplyKeyboardBootEffectAsync(), _ => true);
        ResetKeyboardDefaultCommand = new RelayCommand(_ => _ = ResetKeyboardDefaultAsync(), _ => true);

        ApplyCpuPowerPresetCommand = new RelayCommand(param =>
        {
            if (param is string preset)
                SelectCpuPowerPreset(preset);
        }, _ => true);
        ApplyCpuPowerLimitsCommand = new RelayCommand(_ => { ManualChangeOccurred?.Invoke(this, EventArgs.Empty); _ = ApplyCpuPowerLimitsAsync(); }, _ => true);
        ResetCpuPowerLimitsCommand = new RelayCommand(_ => { ManualChangeOccurred?.Invoke(this, EventArgs.Empty); _ = ResetCpuPowerLimitsAsync(); }, _ => true);

        CpuTurboBoostOptions =
        [
            new CpuTurboBoostOption(CpuTurboBoostMode.Disabled, "Disabled (Cool / Silent)"),
            new CpuTurboBoostOption(CpuTurboBoostMode.EfficientEnabled, "Efficient Enabled"),
            new CpuTurboBoostOption(CpuTurboBoostMode.Aggressive, "Aggressive")
        ];
        _selectedCpuTurboBoostOption = CpuTurboBoostOptions[2];
        SetCpuTurboBoostModeCommand = new RelayCommand(param =>
        {
            if (param is CpuTurboBoostMode mode)
                CpuTurboBoostMode = mode;
            else if (param is CpuTurboBoostOption option)
                CpuTurboBoostMode = option.Mode;
            else if (param is string text && Enum.TryParse<CpuTurboBoostMode>(text, ignoreCase: true, out var parsed))
                CpuTurboBoostMode = parsed;
        }, _ => true);
        ApplyCpuTuningCommand = new RelayCommand(_ => { ManualChangeOccurred?.Invoke(this, EventArgs.Empty); _ = ApplyCpuTuningAsync(); }, _ => true);
        ResetCpuTuningDefaultCommand = new RelayCommand(_ => { ManualChangeOccurred?.Invoke(this, EventArgs.Empty); _ = ResetCpuTuningDefaultAsync(); }, _ => true);

        UpdateThresholdValidation();
        UpdateCpuPowerValidation();
        RefreshDisplayRates();
    }

    public bool CanWriteHardware => _isCpuPowerUnlocked();
    public bool CanWriteCpuPower => _isCpuPowerUnlocked();
    public bool CanWriteBattery => _isBatteryUnlocked();
    public bool CanWriteKeyboardControl => _isKeyboardUnlocked();
    public bool IsFullProfileSelected => SelectedBatteryProfile == BatteryLimitProfile.Full100;
    public bool IsDeskCapProfileSelected => SelectedBatteryProfile == BatteryLimitProfile.DeskCap80;
    public bool IsCustomProfileSelected => SelectedBatteryProfile == BatteryLimitProfile.CustomFlexi;

    public BatteryLimitProfile SelectedBatteryProfile
    {
        get => _selectedBatteryProfile;
        set
        {
            if (!SetProperty(ref _selectedBatteryProfile, value))
                return;

            OnPropertyChanged(nameof(IsFullProfileSelected));
            OnPropertyChanged(nameof(IsDeskCapProfileSelected));
            OnPropertyChanged(nameof(IsCustomProfileSelected));
            OnPropertyChanged(nameof(CanApplyBatteryLimit));
        }
    }

    public ObservableCollection<int> SupportedStartPercents { get; }
    public ObservableCollection<int> SupportedStopPercents { get; }
    public ObservableCollection<BatteryThresholdOption> SupportedStartOptions { get; }
    public ObservableCollection<BatteryThresholdOption> SupportedStopOptions { get; }

    public int StartThresholdPercent
    {
        get => _startThresholdPercent;
        set
        {
            if (_syncingBatteryOptions)
                return;
            if (!SetProperty(ref _startThresholdPercent, Math.Clamp(value, 0, 100)))
                return;
            UpdateThresholdValidation();
        }
    }

    public int StopThresholdPercent
    {
        get => _stopThresholdPercent;
        set
        {
            if (_syncingBatteryOptions)
                return;
            if (!SetProperty(ref _stopThresholdPercent, Math.Clamp(value, 0, 100)))
                return;
            UpdateThresholdValidation();
        }
    }

    public bool IsThresholdValid => _isThresholdValid;
    public string ThresholdValidationMessage { get => _thresholdValidationMessage; private set => SetProperty(ref _thresholdValidationMessage, value); }
    public string BatteryControlStatus { get => _batteryControlStatus; private set => SetProperty(ref _batteryControlStatus, value); }
    public string BatteryModeReadout => _batteryService.CurrentState is { } state
        ? state.IsFlexiChargerEnabled == false
            ? "Full Capacity (100%)"
            : state.StartPercent is byte s && state.StopPercent is byte e
                ? $"{state.ModeName} · {s}%–{e}%"
                : $"{state.ModeName} (0x{state.CurrentMode:X2})"
        : "Unavailable";
    public string BatterySupportedModesSummary => _batteryService.CurrentState?.SupportedModesSummary ?? "Not reported";
    public string BatteryCapBadge => _batteryService.CurrentState is { } state
        ? state.IsFlexiChargerEnabled == false
            ? "Full 100%"
            : state.StartPercent is byte s && state.StopPercent is byte e
                ? $"{e}% Cap ({s}–{e}%)"
                : state.CurrentMode == (byte)BatteryChargeMode.FullCapacity
                    ? "Full 100%"
                    : state.ModeName
        : "N/A";
    public bool CanApplyBatteryLimit =>
        CanWriteBattery &&
        (SelectedBatteryProfile != BatteryLimitProfile.CustomFlexi || IsThresholdValid);

    public ObservableCollection<OemPowerModeOption> OemPowerModes { get; }
    public OemPowerModeOption? SelectedOemPowerMode
    {
        get => _selectedOemPowerMode;
        set
        {
            if (SetProperty(ref _selectedOemPowerMode, value))
                OnPropertyChanged(nameof(CanApplyOemPowerMode));
        }
    }
    public string CurrentOemPowerModeLabel => _powerModeService.CurrentState?.CurrentModeName ?? "Unavailable";
    public bool IsOemPowerModeAvailable => _powerModeService.IsAvailable;
    public string OemPowerModeStatus { get => _oemPowerModeStatus; private set => SetProperty(ref _oemPowerModeStatus, value); }
    public bool CanApplyOemPowerMode => CanWriteCpuPower && SelectedOemPowerMode is not null;

    public IReadOnlyList<uint> SupportedRefreshRates { get => _supportedRefreshRates; private set => SetProperty(ref _supportedRefreshRates, value); }
    public string SupportedRefreshRatesSummary => SupportedRefreshRates.Count == 0
        ? "Unavailable"
        : string.Join(", ", SupportedRefreshRates.Select(r => $"{r} Hz"));
    public uint? CurrentRefreshRate { get => _currentRefreshRate; private set => SetProperty(ref _currentRefreshRate, value); }
    public string CurrentRefreshRateLabel => CurrentRefreshRate is uint rate ? $"{rate} Hz" : "N/A";
    public bool IsRefresh60HzActive => CurrentRefreshRate == 60;
    public bool IsRefresh165HzActive => CurrentRefreshRate == 165;
    public string AlternateRefreshRateLabel => _displayRefreshService.GetAlternateRefreshRate() is uint alt
        ? $"Switch to {alt} Hz"
        : "Single Rate";
    public bool CanToggleRefreshRate => _displayRefreshService.GetAlternateRefreshRate().HasValue;
    public string QuickRefreshStatus { get => _quickRefreshStatus; private set => SetProperty(ref _quickRefreshStatus, value); }

    public ICommand RefreshBatteryModeCommand { get; }
    public ICommand SelectFullModeCommand { get; }
    public ICommand SelectDeskCapCommand { get; }
    public ICommand SelectCustomFlexiCommand { get; }
    public ICommand ApplyBatteryLimitCommand { get; }
    public ICommand ResetBatteryDefaultCommand { get; }
    public ICommand RefreshOemPowerModeCommand { get; }
    public ICommand ApplyOemPowerModeCommand { get; }
    public ICommand RefreshDisplayRatesCommand { get; }
    public ICommand ToggleRefreshRateCommand { get; }
    public ICommand SwitchRefreshRateCommand { get; }

    public ObservableCollection<KeyboardColorSwatch> KeyboardColorSwatches { get; }
    public IReadOnlyList<KeyboardLightingEffectOption> KeyboardLightingEffects { get; }
    public IReadOnlyList<KeyboardEffectModeOption> KeyboardEffectModes { get; }
    public IReadOnlyList<KeyboardEffectSpeedOption> KeyboardEffectSpeeds { get; }
    public IReadOnlyList<KeyboardSleepTimerOption> KeyboardSleepTimerOptions { get; }
    public string SelectedColorName { get => _selectedColorName; private set => SetProperty(ref _selectedColorName, value); }
    public KeyboardBrightnessLevel SelectedKeyboardBrightness { get => _selectedKeyboardBrightness; private set => SetProperty(ref _selectedKeyboardBrightness, value); }
    public KeyboardLightingEffect SelectedKeyboardEffect { get => _selectedKeyboardEffect; private set => SetProperty(ref _selectedKeyboardEffect, value); }
    public KeyboardEffectMode ActiveKeyboardEffectMode { get => _activeKeyboardEffectMode; private set => SetProperty(ref _activeKeyboardEffectMode, value); }
    public KeyboardEffectSpeed SelectedKeyboardEffectSpeed { get => _selectedKeyboardEffectSpeed; private set => SetProperty(ref _selectedKeyboardEffectSpeed, value); }
    public string KeyboardSelectedReadout => ActiveKeyboardEffectMode == KeyboardEffectMode.Static
        ? $"{SelectedColorName} · {KeyboardHexPreview} · Static"
        : $"Dynamic · {ActiveKeyboardEffectMode} ({SelectedKeyboardEffectSpeed})";
    public string KeyboardQuickSummary
    {
        get
        {
            if (_lightingEngine is { IsDisplayOffSuspended: true } && ActiveKeyboardEffectMode != KeyboardEffectMode.Static)
                return "Suspended (Display Off)";
            if (_lightingEngine is { IsPausedForBattery: true } && ActiveKeyboardEffectMode != KeyboardEffectMode.Static)
                return "Paused on Battery (Static)";
            if (_lightingEngine is { IsSuspendedForZeroBrightness: true } && ActiveKeyboardEffectMode != KeyboardEffectMode.Static)
                return "Suspended (0% Off)";
            return ActiveKeyboardEffectMode switch
            {
                KeyboardEffectMode.Static => $"Static · {SelectedColorName}",
                KeyboardEffectMode.Breathing => $"Breathing · {SelectedKeyboardEffectSpeed}",
                KeyboardEffectMode.SpectrumCycle => $"Spectrum Cycle · {SelectedKeyboardEffectSpeed}",
                KeyboardEffectMode.ThermalReactive => $"Thermal Reactive · {SelectedKeyboardEffectSpeed}",
                _ => $"{ActiveKeyboardEffectMode} · {SelectedKeyboardEffectSpeed}"
            };
        }
    }
    public bool PauseKeyboardEffectsOnBattery
    {
        get => _pauseKeyboardEffectsOnBattery;
        set
        {
            if (!SetProperty(ref _pauseKeyboardEffectsOnBattery, value))
                return;
            NotifyBatteryPowerState(_lastIsOnBattery);
            OnPropertyChanged(nameof(KeyboardQuickSummary));
            OnPropertyChanged(nameof(KeyboardDedupSummary));
        }
    }
    public string KeyboardDedupSummary => EcBusHealthSummary;
    public string EcBusHealthSummary => _lightingEngine is null
        ? "0 writes/min · 0 dropped (EC busy) · 0 skipped (delta/display-off)"
        : _lightingEngine.EcBusHealthSummary;

    public void SetDisplayOn(bool isDisplayOn)
    {
        _lightingEngine?.SetDisplayOn(isDisplayOn);
        OnPropertyChanged(nameof(KeyboardQuickSummary));
        OnPropertyChanged(nameof(EcBusHealthSummary));
        OnPropertyChanged(nameof(KeyboardDedupSummary));
    }

    public void NotifyBatteryPowerState(bool isOnBattery)
    {
        _lastIsOnBattery = isOnBattery;
        _lightingEngine?.SetPowerState(isOnBattery, _pauseKeyboardEffectsOnBattery);
        if (_lightingEngine is { IsPausedForBattery: true } && ActiveKeyboardEffectMode != KeyboardEffectMode.Static)
            KeyboardStatus = "Paused on Battery (Static) — resumes on AC power.";
        else if (ActiveKeyboardEffectMode != KeyboardEffectMode.Static && CanWriteKeyboardControl)
            KeyboardStatus = FormatActiveEffectStatus(ActiveKeyboardEffectMode, _selectedKeyboardEffectSpeed);
        OnPropertyChanged(nameof(KeyboardQuickSummary));
        OnPropertyChanged(nameof(KeyboardDedupSummary));
    }

    public void SetKeyboardUiMinimized(bool isMinimized) =>
        _lightingEngine?.SetUiMinimized(isMinimized);
    public string KeyboardEffectDiagnosticLabel => ActiveKeyboardEffectMode switch
    {
        KeyboardEffectMode.Static => $"Static ({SelectedColorName})",
        KeyboardEffectMode.Breathing => $"Breathing ({SelectedKeyboardEffectSpeed}, {SelectedColorName})",
        KeyboardEffectMode.SpectrumCycle => $"Spectrum Cycle ({SelectedKeyboardEffectSpeed})",
        KeyboardEffectMode.ThermalReactive => "Thermal Reactive",
        _ => ActiveKeyboardEffectMode.ToString()
    };
    public byte KeyboardRed
    {
        get => _keyboardRed;
        set
        {
            if (SetProperty(ref _keyboardRed, value))
                OnPropertyChanged(nameof(KeyboardHexPreview));
        }
    }
    public byte KeyboardGreen
    {
        get => _keyboardGreen;
        set
        {
            if (SetProperty(ref _keyboardGreen, value))
                OnPropertyChanged(nameof(KeyboardHexPreview));
        }
    }
    public byte KeyboardBlue
    {
        get => _keyboardBlue;
        set
        {
            if (SetProperty(ref _keyboardBlue, value))
                OnPropertyChanged(nameof(KeyboardHexPreview));
        }
    }
    public string KeyboardHexPreview => $"#{_keyboardRed:X2}{_keyboardGreen:X2}{_keyboardBlue:X2}";
    public string CustomHexInput
    {
        get => _customHexInput;
        set
        {
            if (!SetProperty(ref _customHexInput, value))
                return;
            if (TryParseHexColor(value, out var r, out var g, out var b))
            {
                CustomHexError = string.Empty;
                KeyboardRed = r;
                KeyboardGreen = g;
                KeyboardBlue = b;
            }
            else
            {
                CustomHexError = "Enter valid hex (#RRGGBB).";
            }
        }
    }
    public string CustomHexError { get => _customHexError; private set => SetProperty(ref _customHexError, value); }
    public ICommand ApplyCustomColorCommand { get; }

    public static bool TryParseHexColor(string? input, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(input))
            return false;

        var hex = input.Trim();
        if (hex.StartsWith('#'))
            hex = hex[1..];
        if (hex.Length != 6)
            return false;

        return byte.TryParse(hex[0..2], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out r) &&
               byte.TryParse(hex[2..4], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out g) &&
               byte.TryParse(hex[4..6], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out b);
    }

    public async Task ApplyCustomHexColorAsync()
    {
        if (!TryParseHexColor(_customHexInput, out var r, out var g, out var b))
        {
            CustomHexError = "Enter valid hex (#RRGGBB).";
            KeyboardStatus = "Invalid custom hex color — use #RRGGBB (e.g. #FF5500).";
            return;
        }

        CustomHexError = string.Empty;
        KeyboardRed = r;
        KeyboardGreen = g;
        KeyboardBlue = b;
        SelectedColorName = $"Custom ({KeyboardHexPreview})";
        UpdateSelectedSwatchHighlight(string.Empty);
        OnPropertyChanged(nameof(KeyboardSelectedReadout));
        OnPropertyChanged(nameof(KeyboardQuickSummary));

        if (!CanWriteKeyboardControl)
        {
            KeyboardStatus = $"Custom color {KeyboardHexPreview} ready. Unlock Keyboard Control to apply.";
            return;
        }

        if (ActiveKeyboardEffectMode == KeyboardEffectMode.Breathing && _lightingEngine is { IsRunning: true })
        {
            _lightingEngine.UpdateBaseColor(new RgbColor(r, g, b));
            KeyboardStatus = $"Breathing base color updated live to Custom ({KeyboardHexPreview}).";
            OnPropertyChanged(nameof(KeyboardEffectDiagnosticLabel));
            OnPropertyChanged(nameof(KeyboardDiagnosticSummary));
            return;
        }

        _lightingEngine?.StopEffect();
        ActiveKeyboardEffectMode = KeyboardEffectMode.Static;
        OnPropertyChanged(nameof(KeyboardEffectDiagnosticLabel));
        OnPropertyChanged(nameof(KeyboardSelectedReadout));
        OnPropertyChanged(nameof(KeyboardQuickSummary));
        await ApplyKeyboardColorAsync();
    }
    public bool KeyboardAllZones { get => _keyboardAllZones; set => SetProperty(ref _keyboardAllZones, value); }
    public bool KeyboardBootEffectEnabled { get => _keyboardBootEffectEnabled; set => SetProperty(ref _keyboardBootEffectEnabled, value); }
    public KeyboardSleepTimerOption SelectedKeyboardSleepTimer { get => _selectedKeyboardSleepTimer; set => SetProperty(ref _selectedKeyboardSleepTimer, value); }
    public string KeyboardStatus { get => _keyboardStatus; private set => SetProperty(ref _keyboardStatus, value); }
    public bool CanWriteKeyboard => CanWriteKeyboardControl && _keyboardService is not null;
    public string KeyboardDiagnosticSummary => _keyboardService?.CurrentState is { } kb
        ? $"{KeyboardEffectDiagnosticLabel} · {kb.HexColor} ({(kb.AllZones ? "All Zones" : "Zone 1")}) · Brightness {kb.BrightnessLabel} · Sleep {kb.SleepTimerLabel} · Boot {(kb.BootEffectEnabled ? "On" : "Off")}"
        : "Unavailable";

    public int CpuPl1Watts
    {
        get => _cpuPl1Watts;
        set
        {
            if (SetProperty(ref _cpuPl1Watts, Math.Clamp(value, 10, 75)))
                UpdateCpuPowerValidation();
        }
    }
    public int CpuPl2Watts
    {
        get => _cpuPl2Watts;
        set
        {
            if (SetProperty(ref _cpuPl2Watts, Math.Clamp(value, 15, 125)))
                UpdateCpuPowerValidation();
        }
    }
    public int CpuPl4Watts
    {
        get => _cpuPl4Watts;
        set
        {
            if (SetProperty(ref _cpuPl4Watts, Math.Clamp(value, 15, 145)))
                UpdateCpuPowerValidation();
        }
    }
    public string? ActiveCpuPowerPreset { get => _activeCpuPowerPreset; private set => SetProperty(ref _activeCpuPowerPreset, value); }
    public bool IsCpuPowerValid => _isCpuPowerValid;
    public string CpuPowerValidationMessage { get => _cpuPowerValidationMessage; private set => SetProperty(ref _cpuPowerValidationMessage, value); }
    public string CpuPowerStatus { get => _cpuPowerStatus; private set => SetProperty(ref _cpuPowerStatus, value); }
    public bool CanApplyCpuPowerLimits => CanWriteCpuPower && _cpuPowerService is not null && IsCpuPowerValid;
    public bool CanResetCpuPowerLimits => CanWriteCpuPower && _cpuPowerService is not null;
    public string CpuPowerDiagnosticSummary => _cpuPowerService?.CurrentState.Summary ?? "Unavailable";

    public IReadOnlyList<CpuTurboBoostOption> CpuTurboBoostOptions { get; }
    public CpuTurboBoostMode CpuTurboBoostMode
    {
        get => _cpuTurboBoostMode;
        set
        {
            if (!SetProperty(ref _cpuTurboBoostMode, value))
                return;
            _selectedCpuTurboBoostOption = CpuTurboBoostOptions.FirstOrDefault(o => o.Mode == value) ?? CpuTurboBoostOptions[2];
            OnPropertyChanged(nameof(SelectedCpuTurboBoostOption));
            OnPropertyChanged(nameof(CpuTurboBoostLabel));
        }
    }
    public CpuTurboBoostOption? SelectedCpuTurboBoostOption
    {
        get => _selectedCpuTurboBoostOption;
        set
        {
            if (SetProperty(ref _selectedCpuTurboBoostOption, value) && value is not null)
            {
                _cpuTurboBoostMode = value.Mode;
                OnPropertyChanged(nameof(CpuTurboBoostMode));
                OnPropertyChanged(nameof(CpuTurboBoostLabel));
            }
        }
    }
    public string CpuTurboBoostLabel => CpuTuningState.FormatTurboMode(_cpuTurboBoostMode);
    public int CpuEpp
    {
        get => _cpuEpp;
        set => SetProperty(ref _cpuEpp, WindowsCpuTuningService.ClampEpp(value));
    }
    public int CpuMaxProcessorStatePercent
    {
        get => _cpuMaxProcessorStatePercent;
        set => SetProperty(ref _cpuMaxProcessorStatePercent, WindowsCpuTuningService.ClampMaxProcessorState(value));
    }
    public string CpuTuningStatus { get => _cpuTuningStatus; private set => SetProperty(ref _cpuTuningStatus, value); }
    public bool CanApplyCpuTuning => CanWriteCpuPower && _cpuTuningService is not null;
    public string CpuTuningDiagnosticSummary => _cpuTuningService?.CurrentState.Summary ?? "Unavailable";

    public ICommand SetCpuTurboBoostModeCommand { get; }
    public ICommand ApplyCpuTuningCommand { get; }
    public ICommand ResetCpuTuningDefaultCommand { get; }

    public ICommand SetKeyboardBrightnessCommand { get; }
    public ICommand SelectKeyboardSwatchCommand { get; }
    public ICommand ApplyKeyboardEffectCommand { get; }
    public ICommand SetKeyboardEffectModeCommand { get; }
    public ICommand SetKeyboardEffectSpeedCommand { get; }
    public ICommand ApplyKeyboardColorCommand { get; }
    public ICommand ApplyKeyboardSleepTimerCommand { get; }
    public ICommand ToggleKeyboardBootEffectCommand { get; }
    public ICommand ResetKeyboardDefaultCommand { get; }
    public ICommand ApplyCpuPowerPresetCommand { get; }
    public ICommand ApplyCpuPowerLimitsCommand { get; }
    public ICommand ResetCpuPowerLimitsCommand { get; }

    public async Task InitializeAsync()
    {
        RefreshDisplayRates();
        RefreshCpuTuningFromSystem();
        await RefreshBatteryModeAsync();
        await RefreshOemPowerModeAsync();
    }

    public void RefreshCpuTuningFromSystem()
    {
        if (_cpuTuningService is null)
            return;

        try
        {
            var state = _cpuTuningService.ReadCurrentState();
            if (state.IsSupported)
            {
                CpuTurboBoostMode = state.TurboBoostMode;
                CpuEpp = state.Epp;
                CpuMaxProcessorStatePercent = state.MaxProcessorStatePercent;
                CpuTuningStatus = $"Current: {state.Summary}";
            }
            else
            {
                CpuTuningStatus = "Windows powrprof CPU tuning unavailable.";
            }
        }
        catch (Exception ex)
        {
            CpuTuningStatus = $"Could not read CPU tuning state: {ex.Message}";
        }

        OnPropertyChanged(nameof(CpuTuningDiagnosticSummary));
    }

    public void NotifyLockStateChanged()
    {
        if (!_isKeyboardUnlocked() && _lightingEngine is { IsRunning: true })
        {
            _lightingEngine.StopEffect();
            ActiveKeyboardEffectMode = KeyboardEffectMode.Static;
            OnPropertyChanged(nameof(KeyboardSelectedReadout));
            OnPropertyChanged(nameof(KeyboardEffectDiagnosticLabel));
            OnPropertyChanged(nameof(KeyboardDiagnosticSummary));
        }

        OnPropertyChanged(nameof(CanWriteHardware));
        OnPropertyChanged(nameof(CanWriteCpuPower));
        OnPropertyChanged(nameof(CanWriteBattery));
        OnPropertyChanged(nameof(CanWriteKeyboardControl));
        OnPropertyChanged(nameof(CanApplyBatteryLimit));
        OnPropertyChanged(nameof(CanApplyOemPowerMode));
        OnPropertyChanged(nameof(CanWriteKeyboard));
        OnPropertyChanged(nameof(CanApplyCpuPowerLimits));
        OnPropertyChanged(nameof(CanResetCpuPowerLimits));
        OnPropertyChanged(nameof(CanApplyCpuTuning));
    }

    public async Task RefreshBatteryModeAsync()
    {
        try
        {
            var result = await _batteryService.ReadModeAsync();
            BatteryControlStatus = result.Message;
            SyncBatteryStateFromService();
        }
        catch (Exception ex)
        {
            BatteryControlStatus = $"Battery charge mode read error: {ex.Message}";
        }

        NotifyBatteryState();
    }

    public async Task RefreshOemPowerModeAsync()
    {
        try
        {
            var result = await _powerModeService.ReadModeAsync();
            OemPowerModeStatus = result.Message;
            SyncOemPowerModeOptions();
        }
        catch (Exception ex)
        {
            OemPowerModeStatus = $"OEM power mode read error: {ex.Message}";
        }

        NotifyPowerModeState();
    }

    public void RefreshDisplayRates()
    {
        try
        {
            SupportedRefreshRates = _displayRefreshService.GetSupportedRefreshRates();
            CurrentRefreshRate = _displayRefreshService.GetCurrentRefreshRate();
            QuickRefreshStatus = $"Current: {CurrentRefreshRateLabel} · Supported: {SupportedRefreshRatesSummary}";
        }
        catch (Exception ex)
        {
            SupportedRefreshRates = [];
            CurrentRefreshRate = null;
            QuickRefreshStatus = $"Display refresh enumeration failed: {ex.Message}";
        }

        NotifyDisplayState();
    }

    public async Task ApplyBatteryLimitAsync()
    {
        if (!CanWriteBattery)
        {
            BatteryControlStatus = "Unlock Battery Control before applying battery charge settings.";
            return;
        }

        try
        {
            SystemControlOperationResult result;
            if (SelectedBatteryProfile == BatteryLimitProfile.Full100)
            {
                StartThresholdPercent = 95;
                StopThresholdPercent = 100;
                result = await _batteryService.SetFlexiChargerThresholdsAsync(0, 95, 100);
            }
            else if (SelectedBatteryProfile == BatteryLimitProfile.DeskCap80)
            {
                StartThresholdPercent = 70;
                StopThresholdPercent = 80;
                result = await _batteryService.SetFlexiChargerThresholdsAsync(1, 70, 80);
            }
            else
            {
                if (!IsThresholdValid)
                {
                    BatteryControlStatus = ThresholdValidationMessage;
                    return;
                }

                result = await _batteryService.SetFlexiChargerThresholdsAsync(
                    1,
                    (byte)StartThresholdPercent,
                    (byte)StopThresholdPercent);
            }

            BatteryControlStatus = result.Message;
            SyncBatteryStateFromService();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException or System.IO.IOException or UnauthorizedAccessException)
        {
            BatteryControlStatus = ex.Message;
        }

        NotifyBatteryState();
    }

    public async Task ResetBatteryDefaultAsync()
    {
        if (!CanWriteBattery)
        {
            BatteryControlStatus = "Unlock Battery Control before resetting battery charge mode.";
            return;
        }

        SelectedBatteryProfile = BatteryLimitProfile.Full100;
        StartThresholdPercent = 95;
        StopThresholdPercent = 100;

        try
        {
            var result = await _batteryService.SetFlexiChargerThresholdsAsync(0, 95, 100);
            BatteryControlStatus = result.Succeeded
                ? "Restored Default: Full Capacity (100% · FlexiCharger OFF, 95% / 100%)."
                : result.Message;
            SyncBatteryStateFromService();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException or System.IO.IOException or UnauthorizedAccessException)
        {
            BatteryControlStatus = ex.Message;
        }

        NotifyBatteryState();
    }

    public async Task ApplyOemPowerModeAsync()
    {
        if (!CanWriteCpuPower)
        {
            OemPowerModeStatus = "Unlock CPU Power before changing OEM power mode.";
            return;
        }

        if (SelectedOemPowerMode is null)
        {
            OemPowerModeStatus = "Select an OEM power mode first.";
            return;
        }

        try
        {
            var result = await _powerModeService.SetModeAsync(SelectedOemPowerMode.Index);
            OemPowerModeStatus = result.Message;
            if (result.Succeeded)
                OemPowerModeApplied?.Invoke(this, SelectedOemPowerMode.Index);
            SyncOemPowerModeOptions();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException or System.IO.IOException or UnauthorizedAccessException)
        {
            OemPowerModeStatus = ex.Message;
        }

        NotifyPowerModeState();
    }

    public async Task ToggleRefreshRateAsync()
    {
        var result = await _displayRefreshService.TogglePrimaryRefreshRateAsync();
        RefreshDisplayRates();
        QuickRefreshStatus = result.Detail;
        NotifyDisplayState();
    }

    public async Task SwitchRefreshRateAsync(uint targetRefreshRate)
    {
        var result = await _displayRefreshService.SwitchRefreshRateAsync(targetRefreshRate);
        RefreshDisplayRates();
        QuickRefreshStatus = result.Detail;
        NotifyDisplayState();
    }

    public async Task SetKeyboardBrightnessAsync(KeyboardBrightnessLevel level)
    {
        if (_keyboardService is null)
        {
            KeyboardStatus = "Keyboard lighting service is unavailable.";
            return;
        }

        if (!CanWriteKeyboardControl)
        {
            KeyboardStatus = "Unlock Keyboard Control before changing keyboard brightness.";
            return;
        }

        try
        {
            var result = await _keyboardService.SetBrightnessAsync(level);
            if (result.Succeeded)
            {
                SelectedKeyboardBrightness = level;
                _lightingEngine?.SetBrightnessLevel(level);
                if (level == KeyboardBrightnessLevel.Off && ActiveKeyboardEffectMode != KeyboardEffectMode.Static)
                    KeyboardStatus = "Brightness Off (0%) — animation suspended (0 EC writes).";
                else
                    KeyboardStatus = result.Message;
                OnPropertyChanged(nameof(KeyboardQuickSummary));
                OnPropertyChanged(nameof(KeyboardDedupSummary));
            }
            else
            {
                KeyboardStatus = result.Message;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException or System.IO.IOException or UnauthorizedAccessException)
        {
            KeyboardStatus = ex.Message;
        }

        OnPropertyChanged(nameof(KeyboardDiagnosticSummary));
    }

    private async Task SelectAndApplySwatchAsync(KeyboardColorSwatch swatch)
    {
        KeyboardRed = swatch.R;
        KeyboardGreen = swatch.G;
        KeyboardBlue = swatch.B;
        SelectedColorName = swatch.Name;
        UpdateSelectedSwatchHighlight(swatch.Name);
        SelectedKeyboardEffect = KeyboardLightingEffect.Static;
        OnPropertyChanged(nameof(KeyboardSelectedReadout));

        if (!CanWriteKeyboardControl)
        {
            KeyboardStatus = $"Selected {swatch.Name} ({swatch.Hex}). Unlock Keyboard Control to apply.";
            return;
        }

        if (ActiveKeyboardEffectMode == KeyboardEffectMode.Breathing && _lightingEngine is { IsRunning: true })
        {
            _lightingEngine.UpdateBaseColor(new RgbColor(swatch.R, swatch.G, swatch.B));
            KeyboardStatus = $"Breathing base color updated live to {swatch.Name} ({swatch.Hex}).";
            OnPropertyChanged(nameof(KeyboardEffectDiagnosticLabel));
            OnPropertyChanged(nameof(KeyboardDiagnosticSummary));
            return;
        }

        _lightingEngine?.StopEffect();
        ActiveKeyboardEffectMode = KeyboardEffectMode.Static;
        OnPropertyChanged(nameof(KeyboardEffectDiagnosticLabel));
        OnPropertyChanged(nameof(KeyboardSelectedReadout));
        OnPropertyChanged(nameof(KeyboardQuickSummary));
        await ApplyKeyboardColorAsync();
    }

    public async Task SetKeyboardEffectModeAsync(KeyboardEffectMode mode)
    {
        if (mode == KeyboardEffectMode.Static)
        {
            _lightingEngine?.StopEffect();
            ActiveKeyboardEffectMode = KeyboardEffectMode.Static;
            OnPropertyChanged(nameof(KeyboardEffectDiagnosticLabel));
            OnPropertyChanged(nameof(KeyboardSelectedReadout));
            OnPropertyChanged(nameof(KeyboardQuickSummary));
            if (CanWriteKeyboardControl)
                await ApplyKeyboardColorAsync();
            else
                KeyboardStatus = $"Static mode selected ({SelectedColorName}). Unlock Keyboard Control to apply.";
            return;
        }

        if (!CanWriteKeyboardControl)
        {
            KeyboardStatus = "Unlock Keyboard Control before starting a software lighting effect.";
            return;
        }

        if (_lightingEngine is null)
        {
            KeyboardStatus = "Software lighting engine is unavailable.";
            return;
        }

        try
        {
            _lightingEngine.StartEffect(
                mode,
                new RgbColor(_keyboardRed, _keyboardGreen, _keyboardBlue),
                _selectedKeyboardEffectSpeed,
                _thermalTempProvider,
                _keyboardAllZones);
            ActiveKeyboardEffectMode = mode;
            OnPropertyChanged(nameof(KeyboardEffectDiagnosticLabel));
            OnPropertyChanged(nameof(KeyboardSelectedReadout));
            OnPropertyChanged(nameof(KeyboardQuickSummary));
            KeyboardStatus = FormatActiveEffectStatus(mode, _selectedKeyboardEffectSpeed);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
        {
            KeyboardStatus = ex.Message;
        }

        OnPropertyChanged(nameof(KeyboardDiagnosticSummary));
    }

    public void SetKeyboardEffectSpeed(KeyboardEffectSpeed speed)
    {
        SelectedKeyboardEffectSpeed = speed;
        if (CanWriteKeyboardControl && _lightingEngine is { IsRunning: true } && ActiveKeyboardEffectMode != KeyboardEffectMode.Static)
        {
            _lightingEngine.UpdateSpeed(speed);
            KeyboardStatus = FormatActiveEffectStatus(ActiveKeyboardEffectMode, speed);
        }
        else if (ActiveKeyboardEffectMode != KeyboardEffectMode.Static && _lightingEngine is not null)
        {
            _lightingEngine.UpdateSpeed(speed);
        }

        OnPropertyChanged(nameof(KeyboardEffectDiagnosticLabel));
        OnPropertyChanged(nameof(KeyboardQuickSummary));
        OnPropertyChanged(nameof(KeyboardDiagnosticSummary));
    }

    private string FormatActiveEffectStatus(KeyboardEffectMode mode, KeyboardEffectSpeed speed) => mode switch
    {
        KeyboardEffectMode.Breathing => $"Breathing active ({speed} · {SelectedColorName} {KeyboardHexPreview}).",
        KeyboardEffectMode.SpectrumCycle => $"Spectrum Cycle active ({speed} · smooth HSV loop).",
        KeyboardEffectMode.ThermalReactive => $"Thermal Reactive active ({speed} · tracking live CPU/GPU temperature).",
        _ => $"Effect {mode} active ({speed})."
    };

    public async Task ApplyKeyboardEffectAsync(KeyboardLightingEffect effect)
    {
        if (_keyboardService is null)
        {
            KeyboardStatus = "Keyboard lighting service is unavailable.";
            return;
        }

        if (!CanWriteKeyboardControl)
        {
            KeyboardStatus = "Unlock Keyboard Control before changing lighting effects.";
            return;
        }

        try
        {
            var result = await _keyboardService.SetEffectAsync(effect);
            if (result.Succeeded)
            {
                SelectedKeyboardEffect = effect;
                OnPropertyChanged(nameof(KeyboardSelectedReadout));
            }
            KeyboardStatus = result.Message;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException or System.IO.IOException or UnauthorizedAccessException)
        {
            KeyboardStatus = ex.Message;
        }

        OnPropertyChanged(nameof(KeyboardDiagnosticSummary));
    }

    public async Task ApplyKeyboardColorAsync()
    {
        if (_keyboardService is null)
        {
            KeyboardStatus = "Keyboard lighting service is unavailable.";
            return;
        }

        if (!CanWriteKeyboardControl)
        {
            KeyboardStatus = "Unlock Keyboard Control before changing keyboard RGB color.";
            return;
        }

        try
        {
            var result = await _keyboardService.SetRgbColorAsync(_keyboardRed, _keyboardGreen, _keyboardBlue, _keyboardAllZones, colorName: _selectedColorName);
            if (result.Succeeded)
            {
                SelectedKeyboardEffect = KeyboardLightingEffect.Static;
                OnPropertyChanged(nameof(KeyboardSelectedReadout));
            }
            KeyboardStatus = result.Message;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException or System.IO.IOException or UnauthorizedAccessException)
        {
            KeyboardStatus = ex.Message;
        }

        OnPropertyChanged(nameof(KeyboardDiagnosticSummary));
    }

    public async Task ResetKeyboardDefaultAsync()
    {
        _lightingEngine?.StopEffect();
        ActiveKeyboardEffectMode = KeyboardEffectMode.Static;
        KeyboardRed = 0xFF;
        KeyboardGreen = 0xFF;
        KeyboardBlue = 0xFF;
        SelectedColorName = "Pure White";
        UpdateSelectedSwatchHighlight("Pure White");
        SelectedKeyboardBrightness = KeyboardBrightnessLevel.Percent50;
        SelectedKeyboardEffect = KeyboardLightingEffect.Static;
        SelectedKeyboardSleepTimer = KeyboardSleepTimerOptions[0];
        OnPropertyChanged(nameof(KeyboardSelectedReadout));
        OnPropertyChanged(nameof(KeyboardEffectDiagnosticLabel));
        OnPropertyChanged(nameof(KeyboardQuickSummary));

        if (_keyboardService is null || !CanWriteKeyboardControl)
        {
            KeyboardStatus = "UI reset to Default: Static · Pure White (#FFFFFF) · 50% · Sleep Off. Unlock Keyboard Control to apply to hardware.";
            return;
        }

        try
        {
            var result = await _keyboardService.ResetToDefaultAsync();
            KeyboardStatus = result.Message;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException or System.IO.IOException or UnauthorizedAccessException)
        {
            KeyboardStatus = ex.Message;
        }

        OnPropertyChanged(nameof(KeyboardDiagnosticSummary));
    }

    public async Task ApplyKeyboardSleepTimerAsync()
    {
        if (_keyboardService is null)
        {
            KeyboardStatus = "Keyboard lighting service is unavailable.";
            return;
        }

        if (!CanWriteKeyboardControl)
        {
            KeyboardStatus = "Unlock Keyboard Control before changing keyboard sleep timer.";
            return;
        }

        try
        {
            var result = await _keyboardService.SetSleepTimerAsync(_selectedKeyboardSleepTimer.Seconds);
            KeyboardStatus = result.Message;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException or System.IO.IOException or UnauthorizedAccessException)
        {
            KeyboardStatus = ex.Message;
        }

        OnPropertyChanged(nameof(KeyboardDiagnosticSummary));
    }

    public async Task ApplyKeyboardBootEffectAsync()
    {
        if (_keyboardService is null)
        {
            KeyboardStatus = "Keyboard lighting service is unavailable.";
            return;
        }

        if (!CanWriteKeyboardControl)
        {
            KeyboardStatus = "Unlock Keyboard Control before changing keyboard boot effect.";
            return;
        }

        try
        {
            var result = await _keyboardService.SetBootEffectAsync(_keyboardBootEffectEnabled);
            KeyboardStatus = result.Message;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException or System.IO.IOException or UnauthorizedAccessException)
        {
            KeyboardStatus = ex.Message;
        }

        OnPropertyChanged(nameof(KeyboardDiagnosticSummary));
    }

    private void UpdateSelectedSwatchHighlight(string selectedName)
    {
        for (var i = 0; i < KeyboardColorSwatches.Count; i++)
        {
            var item = KeyboardColorSwatches[i];
            var shouldSelect = string.Equals(item.Name, selectedName, StringComparison.Ordinal);
            if (item.IsSelected != shouldSelect)
                KeyboardColorSwatches[i] = item with { IsSelected = shouldSelect };
        }
    }

    public static IReadOnlyList<KeyboardColorSwatch> BuildDefaultSwatches() =>
    [
        new("Pure White", 0xFF, 0xFF, 0xFF, IsSelected: true),
        new("Warm White", 0xFF, 0xE4, 0xB5),
        new("Ice Blue", 0xAE, 0xEB, 0xFF),
        new("Cyan", 0x00, 0xE5, 0xFF),
        new("Teal", 0x00, 0xBF, 0xA5),
        new("Sky Blue", 0x29, 0xB6, 0xF6),
        new("Royal Blue", 0x29, 0x62, 0xFF),
        new("Indigo", 0x53, 0x6D, 0xFE),
        new("Violet", 0x7C, 0x4D, 0xFF),
        new("Purple", 0xAA, 0x00, 0xFF),
        new("Magenta", 0xE0, 0x40, 0xFB),
        new("Hot Pink", 0xFF, 0x40, 0x81),
        new("Crimson", 0xFF, 0x17, 0x44),
        new("Coral", 0xFF, 0x52, 0x52),
        new("Flame Orange", 0xFF, 0x6D, 0x00),
        new("Amber", 0xFF, 0xAB, 0x00),
        new("Gold Yellow", 0xFF, 0xD6, 0x00),
        new("Lime", 0xAE, 0xEA, 0x00),
        new("Emerald", 0x00, 0xE6, 0x76),
        new("Mint", 0x64, 0xFF, 0xDA)
    ];

    private void SelectCpuPowerPreset(string preset)
    {
        ActiveCpuPowerPreset = preset;
        switch (preset)
        {
            case "StudyCool":
                CpuPl1Watts = 25;
                CpuPl2Watts = 35;
                CpuPl4Watts = 55;
                break;
            case "Balanced":
                CpuPl1Watts = 45;
                CpuPl2Watts = 65;
                CpuPl4Watts = 95;
                break;
            case "MaxPerformance":
                CpuPl1Watts = 55;
                CpuPl2Watts = 95;
                CpuPl4Watts = 115;
                break;
        }
    }

    public async Task ApplyCpuPowerLimitsAsync()
    {
        if (_cpuPowerService is null)
        {
            CpuPowerStatus = "CPU power tuning service is unavailable.";
            return;
        }

        if (!CanWriteCpuPower)
        {
            CpuPowerStatus = "Unlock CPU Power before applying CPU power limits.";
            return;
        }

        if (!IsCpuPowerValid)
        {
            CpuPowerStatus = CpuPowerValidationMessage;
            return;
        }

        try
        {
            var result = await _cpuPowerService.ApplyLimitsAsync(_cpuPl1Watts, _cpuPl2Watts, _cpuPl4Watts);
            CpuPowerStatus = result.Message;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException or System.IO.IOException or UnauthorizedAccessException)
        {
            CpuPowerStatus = ex.Message;
        }

        OnPropertyChanged(nameof(CpuPowerDiagnosticSummary));
    }

    public async Task ResetCpuPowerLimitsAsync()
    {
        if (_cpuPowerService is null)
        {
            CpuPowerStatus = "CPU power tuning service is unavailable.";
            return;
        }

        if (!CanWriteCpuPower)
        {
            CpuPowerStatus = "Unlock CPU Power before resetting CPU power limits.";
            return;
        }

        try
        {
            var result = await _cpuPowerService.ResetToEcDefaultAsync();
            if (result.Succeeded)
            {
                CpuPl1Watts = 45;
                CpuPl2Watts = 65;
                CpuPl4Watts = 95;
                ActiveCpuPowerPreset = null;
                CpuPowerStatus = "Active: EC Default (Firmware Managed · 45W / 65W / 95W baseline)";
            }
            else
            {
                CpuPowerStatus = result.Message;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException or System.IO.IOException or UnauthorizedAccessException)
        {
            CpuPowerStatus = ex.Message;
        }

        OnPropertyChanged(nameof(CpuPowerDiagnosticSummary));
    }

    public async Task ApplyCpuTuningAsync()
    {
        if (_cpuTuningService is null)
        {
            CpuTuningStatus = "Windows CPU tuning service is unavailable.";
            return;
        }

        if (!CanWriteCpuPower)
        {
            CpuTuningStatus = "Unlock CPU Power before modifying CPU Turbo, EPP, or Max Processor State.";
            return;
        }

        try
        {
            var result = await _cpuTuningService.ApplyAsync(_cpuTurboBoostMode, _cpuEpp, _cpuMaxProcessorStatePercent);
            CpuTuningStatus = result.Message;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
        {
            CpuTuningStatus = ex.Message;
        }

        OnPropertyChanged(nameof(CpuTuningDiagnosticSummary));
    }

    public async Task ResetCpuTuningDefaultAsync()
    {
        CpuTurboBoostMode = WindowsCpuTuningService.DefaultTurboBoostMode;
        CpuEpp = WindowsCpuTuningService.DefaultEpp;
        CpuMaxProcessorStatePercent = WindowsCpuTuningService.DefaultMaxProcessorState;
        CpuPl1Watts = 45;
        CpuPl2Watts = 65;
        CpuPl4Watts = 95;
        ActiveCpuPowerPreset = null;

        if (!CanWriteCpuPower)
        {
            CpuTuningStatus = "UI reset to Default (Aggressive · EPP 50 · Max 100%). Unlock CPU Power to apply.";
            return;
        }

        var parts = new List<string>();
        if (_cpuTuningService is not null)
        {
            try
            {
                var tuneResult = await _cpuTuningService.ResetToDefaultAsync();
                parts.Add(tuneResult.Message);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
            {
                parts.Add(ex.Message);
            }
        }

        if (_cpuPowerService is not null)
        {
            try
            {
                var plResult = await _cpuPowerService.ResetToEcDefaultAsync();
                CpuPowerStatus = plResult.Succeeded
                    ? "Active: EC Default (Firmware Managed · 45W / 65W / 95W baseline)"
                    : plResult.Message;
                parts.Add(plResult.Succeeded ? "EC 0x44 Default restored" : plResult.Message);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException or System.IO.IOException or UnauthorizedAccessException)
            {
                parts.Add(ex.Message);
            }
        }

        CpuTuningStatus = parts.Count == 0
            ? "Reset to CPU Tuning Default."
            : string.Join(" · ", parts);
        OnPropertyChanged(nameof(CpuTuningDiagnosticSummary));
        OnPropertyChanged(nameof(CpuPowerDiagnosticSummary));
    }

    public bool HasCpuPowerOverride => _cpuPowerService?.HasPendingOrActiveOverride ?? false;
    public bool HasCpuTuningOverride => _cpuTuningService?.HasSessionOverride ?? false;

    public async Task<bool> AutoRevertCpuPowerOnShutdownAsync()
    {
        if (_cpuPowerService is null)
            return true;

        var result = await _cpuPowerService.AutoRevertOnShutdownAsync();
        CpuPowerStatus = result.Message;
        OnPropertyChanged(nameof(CpuPowerDiagnosticSummary));
        return result.Succeeded;
    }

    public async Task<bool> AutoRevertCpuPowerTuningOnShutdownAsync()
    {
        if (_cpuTuningService is null)
            return true;

        var result = await _cpuTuningService.AutoRevertOnShutdownAsync();
        CpuTuningStatus = result.Message;
        OnPropertyChanged(nameof(CpuTuningDiagnosticSummary));
        return result.Succeeded;
    }

    private void SelectBatteryProfile(BatteryLimitProfile profile)
    {
        SelectedBatteryProfile = profile;
        if (profile == BatteryLimitProfile.Full100)
        {
            StartThresholdPercent = 95;
            StopThresholdPercent = 100;
        }
        else if (profile == BatteryLimitProfile.DeskCap80)
        {
            StartThresholdPercent = 70;
            StopThresholdPercent = 80;
        }
    }

    private void SyncBatteryStateFromService()
    {
        var state = _batteryService.CurrentState;
        if (state is null)
            return;

        if (state.SupportedStartPercents is { Count: > 0 } starts)
            SyncThresholdCollection(SupportedStartPercents, SupportedStartOptions, starts);

        if (state.SupportedStopPercents is { Count: > 0 } stops)
            SyncThresholdCollection(SupportedStopPercents, SupportedStopOptions, stops);

        if (state.IsFlexiChargerEnabled == false)
        {
            SelectedBatteryProfile = BatteryLimitProfile.Full100;
            if (state.StartPercent is byte start && SupportedStartPercents.Contains(start))
                StartThresholdPercent = start;
            if (state.StopPercent is byte stop && SupportedStopPercents.Contains(stop))
                StopThresholdPercent = stop;
        }
        else if (state.IsFlexiChargerEnabled == true)
        {
            if (state.StartPercent is byte start && state.StopPercent is byte stop)
            {
                SelectedBatteryProfile = start == 70 && stop == 80
                    ? BatteryLimitProfile.DeskCap80
                    : BatteryLimitProfile.CustomFlexi;
                StartThresholdPercent = start;
                StopThresholdPercent = stop;
            }
            else
            {
                SelectedBatteryProfile = BatteryLimitProfile.CustomFlexi;
            }
        }
    }

    private void SyncThresholdCollection(
        ObservableCollection<int> values,
        ObservableCollection<BatteryThresholdOption> options,
        IReadOnlyList<byte> incoming)
    {
        var incomingInts = incoming.Select(b => (int)b).ToArray();
        if (values.SequenceEqual(incomingInts))
            return;

        _syncingBatteryOptions = true;
        try
        {
            values.Clear();
            options.Clear();
            foreach (var value in incomingInts)
            {
                values.Add(value);
                options.Add(new BatteryThresholdOption(value));
            }
        }
        finally
        {
            _syncingBatteryOptions = false;
        }
    }

    private void UpdateThresholdValidation()
    {
        _isThresholdValid = Clv0001SystemControlPacketBuilder.ValidateBatteryThresholds(
            _startThresholdPercent,
            _stopThresholdPercent,
            out var error);
        if (_isThresholdValid && SupportedStartPercents.Count > 0 && !SupportedStartPercents.Contains(_startThresholdPercent))
        {
            _isThresholdValid = false;
            error = $"Start threshold {_startThresholdPercent}% is not supported by EC ({string.Join(", ", SupportedStartPercents)}%).";
        }
        else if (_isThresholdValid && SupportedStopPercents.Count > 0 && !SupportedStopPercents.Contains(_stopThresholdPercent))
        {
            _isThresholdValid = false;
            error = $"Stop threshold {_stopThresholdPercent}% is not supported by EC ({string.Join(", ", SupportedStopPercents)}%).";
        }

        ThresholdValidationMessage = _isThresholdValid
            ? $"Valid thresholds · Start {_startThresholdPercent}% / Stop {_stopThresholdPercent}% (gap {_stopThresholdPercent - _startThresholdPercent}%)."
            : error ?? "Invalid battery thresholds.";
        OnPropertyChanged(nameof(IsThresholdValid));
        OnPropertyChanged(nameof(CanApplyBatteryLimit));
    }

    private void UpdateCpuPowerValidation()
    {
        _isCpuPowerValid = Clv0001CpuPowerPacketBuilder.ValidatePowerLimits(
            _cpuPl1Watts,
            _cpuPl2Watts,
            _cpuPl4Watts,
            out var error);
        CpuPowerValidationMessage = _isCpuPowerValid
            ? $"Valid envelope · PL1 {_cpuPl1Watts}W / PL2 {_cpuPl2Watts}W / PL4 {_cpuPl4Watts}W."
            : error ?? "Invalid CPU power limits.";
        OnPropertyChanged(nameof(IsCpuPowerValid));
        OnPropertyChanged(nameof(CanApplyCpuPowerLimits));
    }

    private void SyncOemPowerModeOptions()
    {
        var state = _powerModeService.CurrentState;
        if (state is null)
            return;

        OemPowerModes.Clear();
        foreach (var option in state.SupportedModes)
            OemPowerModes.Add(option);

        SelectedOemPowerMode = OemPowerModes.FirstOrDefault(o => o.Index == state.CurrentModeIndex)
                               ?? OemPowerModes.FirstOrDefault();
    }

    private void OnServiceStateChanged(object? sender, EventArgs e)
    {
        if (_dispatcher.CheckAccess())
        {
            NotifyBatteryState();
            NotifyPowerModeState();
            OnPropertyChanged(nameof(KeyboardDiagnosticSummary));
            OnPropertyChanged(nameof(CpuPowerDiagnosticSummary));
            return;
        }

        if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
        {
            _dispatcher.BeginInvoke(new Action(() =>
            {
                NotifyBatteryState();
                NotifyPowerModeState();
                OnPropertyChanged(nameof(KeyboardDiagnosticSummary));
                OnPropertyChanged(nameof(CpuPowerDiagnosticSummary));
            }));
        }
    }

    private void NotifyBatteryState()
    {
        OnPropertyChanged(nameof(BatteryModeReadout));
        OnPropertyChanged(nameof(BatterySupportedModesSummary));
        OnPropertyChanged(nameof(BatteryCapBadge));
        OnPropertyChanged(nameof(CanApplyBatteryLimit));
    }

    private void NotifyPowerModeState()
    {
        OnPropertyChanged(nameof(CurrentOemPowerModeLabel));
        OnPropertyChanged(nameof(IsOemPowerModeAvailable));
        OnPropertyChanged(nameof(CanApplyOemPowerMode));
    }

    private void NotifyDisplayState()
    {
        OnPropertyChanged(nameof(SupportedRefreshRatesSummary));
        OnPropertyChanged(nameof(CurrentRefreshRateLabel));
        OnPropertyChanged(nameof(IsRefresh60HzActive));
        OnPropertyChanged(nameof(IsRefresh165HzActive));
        OnPropertyChanged(nameof(AlternateRefreshRateLabel));
        OnPropertyChanged(nameof(CanToggleRefreshRate));
    }

    public void Dispose()
    {
        _lightingEngine?.Dispose();
        _batteryService.StateChanged -= OnServiceStateChanged;
        _powerModeService.StateChanged -= OnServiceStateChanged;
        if (_keyboardService is not null)
            _keyboardService.StateChanged -= OnServiceStateChanged;
        if (_cpuPowerService is not null)
            _cpuPowerService.StateChanged -= OnServiceStateChanged;
        if (_cpuTuningService is not null)
            _cpuTuningService.StateChanged -= OnServiceStateChanged;
    }
}
