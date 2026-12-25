using System.ComponentModel;
using System.Runtime.InteropServices;

namespace G6ControlCenter.Services;

public sealed class WindowsPowerPlanControlBackend : IPowerPlanControlBackend
{
    private const uint AccessScheme = 16;
    private const uint ErrorMoreData = 234;
    private const uint ErrorNoMoreItems = 259;
    private const uint MaximumEnumerationBufferBytes = 1024 * 1024;
    private readonly IPowerPlanNativeMethods _nativeMethods;

    public WindowsPowerPlanControlBackend()
        : this(new WindowsPowerPlanNativeMethods())
    {
    }

    internal WindowsPowerPlanControlBackend(IPowerPlanNativeMethods nativeMethods)
    {
        _nativeMethods = nativeMethods;
    }

    public IReadOnlyList<PowerPlan> EnumeratePowerPlans()
    {
        var plans = new List<PowerPlan>();
        for (uint index = 0; ; index++)
        {
            var bufferSize = (uint)Marshal.SizeOf<Guid>();
            var buffer = Marshal.AllocHGlobal((int)bufferSize);
            try
            {
                var status = _nativeMethods.PowerEnumerate(
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, AccessScheme, index, buffer, ref bufferSize);
                if (status == ErrorMoreData)
                {
                    if (bufferSize < Marshal.SizeOf<Guid>() || bufferSize > MaximumEnumerationBufferBytes)
                        throw new InvalidOperationException("PowerEnumerate returned an invalid power-scheme buffer size.");

                    Marshal.FreeHGlobal(buffer);
                    buffer = IntPtr.Zero;
                    buffer = Marshal.AllocHGlobal((int)bufferSize);
                    var allocatedSize = bufferSize;
                    status = _nativeMethods.PowerEnumerate(
                        IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, AccessScheme, index, buffer, ref allocatedSize);
                    bufferSize = allocatedSize;
                }
                if (status == ErrorNoMoreItems)
                    break;
                EnsureSuccess(status, "PowerEnumerate");
                if (bufferSize < Marshal.SizeOf<Guid>())
                    throw new InvalidOperationException("PowerEnumerate returned an incomplete power-scheme GUID.");

                var id = Marshal.PtrToStructure<Guid>(buffer);
                plans.Add(new PowerPlan(id, ReadFriendlyName(id)));
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(buffer);
            }
        }
        return plans;
    }

    public Guid GetActivePowerPlan()
    {
        var status = PowerGetActiveScheme(IntPtr.Zero, out var activeScheme);
        if (status != 0)
        {
            if (activeScheme != IntPtr.Zero)
                LocalFree(activeScheme);
            throw new Win32Exception((int)status, "PowerGetActiveScheme failed.");
        }
        if (activeScheme == IntPtr.Zero)
            throw new InvalidOperationException("PowerGetActiveScheme returned no active scheme GUID.");
        try
        {
            return Marshal.PtrToStructure<Guid>(activeScheme);
        }
        finally
        {
            LocalFree(activeScheme);
        }
    }

    public void SetActivePowerPlan(Guid planId)
    {
        var status = PowerSetActiveScheme(IntPtr.Zero, ref planId);
        EnsureSuccess(status, "PowerSetActiveScheme");
    }

    private string ReadFriendlyName(Guid planId)
        => PowerPlanFriendlyNameReader.Read(planId, _nativeMethods) ?? planId.ToString("D");

    private static void EnsureSuccess(uint status, string api)
    {
        if (status != 0)
            throw new Win32Exception((int)status, $"{api} failed.");
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
