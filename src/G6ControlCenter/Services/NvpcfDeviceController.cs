using System.Runtime.InteropServices;

namespace G6ControlCenter.Services;

public interface INvpcfDeviceController
{
    bool DisableNvpcf();
    bool EnableNvpcf();
    bool ReenumeratePcieBus();
}

/// <summary>
/// Pure Win32 cfgmgr32.dll controller for the NVIDIA Platform Controllers and Framework
/// node (ACPI\NVDA0820\NPCF) and root PCIe bus re-enumeration.
/// Zero OEM binaries, zero WinRing0, System32-safe DLL imports.
/// </summary>
public sealed class CfgMgr32NvpcfDeviceController : INvpcfDeviceController
{
    public const string NvpcfDeviceInstanceId = @"ACPI\NVDA0820\NPCF";

    private const uint CrSuccess = 0x00000000;
    private const uint CrNoSuchDevnode = 0x0000000D;
    private const uint CmLocateDevnodeNormal = 0x00000000;

    public bool DisableNvpcf()
    {
        try
        {
            var locateRc = CM_Locate_DevNodeW(out var devInst, NvpcfDeviceInstanceId, CmLocateDevnodeNormal);
            if (locateRc == CrNoSuchDevnode)
                return true; // Device already absent — treat gracefully.

            if (locateRc != CrSuccess)
                return false;

            var disableRc = CM_Disable_DevNode(devInst, 0);
            return disableRc is CrSuccess or CrNoSuchDevnode;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    public bool EnableNvpcf()
    {
        try
        {
            var locateRc = CM_Locate_DevNodeW(out var devInst, NvpcfDeviceInstanceId, CmLocateDevnodeNormal);
            if (locateRc == CrNoSuchDevnode)
                return true; // Device absent on this hardware — treat gracefully.

            if (locateRc != CrSuccess)
                return false;

            return CM_Enable_DevNode(devInst, 0) == CrSuccess;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    public bool ReenumeratePcieBus()
    {
        try
        {
            var locateRc = CM_Locate_DevNodeW(out var rootDevInst, null, CmLocateDevnodeNormal);
            if (locateRc != CrSuccess)
                return false;

            return CM_Reenumerate_DevNode(rootDevInst, 0) == CrSuccess;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string? pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Disable_DevNode(uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Enable_DevNode(uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Reenumerate_DevNode(uint dnDevInst, uint ulFlags);
}
