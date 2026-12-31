using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

/// <summary>
/// In-process NVIDIA NVML telemetry reader using safe full-path loading
/// (System32 and Program Files\NVIDIA Corporation\NVSMI only; PATH is never searched).
/// Keeps nvmlInit_v2 alive across polls and cleanly calls nvmlShutdown on error/sleep/dispose.
/// </summary>
public sealed class NvmlTelemetryService : IDisposable
{
    public const int NvmlSuccess = 0;
    private const int NvmlErrorUninitialized = 1;
    private const int NvmlErrorInvalidArgument = 2;
    private const int NvmlErrorNotSupported = 3;
    private const int NvmlErrorDriverNotLoaded = 9;
    private const int NvmlErrorGpuIsLost = 15;

    private const int NvmlTemperatureGpu = 0;
    private const int NvmlClockGraphics = 0;
    private const int NvmlClockMem = 2;
    private const uint NameBufferSize = 96;
    private const uint DriverVersionBufferSize = 80;

    // Verified G6 KF RTX 4060 Laptop GPU spec: 75 W MGP with Dynamic Boost, 2010 MHz boost, VBIOS 95.07.34.00.6E
    public const uint MaxSanePowerMw = 110_000u;
    public const double MaxSanePowerWatts = MaxSanePowerMw / 1000.0;
    public const double PowerLimitHeadroomMultiplier = 1.35;
    public const double IdleClockMaxMHz = 300.0;
    public const double IdleUtilMaxPercent = 2.0;
    public const double IdleMaxPowerWatts = 30.0;
    public const double P8IdleMemClockMHz = 1000.0;

    private readonly object _gate = new();
    private readonly Func<string?> _nvmlPathResolver;
    private nint _libraryHandle;
    private nint _deviceHandle;
    private uint? _cachedPowerLimitMw;
    private bool _powerLimitReadAttempted;
    private bool _initialized;
    private bool _disposed;

    private NvmlInitDelegate? _init;
    private NvmlShutdownDelegate? _shutdown;
    private NvmlDeviceGetHandleByIndexDelegate? _getHandleByIndex;
    private NvmlDeviceGetNameDelegate? _getName;
    private NvmlSystemGetDriverVersionDelegate? _getDriverVersion;
    private NvmlDeviceGetTemperatureDelegate? _getTemperature;
    private NvmlDeviceGetUtilizationRatesDelegate? _getUtilization;
    private NvmlDeviceGetPowerUsageDelegate? _getPowerUsage;
    private NvmlDeviceGetPowerManagementLimitDelegate? _getPowerManagementLimit;
    private NvmlDeviceGetMemoryInfoDelegate? _getMemoryInfo;
    private NvmlDeviceGetClockInfoDelegate? _getClockInfo;
    private NvmlDeviceGetRunningProcessesDelegate? _getGraphicsRunningProcesses;
    private NvmlDeviceGetRunningProcessesDelegate? _getComputeRunningProcesses;
    private const int NvmlErrorInsufficientSize = 7;

    public NvmlTelemetryService(Func<string?>? nvmlPathResolver = null)
    {
        _nvmlPathResolver = nvmlPathResolver ?? FindTrustedNvmlPath;
    }

    public bool IsInitialized
    {
        get
        {
            lock (_gate)
                return _initialized;
        }
    }

