using System.Runtime.InteropServices;
using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

public interface IWindowsCpuTuningBackend
{
    bool TryGetActiveScheme(out Guid schemeGuid);
    uint ReadAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, out uint value);
    uint ReadDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, out uint value)
    {
        value = 0;
        return 1;
    }
    uint WriteAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, uint value);
    uint WriteDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, uint value);
    uint SetActiveScheme(Guid schemeGuid);
}

public interface IWindowsCpuTuningService
{
    event EventHandler? StateChanged;
    CpuTuningState CurrentState { get; }
    bool HasSessionOverride => CurrentState.HasSessionOverride;
    CpuTuningState ReadCurrentState();
    Task<SystemControlOperationResult> ApplyAsync(
        CpuTurboBoostMode turboBoostMode,
        int epp,
        int maxProcessorStatePercent,
        CancellationToken cancellationToken = default);
    Task<SystemControlOperationResult> ResetToDefaultAsync(CancellationToken cancellationToken = default);
    Task<SystemControlOperationResult> AutoRevertOnShutdownAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new SystemControlOperationResult(true, "No Windows CPU tuning override active."));
}

/// <summary>
/// Pure Win32 powrprof.dll CPU tuning service (ThrottleStop / XTU style):
/// - Turbo Boost Mode (SUB_PROCESSOR / PERFBOOSTMODE)
/// - Energy Performance Preference / EPP (SUB_PROCESSOR / PERFEPP, 0–100)
/// - Max Processor State (SUB_PROCESSOR / PROCTHROTTLEMAX, 50–100%)
/// </summary>
public sealed class WindowsCpuTuningService : IWindowsCpuTuningService
{
    public static readonly Guid SubProcessorGuid = new("54533251-82be-4824-96c1-47b60b740d00");
    public static readonly Guid PerfBoostModeGuid = new("be337238-0d82-4146-a960-4f3749d470c7");
    public static readonly Guid PerfEppGuid = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863");
    public static readonly Guid ProcThrottleMaxGuid = new("bc5038f7-23e0-4960-96da-33abaf5935ec");

    public const int MinEpp = 0;
    public const int MaxEpp = 100;
    public const int DefaultEpp = 50;

    public const int MinMaxProcessorState = 50;
    public const int MaxMaxProcessorState = 100;
    public const int DefaultMaxProcessorState = 100;

    public const CpuTurboBoostMode DefaultTurboBoostMode = CpuTurboBoostMode.Aggressive;

    private readonly IWindowsCpuTuningBackend _backend;
    private readonly IControlAuditLog _auditLog;
    private readonly Func<bool> _isCpuPowerUnlocked;
    private readonly object _gate = new();
    private CpuTuningState _currentState = CpuTuningState.Default;
    private OriginalCpuSchemeValues? _originalValues;

    private sealed record OriginalCpuSchemeValues(
        Guid SchemeGuid,
        uint AcTurbo,
        uint DcTurbo,
        uint AcEpp,
        uint DcEpp,
        uint AcMaxState,
        uint DcMaxState);

    public WindowsCpuTuningService(
        IControlAuditLog auditLog,
        Func<bool> isCpuPowerUnlocked,
        IWindowsCpuTuningBackend? backend = null)
    {
        _auditLog = auditLog ?? throw new ArgumentNullException(nameof(auditLog));
        _isCpuPowerUnlocked = isCpuPowerUnlocked ?? throw new ArgumentNullException(nameof(isCpuPowerUnlocked));
        _backend = backend ?? new NativeWindowsCpuTuningBackend();
    }

    public event EventHandler? StateChanged;

    public CpuTuningState CurrentState
    {
        get
        {
            lock (_gate)
                return _currentState;
        }
    }

    public bool HasSessionOverride
    {
        get
        {
            lock (_gate)
                return _currentState.HasSessionOverride || _originalValues is not null;
        }
    }

    public static int ClampEpp(int epp) => Math.Clamp(epp, MinEpp, MaxEpp);
    public static int ClampMaxProcessorState(int percent) => Math.Clamp(percent, MinMaxProcessorState, MaxMaxProcessorState);

    public static bool ValidateEpp(int epp, out string? error)
    {
        if (epp is < MinEpp or > MaxEpp)
        {
            error = $"EPP must be between {MinEpp} (Max Performance) and {MaxEpp} (Max Efficiency).";
            return false;
        }

        error = null;
        return true;
    }

