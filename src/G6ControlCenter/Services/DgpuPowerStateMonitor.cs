using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace G6ControlCenter.Services;

/// <summary>
/// Hardware PCI power state reported by cfgmgr32.dll without waking the dGPU.
/// </summary>
public enum DgpuPowerState
{
    Unknown,
    AwakeD0,
    AsleepD3,
    HardwareGated
}

/// <summary>
/// Explicit 4-state UI representation for Dashboard and GPU views.
/// Ensures AwakePausedOnBattery never renders "Sleeping (D3)" or "Zero Power Draw".
/// </summary>
public enum GpuUiState
{
    Active,
    AwakePausedOnBattery,
    AsleepD3,
    HardwareGated
}

public interface IDgpuPowerStateMonitor
{
    DgpuPowerState QueryPowerState();
    void InvalidateCache() { }
}

/// <summary>
/// Queries the NVIDIA PCI device power state via cfgmgr32.dll
/// (CM_Get_DevNode_Status + DEVPKEY_Device_PowerData)
/// WITHOUT waking a sleeping or hardware-gated RTX 4060.
/// </summary>
public sealed class CfgMgr32DgpuPowerStateMonitor : IDgpuPowerStateMonitor
{
    public const uint CrSuccess = 0x00000000;
    public const uint CrNoSuchDevnode = 0x0000000D;
    public const uint CmProbDisabled = 22;          // 0x16 (cfg.h)
    public const uint CmProbHardwareDisabled = 29;  // 0x1D (cfg.h)
    public const uint CmProbPhantom = 45;           // 0x2D (cfg.h)
    public const uint DnHasProblem = 0x00000400;

    private const uint CmGetIdListFilterClass = 0x00000200;
    private const uint CmGetIdListFilterPresent = 0x00000100;
    private const uint DevPropTypeBinary = 3;
    private const uint DnStarted = 0x00000008;
    private const int PowerDeviceD0 = 1;
    private const int PowerDeviceD3 = 4;

    // PCI Display Controller class GUID: {4d36e968-e325-11ce-bfc1-08002be10318}
    private static readonly string DisplayClassGuid = "{4d36e968-e325-11ce-bfc1-08002be10318}";

    // DEVPKEY_Device_PowerData = {A45C254E-DF1C-4EFD-8020-67D146A850E0}, 32
    private static readonly DEVPROPKEY DevpkeyDevicePowerData = new()
    {
        fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
        pid = 32
    };

    private uint? _cachedNvidiaDevInst;

    public static bool IsHardwareGatedProblem(uint problemNumber) =>
        problemNumber is CmProbPhantom or CmProbHardwareDisabled or CmProbDisabled;

    public static DgpuPowerState ParseDevicePowerState(ReadOnlySpan<byte> powerData)
    {
        // CM_POWER_DATA starts with uint PD_Size (offset 0), then DEVICE_POWER_STATE PD_MostRecentPowerState (offset 4).
        if (powerData.Length < 8)
            return DgpuPowerState.Unknown;

        var mostRecent = BinaryPrimitives.ReadInt32LittleEndian(powerData.Slice(4, 4));
        return mostRecent switch
        {
            PowerDeviceD0 => DgpuPowerState.AwakeD0,
            PowerDeviceD3 => DgpuPowerState.AsleepD3,
            _ => DgpuPowerState.Unknown
        };
    }

    public static DgpuPowerState ClassifyDevNodeStatus(
        uint statusRc,
        uint devNodeStatus,
        uint problemNumber,
        bool hasPhantomNvidiaNode)
    {
        if (statusRc == CrNoSuchDevnode)
            return hasPhantomNvidiaNode ? DgpuPowerState.HardwareGated : DgpuPowerState.Unknown;

        if (statusRc == CrSuccess)
        {
            if (IsHardwareGatedProblem(problemNumber))
                return DgpuPowerState.HardwareGated;
        }

        _ = devNodeStatus;
        return DgpuPowerState.Unknown;
    }

    public void InvalidateCache() => _cachedNvidiaDevInst = null;

    public static DgpuPowerState FallbackFromStartedStatus(
        uint devNodeStatus,
        uint problemNumber,
        DgpuPowerState parsedPowerData)
    {
        if (parsedPowerData is DgpuPowerState.AwakeD0 or DgpuPowerState.AsleepD3)
            return parsedPowerData;

        if ((devNodeStatus & DnStarted) != 0 && !IsHardwareGatedProblem(problemNumber))
            return DgpuPowerState.AwakeD0;

        return DgpuPowerState.Unknown;
    }

