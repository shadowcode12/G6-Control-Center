using System.Runtime.InteropServices;

namespace G6ControlCenter.Services;

internal interface IPowerPlanNativeMethods
{
    uint PowerEnumerate(
        IntPtr RootPowerKey,
        IntPtr SchemeGuid,
        IntPtr SubGroupOfPowerSettingsGuid,
        uint AccessFlags,
        uint Index,
        IntPtr Buffer,
        ref uint BufferSize);

    uint PowerReadFriendlyName(
        IntPtr RootPowerKey,
        ref Guid SchemeGuid,
        IntPtr SubGroupOfPowerSettingsGuid,
        IntPtr PowerSettingGuid,
        IntPtr Buffer,
        ref uint BufferSize);
}

internal sealed class WindowsPowerPlanNativeMethods : IPowerPlanNativeMethods
{
    public uint PowerEnumerate(
        IntPtr RootPowerKey,
        IntPtr SchemeGuid,
        IntPtr SubGroupOfPowerSettingsGuid,
        uint AccessFlags,
        uint Index,
        IntPtr Buffer,
        ref uint BufferSize) =>
        PowerEnumerateNative(
            RootPowerKey, SchemeGuid, SubGroupOfPowerSettingsGuid, AccessFlags, Index, Buffer, ref BufferSize);

    public uint PowerReadFriendlyName(
        IntPtr RootPowerKey,
        ref Guid SchemeGuid,
        IntPtr SubGroupOfPowerSettingsGuid,
        IntPtr PowerSettingGuid,
        IntPtr Buffer,
        ref uint BufferSize) =>
        PowerReadFriendlyNameNative(
            RootPowerKey, ref SchemeGuid, SubGroupOfPowerSettingsGuid, PowerSettingGuid, Buffer, ref BufferSize);

    [DllImport("powrprof.dll", EntryPoint = "PowerEnumerate", ExactSpelling = true)]
    private static extern uint PowerEnumerateNative(
        IntPtr RootPowerKey,
        IntPtr SchemeGuid,
        IntPtr SubGroupOfPowerSettingsGuid,
        uint AccessFlags,
        uint Index,
        IntPtr Buffer,
        ref uint BufferSize);

    [DllImport("powrprof.dll", EntryPoint = "PowerReadFriendlyName", ExactSpelling = true)]
    private static extern uint PowerReadFriendlyNameNative(
        IntPtr RootPowerKey,
        ref Guid SchemeGuid,
        IntPtr SubGroupOfPowerSettingsGuid,
        IntPtr PowerSettingGuid,
        IntPtr Buffer,
        ref uint BufferSize);
}

internal static class PowerPlanFriendlyNameReader
{
    private const uint ErrorMoreData = 234;
    private const uint MaximumBufferSize = 1024 * 1024;

    public static string? Read(Guid schemeGuid, IPowerPlanNativeMethods nativeMethods)
    {
        uint bufferSize = 0;
        var status = nativeMethods.PowerReadFriendlyName(
            IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref bufferSize);
        if ((status != 0 && status != ErrorMoreData) ||
            bufferSize < sizeof(char) ||
            bufferSize > MaximumBufferSize)
            return null;

        var buffer = Marshal.AllocHGlobal((int)bufferSize);
        try
        {
            var allocatedSize = bufferSize;
            status = nativeMethods.PowerReadFriendlyName(
                IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, buffer, ref allocatedSize);
            if (status != 0 || allocatedSize > bufferSize || allocatedSize < sizeof(char))
                return null;

            var name = Marshal.PtrToStringUni(buffer)?.TrimEnd('\0');
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
