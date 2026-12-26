using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace G6ControlCenter.Services;

public sealed record GpuClockOffsetResult(
    bool Success,
    bool RequiresElevation,
    bool NotSupported,
    string Message);

public interface IGpuClockOffsetProvider : IDisposable
{
    GpuClockOffsetResult ApplyClockOffsets(int coreOffsetMHz, int memoryOffsetMHz);
    GpuClockOffsetResult ProbeCapabilities() =>
        new(true, false, false, "Clock offset probe not implemented.");
}

/// <summary>
/// Pure C# NVAPI P-State 2.0 clock offset provider using nvapi64.dll (nvapi_QueryInterface).
/// Targets P0 (pstateId = 0) Graphics Core (domainId = 0) and Memory (domainId = 4) deltas in kHz.
/// </summary>
public sealed class NvapiGpuClockOffsetProvider : IGpuClockOffsetProvider
{
    public const uint IdInitialize = 0x0150E828;
    public const uint IdUnload = 0xD22BDD7E;
    public const uint IdEnumPhysicalGpus = 0xE5AC921F;
    public const uint IdGetPstates20 = 0x6FF81213;
    public const uint IdSetPstates20 = 0x0F4DE6B5;

    public const int NvapiOk = 0;
    public const int NvapiError = -1;
    public const int NvapiErrorInvalidArgument = -5;
    public const int NvapiErrorNotSupported = -104;

    public const uint PstateIdP0 = 0;
    public const uint DomainIdGraphics = 0;
    public const uint DomainIdMemory = 4;
    public const int Pstates20Version = (2 << 16) | Pstates20BufferSize;
    public const int Pstates20BufferSize = 408; // Conservative V2 payload buffer for single P0 + 2 clock domains

    // Byte layout offsets inside NV_GPU_PERF_PSTATES20_INFO_V2 (version 0x0002xxxx)
    public const int OffsetVersion = 0;
    public const int OffsetNumPstates = 8;
    public const int OffsetNumClocks = 12;
    public const int OffsetPstateEntry0 = 20;
    public const int OffsetPstate0Id = OffsetPstateEntry0 + 0;
    public const int OffsetPstate0Clock0 = OffsetPstateEntry0 + 8;
    public const int ClockEntrySize = 44;

    private bool _initialized;
    private nint _gpuHandle;
    private GetPstates20Delegate? _getPstates20;
    private SetPstates20Delegate? _setPstates20;
    private UnloadDelegate? _unload;

    public static int ToKilohertz(int offsetMHz) => checked(offsetMHz * 1000);

    public static byte[] BuildSetPstates20Buffer(int coreOffsetMHz, int memoryOffsetMHz)
    {
        if (!NvmlGpuTuningService.ValidateCoreOffset(coreOffsetMHz, out var coreError))
            throw new ArgumentOutOfRangeException(nameof(coreOffsetMHz), coreError);
        if (!NvmlGpuTuningService.ValidateMemoryOffset(memoryOffsetMHz, out var memError))
            throw new ArgumentOutOfRangeException(nameof(memoryOffsetMHz), memError);

        var buffer = new byte[Pstates20BufferSize];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(OffsetVersion, 4), (uint)Pstates20Version);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(OffsetNumPstates, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(OffsetNumClocks, 4), 2u);

