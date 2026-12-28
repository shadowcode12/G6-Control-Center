using System.Runtime.InteropServices;

namespace G6ControlCenter.Services;

/// <summary>
/// Checks whether the primary active display target is the laptop's internal panel
/// (LVDS / eDP / Internal) so automatic AC/DC refresh-rate switching never touches
/// external HDMI or DisplayPort monitors.
/// </summary>
public static class InternalDisplayDetector
{
    private const uint QdcOnlyActivePaths = 0x00000002;
    private const uint OutputTechLvds = 6;
    private const uint OutputTechDisplayPortEmbedded = 11;
    private const uint OutputTechInternal = 0x80000000;

    public static bool IsInternalOutputTechnology(uint outputTechnology) =>
        outputTechnology is OutputTechInternal or OutputTechDisplayPortEmbedded or OutputTechLvds;

    public static bool HasExternalDisplayInPaths(ReadOnlySpan<uint> outputTechnologies)
    {
        if (outputTechnologies.Length > 1)
            return true;

        for (var i = 0; i < outputTechnologies.Length; i++)
        {
            if (!IsInternalOutputTechnology(outputTechnologies[i]))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true if any external (non-internal) display is active or multiple displays are connected.
    /// On the G6 KF, HDMI is wired directly to the RTX 4060, so switching to Eco (iGPU-Only) must be blocked.
    /// </summary>
    public static bool HasExternalDisplayConnected()
    {
        try
        {
            var rc = GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount);
            if (rc != 0 || pathCount == 0)
                return false;

            var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
            rc = QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, nint.Zero);
            if (rc != 0 || pathCount == 0)
                return false;

            if (pathCount > 1)
                return true;

            for (var i = 0; i < pathCount; i++)
            {
                if (!IsInternalOutputTechnology(paths[i].targetInfo.outputTechnology))
                    return true;
            }

            return false;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    public static bool IsPrimaryInternalPanel()
    {
        try
        {
            var rc = GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount);
            if (rc != 0 || pathCount == 0)
                return false;

            var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
            rc = QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, nint.Zero);
            if (rc != 0 || pathCount == 0)
                return false;

            // Only allow auto-Hz when the sole/primary active path (at origin 0,0) is the internal laptop panel.
            var primaryCount = 0;
            for (var i = 0; i < pathCount; i++)
            {
                if (IsInternalOutputTechnology(paths[i].targetInfo.outputTechnology))
                    primaryCount++;
            }

            // If an external monitor is the only active display (clamshell / external-only), skip auto-Hz.
            return primaryCount > 0 && pathCount == 1;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_RATIONAL { public uint Numerator; public uint Denominator; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_SOURCE_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public DISPLAYCONFIG_RATIONAL refreshRate;
        public uint scanLineOrdering;
        [MarshalAs(UnmanagedType.Bool)]
        public bool targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_INFO
    {
        public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
        public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct DISPLAYCONFIG_MODE_INFO { }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray,
        nint currentTopologyId);
}