    /// <summary>
    /// Searches only trusted system locations for nvml.dll. PATH is intentionally never searched.
    /// </summary>
    public static string? FindTrustedNvmlPath()
    {
        string[] candidates =
        [
            Path.Combine(Environment.SystemDirectory, "nvml.dll"),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "NVIDIA Corporation", "NVSMI", "nvml.dll")
        ];

        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// Attempts to read GPU telemetry in-process via nvml.dll.
    /// Returns false with <paramref name="shouldFallbackToSmi"/> set to true only when
    /// nvml.dll is unavailable or cannot be initialized on this machine.
    /// </summary>
    public bool TryRead(out GpuSnapshot snapshot, out bool shouldFallbackToSmi)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                snapshot = GpuSnapshot.Unavailable("NVML telemetry service is disposed.");
                shouldFallbackToSmi = false;
                return false;
            }

            if (!EnsureInitializedLocked(out var initError))
            {
                snapshot = GpuSnapshot.Unavailable(initError);
                shouldFallbackToSmi = true;
                return false;
            }

            try
            {
                var name = ReadAsciiString(_deviceHandle, NameBufferSize, (d, b, l) => _getName!(d, b, l)) ?? "NVIDIA GPU";
                var driver = ReadDriverVersion() ?? "Unknown";

                double? temperatureC = null;
                var fatalError = false;

                var tempRc = NvmlErrorNotSupported;
                if (_getTemperature is not null)
                {
                    tempRc = _getTemperature(_deviceHandle, NvmlTemperatureGpu, out var rawTemp);
                    if (tempRc == NvmlSuccess && rawTemp is > 0 and < 130)
                        temperatureC = rawTemp;
                    else if (IsFatalNvmlError(tempRc))
                        fatalError = true;
                }

                double? utilizationPercent = null;
                if (!fatalError && _getUtilization is not null)
                {
                    var utilRc = _getUtilization(_deviceHandle, out var util);
                    if (utilRc == NvmlSuccess && util.Gpu <= 100)
                        utilizationPercent = util.Gpu;
                    else if (IsFatalNvmlError(utilRc))
                        fatalError = true;
                }

                uint? rawPowerMw = null;
                if (!fatalError && _getPowerUsage is not null)
                {
                    var pwrRc = _getPowerUsage(_deviceHandle, out var powerMw);
                    if (pwrRc == NvmlSuccess)
                        rawPowerMw = powerMw;
                    else if (IsFatalNvmlError(pwrRc))
                        fatalError = true;
                }

                double? memUsedMiB = null;
                double? memTotalMiB = null;
                if (!fatalError && _getMemoryInfo is not null)
                {
                    var memRc = _getMemoryInfo(_deviceHandle, out var mem);
                    if (memRc == NvmlSuccess && mem.Total > 0)
                    {
                        memUsedMiB = mem.Used / (1024.0 * 1024.0);
                        memTotalMiB = mem.Total / (1024.0 * 1024.0);
                    }
                    else if (IsFatalNvmlError(memRc))
                    {
                        fatalError = true;
                    }
                }

                double? coreClockMHz = null;
                double? memClockMHz = null;
                if (!fatalError && _getClockInfo is not null)
                {
                    var grRc = _getClockInfo(_deviceHandle, NvmlClockGraphics, out var grMHz);
                    if (grRc == NvmlSuccess)
                        coreClockMHz = grMHz;
                    else if (IsFatalNvmlError(grRc))
                        fatalError = true;

                    if (!fatalError)
                    {
                        var mcRc = _getClockInfo(_deviceHandle, NvmlClockMem, out var mcMHz);
                        if (mcRc == NvmlSuccess)
                            memClockMHz = mcMHz;
                        else if (IsFatalNvmlError(mcRc))
                            fatalError = true;
                    }
                }

                if (fatalError)
                {
                    ShutdownLocked();
                    snapshot = GpuSnapshot.Unavailable("NVML session lost (GPU sleeping or driver reset).");
                    shouldFallbackToSmi = false;
                    return false;
                }

                var powerLimitMw = ReadCachedPowerLimitMwLocked();
                var powerWatts = rawPowerMw is uint mw
                    ? FilterPowerUsageMw(mw, powerLimitMw, coreClockMHz, memClockMHz, utilizationPercent)
                    : null;

                snapshot = new GpuSnapshot(
                    IsAvailable: true,
                    Name: name,
                    TemperatureC: temperatureC,
                    UtilizationPercent: utilizationPercent,
                    PowerWatts: powerWatts,
                    MemoryUsedMiB: memUsedMiB,
                    MemoryTotalMiB: memTotalMiB,
                    GraphicsClockMHz: coreClockMHz,
                    MemoryClockMHz: memClockMHz,
                    DriverVersion: driver,
                    StatusMessage: $"Online · NVML in-process · driver {driver}");
                shouldFallbackToSmi = false;
                return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or AccessViolationException)
            {
                ShutdownLocked();
                snapshot = GpuSnapshot.Unavailable($"NVML read error: {ex.Message}");
                shouldFallbackToSmi = true;
                return false;
            }
        }
    }

    /// <summary>
    /// Filters bogus NVML power readings (e.g. 590 W spikes and 53.5 W idle glitches on RTX 4060 Laptop P0/P8 transitions)
    /// using the verified G6 KF 75 W spec: ceiling = min(110,000 mW, powerLimitMw * 1.35) and idle clock/util sanity check.
    /// </summary>
    public static double? FilterPowerUsageMw(
        uint powerMw,
        uint? powerLimitMw,
        double? coreClockMHz,
        double? memClockMHz,
        double? utilizationPercent)
    {
        if (powerMw == 0)
            return null;

        uint maxAllowedMw = MaxSanePowerMw;
        if (powerLimitMw is > 0)
        {
            var scaled = powerLimitMw.Value * PowerLimitHeadroomMultiplier;
            maxAllowedMw = scaled >= MaxSanePowerMw ? MaxSanePowerMw : (uint)scaled;
        }

        if (powerMw > maxAllowedMw)
            return null;

        var watts = powerMw / 1000.0;
        if (!double.IsFinite(watts) || watts <= 0)
            return null;

        var isIdleClock = coreClockMHz is double core && core <= IdleClockMaxMHz &&
                          ((utilizationPercent is double util && util <= IdleUtilMaxPercent) ||
                           (!utilizationPercent.HasValue && memClockMHz is double mem && mem <= P8IdleMemClockMHz));
        if (isIdleClock && watts > IdleMaxPowerWatts)
            return null;

        return watts;
    }

    /// <summary>
    /// Returns unique names of other processes holding a graphics or compute context on the dGPU.
    /// Returns an empty list if NVML is unavailable, asleep, or does not expose the query.
    /// </summary>
    public IReadOnlyList<string> GetActiveProcessNames()
    {
        lock (_gate)
        {
            if (_disposed || !_initialized || _deviceHandle == nint.Zero)
                return [];

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectRunningProcessNamesLocked(_getGraphicsRunningProcesses, names);
            CollectRunningProcessNamesLocked(_getComputeRunningProcesses, names);
            return names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    private void CollectRunningProcessNamesLocked(NvmlDeviceGetRunningProcessesDelegate? query, HashSet<string> names)
    {
        if (query is null || _deviceHandle == nint.Zero)
            return;

        try
        {
            uint count = 32;
            var buffer = new NvmlProcessInfo[count];
            var rc = query(_deviceHandle, ref count, buffer);
            if (rc == NvmlErrorInsufficientSize && count is > 0 and <= 512)
            {
                buffer = new NvmlProcessInfo[count];
                rc = query(_deviceHandle, ref count, buffer);
            }

            if (rc != NvmlSuccess || count == 0)
                return;

            var ownPid = Environment.ProcessId;
            var limit = Math.Min((int)count, buffer.Length);
            for (var i = 0; i < limit; i++)
            {
                var pid = buffer[i].Pid;
                if (pid == 0 || pid == 4 || pid == (uint)ownPid)
                    continue;
                try
                {
                    using var proc = Process.GetProcessById(checked((int)pid));
                    if (!string.IsNullOrWhiteSpace(proc.ProcessName))
                        names.Add(proc.ProcessName);
                }
                catch
                {
                    // Process exited or access denied.
                }
            }
        }
        catch
        {
            // Optional diagnostic query must never break dGPU control.
        }
    }

    /// <summary>
    /// Cleanly shuts down the active NVML session (e.g., when dGPU enters D3/HardwareGated or system suspends).
    /// </summary>
    public void Shutdown()
    {
        lock (_gate)
            ShutdownLocked();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            ShutdownLocked();
            if (_libraryHandle != nint.Zero)
            {
                NativeLibrary.Free(_libraryHandle);
                _libraryHandle = nint.Zero;
            }

            _init = null;
            _shutdown = null;
            _getHandleByIndex = null;
            _getName = null;
            _getDriverVersion = null;
            _getTemperature = null;
            _getUtilization = null;
            _getPowerUsage = null;
            _getPowerManagementLimit = null;
            _getMemoryInfo = null;
            _getClockInfo = null;
            _getGraphicsRunningProcesses = null;
            _getComputeRunningProcesses = null;
        }
    }

    private bool EnsureInitializedLocked(out string error)
    {
        if (_initialized && _deviceHandle != nint.Zero)
        {
            error = string.Empty;
            return true;
        }

        if (_libraryHandle == nint.Zero)
        {
            var nvmlPath = _nvmlPathResolver();
            if (string.IsNullOrWhiteSpace(nvmlPath) || !Path.IsPathFullyQualified(nvmlPath) || !File.Exists(nvmlPath))
            {
                error = "nvml.dll was not found in System32 or NVIDIA NVSMI directory.";
                return false;
            }

            if (!NativeLibrary.TryLoad(nvmlPath, out _libraryHandle))
            {
                error = "Failed to load trusted nvml.dll.";
                return false;
            }

            _init = TryBind<NvmlInitDelegate>("nvmlInit_v2");
            _shutdown = TryBind<NvmlShutdownDelegate>("nvmlShutdown");
            _getHandleByIndex = TryBind<NvmlDeviceGetHandleByIndexDelegate>("nvmlDeviceGetHandleByIndex_v2");
            _getName = TryBind<NvmlDeviceGetNameDelegate>("nvmlDeviceGetName");
            _getDriverVersion = TryBind<NvmlSystemGetDriverVersionDelegate>("nvmlSystemGetDriverVersion");
            _getTemperature = TryBind<NvmlDeviceGetTemperatureDelegate>("nvmlDeviceGetTemperature");
            _getUtilization = TryBind<NvmlDeviceGetUtilizationRatesDelegate>("nvmlDeviceGetUtilizationRates");
            _getPowerUsage = TryBind<NvmlDeviceGetPowerUsageDelegate>("nvmlDeviceGetPowerUsage");
            _getPowerManagementLimit = TryBind<NvmlDeviceGetPowerManagementLimitDelegate>("nvmlDeviceGetPowerManagementLimit");
            _getMemoryInfo = TryBind<NvmlDeviceGetMemoryInfoDelegate>("nvmlDeviceGetMemoryInfo");
            _getClockInfo = TryBind<NvmlDeviceGetClockInfoDelegate>("nvmlDeviceGetClockInfo");
            _getGraphicsRunningProcesses = TryBind<NvmlDeviceGetRunningProcessesDelegate>("nvmlDeviceGetGraphicsRunningProcesses_v3");
            _getComputeRunningProcesses = TryBind<NvmlDeviceGetRunningProcessesDelegate>("nvmlDeviceGetComputeRunningProcesses_v3");

            if (_init is null || _shutdown is null || _getHandleByIndex is null || _getName is null)
            {
                error = "nvml.dll is missing required telemetry entry points.";
                NativeLibrary.Free(_libraryHandle);
                _libraryHandle = nint.Zero;
                return false;
            }
        }

        var initRc = _init!();
        if (initRc != NvmlSuccess)
        {
            error = $"nvmlInit_v2 failed (status {initRc}).";
            return false;
        }

        var devRc = _getHandleByIndex!(0, out var handle);
        if (devRc != NvmlSuccess || handle == nint.Zero)
        {
            try { _ = _shutdown?.Invoke(); } catch { }
            error = $"nvmlDeviceGetHandleByIndex_v2 failed (status {devRc}).";
            return false;
        }

        _deviceHandle = handle;
        _initialized = true;
        error = string.Empty;
        return true;
    }

    private uint? ReadCachedPowerLimitMwLocked()
    {
        if (_powerLimitReadAttempted)
            return _cachedPowerLimitMw;

        _powerLimitReadAttempted = true;
        if (_getPowerManagementLimit is null || _deviceHandle == nint.Zero)
            return null;

        var rc = _getPowerManagementLimit(_deviceHandle, out var limitMw);
        if (rc == NvmlSuccess && limitMw > 0)
            _cachedPowerLimitMw = limitMw;

        return _cachedPowerLimitMw;
    }

    private void ShutdownLocked()
    {
        if (!_initialized)
            return;

        _initialized = false;
        _deviceHandle = nint.Zero;
        _cachedPowerLimitMw = null;
        _powerLimitReadAttempted = false;
        try { _ = _shutdown?.Invoke(); }
        catch { }
    }

    private TDelegate? TryBind<TDelegate>(string exportName) where TDelegate : Delegate
    {
        if (_libraryHandle == nint.Zero || !NativeLibrary.TryGetExport(_libraryHandle, exportName, out var ptr))
            return null;

        return Marshal.GetDelegateForFunctionPointer<TDelegate>(ptr);
    }

    private string? ReadDriverVersion()
    {
        if (_getDriverVersion is null)
            return null;

        var buffer = new byte[DriverVersionBufferSize];
        var rc = _getDriverVersion(buffer, DriverVersionBufferSize);
        return rc == NvmlSuccess ? DecodeNullTerminatedUtf8(buffer) : null;
    }

    private static string? ReadAsciiString(nint device, uint bufferSize, Func<nint, byte[], uint, int> reader)
    {
        var buffer = new byte[bufferSize];
        var rc = reader(device, buffer, bufferSize);
        return rc == NvmlSuccess ? DecodeNullTerminatedUtf8(buffer) : null;
    }

    private static string? DecodeNullTerminatedUtf8(byte[] buffer)
    {
        var zeroIndex = Array.IndexOf(buffer, (byte)0);
        var length = zeroIndex >= 0 ? zeroIndex : buffer.Length;
        if (length == 0)
            return null;

        var text = Encoding.UTF8.GetString(buffer, 0, length).Trim();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static bool IsFatalNvmlError(int status) =>
        status is NvmlErrorUninitialized or NvmlErrorInvalidArgument or NvmlErrorDriverNotLoaded or NvmlErrorGpuIsLost;

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlInitDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlShutdownDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetHandleByIndexDelegate(uint index, out nint device);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetNameDelegate(nint device, [Out] byte[] name, uint length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlSystemGetDriverVersionDelegate([Out] byte[] version, uint length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetTemperatureDelegate(nint device, int sensorType, out uint temp);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetUtilizationRatesDelegate(nint device, out NvmlUtilization utilization);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetPowerUsageDelegate(nint device, out uint powerMw);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetPowerManagementLimitDelegate(nint device, out uint limitMw);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetMemoryInfoDelegate(nint device, out NvmlMemory memory);

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlProcessInfo
    {
        public uint Pid;
        public ulong UsedGpuMemory;
        public uint GpuInstanceId;
        public uint ComputeInstanceId;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetClockInfoDelegate(nint device, int clockType, out uint clockMHz);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetRunningProcessesDelegate(nint device, ref uint infoCount, [Out] NvmlProcessInfo[] infos);
}
