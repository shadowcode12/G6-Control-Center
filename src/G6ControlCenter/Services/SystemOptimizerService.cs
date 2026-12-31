using System.Diagnostics;
using System.Runtime.InteropServices;
using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

public sealed record OptimizerRefreshSnapshot(RamSummary RamSummary, IReadOnlyDictionary<string, double> RunningAppMemoryMB);

public interface ISystemOptimizerService
{
    event EventHandler? StateChanged;
    bool IsGamingBoostActive { get; }
    int BoostedProcessCount { get; }
    string StatusMessage { get; }
    string DiagnosticSummary { get; }
    RamSummary GetRamSummary(bool includeProcessCount = true);
    IReadOnlyDictionary<string, double> GetRunningAppMemoryMB() => new Dictionary<string, double>();
    OptimizerRefreshSnapshot GetRefreshSnapshot(bool includeProcessCount = true) =>
        new(GetRamSummary(includeProcessCount), includeProcessCount ? GetRunningAppMemoryMB() : new Dictionary<string, double>());
    Task<RamCleanResult> CleanRamAsync(CancellationToken cancellationToken = default);
    Task<GamingBoostResult> ActivateGamingBoostAsync(IEnumerable<string> selectedAppProcessNames, CancellationToken cancellationToken = default);
    Task<GamingBoostResult> RestoreNormalModeAsync(CancellationToken cancellationToken = default);
    Task<GamingBoostResult> AutoRevertOnShutdownAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Pure Win32 System &amp; Gaming Optimizer (psapi.dll / kernel32.dll, zero vendor DLLs).
/// Strictly protects critical Windows, session, and driver processes.
/// </summary>
public sealed class SystemOptimizerService : ISystemOptimizerService
{
    public static readonly string[] DefaultBoostableApps =
    [
        "chrome",
        "msedge",
        "firefox",
        "brave",
        "onedrive",
        "teams",
        "ms-teams",
        "discord",
        "spotify",
        "epicgameslauncher",
        "adobeipcbroker",
        "googledrivefs"
    ];

    private static readonly HashSet<string> ProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "csrss",
        "lsass",
        "wininit",
        "dwm",
        "explorer",
        "svchost",
        "services",
        "smss",
        "system",
        "idle",
        "g6controlcenter",
        "winlogon",
        "fontdrvhost",
        "registry",
        "memory compression",
        "audiodg",
        "sihost",
        "taskhostw",
        "runtimebroker",
        "ctfmon",
        "conhost",
        "dllhost",
        "wudfhost",
        "spoolsv",
        "wlanext",
        "searchhost",
        "startmenuexperiencehost",
        "shellexperiencehost",
        "securityhealthservice",
        "msmpeng",
        "nvdisplay.container",
        "nvcontainer",
        "nvcplui",
        "igfxem",
        "igfxhk",
        "igfxtray",
        "igfxext",
        "rtkaudio",
        "rtkauduservice64",
        "rtkngui64",
        "realtek",
        "rthdvcpl",
        "intelcphdcpsvc",
        "intelcphecisvc",
        "ipf_uf",
        "ipfsvc"
    };

    private static readonly Guid HighPerformanceGuid = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private static readonly Guid UltimatePerformanceGuid = new("e9a42b02-d5df-448d-aa00-03f14749eb61");

    private readonly IControlAuditLog _auditLog;
    private readonly Func<bool> _isUnlocked;
    private readonly IPowerPlanControlBackend? _powerPlanBackend;
    private readonly Func<int>? _getForegroundPid;
    private readonly Func<string, bool>? _isGameProcess;
    private readonly Func<int?>? _getTrackedGamingPid;
    private readonly object _gate = new();
    private readonly Dictionary<int, (string Name, ProcessPriorityClass OriginalPriority)> _savedPriorities = [];
    private Guid? _previousPowerPlanId;
    private bool _isGamingBoostActive;
    private string _statusMessage = "Optimizer ready (locked by default).";
    private double _lastFreedMB;