        // P0 entry
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(OffsetPstate0Id, 4), PstateIdP0);

        // Clock 0: Graphics Core (domainId = 0)
        WriteClockDeltaEntry(buffer, OffsetPstate0Clock0, DomainIdGraphics, ToKilohertz(coreOffsetMHz));

        // Clock 1: Memory (domainId = 4)
        WriteClockDeltaEntry(buffer, OffsetPstate0Clock0 + ClockEntrySize, DomainIdMemory, ToKilohertz(memoryOffsetMHz));

        return buffer;
    }

    private static void WriteClockDeltaEntry(byte[] buffer, int offset, uint domainId, int deltaKHz)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset + 0, 4), domainId);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset + 4, 4), 0u); // NVAPI_GPU_PERF_PSTATE_TYPE_ID / typeId = single
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset + 8, 4), 1u); // bIsEditable = 1
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(offset + 12, 4), deltaKHz); // freqDelta_kHz.value
    }

    public static bool IsVbiosLockedOrUnsupportedStatus(int status) =>
        status is NvapiError or NvapiErrorNotSupported;

    public static GpuClockOffsetResult MapNvapiStatus(int status, string operation, int coreOffsetMHz = 0, int memoryOffsetMHz = 0)
    {
        if (status == NvapiOk)
        {
            return new GpuClockOffsetResult(
                true,
                false,
                false,
                $"Core {coreOffsetMHz:+#;-#;0} MHz, Mem {memoryOffsetMHz:+#;-#;0} MHz (NVAPI)");
        }

        if (IsVbiosLockedOrUnsupportedStatus(status))
        {
            return new GpuClockOffsetResult(
                false,
                false,
                true,
                $"Clock offsets locked by RTX 4060 VBIOS (NVAPI status {status}).");
        }

        return new GpuClockOffsetResult(false, false, false, $"{operation} failed (NVAPI status {status}).");
    }

    public GpuClockOffsetResult ProbeCapabilities()
    {
        var initResult = EnsureInitialized();
        if (!initResult.Success)
            return initResult;

        if (_getPstates20 is null || _gpuHandle == nint.Zero)
            return new GpuClockOffsetResult(false, false, true, "NVAPI GetPstates20 interface is unavailable.");

        var probeBuffer = new byte[Pstates20BufferSize];
        BinaryPrimitives.WriteUInt32LittleEndian(probeBuffer.AsSpan(OffsetVersion, 4), (uint)Pstates20Version);
        var probePin = GCHandle.Alloc(probeBuffer, GCHandleType.Pinned);
        try
        {
            var getStatus = _getPstates20(_gpuHandle, probePin.AddrOfPinnedObject());
            return MapNvapiStatus(getStatus, "NVAPI GetPstates20");
        }
        finally
        {
            probePin.Free();
        }
    }

    public GpuClockOffsetResult ApplyClockOffsets(int coreOffsetMHz, int memoryOffsetMHz)
    {
        if (!NvmlGpuTuningService.ValidateCoreOffset(coreOffsetMHz, out var coreError))
            throw new ArgumentOutOfRangeException(nameof(coreOffsetMHz), coreError);
        if (!NvmlGpuTuningService.ValidateMemoryOffset(memoryOffsetMHz, out var memError))
            throw new ArgumentOutOfRangeException(nameof(memoryOffsetMHz), memError);

        var initResult = EnsureInitialized();
        if (!initResult.Success)
            return initResult;

        if (_setPstates20 is null || _gpuHandle == nint.Zero)
            return new GpuClockOffsetResult(false, false, true, "NVAPI SetPstates20 interface is unavailable.");

        // Probe GetPstates20 first to detect VBIOS-locked / unsupported Pstates20 cleanly
        if (_getPstates20 is not null)
        {
            var probeBuffer = new byte[Pstates20BufferSize];
            BinaryPrimitives.WriteUInt32LittleEndian(probeBuffer.AsSpan(OffsetVersion, 4), (uint)Pstates20Version);
            var probePin = GCHandle.Alloc(probeBuffer, GCHandleType.Pinned);
            try
            {
                var getStatus = _getPstates20(_gpuHandle, probePin.AddrOfPinnedObject());
                if (IsVbiosLockedOrUnsupportedStatus(getStatus))
                    return MapNvapiStatus(getStatus, "NVAPI GetPstates20", coreOffsetMHz, memoryOffsetMHz);
            }
            finally
            {
                probePin.Free();
            }
        }

        var payload = BuildSetPstates20Buffer(coreOffsetMHz, memoryOffsetMHz);
        var pin = GCHandle.Alloc(payload, GCHandleType.Pinned);
        try
        {
            var status = _setPstates20(_gpuHandle, pin.AddrOfPinnedObject());
            return MapNvapiStatus(status, "NVAPI SetPstates20", coreOffsetMHz, memoryOffsetMHz);
        }
        finally
        {
            pin.Free();
        }
    }

    private GpuClockOffsetResult EnsureInitialized()
    {
        if (_initialized && _gpuHandle != nint.Zero)
            return new GpuClockOffsetResult(true, false, false, "NVAPI ready.");

        try
        {
            var initPtr = nvapi_QueryInterface(IdInitialize);
            var enumPtr = nvapi_QueryInterface(IdEnumPhysicalGpus);
            var getPtr = nvapi_QueryInterface(IdGetPstates20);
            var setPtr = nvapi_QueryInterface(IdSetPstates20);
            var unloadPtr = nvapi_QueryInterface(IdUnload);

            if (initPtr == nint.Zero || enumPtr == nint.Zero || setPtr == nint.Zero)
                return new GpuClockOffsetResult(false, false, true, "nvapi64.dll did not expose required Pstates20 interfaces.");

            var initialize = Marshal.GetDelegateForFunctionPointer<InitializeDelegate>(initPtr);
            var initRc = initialize();
            if (initRc != NvapiOk)
                return new GpuClockOffsetResult(false, false, false, $"NvAPI_Initialize failed (status {initRc}).");

            var enumGpus = Marshal.GetDelegateForFunctionPointer<EnumPhysicalGpusDelegate>(enumPtr);
            var handles = new nint[64];
            var enumRc = enumGpus(handles, out var gpuCount);
            if (enumRc != NvapiOk || gpuCount == 0 || handles[0] == nint.Zero)
                return new GpuClockOffsetResult(false, false, true, $"NvAPI_EnumPhysicalGPUs returned no GPU (status {enumRc}).");

            _gpuHandle = handles[0];
            _getPstates20 = getPtr != nint.Zero ? Marshal.GetDelegateForFunctionPointer<GetPstates20Delegate>(getPtr) : null;
            _setPstates20 = Marshal.GetDelegateForFunctionPointer<SetPstates20Delegate>(setPtr);
            _unload = unloadPtr != nint.Zero ? Marshal.GetDelegateForFunctionPointer<UnloadDelegate>(unloadPtr) : null;
            _initialized = true;
            return new GpuClockOffsetResult(true, false, false, "NVAPI initialized.");
        }
        catch (DllNotFoundException)
        {
            return new GpuClockOffsetResult(false, false, true, "nvapi64.dll is unavailable on this system.");
        }
        catch (EntryPointNotFoundException)
        {
            return new GpuClockOffsetResult(false, false, true, "nvapi64.dll entry point nvapi_QueryInterface not found.");
        }
    }

    public void Dispose()
    {
        if (!_initialized)
            return;

        _initialized = false;
        _gpuHandle = nint.Zero;
        try { _ = _unload?.Invoke(); }
        catch { }
    }

    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint nvapi_QueryInterface(uint id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int InitializeDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int UnloadDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EnumPhysicalGpusDelegate([Out] nint[] gpuHandles, out uint gpuCount);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetPstates20Delegate(nint gpuHandle, nint pstatesInfo);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetPstates20Delegate(nint gpuHandle, nint pstatesInfo);
}
