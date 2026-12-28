using System.Windows.Input;
using G6ControlCenter.Infrastructure;
using G6ControlCenter.Services;

namespace G6ControlCenter.UI;

public sealed class DeviceQuickControlsViewModel : ObservableObject, IDisposable
{
    private readonly IDeviceQuickControlsService _service;
    private int _screenBrightness = 70;
    private bool _isBrightnessSupported;
    private int _masterVolume = 50;
    private bool _isMuted;
    private bool _isAudioSupported;
    private bool _isWinKeyLocked;
    private bool _autoLockWinKeyInGaming;
    private bool _initialized;
    private bool _isDraggingVolume;

    public DeviceQuickControlsViewModel(IDeviceQuickControlsService? service = null)
    {
        _service = service ?? new DeviceQuickControlsService();
        ToggleMuteCommand = new RelayCommand(_ => IsMuted = !IsMuted, _ => IsAudioSupported);
        OpenNightLightCommand = new RelayCommand(_ => _service.OpenNightLightSettings(), _ => true);
        RefreshCommand = new RelayCommand(_ => RefreshOnDemand(), _ => true);
    }

    public bool IsBrightnessSupported { get => _isBrightnessSupported; private set => SetProperty(ref _isBrightnessSupported, value); }
    public int ScreenBrightness
    {
        get => _screenBrightness;
        set
        {
            var clamped = Math.Clamp(value, 0, 100);
            if (!SetProperty(ref _screenBrightness, clamped))
                return;
            if (_initialized && IsBrightnessSupported)
                _service.SetScreenBrightness(clamped);
        }
    }

    public bool IsAudioSupported { get => _isAudioSupported; private set => SetProperty(ref _isAudioSupported, value); }
    public bool IsDraggingVolume { get => _isDraggingVolume; set => SetProperty(ref _isDraggingVolume, value); }
    public int MasterVolume
    {
        get => _masterVolume;
        set
        {
            var clamped = Math.Clamp(value, 0, 100);
            if (!SetProperty(ref _masterVolume, clamped))
                return;
            if (_initialized && IsAudioSupported)
                _service.SetMasterVolume(clamped);
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (!SetProperty(ref _isMuted, value))
                return;
            OnPropertyChanged(nameof(MuteButtonLabel));
            if (_initialized && IsAudioSupported)
                _service.SetMasterMute(value);
        }
    }
    public string MuteButtonLabel => IsMuted ? "Unmute" : "Mute";

    public bool IsWinKeyLocked
    {
        get => _isWinKeyLocked;
        set
        {
            if (_isWinKeyLocked == value)
                return;
            if (_service.SetWinKeyLock(value))
            {
                _isWinKeyLocked = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(WinKeyLockLabel));
            }
        }
    }
    public string WinKeyLockLabel => IsWinKeyLocked ? "Win Key Locked" : "Win Key Lock";
    public bool AutoLockWinKeyInGaming { get => _autoLockWinKeyInGaming; set => SetProperty(ref _autoLockWinKeyInGaming, value); }

    public ICommand ToggleMuteCommand { get; }
    public ICommand OpenNightLightCommand { get; }
    public ICommand RefreshCommand { get; }

    public void RefreshOnDemand()
    {
        var wasDraggingVolume = _isDraggingVolume;
        if (!wasDraggingVolume)
            _initialized = false;
        try
        {
            var brightness = _service.GetScreenBrightness();
            IsBrightnessSupported = brightness.HasValue;
            if (brightness.HasValue)
                SetProperty(ref _screenBrightness, brightness.Value, nameof(ScreenBrightness));

            var audio = _service.GetMasterAudio();
            IsAudioSupported = audio.HasValue;
            if (audio is { } a)
            {
                // Never overwrite the volume slider mid-drag.
                if (!wasDraggingVolume && !_isDraggingVolume)
                    SetProperty(ref _masterVolume, a.VolumePercent, nameof(MasterVolume));
                SetProperty(ref _isMuted, a.IsMuted, nameof(IsMuted));
                OnPropertyChanged(nameof(MuteButtonLabel));
            }
        }
        finally
        {
            _initialized = true;
        }
    }

    public void Dispose() => _service.Dispose();
}
