using System.Globalization;
using System.Runtime.InteropServices;

namespace G6ControlCenter.Services;

public sealed record IgpuSnapshot(
    bool IsAvailable,
    string Status,
    double? Engine3dPercent,
    double? VideoDecodePercent,
    double? SharedMemoryUsedGiB,
    double? SharedMemoryTotalGiB,
    string? AdapterLuidToken)
{
    public static IgpuSnapshot Unavailable { get; } = new(false, "Unavailable", null, null, null, null, null);
}

public sealed record IgpuPdhMetrics(
    double? Engine3dPercent,
    double? VideoDecodePercent,
    double? SharedMemoryUsedGiB,
    double? SharedMemoryTotalGiB,
    bool HasAnySample);

/// <summary>
/// Lightweight read-only Intel UHD Graphics telemetry using DXGI adapter LUID discovery
/// (vendor ID 0x8086) paired with Windows PDH wildcard counters:
/// - \GPU Engine(*)\Utilization Percentage (filtered to Intel LUID + engtype_3D / engtype_VideoDecode)
/// - \GPU Adapter Memory(*)\Shared Usage (filtered to Intel LUID)
/// Zero child processes, zero vendor DLLs, zero dGPU wake.
/// </summary>
public sealed class IgpuTelemetryService : IDisposable
{
    public const uint IntelVendorId = 0x8086;
    private const uint DxgiAdapterFlagSoftware = 2;
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;
    private const uint ErrorSuccess = 0;

    private static readonly Guid DxgiFactory1Iid = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private const string GpuEngineCounterPath = @"\GPU Engine(*)\Utilization Percentage";
    private const string GpuAdapterMemoryCounterPath = @"\GPU Adapter Memory(*)\Shared Usage";

    private readonly object _gate = new();
    private string? _intelLuidToken;
    private double? _sharedTotalGiB;
    private bool _luidLookupAttempted;
    private nint _queryHandle;
    private nint _engineCounterHandle;
    private nint _memoryCounterHandle;
    private bool _pdhPrimed;
    private bool _disposed;

    public static string FormatLuidToken(int highPart, uint lowPart) =>
        $"luid_0x{highPart:X8}_0x{lowPart:X8}";

    public static string FormatSharedMemory(double? usedGiB, double? totalGiB)
    {
        if (usedGiB is not double used || !double.IsFinite(used) || used < 0)
            return TelemetryFormatter.UnavailableText;

        if (totalGiB is double total && double.IsFinite(total) && total > 0)
            return $"{used.ToString("0.0", CultureInfo.InvariantCulture)} / {total.ToString("0.0", CultureInfo.InvariantCulture)} GB";

        return $"{used.ToString("0.0", CultureInfo.InvariantCulture)} GB";
    }

    public static string ResolveStatusLabel(bool isAvailable, bool isDgpuHardwareGated)
    {
        if (isDgpuHardwareGated)
            return "Primary (iGPU-Only)";

        return isAvailable ? "Active" : "Unavailable";
    }

    public static bool MatchesEngineType(string instanceName, string luidToken, string engineType)
    {
        if (string.IsNullOrEmpty(instanceName) || string.IsNullOrEmpty(luidToken))
            return false;

        if (!instanceName.Contains(luidToken, StringComparison.OrdinalIgnoreCase))
            return false;

        var token = $"_engtype_{engineType}";
        var idx = instanceName.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return false;

        var afterIdx = idx + token.Length;
        return afterIdx == instanceName.Length || instanceName[afterIdx] == '_';
    }

    public static IgpuPdhMetrics AggregatePdhSamples(
        string luidToken,
        IReadOnlyList<(string InstanceName, double Value)> engineItems,
        IReadOnlyList<(string InstanceName, double Value)> memoryItems,
        double? sharedTotalGiB)
    {
        double sum3d = 0;
        var has3d = false;
        double sumDecode = 0;
        var hasDecode = false;

        for (var i = 0; i < engineItems.Count; i++)
        {
            var (name, rawVal) = engineItems[i];
            if (!double.IsFinite(rawVal) || rawVal < 0)
                continue;

            if (MatchesEngineType(name, luidToken, "3D"))
            {
                sum3d += rawVal;
                has3d = true;
            }
            else if (MatchesEngineType(name, luidToken, "VideoDecode"))
            {
                sumDecode += rawVal;
                hasDecode = true;
            }
        }

        double sumSharedBytes = 0;
        var hasShared = false;
        for (var i = 0; i < memoryItems.Count; i++)
        {
            var (name, rawVal) = memoryItems[i];
            if (!double.IsFinite(rawVal) || rawVal < 0)
                continue;

            if (name.Contains(luidToken, StringComparison.OrdinalIgnoreCase))
            {
                sumSharedBytes += rawVal;
                hasShared = true;
            }
        }

        var sharedUsedGiB = hasShared ? sumSharedBytes / (1024.0 * 1024.0 * 1024.0) : (double?)null;
        return new IgpuPdhMetrics(
            Engine3dPercent: has3d ? Math.Clamp(sum3d, 0.0, 100.0) : null,
            VideoDecodePercent: hasDecode ? Math.Clamp(sumDecode, 0.0, 100.0) : null,
            SharedMemoryUsedGiB: sharedUsedGiB,
            SharedMemoryTotalGiB: sharedTotalGiB,
            HasAnySample: has3d || hasDecode || hasShared);
    }

