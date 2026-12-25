using System.ComponentModel;
using System.Runtime.InteropServices;

namespace G6ControlCenter.Services;

public sealed class WindowsDisplayControlBackend : IDisplayControlBackend
{
    private const int CurrentSettings = -1;
    private const uint DmDisplayFrequency = 0x00400000;
    private const uint CdsUpdateRegistry = 0x00000001;
    private const uint CdsTest = 0x00000002;

    public DisplayMode GetCurrentMode() => ToDisplayMode(ReadMode(CurrentSettings));

    public IReadOnlyList<DisplayMode> EnumerateModes()
    {
        var modes = new List<DisplayMode>();
        for (var index = 0; ; index++)
        {
            try
            {
                modes.Add(ToDisplayMode(ReadMode(index)));
            }
            catch (Win32Exception)
            {
                break;
            }
        }
        return modes;
    }

    public int TestRefreshRate(uint refreshRate) => ChangeRefreshRate(refreshRate, CdsTest);

    public int ApplyRefreshRate(uint refreshRate) => ChangeRefreshRate(refreshRate, CdsUpdateRegistry);

    private static int ChangeRefreshRate(uint refreshRate, uint flags)
    {
        var mode = ReadMode(CurrentSettings);
        mode.dmFields = DmDisplayFrequency;
        mode.dmDisplayFrequency = refreshRate;
        return ChangeDisplaySettingsEx(null, ref mode, IntPtr.Zero, flags, IntPtr.Zero);
    }

    private static DEVMODEW ReadMode(int modeNumber)
    {
        var mode = new DEVMODEW
        {
            dmDeviceName = new string('\0', 32),
            dmFormName = new string('\0', 32),
            dmSize = (ushort)Marshal.SizeOf<DEVMODEW>()
        };
        if (!EnumDisplaySettings(null, modeNumber, ref mode))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "EnumDisplaySettingsW could not read a display mode.");
        return mode;
    }

    private static DisplayMode ToDisplayMode(DEVMODEW mode) =>
        new(mode.dmPelsWidth, mode.dmPelsHeight, mode.dmBitsPerPel, mode.dmDisplayFrequency);

    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettings(string? deviceName, int modeNumber, ref DEVMODEW devMode);

    [DllImport("user32.dll", EntryPoint = "ChangeDisplaySettingsExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int ChangeDisplaySettingsEx(
        string? deviceName,
        ref DEVMODEW devMode,
        IntPtr window,
        uint flags,
        IntPtr parameter);
}
