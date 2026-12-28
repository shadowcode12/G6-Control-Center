using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;

namespace G6ControlCenter.Services;

public interface IWinKeyHookBackend
{
    bool Install(out nint handle);
    void Uninstall(nint handle);
}

/// <summary>
/// Opt-in WH_KEYBOARD_LL hook suppressing VK_LWIN / VK_RWIN strictly while enabled.
/// Always unhooks on disable or Dispose() so the Windows key can never remain stuck.
/// </summary>
public sealed class WinKeyLockService : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const int VkLWin = 0x5B;
    private const int VkRWin = 0x5C;

    private readonly IWinKeyHookBackend _backend;
    private readonly object _gate = new();
    private nint _hookHandle;
    private bool _isLocked;
    private bool _disposed;

    public WinKeyLockService(IWinKeyHookBackend? backend = null)
    {
        _backend = backend ?? new NativeWinKeyHookBackend();
    }

    public bool IsLocked { get { lock (_gate) return _isLocked; } }

    public bool SetLocked(bool locked)
    {
        lock (_gate)
        {
            if (_disposed)
                return false;

            if (locked == _isLocked)
                return true;

            if (locked)
            {
                if (_backend.Install(out var handle))
                {
                    _hookHandle = handle;
                    _isLocked = true;
                    return true;
                }

                return false;
            }

            if (_hookHandle != nint.Zero)
            {
                _backend.Uninstall(_hookHandle);
                _hookHandle = nint.Zero;
            }
            _isLocked = false;
            return true;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_hookHandle != nint.Zero)
            {
                _backend.Uninstall(_hookHandle);
                _hookHandle = nint.Zero;
            }
            _isLocked = false;
        }
    }

    private sealed class NativeWinKeyHookBackend : IWinKeyHookBackend
    {
        private LowLevelKeyboardProc? _proc;

        public bool Install(out nint handle)
        {
            _proc = HookCallback;
            using var curProcess = Process.GetCurrentProcess();
            using var curModule = curProcess.MainModule;
            var modHandle = curModule is not null ? GetModuleHandleW(curModule.ModuleName) : nint.Zero;
            handle = SetWindowsHookExW(WhKeyboardLl, _proc, modHandle, 0);
            return handle != nint.Zero;
        }

        public void Uninstall(nint handle)
        {
            if (handle != nint.Zero)
                _ = UnhookWindowsHookEx(handle);
            _proc = null;
        }

        private static nint HookCallback(int nCode, nint wParam, nint lParam)
        {
            if (nCode >= 0)
            {
                var msg = wParam.ToInt32();
                if (msg is WmKeyDown or WmKeyUp or WmSysKeyDown or WmSysKeyUp)
                {
                    var vkCode = Marshal.ReadInt32(lParam);
                    if (vkCode is VkLWin or VkRWin)
                        return 1; // Suppress Windows key
                }
            }

            return CallNextHookEx(nint.Zero, nCode, wParam, lParam);
        }

        private delegate nint LowLevelKeyboardProc(int nCode, nint wParam, nint lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, nint hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(nint hhk);

        [DllImport("user32.dll")]
        private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint GetModuleHandleW(string? lpModuleName);
    }
}

public interface IDeviceQuickControlsService : IDisposable
{
    int? GetScreenBrightness();
    bool SetScreenBrightness(int percent);
    (int VolumePercent, bool IsMuted)? GetMasterAudio();
    bool SetMasterVolume(int percent);
    bool SetMasterMute(bool muted);
    bool IsWinKeyLocked { get; }
    bool SetWinKeyLock(bool locked);
    void OpenNightLightSettings();
}

/// <summary>
/// Pure Win32/COM/WMI on-demand Quick Device Controls (zero vendor DLLs, zero polling):
/// - Screen Brightness (WmiMonitorBrightnessMethods, on-demand only)
/// - Master Volume &amp; Mute (CoreAudio IAudioEndpointVolume COM)
/// - Windows Key Lock (WinKeyLockService WH_KEYBOARD_LL)
/// - Night Light shortcut (ms-settings:nightlight)
/// </summary>
public sealed class DeviceQuickControlsService : IDeviceQuickControlsService
{
    private readonly WinKeyLockService _winKeyLock;