    public SystemOptimizerService(
        IControlAuditLog auditLog,
        Func<bool> isUnlocked,
        IPowerPlanControlBackend? powerPlanBackend = null,
        Func<int>? getForegroundPid = null,
        Func<string, bool>? isGameProcess = null,
        Func<int?>? getTrackedGamingPid = null)
    {
        _auditLog = auditLog ?? throw new ArgumentNullException(nameof(auditLog));
        _isUnlocked = isUnlocked ?? throw new ArgumentNullException(nameof(isUnlocked));
        _powerPlanBackend = powerPlanBackend;
        _getForegroundPid = getForegroundPid;
        _isGameProcess = isGameProcess;
        _getTrackedGamingPid = getTrackedGamingPid;
    }

    public static bool ShouldLowerPriority(ProcessPriorityClass current) =>
        current is not (ProcessPriorityClass.Idle or ProcessPriorityClass.BelowNormal);

    public event EventHandler? StateChanged;

    public bool IsGamingBoostActive { get { lock (_gate) return _isGamingBoostActive; } }
    public int BoostedProcessCount { get { lock (_gate) return _savedPriorities.Count; } }
    public string StatusMessage { get { lock (_gate) return _statusMessage; } }
    public string DiagnosticSummary
    {
        get
        {
            lock (_gate)
            {
                var boost = _isGamingBoostActive ? $"Gaming Boost ON ({_savedPriorities.Count} apps lowered)" : "Normal";
                var cleaned = _lastFreedMB > 0 ? $" · Last RAM clean: Freed {_lastFreedMB:0} MB" : string.Empty;
                return $"{boost}{cleaned}";
            }
        }
    }

    public static string NormalizeProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return string.Empty;

