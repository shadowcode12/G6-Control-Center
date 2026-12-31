using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using G6ControlCenter.Infrastructure;
using G6ControlCenter.Models;
using G6ControlCenter.Services;

namespace G6ControlCenter.UI;

public sealed class BoostableAppItem : ObservableObject
{
    private static readonly Brush RunningDotBrush = CreateFrozenBrush(0x10, 0xB9, 0x81);
    private static readonly Brush IdleDotBrush = CreateFrozenBrush(0x47, 0x55, 0x69);

    private bool _isSelected;
    private bool _isRunning;
    private double _memoryMB;

    public BoostableAppItem(string processName, bool isSelected = true, bool isCustom = false)
    {
        ProcessName = processName;
        _isSelected = isSelected;
        IsCustom = isCustom;
    }

    public string ProcessName { get; }
    public bool IsCustom { get; }
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }
    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (SetProperty(ref _isRunning, value))
            {
                OnPropertyChanged(nameof(StatusLabel));
                OnPropertyChanged(nameof(StatusDotBrush));
            }
        }
    }
    public double MemoryMB
    {
        get => _memoryMB;
        private set
        {
            if (SetProperty(ref _memoryMB, value))
                OnPropertyChanged(nameof(StatusLabel));
        }
    }

    public string StatusLabel => IsRunning ? $"Running ({MemoryMB:0} MB)" : "Idle";
    public Brush StatusDotBrush => IsRunning ? RunningDotBrush : IdleDotBrush;

    public void UpdateRuntimeStatus(bool isRunning, double memoryMB)
    {
        IsRunning = isRunning;
        MemoryMB = isRunning ? memoryMB : 0;
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

public sealed class OptimizerViewModel : ObservableObject, IDisposable
{
    private readonly ISystemOptimizerService _service;
    private readonly IOptimizerConfigService _configService;
    private readonly OptimizerConfig _config;
    private readonly Func<bool> _isUnlocked;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private int _refreshInFlight;

    private RamSummary _ramSummary = new(0, 0, 0, 0, 0, 0, 0, 0);
    private string _statusMessage = "Optimizer ready (unlock Optimizer to clean RAM or enable Gaming Boost).";
    private string _lastRamCleanMessage = "Not run in this session.";
    private string _lastRamCleanSummary = "Not run in this session.";
    private bool _hasRamCleanResult;
    private bool _isCleaningRam;
    private string _newBoostAppName = string.Empty;

    public OptimizerViewModel(
        ISystemOptimizerService service,
        Func<bool> isUnlocked,
        IOptimizerConfigService? configService = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _isUnlocked = isUnlocked ?? throw new ArgumentNullException(nameof(isUnlocked));
        _configService = configService ?? new JsonOptimizerConfigService();
        _config = _configService.Load();
        _service.StateChanged += OnServiceStateChanged;

        var uncheckedSet = new HashSet<string>(_config.UncheckedApps, StringComparer.OrdinalIgnoreCase);
        var items = new List<BoostableAppItem>();
        foreach (var name in SystemOptimizerService.DefaultBoostableApps)
            items.Add(CreateAppItem(name, !uncheckedSet.Contains(name), isCustom: false));

        foreach (var custom in _config.CustomBoostApps)
        {
            var normalized = SystemOptimizerService.NormalizeProcessName(custom);
            if (!string.IsNullOrEmpty(normalized) &&
                !SystemOptimizerService.IsProtectedProcess(normalized) &&
                items.All(i => !string.Equals(i.ProcessName, normalized, StringComparison.OrdinalIgnoreCase)))
            {
                items.Add(CreateAppItem(normalized, !uncheckedSet.Contains(normalized), isCustom: true));
            }
        }

        BoostableApps = new ObservableCollection<BoostableAppItem>(items);

        RefreshCommand = new RelayCommand(_ => _ = RefreshSummaryAsync(includeProcessScan: true), _ => true);
        CleanRamCommand = new RelayCommand(_ => _ = CleanRamAsync(), _ => true);
        EnableGamingBoostCommand = new RelayCommand(_ => _ = EnableGamingBoostAsync(), _ => true);
        RestoreNormalModeCommand = new RelayCommand(_ => _ = RestoreNormalModeAsync(), _ => true);
        AddBoostAppCommand = new RelayCommand(_ => AddCustomBoostApp(), _ => true);
        RemoveBoostAppCommand = new RelayCommand(p => { if (p is BoostableAppItem item) RemoveCustomBoostApp(item); }, _ => true);

        // Initial fast memory summary without enumerating every OS process at startup
        RefreshSummary(includeProcessScan: false);
    }

    public ObservableCollection<BoostableAppItem> BoostableApps { get; }
    public RamSummary RamSummary { get => _ramSummary; private set => SetProperty(ref _ramSummary, value); }
    public bool IsUnlocked => _isUnlocked();
    public bool IsGamingBoostActive => _service.IsGamingBoostActive;
    public bool CanEnableGamingBoost => IsUnlocked && !IsGamingBoostActive;
    public bool CanRestoreNormal => IsUnlocked && IsGamingBoostActive;
    public string GamingBoostBadgeText => IsGamingBoostActive ? "Gaming Boost: ACTIVE" : "Normal Mode";
    public string EnableGamingBoostButtonLabel => IsGamingBoostActive ? "Gaming Boost Active" : "Enable Gaming Boost";
    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    public string LastRamCleanMessage { get => _lastRamCleanMessage; private set => SetProperty(ref _lastRamCleanMessage, value); }
    public string LastRamCleanSummary { get => _lastRamCleanSummary; private set => SetProperty(ref _lastRamCleanSummary, value); }
    public bool IsCleaningRam { get => _isCleaningRam; private set => SetProperty(ref _isCleaningRam, value); }
    public bool HasRamCleanResult
    {
        get => _hasRamCleanResult;
        private set
        {
            if (SetProperty(ref _hasRamCleanResult, value))
                OnPropertyChanged(nameof(RamCleanBannerVisibility));
        }
    }
    public Visibility RamCleanBannerVisibility => HasRamCleanResult ? Visibility.Visible : Visibility.Collapsed;
    public string NewBoostAppName { get => _newBoostAppName; set => SetProperty(ref _newBoostAppName, value); }
    public string ConfigPath => _configService.ConfigPath;
    public string DiagnosticSummary => _service.DiagnosticSummary;

    public ICommand RefreshCommand { get; }
    public ICommand CleanRamCommand { get; }
    public ICommand EnableGamingBoostCommand { get; }
    public ICommand RestoreNormalModeCommand { get; }
    public ICommand AddBoostAppCommand { get; }
    public ICommand RemoveBoostAppCommand { get; }

    public bool AddCustomBoostApp(string? rawName = null)
    {
        var normalized = SystemOptimizerService.NormalizeProcessName(rawName ?? NewBoostAppName);
        if (string.IsNullOrEmpty(normalized))
            return false;

        if (SystemOptimizerService.IsProtectedProcess(normalized))
        {
            StatusMessage = $"'{normalized}' is a protected Windows/driver process and cannot be added.";
            return false;
        }

        if (BoostableApps.Any(a => string.Equals(a.ProcessName, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            StatusMessage = $"'{normalized}' is already in the Gaming Boost list.";
            NewBoostAppName = string.Empty;
            return false;
        }

        var item = CreateAppItem(normalized, isSelected: true, isCustom: true);
        BoostableApps.Add(item);
        _config.CustomBoostApps.Add(normalized);
        _configService.Save(_config);
        NewBoostAppName = string.Empty;
        StatusMessage = $"Added '{normalized}' to Gaming Boost list (saved to optimizer.json).";
        RefreshRunningAppStatuses();
        return true;
    }

    public void RemoveCustomBoostApp(BoostableAppItem item)
    {
        if (!item.IsCustom)
            return;

        BoostableApps.Remove(item);
        _config.CustomBoostApps.RemoveAll(n => string.Equals(n, item.ProcessName, StringComparison.OrdinalIgnoreCase));
        _config.UncheckedApps.RemoveAll(n => string.Equals(n, item.ProcessName, StringComparison.OrdinalIgnoreCase));
        _configService.Save(_config);
        StatusMessage = $"Removed '{item.ProcessName}' from Gaming Boost list.";
    }

    public void NotifyLockStateChanged()
    {
        OnPropertyChanged(nameof(IsUnlocked));
        OnPropertyChanged(nameof(CanEnableGamingBoost));
        OnPropertyChanged(nameof(CanRestoreNormal));
    }

    public void RefreshSummary(bool includeProcessScan = true)
    {
        var snapshot = _service.GetRefreshSnapshot(includeProcessScan);
        RamSummary = snapshot.RamSummary;
        if (includeProcessScan)
            ApplyRunningAppMemoryMap(snapshot.RunningAppMemoryMB);
        OnPropertyChanged(nameof(DiagnosticSummary));
    }

    public async Task RefreshSummaryAsync(bool includeProcessScan = true)
    {
        if (Interlocked.CompareExchange(ref _refreshInFlight, 1, 0) != 0)
            return;

        try
        {
            var snapshot = await Task.Run(() => _service.GetRefreshSnapshot(includeProcessScan));
            if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
                return;

            void Apply()
            {
                RamSummary = snapshot.RamSummary;
                if (includeProcessScan)
                    ApplyRunningAppMemoryMap(snapshot.RunningAppMemoryMB);
                OnPropertyChanged(nameof(DiagnosticSummary));
            }

            if (_dispatcher.CheckAccess())
                Apply();
            else
                _ = _dispatcher.BeginInvoke(new Action(Apply));
        }
        catch
        {
            // Keep UI responsive across transient process-enumeration errors.
        }
        finally
        {
            Interlocked.Exchange(ref _refreshInFlight, 0);
        }
    }

    public void RefreshRunningAppStatuses() =>
        _ = RefreshSummaryAsync(includeProcessScan: true);

    private void ApplyRunningAppMemoryMap(IReadOnlyDictionary<string, double> runningMap)
    {
        foreach (var item in BoostableApps)
        {
            if (runningMap.TryGetValue(item.ProcessName, out var mb))
                item.UpdateRuntimeStatus(true, mb);
            else
                item.UpdateRuntimeStatus(false, 0);
        }
    }

    public async Task<RamCleanResult?> CleanRamAsync()
    {
        if (!IsUnlocked)
        {
            StatusMessage = "Unlock Optimizer before running RAM Cleaner.";
            return null;
        }

        IsCleaningRam = true;
        LastRamCleanSummary = "Cleaning working sets of non-critical background apps…";
        HasRamCleanResult = true;
        try
        {
            var result = await _service.CleanRamAsync();
            var timestamp = DateTime.Now.ToString("HH:mm:ss");
            LastRamCleanMessage = result.Message;
            LastRamCleanSummary = $"Cleaned {result.FreedMB:0} MB across {result.TrimmedProcessCount} processes · {timestamp}";
            HasRamCleanResult = result.Succeeded;
            StatusMessage = result.Message;
            await RefreshSummaryAsync(includeProcessScan: true);
            return result;
        }
        catch (Exception ex) when (ex is InvalidOperationException)
        {
            StatusMessage = ex.Message;
            LastRamCleanSummary = ex.Message;
            return null;
        }
        finally
        {
            IsCleaningRam = false;
        }
    }

    public async Task<GamingBoostResult?> EnableGamingBoostAsync()
    {
        if (!IsUnlocked)
        {
            StatusMessage = "Unlock Optimizer before enabling Gaming Boost.";
            return null;
        }

        var selected = BoostableApps.Where(a => a.IsSelected).Select(a => a.ProcessName).ToArray();
        try
        {
            var result = await _service.ActivateGamingBoostAsync(selected);
            StatusMessage = result.Message;
            NotifyState();
            return result;
        }
        catch (Exception ex) when (ex is InvalidOperationException)
        {
            StatusMessage = ex.Message;
            return null;
        }
    }

    public async Task<GamingBoostResult?> RestoreNormalModeAsync()
    {
        if (!IsUnlocked)
        {
            StatusMessage = "Unlock Optimizer before restoring Normal Mode.";
            return null;
        }

        try
        {
            var result = await _service.RestoreNormalModeAsync();
            StatusMessage = result.Message;
            NotifyState();
            return result;
        }
        catch (Exception ex) when (ex is InvalidOperationException)
        {
            StatusMessage = ex.Message;
            return null;
        }
    }

    public Task<GamingBoostResult> AutoRevertOnShutdownAsync() => _service.AutoRevertOnShutdownAsync();

    private BoostableAppItem CreateAppItem(string name, bool isSelected, bool isCustom)
    {
        var item = new BoostableAppItem(name, isSelected, isCustom);
        item.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(BoostableAppItem.IsSelected))
            {
                if (item.IsSelected)
                    _config.UncheckedApps.RemoveAll(n => string.Equals(n, item.ProcessName, StringComparison.OrdinalIgnoreCase));
                else if (!_config.UncheckedApps.Contains(item.ProcessName, StringComparer.OrdinalIgnoreCase))
                    _config.UncheckedApps.Add(item.ProcessName);
                _configService.Save(_config);
            }
        };
        return item;
    }

    private void OnServiceStateChanged(object? sender, EventArgs e)
    {
        if (_dispatcher.CheckAccess())
            NotifyState();
        else if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
            _dispatcher.BeginInvoke(new Action(NotifyState));
    }

    private void NotifyState()
    {
        OnPropertyChanged(nameof(IsGamingBoostActive));
        OnPropertyChanged(nameof(CanEnableGamingBoost));
        OnPropertyChanged(nameof(CanRestoreNormal));
        OnPropertyChanged(nameof(GamingBoostBadgeText));
        OnPropertyChanged(nameof(EnableGamingBoostButtonLabel));
        OnPropertyChanged(nameof(DiagnosticSummary));
    }

    public void Dispose()
    {
        _service.StateChanged -= OnServiceStateChanged;
    }
}
