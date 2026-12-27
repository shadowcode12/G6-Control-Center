using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace G6ControlCenter.Services;

public enum DgpuPowerState
{
    Unknown,
    AwakeD0,
    AsleepD3
}

public interface IDgpuPowerStateMonitor
{
    DgpuPowerState QueryPowerState();
}

/// <summary>
/// Queries the NVIDIA PCI device power state via cfgmgr32.dll (DEVPKEY_Device_PowerData)
/// WITHOUT waking a sleeping RTX 4060 from D3 cold/hot sleep on battery.
/// </summary>
public sealed class CfgMgr32DgpuPowerStateMonitor : IDgpuPowerStateMonitor
{
    private const uint CrSuccess = 0;
    private const uint CmGetIdListFilterClass = 0x00000200;
    private const uint CmGetIdListFilterPresent = 0x00000100;
    private const uint DevPropTypeBinary = 3;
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
    private bool _lookupAttempted;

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

    public DgpuPowerState QueryPowerState()
    {
        try
        {
            var devInst = _cachedNvidiaDevInst ?? FindNvidiaDevInst();
            if (devInst is null)
                return DgpuPowerState.Unknown;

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
                _cachedNvidiaDevInst = null;
                _lookupAttempted = false;
                return DgpuPowerState.Unknown;
            }

            return ParseDevicePowerState(buffer.AsSpan(0, (int)Math.Min(propSize, (uint)buffer.Length)));
        }
        catch (DllNotFoundException) { return DgpuPowerState.Unknown; }
        catch (EntryPointNotFoundException) { return DgpuPowerState.Unknown; }
    }

    private uint? FindNvidiaDevInst()
    {
        if (_lookupAttempted)
            return _cachedNvidiaDevInst;

        _lookupAttempted = true;
        var flags = CmGetIdListFilterClass | CmGetIdListFilterPresent;
        if (CM_Get_Device_ID_List_SizeW(out var listLen, DisplayClassGuid, flags) != CrSuccess || listLen <= 1)
            return null;

        var buffer = new char[listLen];
        if (CM_Get_Device_ID_ListW(DisplayClassGuid, buffer, listLen, flags) != CrSuccess)
            return null;

        var ids = new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var nvidiaId = ids.FirstOrDefault(id => id.StartsWith(@"PCI\VEN_10DE", StringComparison.OrdinalIgnoreCase));
        if (nvidiaId is null)
            return null;

        if (CM_Locate_DevNodeW(out var devInst, nvidiaId, 0) == CrSuccess)
        {
            _cachedNvidiaDevInst = devInst;
            return devInst;
        }

        return null;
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
    private static extern uint CM_Get_DevNode_PropertyW(
        uint dnDevInst,
        in DEVPROPKEY propertyKey,
        out uint propertyType,
        [Out] byte[] propertyBuffer,
        ref uint propertyBufferSize,
        uint ulFlags);
}
