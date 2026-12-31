using System.Runtime.InteropServices;
using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

public sealed record GpuTuningResult(
    bool Success,
    bool RequiresElevation,
    bool NotSupported,
    string Message);

public sealed record GpuPowerLimitInfo(
    bool IsSupported,
    bool IsAdjustable,
    int MinWatts,
    int MaxWatts,
    int CurrentWatts,
    int DefaultWatts);

public sealed record GpuTuningState(
    int CoreOffsetMHz,
    int MemoryOffsetMHz,
    int MaxClockLockMHz,
    GpuPowerLimitInfo PowerLimit,
    bool HasSessionOverride,
    bool RequiresElevation)
{
    public string ClockLockLabel => MaxClockLockMHz <= 0 ? "Auto (Unlocked)" : $"Cap {MaxClockLockMHz} MHz";

    public string Summary =>
        $"Core {CoreOffsetMHz:+#;-#;0} MHz · Mem {MemoryOffsetMHz:+#;-#;0} MHz · {ClockLockLabel}" +
        (PowerLimit.IsSupported ? $" · TGP {PowerLimit.CurrentWatts}W" : string.Empty) +
        (RequiresElevation ? " (Admin required)" : string.Empty);

    public static GpuTuningState Stock { get; } = new(
        CoreOffsetMHz: 0,
        MemoryOffsetMHz: 0,
        MaxClockLockMHz: 0,
        PowerLimit: new GpuPowerLimitInfo(false, false, 0, 0, 0, 0),
        HasSessionOverride: false,
        RequiresElevation: false);
}

public interface INvmlBackend : IDisposable
{
    int EnsureInitialized(out nint deviceHandle);
    int SetGpcClkVfOffset(nint device, int offsetMHz);
    int SetMemClkVfOffset(nint device, int offsetMHz);
    int SetGpuLockedClocks(nint device, uint minClockMHz, uint maxClockMHz);
    int ResetGpuLockedClocks(nint device);
    int GetPowerManagementLimitConstraints(nint device, out uint minLimitMw, out uint maxLimitMw);
    int GetPowerManagementLimit(nint device, out uint limitMw);
    int SetPowerManagementLimit(nint device, uint limitMw);
}

public interface IGpuTuningService : IDisposable
{
    event EventHandler? StateChanged;
    GpuTuningState CurrentState { get; }
    bool HasSessionOverride { get; }
    bool HasPendingHardwareReset => false;
    string StatusMessage { get; }
    Task<GpuTuningResult> RefreshPowerLimitAsync(CancellationToken cancellationToken = default);
    Task<GpuTuningResult> ProbeOffsetSupportAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new GpuTuningResult(true, false, false, "Offset probe skipped."));
    Task<GpuTuningResult> FlushPendingResetIfAwakeAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new GpuTuningResult(true, false, false, "No pending reset."));
    Task<GpuTuningResult> ApplyTuningAsync(
        int coreOffsetMHz,
        int memoryOffsetMHz,
        int maxClockLockMHz,
        int? powerLimitWatts = null,
        CancellationToken cancellationToken = default);
    Task<GpuTuningResult> ResetToStockAsync(CancellationToken cancellationToken = default);
    Task<GpuTuningResult> AutoRevertOnShutdownAsync(CancellationToken cancellationToken = default);
}

public sealed class NvmlGpuTuningService : IGpuTuningService
{
    public const int NvmlSuccess = 0;
    public const int NvmlErrorNotSupported = 3;
    public const int NvmlErrorNoPermission = 4;

    public const int MinCoreOffsetMHz = -250;
    public const int MaxCoreOffsetMHz = 200;
    public const int MinMemoryOffsetMHz = -500;
    public const int MaxMemoryOffsetMHz = 1000;
    public const int MinClockLockMHz = 1200;
    public const int MaxClockLockMHz = 2550;

    private readonly INvmlBackend _backend;
    private readonly IGpuClockOffsetProvider _clockOffsetProvider;
    private readonly IControlAuditLog _auditLog;
    private readonly Func<bool> _isUnlocked;
    private readonly Func<bool> _isNvidiaAvailable;
    public const int MaxQueuedOperations = 32;

    private readonly object _gate = new();
    private readonly object _queueGate = new();
    private int _queuedOperations;
    private bool _pendingHardwareReset;
    private Task _operationTail = Task.CompletedTask;
    private GpuTuningState _currentState = GpuTuningState.Stock;
    private string _statusMessage = "RTX 4060 GPU tuning locked (stock clocks).";
    private bool _powerLimitModified;

