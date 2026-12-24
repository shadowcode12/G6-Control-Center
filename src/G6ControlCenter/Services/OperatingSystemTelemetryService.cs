using System.Runtime.InteropServices;
using G6ControlCenter.Models;

namespace G6ControlCenter.Services;

public interface IActivePowerPlanReader
{
    OperatingSystemStatusReading Read();
}

public interface IPrimaryDisplayReader
{
    DisplayStatusReading Read();
}

public sealed class OperatingSystemTelemetryService(
    IActivePowerPlanReader powerPlanReader,
    IPrimaryDisplayReader displayReader)
{
    public OperatingSystemTelemetrySnapshot Read() =>
        new(powerPlanReader.Read(), displayReader.Read());
}

[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct DEVMODEW_DISPLAY_UNION
{
    [FieldOffset(0)]
    public int dmPositionX;
    [FieldOffset(4)]
    public int dmPositionY;
    [FieldOffset(8)]
    public uint dmDisplayOrientation;
    [FieldOffset(12)]
    public uint dmDisplayFixedOutput;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct DEVMODEW
{
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
    public string dmDeviceName;
    public ushort dmSpecVersion;
    public ushort dmDriverVersion;
    public ushort dmSize;
    public ushort dmDriverExtra;
    public uint dmFields;
    public DEVMODEW_DISPLAY_UNION dmDisplayUnion;
    public short dmColor;
    public short dmDuplex;
    public short dmYResolution;
    public short dmTTOption;
    public short dmCollate;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
    public string dmFormName;
    public ushort dmLogPixels;
    public uint dmBitsPerPel;
    public uint dmPelsWidth;
    public uint dmPelsHeight;
    public uint dmDisplayFlags;
    public uint dmDisplayFrequency;
    public uint dmICMMethod;
    public uint dmICMIntent;
    public uint dmMediaType;
    public uint dmDitherType;
    public uint dmReserved1;
    public uint dmReserved2;
    public uint dmPanningWidth;
    public uint dmPanningHeight;
}

public sealed class WindowsActivePowerPlanReader : IActivePowerPlanReader
{
    private const uint ErrorMoreData = 234;
    private const uint MaximumBufferSize = 1024 * 1024;

    public OperatingSystemStatusReading Read()
    {
        IntPtr schemePointer = IntPtr.Zero;
        try
        {
            var status = PowerGetActiveScheme(IntPtr.Zero, out schemePointer);
            if (status != 0 || schemePointer == IntPtr.Zero)
                return Unavailable($"PowerGetActiveScheme failed (0x{status:X8}).");

            var scheme = Marshal.PtrToStructure<Guid>(schemePointer);
            uint bufferSize = 0;
            status = PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref bufferSize);
            if ((status != 0 && status != ErrorMoreData) || bufferSize < sizeof(char) || bufferSize > MaximumBufferSize)
                return Unavailable($"PowerReadFriendlyName size query failed (0x{status:X8}).");

            var buffer = Marshal.AllocHGlobal((int)bufferSize);
            try
            {
                status = PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, buffer, ref bufferSize);
                if (status != 0)
                    return Unavailable($"PowerReadFriendlyName failed (0x{status:X8}).");

                var name = Marshal.PtrToStringUni(buffer)?.TrimEnd('\0');
                return string.IsNullOrWhiteSpace(name)
                    ? Unavailable("Windows returned an empty active power-plan name.")
                    : new OperatingSystemStatusReading(name, "Active power plan · PowerReadFriendlyName", true);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (DllNotFoundException)
        {
            return Unavailable("powrprof.dll is unavailable.");
        }
        catch (EntryPointNotFoundException)
        {
            return Unavailable("The required power-plan API is unavailable.");
        }
        finally
        {
            if (schemePointer != IntPtr.Zero)
                LocalFree(schemePointer);
        }
    }

    private static OperatingSystemStatusReading Unavailable(string detail) =>
        new("N/A", detail, false);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadFriendlyName(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        IntPtr subGroupOfPowerSettingsGuid,
        IntPtr powerSettingGuid,
        IntPtr buffer,
        ref uint bufferSize);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}

public sealed class WindowsPrimaryDisplayReader : IPrimaryDisplayReader
{
    private const int CurrentSettings = -1;

    public DisplayStatusReading Read()
    {
        var mode = new DEVMODEW
        {
            dmDeviceName = new string('\0', 32),
            dmFormName = new string('\0', 32),
            dmSize = (ushort)Marshal.SizeOf<DEVMODEW>()
        };

        try
        {
            if (!EnumDisplaySettings(null, CurrentSettings, ref mode))
                return Unavailable("EnumDisplaySettings did not return the primary display's current mode.");

            var hasResolution = mode.dmPelsWidth is > 0 and <= 100_000 && mode.dmPelsHeight is > 0 and <= 100_000;
            var hasRefreshRate = mode.dmDisplayFrequency is > 0 and <= 1000;
            var resolution = hasResolution ? $"{mode.dmPelsWidth} × {mode.dmPelsHeight}" : "N/A";
            var refreshRate = hasRefreshRate ? $"{mode.dmDisplayFrequency} Hz" : "N/A";
            var detail = hasResolution || hasRefreshRate
                ? "Primary display · EnumDisplaySettings current mode"
                : "Windows did not report a usable resolution or refresh rate.";
            return new DisplayStatusReading(resolution, refreshRate, detail, hasResolution || hasRefreshRate);
        }
        catch (DllNotFoundException)
        {
            return Unavailable("user32.dll is unavailable.");
        }
        catch (EntryPointNotFoundException)
        {
            return Unavailable("EnumDisplaySettings is unavailable.");
        }
    }

    private static DisplayStatusReading Unavailable(string detail) =>
        new("N/A", "N/A", detail, false);

    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettings(string? deviceName, int modeNumber, ref DEVMODEW devMode);
}