    public static DgpuPowerState ClassifyInitialDiscovery(bool hasPresentNvidiaNode, bool hasPhantomNvidiaNode) =>
        !hasPresentNvidiaNode && hasPhantomNvidiaNode
            ? DgpuPowerState.HardwareGated
            : DgpuPowerState.Unknown;

    public DgpuPowerState QueryPowerState()
    {
        try
        {
            var devInst = _cachedNvidiaDevInst;
            if (devInst is null)
            {
                devInst = FindNvidiaDevInst(presentOnly: true);
                if (devInst is null)
                {
                    var hasPhantom = FindNvidiaDeviceId(presentOnly: false) is not null;
                    return ClassifyInitialDiscovery(hasPresentNvidiaNode: false, hasPhantomNvidiaNode: hasPhantom);
                }

                _cachedNvidiaDevInst = devInst;
            }

            var statusRc = CM_Get_DevNode_Status(out var devStatus, out var problemNumber, devInst.Value, 0);
            if (statusRc == CrNoSuchDevnode)
            {
                // The cached devInst vanished (e.g. OEM switched to Power Saving or re-enumerated on wake).
                _cachedNvidiaDevInst = null;
                var rediscovered = FindNvidiaDevInst(presentOnly: true);
                if (rediscovered is null)
                {
                    var hasPhantom = FindNvidiaDeviceId(presentOnly: false) is not null;
                    return ClassifyDevNodeStatus(CrNoSuchDevnode, 0, 0, hasPhantom);
                }

                _cachedNvidiaDevInst = rediscovered;
                devInst = rediscovered;
                statusRc = CM_Get_DevNode_Status(out devStatus, out problemNumber, devInst.Value, 0);
            }

            var statusClass = ClassifyDevNodeStatus(
                statusRc,
                devStatus,
                problemNumber,
                hasPhantomNvidiaNode: statusRc == CrNoSuchDevnode && FindNvidiaDeviceId(presentOnly: false) is not null);
            if (statusClass == DgpuPowerState.HardwareGated)
            {
                // Clear cache so we re-discover immediately once the OEM switches the dGPU back on.
                _cachedNvidiaDevInst = null;
                return DgpuPowerState.HardwareGated;
            }

            if (statusRc != CrSuccess)
            {
                _cachedNvidiaDevInst = null;
                return DgpuPowerState.Unknown;
            }

            uint propType = 0;
            uint propSize = 64;
            var buffer = new byte[64];
            var rc = CM_Get_DevNode_PropertyW(
                devInst.Value,
                in DevpkeyDevicePowerData,
                out propType,
                buffer,
                ref propSize,
                0);
            if (rc != CrSuccess || propType != DevPropTypeBinary)
            {
                if (rc != CrSuccess)
                    _cachedNvidiaDevInst = null;
                return FallbackFromStartedStatus(devStatus, problemNumber, DgpuPowerState.Unknown);
            }

            var parsed = ParseDevicePowerState(buffer.AsSpan(0, (int)Math.Min(propSize, (uint)buffer.Length)));
            return FallbackFromStartedStatus(devStatus, problemNumber, parsed);
        }
        catch (DllNotFoundException) { return DgpuPowerState.Unknown; }
        catch (EntryPointNotFoundException) { return DgpuPowerState.Unknown; }
    }

    private static uint? FindNvidiaDevInst(bool presentOnly)
    {
        var nvidiaId = FindNvidiaDeviceId(presentOnly);
        if (nvidiaId is null)
            return null;

        return CM_Locate_DevNodeW(out var devInst, nvidiaId, 0) == CrSuccess
            ? devInst
            : null;
    }

    private static string? FindNvidiaDeviceId(bool presentOnly)
    {
        var flags = presentOnly
            ? CmGetIdListFilterClass | CmGetIdListFilterPresent
            : CmGetIdListFilterClass;

        if (CM_Get_Device_ID_List_SizeW(out var listLen, DisplayClassGuid, flags) != CrSuccess || listLen <= 1)
            return null;

        var buffer = new char[listLen];
        if (CM_Get_Device_ID_ListW(DisplayClassGuid, buffer, listLen, flags) != CrSuccess)
            return null;

        var ids = new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return ids.FirstOrDefault(id => id.StartsWith(@"PCI\VEN_10DE", StringComparison.OrdinalIgnoreCase));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint pulLen, string? pszFilter, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_ID_ListW(string? pszFilter, [Out] char[] buffer, uint bufferLen, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string? pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_Status(
        out uint pulStatus,
        out uint pulProblemNumber,
        uint dnDevInst,
        uint ulFlags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_PropertyW(
        uint dnDevInst,
        in DEVPROPKEY propertyKey,
        out uint propertyType,
        [Out] byte[] propertyBuffer,
        ref uint propertyBufferSize,
        uint ulFlags);
}