    public static bool ValidateMaxProcessorState(int percent, out string? error)
    {
        if (percent is < MinMaxProcessorState or > MaxMaxProcessorState)
        {
            error = $"Max Processor State must be between {MinMaxProcessorState}% and {MaxMaxProcessorState}%.";
            return false;
        }

        error = null;
        return true;
    }

    public static bool ValidateTurboBoostMode(CpuTurboBoostMode mode, out string? error)
    {
        if (mode is not (CpuTurboBoostMode.Disabled or CpuTurboBoostMode.EfficientEnabled or CpuTurboBoostMode.Aggressive))
        {
            error = $"Unsupported Turbo Boost mode: {mode}.";
            return false;
        }

        error = null;
        return true;
    }

    public CpuTuningState ReadCurrentState()
    {
        if (!_backend.TryGetActiveScheme(out var scheme))
        {
            var unavailable = CpuTuningState.Default with { IsSupported = false };
            lock (_gate)
                _currentState = unavailable;
            return unavailable;
        }

        var turbo = DefaultTurboBoostMode;
        if (_backend.ReadAcValueIndex(scheme, SubProcessorGuid, PerfBoostModeGuid, out var turboRaw) == 0 &&
            turboRaw is 0u or 2u or 3u)
        {
            turbo = (CpuTurboBoostMode)turboRaw;
        }

        var epp = DefaultEpp;
        if (_backend.ReadAcValueIndex(scheme, SubProcessorGuid, PerfEppGuid, out var eppRaw) == 0)
            epp = ClampEpp((int)eppRaw);

        var maxState = DefaultMaxProcessorState;
        if (_backend.ReadAcValueIndex(scheme, SubProcessorGuid, ProcThrottleMaxGuid, out var maxRaw) == 0)
            maxState = ClampMaxProcessorState((int)maxRaw);

        CpuTuningState state;
        lock (_gate)
        {
            state = new CpuTuningState(turbo, epp, maxState, IsSupported: true, _currentState.HasSessionOverride);
            _currentState = state;
        }

        return state;
    }

    public Task<SystemControlOperationResult> ApplyAsync(
        CpuTurboBoostMode turboBoostMode,
        int epp,
        int maxProcessorStatePercent,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => ApplyCore(turboBoostMode, epp, maxProcessorStatePercent, isReset: false), cancellationToken);