    public IgpuSnapshot ReadSnapshot(bool isDgpuHardwareGated = false)
    {
        lock (_gate)
        {
            if (_disposed)
                return IgpuSnapshot.Unavailable;

            if (!EnsureInitializedLocked())
                return new IgpuSnapshot(false, ResolveStatusLabel(false, isDgpuHardwareGated), null, null, null, _sharedTotalGiB, _intelLuidToken);

            try
            {
                if (PdhCollectQueryData(_queryHandle) != ErrorSuccess)
                    return new IgpuSnapshot(false, ResolveStatusLabel(false, isDgpuHardwareGated), null, null, null, _sharedTotalGiB, _intelLuidToken);

                if (!_pdhPrimed)
                {
                    // Rate counters (Utilization Percentage) need two samples; Shared Usage is already valid.
                    _pdhPrimed = true;
                    var initialMem = ReadCounterArray(_memoryCounterHandle);
                    var initialAgg = AggregatePdhSamples(_intelLuidToken!, [], initialMem, _sharedTotalGiB);
                    return new IgpuSnapshot(
                        IsAvailable: true,
                        Status: ResolveStatusLabel(true, isDgpuHardwareGated),
                        Engine3dPercent: 0,
                        VideoDecodePercent: 0,
                        SharedMemoryUsedGiB: initialAgg.SharedMemoryUsedGiB,
                        SharedMemoryTotalGiB: initialAgg.SharedMemoryTotalGiB,
                        AdapterLuidToken: _intelLuidToken);
                }

                var engineItems = ReadCounterArray(_engineCounterHandle);
                var memoryItems = ReadCounterArray(_memoryCounterHandle);
                var agg = AggregatePdhSamples(_intelLuidToken!, engineItems, memoryItems, _sharedTotalGiB);

                return new IgpuSnapshot(
                    IsAvailable: true,
                    Status: ResolveStatusLabel(true, isDgpuHardwareGated),
                    Engine3dPercent: agg.Engine3dPercent ?? 0.0,
                    VideoDecodePercent: agg.VideoDecodePercent ?? 0.0,
                    SharedMemoryUsedGiB: agg.SharedMemoryUsedGiB,
                    SharedMemoryTotalGiB: agg.SharedMemoryTotalGiB,
                    AdapterLuidToken: _intelLuidToken);
            }
            catch (DllNotFoundException)
            {
                return IgpuSnapshot.Unavailable;
            }
            catch (EntryPointNotFoundException)
            {
                return IgpuSnapshot.Unavailable;
            }
        }
    }