    public NvmlGpuTuningService(
        IControlAuditLog auditLog,
        Func<bool> isUnlocked,
        Func<bool> isNvidiaAvailable,
        INvmlBackend? backend = null,
        IGpuClockOffsetProvider? clockOffsetProvider = null)
    {
        _auditLog = auditLog ?? throw new ArgumentNullException(nameof(auditLog));
        _isUnlocked = isUnlocked ?? throw new ArgumentNullException(nameof(isUnlocked));
        _isNvidiaAvailable = isNvidiaAvailable ?? throw new ArgumentNullException(nameof(isNvidiaAvailable));
        _backend = backend ?? new NativeNvmlBackend();
        _clockOffsetProvider = clockOffsetProvider ?? new NvapiGpuClockOffsetProvider();
    }

    public event EventHandler? StateChanged;
    public GpuTuningState CurrentState { get { lock (_gate) return _currentState; } }
    public bool HasSessionOverride { get { lock (_gate) return _currentState.HasSessionOverride; } }
    public string StatusMessage { get { lock (_gate) return _statusMessage; } }

    public static bool ValidateCoreOffset(int coreOffsetMHz, out string? error)
    {
        if (coreOffsetMHz is < MinCoreOffsetMHz or > MaxCoreOffsetMHz)
        {
            error = $"Core clock offset must be between {MinCoreOffsetMHz} MHz and +{MaxCoreOffsetMHz} MHz.";
            return false;
        }

        error = null;
        return true;
    }

    public static bool ValidateMemoryOffset(int memoryOffsetMHz, out string? error)
    {
        if (memoryOffsetMHz is < MinMemoryOffsetMHz or > MaxMemoryOffsetMHz)
        {
            error = $"Memory clock offset must be between {MinMemoryOffsetMHz} MHz and +{MaxMemoryOffsetMHz} MHz.";
            return false;
        }

        error = null;
        return true;
    }

    public static bool ValidateClockLock(int maxClockLockMHz, out string? error)
    {
        if (maxClockLockMHz != 0 && maxClockLockMHz is < MinClockLockMHz or > MaxClockLockMHz)
        {
            error = $"Max clock cap must be 0 (unlocked) or between {MinClockLockMHz} MHz and {MaxClockLockMHz} MHz.";
            return false;
        }

        error = null;
        return true;
    }

    public Task<GpuTuningResult> RefreshPowerLimitAsync(CancellationToken cancellationToken = default) =>
        RunSerialized(RefreshPowerLimitCore, cancellationToken);

    public Task<GpuTuningResult> ProbeOffsetSupportAsync(CancellationToken cancellationToken = default) =>
        RunSerialized(ProbeOffsetSupportCore, cancellationToken);

    private GpuTuningResult ProbeOffsetSupportCore()
    {
        if (!_isNvidiaAvailable())
            return new GpuTuningResult(false, false, true, "dGPU Gated — Wake RTX 4060 to enable GPU tuning.");

        var probe = _clockOffsetProvider.ProbeCapabilities();
        if (probe.NotSupported)
            return new GpuTuningResult(false, false, true, probe.Message);

        return new GpuTuningResult(probe.Success, probe.RequiresElevation, probe.NotSupported, probe.Message);
    }

    public bool HasPendingHardwareReset { get { lock (_gate) return _pendingHardwareReset; } }

    public Task<GpuTuningResult> FlushPendingResetIfAwakeAsync(CancellationToken cancellationToken = default) =>
        RunSerialized(() =>
        {
            if (!_pendingHardwareReset || !_isNvidiaAvailable())
                return new GpuTuningResult(true, false, false, "No pending GPU reset to flush.");

            return ResetToStockCore(requireUnlock: false, reason: "Executing queued GPU clock unlock after dGPU wake.");
        }, cancellationToken);

    public Task<GpuTuningResult> ApplyTuningAsync(
        int coreOffsetMHz,
        int memoryOffsetMHz,
        int maxClockLockMHz,
        int? powerLimitWatts = null,
        CancellationToken cancellationToken = default) =>
        RunSerialized(() => ApplyTuningCore(coreOffsetMHz, memoryOffsetMHz, maxClockLockMHz, powerLimitWatts), cancellationToken);

