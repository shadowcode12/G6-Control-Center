using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using G6ControlCenter.Infrastructure;
using G6ControlCenter.Security;

namespace G6ControlCenter.ViewModels;

public sealed record SecurityBadgeItem(string Label, string Value, string Detail, bool IsHealthy);

public sealed class FaqItem : ObservableObject
{
    private bool _isExpanded;

    public FaqItem(string question, string answer, string tags = "")
    {
        Question = question;
        Answer = answer;
        Tags = tags;
    }

    public string Question { get; }
    public string Answer { get; }
    public string Tags { get; }

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }
}

public sealed record GlossaryItem(string Term, string Summary, string Note);

public sealed class HelpCenterViewModel : ObservableObject
{
    private readonly Func<Task<string>> _emergencyResetAction;
    private readonly Func<string> _rawSupportReportProvider;
    private readonly Action<string> _copyToClipboard;
    private readonly Action<string> _openExternalUrl;
    private readonly Func<bool> _isSafeDllSearchEnforcedProvider;
    private readonly List<FaqItem> _allFaqItems;
    private IReadOnlyList<FaqItem> _filteredFaqItems;
    private string _searchQuery = string.Empty;
    private string _actionStatus = "Offline help ready · zero background network calls.";
    private bool _isResetting;

    public HelpCenterViewModel(
        Func<Task<string>> emergencyResetAction,
        Func<string> rawSupportReportProvider,
        Action<string>? copyToClipboard = null,
        Action<string>? openExternalUrl = null,
        Func<bool>? isSafeDllSearchEnforcedProvider = null)
    {
        _emergencyResetAction = emergencyResetAction ?? throw new ArgumentNullException(nameof(emergencyResetAction));
        _rawSupportReportProvider = rawSupportReportProvider ?? throw new ArgumentNullException(nameof(rawSupportReportProvider));
        _copyToClipboard = copyToClipboard ?? (text => Clipboard.SetText(text));
        _openExternalUrl = openExternalUrl ?? (url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }));
        _isSafeDllSearchEnforcedProvider = isSafeDllSearchEnforcedProvider ?? (() => NativeSecurityBootstrap.IsSafeDllSearchEnforced);

        _allFaqItems = BuildFaqItems();
        _filteredFaqItems = _allFaqItems.ToArray();
        GlossaryItems = BuildGlossaryItems();
        SecurityBadges = BuildSecurityBadges();

        EmergencyResetCommand = new RelayCommand(_ => _ = RequestEmergencyResetAsync(), _ => !IsResetting);
        CopySanitizedReportCommand = new RelayCommand(_ => CopySanitizedSupportReport(), _ => true);
        OpenGitHubIssuesCommand = new RelayCommand(_ => OpenAllowedUrl(NativeSecurityBootstrap.IssuesUrl), _ => true);
        OpenReleasesCommand = new RelayCommand(_ => OpenAllowedUrl(NativeSecurityBootstrap.ReleasesUrl), _ => true);
        ClearSearchCommand = new RelayCommand(_ => SearchQuery = string.Empty, _ => !string.IsNullOrEmpty(SearchQuery));
    }

    public Func<bool>? ConfirmEmergencyReset { get; set; }

    public IReadOnlyList<SecurityBadgeItem> SecurityBadges { get; private set; }
    public IReadOnlyList<GlossaryItem> GlossaryItems { get; }
    public IReadOnlyList<FaqItem> FilteredFaqItems
    {
        get => _filteredFaqItems;
        private set
        {
            if (SetProperty(ref _filteredFaqItems, value))
            {
                OnPropertyChanged(nameof(HasMatchingFaqItems));
                OnPropertyChanged(nameof(ShowNoFaqResults));
            }
        }
    }

    public bool HasMatchingFaqItems => _filteredFaqItems.Count > 0;
    public bool ShowNoFaqResults => _filteredFaqItems.Count == 0;

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (!SetProperty(ref _searchQuery, value ?? string.Empty))
                return;
            ApplyFaqFilter();
            OnPropertyChanged(nameof(HasSearchQuery));
        }
    }

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(_searchQuery);

    public string ActionStatus
    {
        get => _actionStatus;
        private set => SetProperty(ref _actionStatus, value);
    }

    public bool IsResetting
    {
        get => _isResetting;
        private set => SetProperty(ref _isResetting, value);
    }

    public ICommand EmergencyResetCommand { get; }
    public ICommand CopySanitizedReportCommand { get; }
    public ICommand OpenGitHubIssuesCommand { get; }
    public ICommand OpenReleasesCommand { get; }
    public ICommand ClearSearchCommand { get; }

    public void RefreshSecurityStatus()
    {
        SecurityBadges = BuildSecurityBadges();
        OnPropertyChanged(nameof(SecurityBadges));
    }

    public async Task<string> RequestEmergencyResetAsync()
    {
        if (ConfirmEmergencyReset is not null && !ConfirmEmergencyReset())
        {
            ActionStatus = "Emergency reset canceled.";
            return ActionStatus;
        }

        return await ExecuteEmergencyResetAsync();
    }

    public async Task<string> ExecuteEmergencyResetAsync()
    {
        if (IsResetting)
            return ActionStatus;

        IsResetting = true;
        try
        {
            var result = await _emergencyResetAction();
            ActionStatus = string.IsNullOrWhiteSpace(result)
                ? "All hardware controls reset to safe defaults and re-locked (SAFE MODE)."
                : result;
            return ActionStatus;
        }
        catch (Exception ex)
        {
            ActionStatus = $"Emergency reset encountered an error: {ex.Message}";
            return ActionStatus;
        }
        finally
        {
            IsResetting = false;
        }
    }

    public string BuildSanitizedSupportReport()
    {
        var raw = _rawSupportReportProvider();
        return LogSanitizer.SanitizeForPublicSupport(raw);
    }

    public void CopySanitizedSupportReport()
    {
        try
        {
            var sanitized = BuildSanitizedSupportReport();
            _copyToClipboard(sanitized);
            ActionStatus = "Sanitized support report copied (usernames, paths, and machine name redacted).";
        }
        catch (Exception ex)
        {
            ActionStatus = $"Could not copy sanitized report: {ex.Message}";
        }
    }

    public bool OpenAllowedUrl(string? url)
    {
        if (!NativeSecurityBootstrap.IsAllowedHttpsUrl(url))
        {
            ActionStatus = "Blocked disallowed URL (only hardcoded GitHub HTTPS links are permitted).";
            return false;
        }

        try
        {
            _openExternalUrl(url!);
            ActionStatus = $"Opened {url}";
            return true;
        }
        catch (Exception ex)
        {
            ActionStatus = $"Could not open link: {ex.Message}";
            return false;
        }
    }

    private void ApplyFaqFilter()
    {
        var query = _searchQuery.Trim();
        if (string.IsNullOrEmpty(query))
        {
            FilteredFaqItems = _allFaqItems.ToArray();
            return;
        }

        FilteredFaqItems = _allFaqItems
            .Where(item =>
                item.Question.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Answer.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Tags.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private IReadOnlyList<SecurityBadgeItem> BuildSecurityBadges()
    {
        var dllLocked = _isSafeDllSearchEnforcedProvider();
        return
        [
            new(
                Label: "KERNEL / RING-0 DRIVERS",
                Value: "None (Zero WinRing0)",
                Detail: "Uses only Windows System32 APIs, official NVIDIA libraries, and signed OEM CLV0001.",
                IsHealthy: true),
            new(
                Label: "DLL SEARCH ORDER",
                Value: dllLocked ? "Locked to System32" : "System32 Attribute Set",
                Detail: dllLocked
                    ? "SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32) verified active at startup."
                    : "DefaultDllImportSearchPaths(System32) is enforced via assembly attribute.",
                IsHealthy: dllLocked),
            new(
                Label: "NETWORK & TELEMETRY",
                Value: "100% Offline (Zero Background Calls)",
                Detail: "No embedded browser, no analytics, no auto-updater, and zero outbound HTTP requests.",
                IsHealthy: true),
            new(
                Label: "HARDWARE SAFETY",
                Value: "6 Per-Section Locks + EC Bounds + Auto-Revert",
                Detail: "All hardware writes start locked each launch, enforce safety ranges, and log to control-audit.log.",
                IsHealthy: true)
        ];
    }

    private static List<FaqItem> BuildFaqItems() =>
    [
        new(
            question: "Why do controls start locked (SAFE MODE)?",
            answer: "Every launch starts with all 6 hardware sections locked (Fans, CPU Power, Battery, Keyboard, GPU Tuning, and Optimizer) so accidental clicks or background automation cannot touch EC registers until you explicitly opt in for the current session.",
            tags: "lock safe mode startup armed"),
        new(
            question: "Why does GPU Tuning show dGPU Gated or VBIOS Locked?",
            answer: "When Windows runs on Intel UHD graphics to save battery, the RTX 4060 sleeps in zero-power dGPU Gated mode and hides NVML telemetry until a game or app wakes it. On many consumer laptop VBIOS builds, NVAPI Core/Memory voltage-frequency offsets are also locked read-only by the firmware — when detected, G6 Control Center disables offsets cleanly while keeping NVML Max Clock Cap available.",
            tags: "gpu rtx 4060 dgpu gated vbios locked nvml nvapi"),
        new(
            question: "When do I need Relaunch as Admin?",
            answer: "Normal monitoring, display refresh switching, battery telemetry, and most Windows power settings work without elevation. You only need Relaunch as Admin if Windows denies access to CLV0001 hardware commands or when NVML returns NVML_ERROR_NO_PERMISSION for RTX 4060 clock capping.",
            tags: "admin elevation administrator permission nvml clv0001"),
        new(
            question: "Why are Fans / Keyboard unavailable (CLV0001 missing)?",
            answer: "Fan RPM/curves, FlexiCharger battery charge limits, CPU PL1/PL2/PL4 limits, and keyboard lighting communicate over the signed GIGABYTE/Insyde ACPI Bridge driver (CLV0001 / AcpiBridge.sys). If it is missing on a clean Windows install, install the official GIGABYTE ACPI Bridge driver and restart G6 Control Center.",
            tags: "fans keyboard clv0001 acpibridge driver missing unavailable"),
        new(
            question: "Is the Software Keyboard RGB Engine safe for my laptop EC/LEDs?",
            answer: "Yes. Animated effects run in user mode over the verified cmd=0x67 channel with a hard 100 ms minimum EC cooldown, step-8 RGB quantization, delta deduplication, non-blocking drop-on-busy contention protection, and automatic pause when the display turns off, locks, or switches to 0% brightness. No NVRAM/EEPROM writes occur during animations.",
            tags: "keyboard rgb ec led safe breathing spectrum thermal"),
        new(
            question: "Why did Windows SmartScreen warn on an unsigned open-source .exe?",
            answer: "Independent open-source releases do not carry a paid commercial EV code-signing certificate, so Windows Defender SmartScreen displays an unrecognized app warning on first launch. You can verify source code, build it yourself with the .NET 10 SDK, and check release SHA-256 hashes on GitHub before running.",
            tags: "smartscreen warning unsigned defender open source"),
        new(
            question: "How does Smart Auto work without flickering my display?",
            answer: "Smart Auto uses EMA load smoothing, scale-up/scale-down dwell timers, and thermal cooldown guards to prevent flapping. Display refresh rate (60 Hz / 165 Hz) NEVER switches on CPU/GPU load changes — it only changes on real AC/Battery plug or unplug events when Auto 60/165Hz on AC/Battery is enabled.",
            tags: "smart auto flicker refresh rate 60hz 165hz hysteresis battery ac")
    ];

    private static IReadOnlyList<GlossaryItem> BuildGlossaryItems() =>
    [
        new("Smart Auto", "Adaptive performance mode switching between Study, Entertainment, Editing, and Gaming based on AC/DC state, smoothed load, temps, and active foreground apps.", "Pause anytime by clicking a manual profile"),
        new("PL1 / PL2 / PL4", "Intel sustained (PL1), short burst (PL2), and peak (PL4) CPU power limits written through CLV0001 cmd=4 / sub=0x44.", "Bounds: PL1 15–65W · PL2 ≤115W · PL4 ≤135W"),
        new("Turbo Boost & EPP", "Windows powrprof.dll controls for CPU boost policy (Disabled / Efficient / Aggressive) and Energy Performance Preference (0 = max speed, 100 = max efficiency).", "Synced on the active Balanced plan"),
        new("NVML Max Clock Cap", "Official NVIDIA Management Library ceiling that caps RTX 4060 boost clocks to reduce heat and fan noise without changing voltage curves.", "Range: Unlocked or 1200–2550 MHz"),
        new("FlexiCharger", "Firmware battery charge threshold (Start/Stop %) that slows long-term cell wear when plugged in at a desk.", "Bounds: 40–100% with ≥5% gap"),
        new("Reversible Gaming Boost", "Lowers priority on selected non-essential background apps and trims working sets, leaving core Windows/driver processes untouched.", "Full priority restore on click or exit")
    ];
}