    private bool EnsureInitializedLocked()
    {
        if (!_luidLookupAttempted)
        {
            _luidLookupAttempted = true;
            (_intelLuidToken, _sharedTotalGiB) = FindIntelAdapterLuid();
        }

        if (string.IsNullOrEmpty(_intelLuidToken))
            return false;

        if (_queryHandle != nint.Zero)
            return true;

        try
        {
            if (PdhOpenQueryW(null, nint.Zero, out var query) != ErrorSuccess || query == nint.Zero)
                return false;

            if (PdhAddEnglishCounterW(query, GpuEngineCounterPath, nint.Zero, out var engineCounter) != ErrorSuccess ||
                PdhAddEnglishCounterW(query, GpuAdapterMemoryCounterPath, nint.Zero, out var memCounter) != ErrorSuccess)
            {
                _ = PdhCloseQuery(query);
                return false;
            }

            _queryHandle = query;
            _engineCounterHandle = engineCounter;
            _memoryCounterHandle = memCounter;
            _pdhPrimed = false;
            return true;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static (string? LuidToken, double? SharedTotalGiB) FindIntelAdapterLuid()
    {
        IDXGIFactory1? factory = null;
        try
        {
            var riid = DxgiFactory1Iid;
            if (CreateDXGIFactory1(in riid, out factory) != 0 || factory is null)
                return (null, null);

            for (uint index = 0; index < 16; index++)
            {
                if (factory.EnumAdapters1(index, out var adapter) != 0 || adapter is null)
                    break;

                try
                {
                    if (adapter.GetDesc1(out var desc) != 0)
                        continue;

                    if ((desc.Flags & DxgiAdapterFlagSoftware) != 0)
                        continue;

                    if (desc.VendorId == IntelVendorId)
                    {
                        var token = FormatLuidToken(desc.AdapterLuid.HighPart, desc.AdapterLuid.LowPart);
                        var sharedTotalGiB = desc.SharedSystemMemory > 0
                            ? desc.SharedSystemMemory / (1024.0 * 1024.0 * 1024.0)
                            : (double?)null;
                        return (token, sharedTotalGiB);
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(adapter);
                }
            }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        catch (COMException) { }
        finally
        {
            if (factory is not null)
                Marshal.ReleaseComObject(factory);
        }

        return (null, null);
    }

    private static List<(string InstanceName, double Value)> ReadCounterArray(nint counterHandle)
    {
        var results = new List<(string, double)>();
        if (counterHandle == nint.Zero)
            return results;

        uint bufferSize = 0;
        var rc = PdhGetFormattedCounterArrayW(counterHandle, PdhFmtDouble, ref bufferSize, out var itemCount, nint.Zero);
        if (rc != PdhMoreData || bufferSize == 0)
            return results;

        var buffer = Marshal.AllocHGlobal((int)bufferSize);
        try
        {
            rc = PdhGetFormattedCounterArrayW(counterHandle, PdhFmtDouble, ref bufferSize, out itemCount, buffer);
            if (rc != ErrorSuccess || itemCount == 0)
                return results;

            var itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
            for (uint i = 0; i < itemCount; i++)
            {
                var ptr = nint.Add(buffer, (int)(i * itemSize));
                var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(ptr);
                if (item.CStatus != ErrorSuccess && item.CStatus != 1 /* PDH_CSTATUS_NEW_DATA */)
                    continue;

                var name = Marshal.PtrToStringUni(item.szName);
                if (!string.IsNullOrEmpty(name))
                    results.Add((name, item.DoubleValue));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return results;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            if (_queryHandle != nint.Zero)
            {
                try { _ = PdhCloseQuery(_queryHandle); } catch { }
                _queryHandle = nint.Zero;
                _engineCounterHandle = nint.Zero;
                _memoryCounterHandle = nint.Zero;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public LUID AdapterLuid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_ITEM
    {
        public nint szName;
        public uint CStatus;
        public double DoubleValue;
    }

    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        [PreserveSig] int SetPrivateData(in Guid name, uint dataSize, nint data);
        [PreserveSig] int SetPrivateDataInterface(in Guid name, nint unknown);
        [PreserveSig] int GetPrivateData(in Guid name, ref uint dataSize, nint data);
        [PreserveSig] int GetParent(in Guid riid, out nint parent);
        [PreserveSig] int EnumAdapters(uint adapter, out nint ppAdapter);
        [PreserveSig] int MakeWindowAssociation(nint windowHandle, uint flags);
        [PreserveSig] int GetWindowAssociation(out nint windowHandle);
        [PreserveSig] int CreateSwapChain(nint device, nint desc, out nint swapChain);
        [PreserveSig] int CreateSoftwareAdapter(nint module, out nint adapter);
        [PreserveSig] int EnumAdapters1(uint adapter, out IDXGIAdapter1? ppAdapter);
        [PreserveSig] int IsCurrent();
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        [PreserveSig] int SetPrivateData(in Guid name, uint dataSize, nint data);
        [PreserveSig] int SetPrivateDataInterface(in Guid name, nint unknown);
        [PreserveSig] int GetPrivateData(in Guid name, ref uint dataSize, nint data);
        [PreserveSig] int GetParent(in Guid riid, out nint parent);
        [PreserveSig] int EnumOutputs(uint output, out nint ppOutput);
        [PreserveSig] int GetDesc(nint desc);
        [PreserveSig] int CheckInterfaceSupport(in Guid interfaceName, out long umdVersion);
        [PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 desc);
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(in Guid riid, out IDXGIFactory1? ppFactory);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhOpenQueryW(string? szDataSource, nint dwUserData, out nint phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddEnglishCounterW(nint hQuery, string szFullCounterPath, nint dwUserData, out nint phCounter);

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhCollectQueryData(nint hQuery);

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhGetFormattedCounterArrayW(
        nint hCounter,
        uint dwFormat,
        ref uint lpdwBufferSize,
        out uint lpdwItemCount,
        nint itemBuffer);

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhCloseQuery(nint hQuery);
}