    public Task<SystemControlOperationResult> ResetToDefaultAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => ApplyCore(DefaultTurboBoostMode, DefaultEpp, DefaultMaxProcessorState, isReset: true), cancellationToken);

    public Task<SystemControlOperationResult> AutoRevertOnShutdownAsync(CancellationToken cancellationToken = default) =>
        Task.Run(AutoRevertOnShutdownCore, cancellationToken);

    private SystemControlOperationResult AutoRevertOnShutdownCore()
    {
        OriginalCpuSchemeValues? original;
        lock (_gate)
            original = _originalValues;

        if (original is null)
            return new SystemControlOperationResult(true, "No Windows CPU tuning override active.");

        var rc = FirstError(
            _backend.WriteAcValueIndex(original.SchemeGuid, SubProcessorGuid, PerfBoostModeGuid, original.AcTurbo),
            _backend.WriteDcValueIndex(original.SchemeGuid, SubProcessorGuid, PerfBoostModeGuid, original.DcTurbo),
            _backend.WriteAcValueIndex(original.SchemeGuid, SubProcessorGuid, PerfEppGuid, original.AcEpp),
            _backend.WriteDcValueIndex(original.SchemeGuid, SubProcessorGuid, PerfEppGuid, original.DcEpp),
            _backend.WriteAcValueIndex(original.SchemeGuid, SubProcessorGuid, ProcThrottleMaxGuid, original.AcMaxState),
            _backend.WriteDcValueIndex(original.SchemeGuid, SubProcessorGuid, ProcThrottleMaxGuid, original.DcMaxState),
            _backend.SetActiveScheme(original.SchemeGuid));

        if (rc != 0)
        {
            var errMsg = $"Failed to revert Windows CPU tuning on shutdown (Win32 error {rc}).";
            _auditLog.Write(new ControlAuditEntry(DateTimeOffset.UtcNow, "CPU tuning auto-revert (powrprof)", ControlAction.Failed, CurrentState.Summary, "Original scheme values", errMsg));
            return new SystemControlOperationResult(false, errMsg);
        }

        lock (_gate)
        {
            _originalValues = null;
            _currentState = new CpuTuningState(
                original.AcTurbo is 0u or 2u or 3u ? (CpuTurboBoostMode)original.AcTurbo : DefaultTurboBoostMode,
                ClampEpp((int)original.AcEpp),
                ClampMaxProcessorState((int)original.AcMaxState),
                IsSupported: true,
                HasSessionOverride: false);
        }

        const string msg = "Reverted Windows CPU tuning (Turbo/EPP/Max CPU) to original values on exit.";
        _auditLog.Write(new ControlAuditEntry(DateTimeOffset.UtcNow, "CPU tuning auto-revert (powrprof)", ControlAction.AutoReverted, "Session override", "Original scheme values", msg));
        StateChanged?.Invoke(this, EventArgs.Empty);
        return new SystemControlOperationResult(true, msg);
    }

    private SystemControlOperationResult ApplyCore(
        CpuTurboBoostMode turboBoostMode,
        int epp,
        int maxProcessorStatePercent,
        bool isReset)
    {
        if (!_isCpuPowerUnlocked())
            throw new InvalidOperationException("Unlock CPU Power before modifying CPU Turbo, EPP, or Max Processor State.");

        if (!ValidateTurboBoostMode(turboBoostMode, out var turboError))
            throw new ArgumentOutOfRangeException(nameof(turboBoostMode), turboError);
        if (!ValidateEpp(epp, out var eppError))
            throw new ArgumentOutOfRangeException(nameof(epp), eppError);
        if (!ValidateMaxProcessorState(maxProcessorStatePercent, out var maxError))
            throw new ArgumentOutOfRangeException(nameof(maxProcessorStatePercent), maxError);

        if (!_backend.TryGetActiveScheme(out var scheme))
        {
            const string msg = "Could not query active Windows power scheme.";
            _auditLog.Write(new ControlAuditEntry(DateTimeOffset.UtcNow, "CPU tuning (powrprof)", ControlAction.Failed, CurrentState.Summary, string.Empty, msg));
            return new SystemControlOperationResult(false, msg);
        }

        var previous = CurrentState.Summary;
        var target = $"Turbo {CpuTuningState.FormatTurboMode(turboBoostMode)} · EPP {epp} · Max {maxProcessorStatePercent}%";
        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            isReset ? "CPU tuning reset (powrprof)" : "CPU tuning (powrprof)",
            ControlAction.Requested,
            previous,
            target,
            isReset ? "Resetting Windows processor power settings to default." : "Applying Windows processor power settings."));

        if (!isReset)
        {
            lock (_gate)
            {
                if (_originalValues is null)
                {
                    var acTurbo = _backend.ReadAcValueIndex(scheme, SubProcessorGuid, PerfBoostModeGuid, out var rAcTurbo) == 0 ? rAcTurbo : (uint)DefaultTurboBoostMode;
                    var dcTurbo = _backend.ReadDcValueIndex(scheme, SubProcessorGuid, PerfBoostModeGuid, out var rDcTurbo) == 0 ? rDcTurbo : acTurbo;
                    var acEpp = _backend.ReadAcValueIndex(scheme, SubProcessorGuid, PerfEppGuid, out var rAcEpp) == 0 ? rAcEpp : (uint)DefaultEpp;
                    var dcEpp = _backend.ReadDcValueIndex(scheme, SubProcessorGuid, PerfEppGuid, out var rDcEpp) == 0 ? rDcEpp : acEpp;
                    var acMax = _backend.ReadAcValueIndex(scheme, SubProcessorGuid, ProcThrottleMaxGuid, out var rAcMax) == 0 ? rAcMax : (uint)DefaultMaxProcessorState;
                    var dcMax = _backend.ReadDcValueIndex(scheme, SubProcessorGuid, ProcThrottleMaxGuid, out var rDcMax) == 0 ? rDcMax : acMax;
                    _originalValues = new OriginalCpuSchemeValues(scheme, acTurbo, dcTurbo, acEpp, dcEpp, acMax, dcMax);
                }
            }
        }

        var rc = FirstError(
            _backend.WriteAcValueIndex(scheme, SubProcessorGuid, PerfBoostModeGuid, (uint)turboBoostMode),
            _backend.WriteDcValueIndex(scheme, SubProcessorGuid, PerfBoostModeGuid, (uint)turboBoostMode),
            _backend.WriteAcValueIndex(scheme, SubProcessorGuid, PerfEppGuid, (uint)epp),
            _backend.WriteDcValueIndex(scheme, SubProcessorGuid, PerfEppGuid, (uint)epp),
            _backend.WriteAcValueIndex(scheme, SubProcessorGuid, ProcThrottleMaxGuid, (uint)maxProcessorStatePercent),
            _backend.WriteDcValueIndex(scheme, SubProcessorGuid, ProcThrottleMaxGuid, (uint)maxProcessorStatePercent),
            _backend.SetActiveScheme(scheme));

        if (rc != 0)
        {
            var errMsg = $"powrprof.dll failed (Win32 error {rc}) while applying {target}.";
            _auditLog.Write(new ControlAuditEntry(DateTimeOffset.UtcNow, "CPU tuning (powrprof)", ControlAction.Failed, previous, target, errMsg));
            return new SystemControlOperationResult(false, errMsg);
        }

        lock (_gate)
        {
            if (isReset)
                _originalValues = null;

            _currentState = new CpuTuningState(
                turboBoostMode,
                epp,
                maxProcessorStatePercent,
                IsSupported: true,
                HasSessionOverride: !isReset &&
                    (turboBoostMode != DefaultTurboBoostMode || epp != DefaultEpp || maxProcessorStatePercent != DefaultMaxProcessorState));
        }

        var message = isReset
            ? $"Restored CPU Tuning Default: {target}."
            : $"Applied CPU Tuning: {target}.";
        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            isReset ? "CPU tuning reset (powrprof)" : "CPU tuning (powrprof)",
            isReset ? ControlAction.Reverted : ControlAction.Applied,
            previous,
            target,
            message));

        StateChanged?.Invoke(this, EventArgs.Empty);
        return new SystemControlOperationResult(true, message);
    }

    private static uint FirstError(params uint[] codes) => codes.FirstOrDefault(c => c != 0);

    private sealed class NativeWindowsCpuTuningBackend : IWindowsCpuTuningBackend
    {
        public bool TryGetActiveScheme(out Guid schemeGuid)
        {
            schemeGuid = Guid.Empty;
            try
            {
                var status = PowerGetActiveScheme(IntPtr.Zero, out var ptr);
                if (status != 0 || ptr == IntPtr.Zero)
                {
                    if (ptr != IntPtr.Zero)
                        LocalFree(ptr);
                    return false;
                }

                try
                {
                    schemeGuid = Marshal.PtrToStructure<Guid>(ptr);
                    return true;
                }
                finally
                {
                    LocalFree(ptr);
                }
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
        }

        public uint ReadAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, out uint value) =>
            PowerReadACValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroupGuid, ref settingGuid, out value);

        public uint ReadDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, out uint value) =>
            PowerReadDCValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroupGuid, ref settingGuid, out value);

        public uint WriteAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, uint value) =>
            PowerWriteACValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroupGuid, ref settingGuid, value);

        public uint WriteDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, uint value) =>
            PowerWriteDCValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroupGuid, ref settingGuid, value);

        public uint SetActiveScheme(Guid schemeGuid) =>
            PowerSetActiveScheme(IntPtr.Zero, ref schemeGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerReadACValueIndex(
            IntPtr rootPowerKey,
            ref Guid schemeGuid,
            ref Guid subGroupOfPowerSettingsGuid,
            ref Guid powerSettingGuid,
            out uint acValueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerReadDCValueIndex(
            IntPtr rootPowerKey,
            ref Guid schemeGuid,
            ref Guid subGroupOfPowerSettingsGuid,
            ref Guid powerSettingGuid,
            out uint dcValueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerWriteACValueIndex(
            IntPtr rootPowerKey,
            ref Guid schemeGuid,
            ref Guid subGroupOfPowerSettingsGuid,
            ref Guid powerSettingGuid,
            uint acValueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerWriteDCValueIndex(
            IntPtr rootPowerKey,
            ref Guid schemeGuid,
            ref Guid subGroupOfPowerSettingsGuid,
            ref Guid powerSettingGuid,
            uint dcValueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);
    }
}