    public Task<GpuTuningResult> ResetToStockAsync(CancellationToken cancellationToken = default) =>
        RunSerialized(() => ResetToStockCore(requireUnlock: true, reason: "User reset GPU tuning to stock defaults."), cancellationToken);

    public Task<GpuTuningResult> AutoRevertOnShutdownAsync(CancellationToken cancellationToken = default) =>
        RunSerialized(() =>
        {
            if (!_currentState.HasSessionOverride)
                return new GpuTuningResult(true, false, false, "No GPU tuning override active.");

            return ResetToStockCore(requireUnlock: false, reason: "Auto-revert GPU tuning to stock defaults on exit.");
        }, cancellationToken);

    private GpuTuningResult RefreshPowerLimitCore()
    {
        if (!_isNvidiaAvailable())
        {
            _statusMessage = "dGPU Gated — Wake RTX 4060 to enable GPU tuning.";
            return new GpuTuningResult(false, false, true, _statusMessage);
        }

        var initRc = _backend.EnsureInitialized(out var device);
        if (initRc != NvmlSuccess)
            return MapNvmlFailure(initRc, "NVML initialization");

        var constraintsRc = _backend.GetPowerManagementLimitConstraints(device, out var minMw, out var maxMw);
        var currentRc = _backend.GetPowerManagementLimit(device, out var curMw);

        if (constraintsRc == NvmlSuccess && currentRc == NvmlSuccess && maxMw > 0)
        {
            var minW = (int)Math.Round(minMw / 1000.0);
            var maxW = (int)Math.Round(maxMw / 1000.0);
            var curW = (int)Math.Round(curMw / 1000.0);
            var defaultW = _currentState.PowerLimit.DefaultWatts > 0 ? _currentState.PowerLimit.DefaultWatts : curW;
            var info = new GpuPowerLimitInfo(true, maxW > minW, minW, maxW, curW, defaultW);
            _currentState = _currentState with { PowerLimit = info };
            _statusMessage = info.IsAdjustable
                ? $"VBIOS power limit: {curW}W (adjustable {minW}W–{maxW}W)."
                : $"VBIOS power limit: {curW}W (read-only / locked by VBIOS).";
            return new GpuTuningResult(true, false, false, _statusMessage);
        }

        _currentState = _currentState with { PowerLimit = new GpuPowerLimitInfo(false, false, 0, 0, 0, 0) };
        _statusMessage = "GPU power limit query not supported by current VBIOS/driver.";
        return new GpuTuningResult(false, constraintsRc == NvmlErrorNoPermission, true, _statusMessage);
    }