    public DeviceQuickControlsService(WinKeyLockService? winKeyLock = null)
    {
        _winKeyLock = winKeyLock ?? new WinKeyLockService();
    }

    public bool IsWinKeyLocked => _winKeyLock.IsLocked;

    public int? GetScreenBrightness()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
            using var results = searcher.Get();
            foreach (ManagementBaseObject obj in results)
            {
                using (obj)
                    return Math.Clamp(Convert.ToInt32(obj["CurrentBrightness"]), 0, 100);
            }
        }
        catch
        {
            // External monitor or unsupported host
        }
        return null;
    }

    public bool SetScreenBrightness(int percent)
    {
        var clamped = (byte)Math.Clamp(percent, 0, 100);
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM WmiMonitorBrightnessMethods");
            using var results = searcher.Get();
            foreach (ManagementObject mObj in results)
            {
                using (mObj)
                {
                    _ = mObj.InvokeMethod("WmiSetBrightness", [1u, clamped]);
                    return true;
                }
            }
        }
        catch
        {
            // Unsupported display
        }
        return false;
    }

    public (int VolumePercent, bool IsMuted)? GetMasterAudio()
    {
        try
        {
            var volume = GetEndpointVolume();
            if (volume is null)
                return null;
            try
            {
                if (volume.GetMasterVolumeLevelScalar(out var scalar) != 0 || !float.IsFinite(scalar))
                    return null;
                var muted = volume.GetMute(out var rawMuted) == 0 && rawMuted;
                return ((int)Math.Clamp(Math.Round(scalar * 100.0f), 0, 100), muted);
            }
            finally
            {
                Marshal.ReleaseComObject(volume);
            }
        }
        catch
        {
            return null;
        }
    }

    public bool SetMasterVolume(int percent)
    {
        var clamped = Math.Clamp(percent, 0, 100) / 100.0f;
        try
        {
            var volume = GetEndpointVolume();
            if (volume is null)
                return false;
            try
            {
                var ctx = Guid.Empty;
                return volume.SetMasterVolumeLevelScalar(clamped, ref ctx) == 0;
            }
            finally
            {
                Marshal.ReleaseComObject(volume);
            }
        }
        catch
        {
            return false;
        }
    }

    public bool SetMasterMute(bool muted)
    {
        try
        {
            var volume = GetEndpointVolume();
            if (volume is null)
                return false;
            try
            {
                var ctx = Guid.Empty;
                return volume.SetMute(muted, ref ctx) == 0;
            }
            finally
            {
                Marshal.ReleaseComObject(volume);
            }
        }
        catch
        {
            return false;
        }
    }

    public bool SetWinKeyLock(bool locked) => _winKeyLock.SetLocked(locked);

    public void OpenNightLightSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:nightlight") { UseShellExecute = true });
        }
        catch
        {
            // Best-effort settings launch
        }
    }

    public void Dispose() => _winKeyLock.Dispose();

    private static IAudioEndpointVolume? GetEndpointVolume()
    {
        var enumeratorType = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"));
        if (enumeratorType is null)
            return null;

        var enumerator = (IMMDeviceEnumerator?)Activator.CreateInstance(enumeratorType);
        if (enumerator is null)
            return null;
        try
        {
            const int eRender = 0;
            const int eConsole = 0;
            const int eMultimedia = 1;

            var hr = enumerator.GetDefaultAudioEndpoint(eRender, eConsole, out var device);
            if (hr != 0 || device is null)
                hr = enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out device);
            if (hr != 0 || device is null)
                return null;
            try
            {
                var iid = typeof(IAudioEndpointVolume).GUID;
                if (device.Activate(ref iid, 23 /* CLSCTX_ALL */, nint.Zero, out var obj) != 0 || obj is null)
                    return null;
                return (IAudioEndpointVolume)obj;
            }
            finally
            {
                Marshal.ReleaseComObject(device);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
        }
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out nint ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? ppEndpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, nint pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(nint pNotify);
        [PreserveSig] int UnregisterControlChangeNotify(nint pNotify);
        [PreserveSig] int GetChannelCount(out uint pnChannelCount);
        [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
        [PreserveSig] int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }
}