        var trimmed = processName.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];
        return trimmed;
    }

    /// <summary>
    /// Returns true if the given process name is strictly protected and must NEVER be trimmed or deprioritized.
    /// </summary>
    public static bool IsProtectedProcess(string? processName)
    {
        var normalized = NormalizeProcessName(processName);
        if (string.IsNullOrEmpty(normalized))
            return true;

        if (ProtectedProcessNames.Contains(normalized))
            return true;

        // Guard common audio/network/GPU driver process prefixes
        return normalized.StartsWith("nvdisplay", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("nvcontainer", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("igfx", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("rtkaud", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("realtek", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("intelgraphics", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("amddvr", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("radeon", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("defender", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("windowsdefender", StringComparison.OrdinalIgnoreCase);
    }

    public static RamSummary ComputeRamSummary(ulong totalBytes, ulong availableBytes, ulong systemCacheBytes, int backgroundAppCount)
    {
        const double bytesPerMB = 1024.0 * 1024.0;
        var totalMB = totalBytes / bytesPerMB;
        var availableMB = Math.Min(totalMB, availableBytes / bytesPerMB);
        var inUseMB = Math.Max(0, totalMB - availableMB);
        var cacheMB = Math.Min(totalMB, systemCacheBytes / bytesPerMB);

        var usedPct = totalMB > 0 ? Math.Round(inUseMB * 100.0 / totalMB) : 0;
        var availPct = totalMB > 0 ? Math.Round(availableMB * 100.0 / totalMB) : 0;
        var cachePct = totalMB > 0 ? Math.Round(cacheMB * 100.0 / totalMB) : 0;

        return new RamSummary(totalMB, inUseMB, availableMB, cacheMB, usedPct, availPct, cachePct, backgroundAppCount);
    }

    public OptimizerRefreshSnapshot GetRefreshSnapshot(bool includeProcessCount = true)
    {
        ReadMemoryCounters(out var totalBytes, out var availableBytes, out var cacheBytes);
        var bgCount = 0;
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        if (includeProcessCount)
        {
            try
            {
                var currentPid = Environment.ProcessId;
                foreach (var proc in Process.GetProcesses())
                {
                    using (proc)
                    {
                        if (proc.Id <= 4 || proc.Id == currentPid)
                            continue;
                        try
                        {
                            var key = NormalizeProcessName(proc.ProcessName);
                            if (string.IsNullOrEmpty(key) || IsProtectedProcess(key))
                                continue;
                            bgCount++;
                            var mb = proc.WorkingSet64 / (1024.0 * 1024.0);
                            map[key] = map.TryGetValue(key, out var existing) ? existing + mb : mb;
                        }
                        catch
                        {
                            // Process exited or access denied
                        }
                    }
                }
            }
            catch
            {
                // Ignore transient enumeration errors
            }
        }

        return new OptimizerRefreshSnapshot(
            ComputeRamSummary(totalBytes, availableBytes, cacheBytes, bgCount),
            map);
    }

    private static void ReadMemoryCounters(out ulong totalBytes, out ulong availableBytes, out ulong cacheBytes)
    {
        totalBytes = 0;
        availableBytes = 0;
        cacheBytes = 0;

        var perfInfo = new PERFORMANCE_INFORMATION { cb = (uint)Marshal.SizeOf<PERFORMANCE_INFORMATION>() };
        if (GetPerformanceInfo(out perfInfo, perfInfo.cb) && perfInfo.PhysicalTotal != 0 && perfInfo.PageSize != 0)
        {
            var pageSize = (ulong)perfInfo.PageSize;
            totalBytes = (ulong)perfInfo.PhysicalTotal * pageSize;
            availableBytes = (ulong)perfInfo.PhysicalAvailable * pageSize;
            cacheBytes = (ulong)perfInfo.SystemCache * pageSize;
        }
        else
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref status))
            {
                totalBytes = status.ullTotalPhys;
                availableBytes = status.ullAvailPhys;
            }
        }
    }

    public RamSummary GetRamSummary(bool includeProcessCount = true) =>
        GetRefreshSnapshot(includeProcessCount).RamSummary;

    public static void TrimOwnWorkingSetQuietly()
    {
        try
        {
            using var current = Process.GetCurrentProcess();
            _ = SetProcessWorkingSetSize(current.Handle, (nint)(-1), (nint)(-1));
        }
        catch
        {
            // Gentle working-set trim is strictly best-effort.
        }
    }

    public Task<RamCleanResult> CleanRamAsync(CancellationToken cancellationToken = default) =>
        Task.Run(CleanRamCore, cancellationToken);

    private RamCleanResult CleanRamCore()
    {
        if (!_isUnlocked())
            throw new InvalidOperationException("Unlock Optimizer before running RAM Cleaner.");

        var before = ReadAvailableMemoryMB();
        var trimmed = 0;
        var skipped = 0;
        var currentPid = Environment.ProcessId;
        var foregroundPid = _getForegroundPid?.Invoke() ?? 0;
        var trackedGamePid = _getTrackedGamingPid?.Invoke() ?? 0;

        foreach (var proc in Process.GetProcesses())
        {
            using (proc)
            {
                try
                {
                    if (proc.Id <= 4 ||
                        proc.Id == currentPid ||
                        (foregroundPid > 0 && proc.Id == foregroundPid) ||
                        (trackedGamePid > 0 && proc.Id == trackedGamePid) ||
                        IsProtectedProcess(proc.ProcessName) ||
                        _isGameProcess?.Invoke(proc.ProcessName) == true)
                    {
                        skipped++;
                        continue;
                    }

                    var handle = OpenProcess(ProcessSetQuota | ProcessQueryLimitedInformation, false, proc.Id);
                    if (handle == nint.Zero)
                        continue;

                    try
                    {
                        if (EmptyWorkingSet(handle) || SetProcessWorkingSetSize(handle, (nint)(-1), (nint)(-1)))
                            trimmed++;
                    }
                    finally
                    {
                        CloseHandle(handle);
                    }
                }
                catch
                {
                    // Process exited or access denied — safe to ignore
                }
            }
        }

        var after = ReadAvailableMemoryMB();
        var freedMB = Math.Max(0, after - before);
        var message = $"Freed {freedMB:0} MB across {trimmed} processes ({skipped} protected skipped).";

        lock (_gate)
        {
            _lastFreedMB = freedMB;
            _statusMessage = message;
        }

        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            "System Optimizer · RAM Clean",
            ControlAction.Applied,
            $"Avail {before:0} MB",
            $"Avail {after:0} MB",
            message));

        StateChanged?.Invoke(this, EventArgs.Empty);
        return new RamCleanResult(true, trimmed, skipped, freedMB, message);
    }

    public Task<GamingBoostResult> ActivateGamingBoostAsync(
        IEnumerable<string> selectedAppProcessNames,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => ActivateGamingBoostCore(selectedAppProcessNames), cancellationToken);

    private GamingBoostResult ActivateGamingBoostCore(IEnumerable<string> selectedAppProcessNames)
    {
        if (!_isUnlocked())
            throw new InvalidOperationException("Unlock Optimizer before activating Gaming Boost.");

        var targets = new HashSet<string>(
            (selectedAppProcessNames ?? [])
                .Select(NormalizeProcessName)
                .Where(n => !string.IsNullOrEmpty(n) && !IsProtectedProcess(n)),
            StringComparer.OrdinalIgnoreCase);

        var adjusted = 0;
        var currentPid = Environment.ProcessId;

        lock (_gate)
        {
            foreach (var proc in Process.GetProcesses())
            {
                using (proc)
                {
                    try
                    {
                        if (proc.Id <= 4 || proc.Id == currentPid || IsProtectedProcess(proc.ProcessName))
                            continue;

                        if (!targets.Contains(NormalizeProcessName(proc.ProcessName)))
                            continue;

                        var currentPriority = proc.PriorityClass;
                        if (!ShouldLowerPriority(currentPriority))
                            continue;

                        if (!_savedPriorities.ContainsKey(proc.Id))
                            _savedPriorities[proc.Id] = (proc.ProcessName, currentPriority);

                        proc.PriorityClass = ProcessPriorityClass.BelowNormal;
                        adjusted++;
                    }
                    catch
                    {
                        // Access denied or exited
                    }
                }
            }

            _isGamingBoostActive = true;
        }

        string? switchedPlanName = null;
        if (_powerPlanBackend is not null)
        {
            try
            {
                var plans = _powerPlanBackend.EnumeratePowerPlans();
                var targetPlan = plans.FirstOrDefault(p => p.Id == UltimatePerformanceGuid)
                                 ?? plans.FirstOrDefault(p => p.Id == HighPerformanceGuid)
                                 ?? plans.FirstOrDefault(p => p.Name.Contains("Ultimate", StringComparison.OrdinalIgnoreCase))
                                 ?? plans.FirstOrDefault(p => p.Name.Contains("High", StringComparison.OrdinalIgnoreCase));
                if (targetPlan is not null)
                {
                    var currentPlan = _powerPlanBackend.GetActivePowerPlan();
                    if (currentPlan != targetPlan.Id)
                    {
                        lock (_gate)
                            _previousPowerPlanId ??= currentPlan;
                        _powerPlanBackend.SetActivePowerPlan(targetPlan.Id);
                        switchedPlanName = targetPlan.Name;
                    }
                }
            }
            catch
            {
                // Plan switch is best-effort
            }
        }

        var planNote = switchedPlanName is not null ? $" · Power Plan: {switchedPlanName}" : string.Empty;
        var message = $"Gaming Boost active: lowered priority on {adjusted} app(s){planNote}.";
        lock (_gate)
            _statusMessage = message;

        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            "System Optimizer · Gaming Boost",
            ControlAction.Applied,
            "Normal",
            $"Boost ({adjusted} apps)",
            message));

        StateChanged?.Invoke(this, EventArgs.Empty);
        return new GamingBoostResult(true, true, adjusted, 0, switchedPlanName, message);
    }

    public Task<GamingBoostResult> RestoreNormalModeAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => RestoreNormalModeCore(requireUnlock: true), cancellationToken);

    public Task<GamingBoostResult> AutoRevertOnShutdownAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => RestoreNormalModeCore(requireUnlock: false), cancellationToken);

    private GamingBoostResult RestoreNormalModeCore(bool requireUnlock)
    {
        if (requireUnlock && !_isUnlocked())
            throw new InvalidOperationException("Unlock Optimizer before restoring Normal Mode.");

        List<KeyValuePair<int, (string Name, ProcessPriorityClass OriginalPriority)>> saved;
        Guid? previousPlan;
        lock (_gate)
        {
            if (!_isGamingBoostActive && _savedPriorities.Count == 0 && !_previousPowerPlanId.HasValue)
                return new GamingBoostResult(true, false, 0, 0, null, "Normal Mode is already active.");

            saved = _savedPriorities.ToList();
            previousPlan = _previousPowerPlanId;
            _savedPriorities.Clear();
            _previousPowerPlanId = null;
            _isGamingBoostActive = false;
        }

        var restored = 0;
        foreach (var entry in saved)
        {
            try
            {
                using var proc = Process.GetProcessById(entry.Key);
                if (!IsProtectedProcess(proc.ProcessName))
                {
                    proc.PriorityClass = entry.Value.OriginalPriority;
                    restored++;
                }
            }
            catch
            {
                // Process already exited or access denied
            }
        }

        string? restoredPlanName = null;
        if (previousPlan.HasValue && _powerPlanBackend is not null)
        {
            try
            {
                _powerPlanBackend.SetActivePowerPlan(previousPlan.Value);
                restoredPlanName = _powerPlanBackend.EnumeratePowerPlans()
                    .FirstOrDefault(p => p.Id == previousPlan.Value)?.Name ?? previousPlan.Value.ToString("D");
            }
            catch
            {
                // Best-effort restore
            }
        }

        var planNote = restoredPlanName is not null ? $" · Power Plan restored: {restoredPlanName}" : string.Empty;
        var message = $"Restored Normal Mode: restored {restored} app priority/priorities{planNote}.";
        lock (_gate)
            _statusMessage = message;

        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            "System Optimizer · Restore Normal",
            ControlAction.Reverted,
            "Gaming Boost",
            "Normal",
            message));

        StateChanged?.Invoke(this, EventArgs.Empty);
        return new GamingBoostResult(true, false, 0, restored, restoredPlanName, message);
    }

    public IReadOnlyDictionary<string, double> GetRunningAppMemoryMB()
    {
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var currentPid = Environment.ProcessId;
            foreach (var proc in Process.GetProcesses())
            {
                using (proc)
                {
                    if (proc.Id <= 4 || proc.Id == currentPid)
                        continue;
                    try
                    {
                        var key = NormalizeProcessName(proc.ProcessName);
                        if (string.IsNullOrEmpty(key) || IsProtectedProcess(key))
                            continue;
                        var mb = proc.WorkingSet64 / (1024.0 * 1024.0);
                        map[key] = map.TryGetValue(key, out var existing) ? existing + mb : mb;
                    }
                    catch
                    {
                        // Process exited or access denied
                    }
                }
            }
        }
        catch
        {
            // Ignore transient enumeration errors
        }

        return map;
    }

    private static double ReadAvailableMemoryMB()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref status) ? status.ullAvailPhys / (1024.0 * 1024.0) : 0;
    }

    private const uint ProcessSetQuota = 0x0100;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PERFORMANCE_INFORMATION
    {
        public uint cb;
        public nuint CommitTotal;
        public nuint CommitLimit;
        public nuint CommitPeak;
        public nuint PhysicalTotal;
        public nuint PhysicalAvailable;
        public nuint SystemCache;
        public nuint KernelTotal;
        public nuint KernelPaged;
        public nuint KernelNonpaged;
        public nuint PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPerformanceInfo(out PERFORMANCE_INFORMATION pPerformanceInformation, uint cb);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyWorkingSet(nint hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(nint hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize);
}