    private GpuTuningResult ApplyTuningCore(int coreOffsetMHz, int memoryOffsetMHz, int maxClockLockMHz, int? powerLimitWatts)
    {
        if (!_isNvidiaAvailable())
            return FailAndAudit("GPU tuning apply", "dGPU Gated — Wake RTX 4060 to enable GPU tuning.", requiresElevation: false, notSupported: true);

        if (!_isUnlocked())
            throw new InvalidOperationException("Unlock GPU Tuning before applying clock or power changes.");

        if (!ValidateCoreOffset(coreOffsetMHz, out var coreError))
            throw new ArgumentOutOfRangeException(nameof(coreOffsetMHz), coreError);
        if (!ValidateMemoryOffset(memoryOffsetMHz, out var memError))
            throw new ArgumentOutOfRangeException(nameof(memoryOffsetMHz), memError);
        if (!ValidateClockLock(maxClockLockMHz, out var lockError))
            throw new ArgumentOutOfRangeException(nameof(maxClockLockMHz), lockError);

        var previous = _currentState.Summary;
        var target = $"Core {coreOffsetMHz:+#;-#;0} MHz · Mem {memoryOffsetMHz:+#;-#;0} MHz · " +
                     (maxClockLockMHz == 0 ? "Auto (Unlocked)" : $"Cap {maxClockLockMHz} MHz") +
                     (powerLimitWatts.HasValue ? $" · TGP {powerLimitWatts.Value}W" : string.Empty);

        _auditLog.Write(new ControlAuditEntry(DateTimeOffset.UtcNow, "GPU tuning (NVAPI+NVML)", ControlAction.Requested, previous, target, "Applying RTX 4060 tuning."));

        var messages = new List<string>();
        var requiresElevation = false;
        var anyFailure = false;
        var anyNotSupported = false;

        var appliedCore = _currentState.CoreOffsetMHz;
        var appliedMem = _currentState.MemoryOffsetMHz;
        var appliedLock = _currentState.MaxClockLockMHz;
        var updatedPower = _currentState.PowerLimit;

        // 1. Independent Clock Offsets via NVAPI (skip if unchanged 0/0)
        var shouldWriteOffsets = coreOffsetMHz != 0 || memoryOffsetMHz != 0 ||
                                 _currentState.CoreOffsetMHz != 0 || _currentState.MemoryOffsetMHz != 0;
        if (shouldWriteOffsets)
        {
            var offsetResult = _clockOffsetProvider.ApplyClockOffsets(coreOffsetMHz, memoryOffsetMHz);
            if (offsetResult.Success)
            {
                appliedCore = coreOffsetMHz;
                appliedMem = memoryOffsetMHz;
                messages.Add(offsetResult.Message);
            }
            else
            {
                anyFailure = true;
                anyNotSupported |= offsetResult.NotSupported;
                requiresElevation |= offsetResult.RequiresElevation;
                messages.Add($"Offsets failed: {offsetResult.Message}");
            }
        }
        else
        {
            messages.Add("Offsets: 0/0");
        }

        // 2. Independent Max Clock Cap & Power Limit via NVML
        var initRc = _backend.EnsureInitialized(out var device);
        if (initRc != NvmlSuccess)
        {
            var nvmlFail = MapNvmlFailure(initRc, "NVML clock cap", previous, target);
            anyFailure = true;
            anyNotSupported |= nvmlFail.NotSupported;
            requiresElevation |= nvmlFail.RequiresElevation;
            messages.Add(nvmlFail.Message);
        }
        else
        {
            var lockRc = maxClockLockMHz == 0
                ? _backend.ResetGpuLockedClocks(device)
                : _backend.SetGpuLockedClocks(device, 0, (uint)maxClockLockMHz);
            if (lockRc == NvmlSuccess)
            {
                appliedLock = maxClockLockMHz;
                messages.Add(maxClockLockMHz == 0 ? "Cap: Unlocked" : $"Cap {maxClockLockMHz} MHz (NVML)");
            }
            else
            {
                var lockFail = MapNvmlFailure(lockRc, "GPU clock cap", previous, target);
                anyFailure = true;
                anyNotSupported |= lockFail.NotSupported;
                requiresElevation |= lockFail.RequiresElevation;
                messages.Add(lockFail.Message);
            }

            if (powerLimitWatts.HasValue && updatedPower.IsAdjustable)
            {
                var clamped = Math.Clamp(powerLimitWatts.Value, updatedPower.MinWatts, updatedPower.MaxWatts);
                var pwrRc = _backend.SetPowerManagementLimit(device, (uint)(clamped * 1000));
                if (pwrRc == NvmlSuccess)
                {
                    updatedPower = updatedPower with { CurrentWatts = clamped };
                    _powerLimitModified = clamped != updatedPower.DefaultWatts;
                    messages.Add($"TGP {clamped}W (NVML)");
                }
                else
                {
                    var pwrFail = MapNvmlFailure(pwrRc, "GPU power limit", previous, target);
                    anyFailure = true;
                    requiresElevation |= pwrFail.RequiresElevation;
                    messages.Add(pwrFail.Message);
                }
            }
        }

        _pendingHardwareReset = false;
        _currentState = new GpuTuningState(
            CoreOffsetMHz: appliedCore,
            MemoryOffsetMHz: appliedMem,
            MaxClockLockMHz: appliedLock,
            PowerLimit: updatedPower,
            HasSessionOverride: appliedCore != 0 || appliedMem != 0 || appliedLock != 0 || _powerLimitModified,
            RequiresElevation: requiresElevation);

        _statusMessage = (anyFailure ? "Partial/Failed: " : "Applied: ") + string.Join(" · ", messages);
        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            "GPU tuning (NVAPI+NVML)",
            anyFailure ? ControlAction.Failed : ControlAction.Applied,
            previous,
            target,
            _statusMessage));

        return new GpuTuningResult(!anyFailure, requiresElevation, anyNotSupported, _statusMessage);
    }

    private GpuTuningResult ResetToStockCore(bool requireUnlock, string reason)
    {
        if (requireUnlock && !_isUnlocked())
            throw new InvalidOperationException("Unlock GPU Tuning before resetting GPU clocks.");

        if (!_isNvidiaAvailable())
        {
            if (_currentState.HasSessionOverride || _pendingHardwareReset)
            {
                _pendingHardwareReset = true;
                _currentState = _currentState with { HasSessionOverride = true };
                _statusMessage = "dGPU asleep/gated — clock unlock queued for next wake.";
                return new GpuTuningResult(false, false, true, _statusMessage);
            }

            _currentState = _currentState with { CoreOffsetMHz = 0, MemoryOffsetMHz = 0, MaxClockLockMHz = 0, HasSessionOverride = false };
            _statusMessage = "dGPU Gated — UI reset to Stock Default (0 / 0 MHz, Unlocked).";
            return new GpuTuningResult(false, false, true, _statusMessage);
        }

        var previous = _currentState.Summary;
        const string target = "Stock Default (0 / 0 MHz, Unlocked)";
        _auditLog.Write(new ControlAuditEntry(DateTimeOffset.UtcNow, "GPU tuning reset (NVAPI+NVML)", ControlAction.Requested, previous, target, reason));

        var messages = new List<string>();
        var requiresElevation = false;
        var anyFailure = false;

        // 1. Reset NVAPI offsets to 0/0 (ignore VBIOS-locked / NotSupported cleanly)
        var offsetResult = _clockOffsetProvider.ApplyClockOffsets(0, 0);
        if (offsetResult.Success)
            messages.Add("Offsets: 0/0 (NVAPI)");
        else if (offsetResult.NotSupported)
            messages.Add("Offsets: VBIOS Locked (Read-Only)");
        else
        {
            anyFailure = true;
            requiresElevation |= offsetResult.RequiresElevation;
            messages.Add($"NVAPI reset: {offsetResult.Message}");
        }

        // 2. Reset NVML locked clocks (and power limit if changed)
        var initRc = _backend.EnsureInitialized(out var device);
        var updatedPower = _currentState.PowerLimit;
        if (initRc != NvmlSuccess)
        {
            var nvmlFail = MapNvmlFailure(initRc, "NVML reset", previous, target);
            anyFailure = true;
            requiresElevation |= nvmlFail.RequiresElevation;
            messages.Add(nvmlFail.Message);
        }
        else
        {
            var lockRc = _backend.ResetGpuLockedClocks(device);
            if (lockRc == NvmlSuccess)
                messages.Add("Cap: Unlocked (NVML)");
            else
            {
                var lockFail = MapNvmlFailure(lockRc, "Unlock GPU clocks", previous, target);
                anyFailure = true;
                requiresElevation |= lockFail.RequiresElevation;
                messages.Add(lockFail.Message);
            }

            if (_powerLimitModified && updatedPower.IsAdjustable && updatedPower.DefaultWatts > 0)
            {
                var pwrRc = _backend.SetPowerManagementLimit(device, (uint)(updatedPower.DefaultWatts * 1000));
                if (pwrRc == NvmlSuccess)
                {
                    updatedPower = updatedPower with { CurrentWatts = updatedPower.DefaultWatts };
                    _powerLimitModified = false;
                }
            }
        }

        if (!anyFailure)
            _pendingHardwareReset = false;

        _currentState = _currentState with
        {
            CoreOffsetMHz = 0,
            MemoryOffsetMHz = 0,
            MaxClockLockMHz = 0,
            PowerLimit = updatedPower,
            HasSessionOverride = anyFailure && (_currentState.HasSessionOverride || _pendingHardwareReset),
            RequiresElevation = requiresElevation
        };

        _statusMessage = (anyFailure ? "Reset partial: " : "Restored Stock Default: ") + string.Join(" · ", messages);
        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            "GPU tuning reset (NVAPI+NVML)",
            anyFailure ? ControlAction.Failed : ControlAction.Applied,
            previous,
            target,
            _statusMessage));

        return new GpuTuningResult(!anyFailure, requiresElevation, false, _statusMessage);
    }

    private GpuTuningResult MapNvmlFailure(int returnCode, string operation, string previous = "", string target = "")
    {
        var requiresElevation = returnCode == NvmlErrorNoPermission;
        var notSupported = returnCode == NvmlErrorNotSupported;
        var message = requiresElevation
            ? $"{operation} requires Administrator privileges (NVML_ERROR_NO_PERMISSION). Use Relaunch as Admin."
            : notSupported
                ? $"{operation} is not supported by this GPU/VBIOS (NVML_ERROR_NOT_SUPPORTED)."
                : $"{operation} failed (NVML error {returnCode}).";

        _currentState = _currentState with { RequiresElevation = requiresElevation };
        _statusMessage = message;
        _auditLog.Write(new ControlAuditEntry(DateTimeOffset.UtcNow, "NVML GPU tuning", ControlAction.Failed, previous, target, message));
        return new GpuTuningResult(false, requiresElevation, notSupported, message);
    }

    private GpuTuningResult FailAndAudit(string op, string message, bool requiresElevation, bool notSupported)
    {
        _statusMessage = message;
        _auditLog.Write(new ControlAuditEntry(DateTimeOffset.UtcNow, op, ControlAction.Failed, _currentState.Summary, string.Empty, message));
        return new GpuTuningResult(false, requiresElevation, notSupported, message);
    }

    private Task<GpuTuningResult> RunSerialized(Func<GpuTuningResult> operation, CancellationToken cancellationToken)
    {
        lock (_queueGate)
        {
            if (_queuedOperations >= MaxQueuedOperations)
                return Task.FromResult(new GpuTuningResult(false, false, false, "GPU tuning queue busy; try again shortly."));

            _queuedOperations++;
            var next = _operationTail.ContinueWith(_ =>
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    GpuTuningResult result;
                    lock (_gate)
                        result = operation();
                    StateChanged?.Invoke(this, EventArgs.Empty);
                    return result;
                }
                finally
                {
                    lock (_queueGate)
                        _queuedOperations--;
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            _operationTail = next.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return next;
        }
    }

    public void Dispose()
    {
        _clockOffsetProvider.Dispose();
        _backend.Dispose();
    }

    private sealed class NativeNvmlBackend : INvmlBackend
    {
        private readonly Func<string?> _nvmlPathResolver;
        private nint _libraryHandle;
        private bool _initialized;
        private nint _deviceHandle;

        private NvmlInitDelegate? _init;
        private NvmlShutdownDelegate? _shutdown;
        private NvmlDeviceGetHandleByIndexDelegate? _getHandleByIndex;
        private NvmlDeviceSetOffsetDelegate? _setGpcOffset;
        private NvmlDeviceSetOffsetDelegate? _setMemOffset;
        private NvmlDeviceSetLockedClocksDelegate? _setLockedClocks;
        private NvmlDeviceHandleOnlyDelegate? _resetLockedClocks;
        private NvmlGetPowerConstraintsDelegate? _getPowerConstraints;
        private NvmlGetPowerLimitDelegate? _getPowerLimit;
        private NvmlSetPowerLimitDelegate? _setPowerLimit;

        public NativeNvmlBackend(Func<string?>? nvmlPathResolver = null)
        {
            _nvmlPathResolver = nvmlPathResolver ?? NvmlTelemetryService.FindTrustedNvmlPath;
        }

        public int EnsureInitialized(out nint deviceHandle)
        {
            if (_initialized && _deviceHandle != nint.Zero)
            {
                deviceHandle = _deviceHandle;
                return NvmlSuccess;
            }

            deviceHandle = nint.Zero;
            try
            {
                if (_libraryHandle == nint.Zero)
                {
                    var nvmlPath = _nvmlPathResolver();
                    if (string.IsNullOrWhiteSpace(nvmlPath) || !System.IO.Path.IsPathFullyQualified(nvmlPath) || !System.IO.File.Exists(nvmlPath))
                        return NvmlErrorNotSupported;

                    if (!System.Runtime.InteropServices.NativeLibrary.TryLoad(nvmlPath, out _libraryHandle))
                        return NvmlErrorNotSupported;

                    _init = TryBind<NvmlInitDelegate>("nvmlInit_v2");
                    _shutdown = TryBind<NvmlShutdownDelegate>("nvmlShutdown");
                    _getHandleByIndex = TryBind<NvmlDeviceGetHandleByIndexDelegate>("nvmlDeviceGetHandleByIndex_v2");
                    _setGpcOffset = TryBind<NvmlDeviceSetOffsetDelegate>("nvmlDeviceSetGpcClkVfOffset");
                    _setMemOffset = TryBind<NvmlDeviceSetOffsetDelegate>("nvmlDeviceSetMemClkVfOffset");
                    _setLockedClocks = TryBind<NvmlDeviceSetLockedClocksDelegate>("nvmlDeviceSetGpuLockedClocks");
                    _resetLockedClocks = TryBind<NvmlDeviceHandleOnlyDelegate>("nvmlDeviceResetGpuLockedClocks");
                    _getPowerConstraints = TryBind<NvmlGetPowerConstraintsDelegate>("nvmlDeviceGetPowerManagementLimitConstraints");
                    _getPowerLimit = TryBind<NvmlGetPowerLimitDelegate>("nvmlDeviceGetPowerManagementLimit");
                    _setPowerLimit = TryBind<NvmlSetPowerLimitDelegate>("nvmlDeviceSetPowerManagementLimit");

                    if (_init is null || _shutdown is null || _getHandleByIndex is null)
                    {
                        System.Runtime.InteropServices.NativeLibrary.Free(_libraryHandle);
                        _libraryHandle = nint.Zero;
                        return NvmlErrorNotSupported;
                    }
                }

                var initRc = _init!();
                if (initRc != NvmlSuccess)
                    return initRc;

                var devRc = _getHandleByIndex!(0, out _deviceHandle);
                if (devRc != NvmlSuccess)
                {
                    try { _ = _shutdown?.Invoke(); } catch { }
                    _deviceHandle = nint.Zero;
                    return devRc;
                }

                _initialized = true;
                deviceHandle = _deviceHandle;
                return NvmlSuccess;
            }
            catch (DllNotFoundException)
            {
                return NvmlErrorNotSupported;
            }
            catch (EntryPointNotFoundException)
            {
                return NvmlErrorNotSupported;
            }
        }

        public int SetGpcClkVfOffset(nint device, int offsetMHz) => _setGpcOffset?.Invoke(device, offsetMHz) ?? NvmlErrorNotSupported;
        public int SetMemClkVfOffset(nint device, int offsetMHz) => _setMemOffset?.Invoke(device, offsetMHz) ?? NvmlErrorNotSupported;
        public int SetGpuLockedClocks(nint device, uint minClockMHz, uint maxClockMHz) => _setLockedClocks?.Invoke(device, minClockMHz, maxClockMHz) ?? NvmlErrorNotSupported;
        public int ResetGpuLockedClocks(nint device) => _resetLockedClocks?.Invoke(device) ?? NvmlErrorNotSupported;
        public int GetPowerManagementLimitConstraints(nint device, out uint minLimitMw, out uint maxLimitMw)
        {
            if (_getPowerConstraints is null) { minLimitMw = 0; maxLimitMw = 0; return NvmlErrorNotSupported; }
            return _getPowerConstraints(device, out minLimitMw, out maxLimitMw);
        }
        public int GetPowerManagementLimit(nint device, out uint limitMw)
        {
            if (_getPowerLimit is null) { limitMw = 0; return NvmlErrorNotSupported; }
            return _getPowerLimit(device, out limitMw);
        }
        public int SetPowerManagementLimit(nint device, uint limitMw) => _setPowerLimit?.Invoke(device, limitMw) ?? NvmlErrorNotSupported;

        private TDelegate? TryBind<TDelegate>(string exportName) where TDelegate : Delegate =>
            _libraryHandle != nint.Zero && System.Runtime.InteropServices.NativeLibrary.TryGetExport(_libraryHandle, exportName, out var ptr)
                ? Marshal.GetDelegateForFunctionPointer<TDelegate>(ptr)
                : null;

        public void Dispose()
        {
            if (_initialized)
            {
                _initialized = false;
                _deviceHandle = nint.Zero;
                try { _ = _shutdown?.Invoke(); }
                catch { }
            }

            if (_libraryHandle != nint.Zero)
            {
                System.Runtime.InteropServices.NativeLibrary.Free(_libraryHandle);
                _libraryHandle = nint.Zero;
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlInitDelegate();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlShutdownDelegate();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetHandleByIndexDelegate(uint index, out nint device);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceSetOffsetDelegate(nint device, int offset);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceSetLockedClocksDelegate(nint device, uint minGpuClockMHz, uint maxGpuClockMHz);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceHandleOnlyDelegate(nint device);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlGetPowerConstraintsDelegate(nint device, out uint minLimit, out uint maxLimit);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlGetPowerLimitDelegate(nint device, out uint limit);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlSetPowerLimitDelegate(nint device, uint limit);
    }
}
