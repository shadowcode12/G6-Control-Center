using System.Runtime.InteropServices;
using G6ControlCenter.Core.Capabilities;
using G6ControlCenter.Core.Models;

namespace G6ControlCenter.Providers.WmiPdh;

public sealed class PdhPerformanceCounter : IPdhPerformanceCounter
{
    private const uint PdhFormatDouble = 0x00000200;
    private const uint PdhStatusValidData = 0;
    private const uint PdhStatusNewData = 1;
    private const string CounterPath = @"\Processor Information(_Total)\% Processor Performance";

    private readonly IntPtr _query;
    private readonly IntPtr _counter;
    private readonly string? _initializationError;
    private bool _disposed;

    public PdhPerformanceCounter()
    {
        try
        {
            var status = PdhOpenQueryW(IntPtr.Zero, UIntPtr.Zero, out _query);
            if (status != 0)
            {
                _initializationError = $"PDH query initialization failed (0x{status:X8}).";
                return;
            }

            status = PdhAddEnglishCounterW(_query, CounterPath, UIntPtr.Zero, out _counter);
            if (status != 0)
            {
                _initializationError = $"Processor Performance counter unavailable (0x{status:X8}).";
                return;
            }

        }
        catch (DllNotFoundException)
        {
            _initializationError = "PDH telemetry unavailable: pdh.dll was not found.";
        }
        catch (EntryPointNotFoundException)
        {
            _initializationError = "PDH telemetry unavailable: a required counter API was not found.";
        }
    }

    public TelemetryReading Read()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_initializationError is not null)
            return new(null, "%", ProviderAvailability.Unavailable, _initializationError);

        try
        {
            var status = PdhCollectQueryData(_query);
            if (status != 0)
                return new(null, "%", ProviderAvailability.Unavailable, $"PDH sample failed (0x{status:X8}).");

            status = PdhGetFormattedCounterValue(_counter, PdhFormatDouble, out _, out var value);
            if (status != 0)
                return new(null, "%", ProviderAvailability.Unavailable, $"PDH formatted value unavailable (0x{status:X8}).");

            if (value.CStatus is not (PdhStatusValidData or PdhStatusNewData) ||
                !double.IsFinite(value.DoubleValue) ||
                value.DoubleValue <= 0 ||
                value.DoubleValue > 300)
            {
                return new(null, "%", ProviderAvailability.Sampling, "Zero or invalid Processor Performance sample; display as N/A.");
            }

            return new(value.DoubleValue, "%", ProviderAvailability.Available, CounterPath);
        }
        catch (DllNotFoundException)
        {
            return new(null, "%", ProviderAvailability.Unavailable, "PDH telemetry unavailable: pdh.dll was not found.");
        }
        catch (EntryPointNotFoundException)
        {
            return new(null, "%", ProviderAvailability.Unavailable, "PDH telemetry unavailable: a required counter API was not found.");
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_query == IntPtr.Zero)
            return;

        var status = PdhCloseQuery(_query);
        if (status != 0)
            throw new InvalidOperationException($"PDH query cleanup failed (0x{status:X8}).");
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct PdhFormattedCounterValue
    {
        [FieldOffset(0)]
        public uint CStatus;

        [FieldOffset(8)]
        public double DoubleValue;
    }

    [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhOpenQueryW(IntPtr dataSource, UIntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddEnglishCounterW(
        IntPtr query,
        string fullCounterPath,
        UIntPtr userData,
        out IntPtr counter);

    [DllImport("pdh.dll", EntryPoint = "PdhCollectQueryData", ExactSpelling = true)]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterValue", ExactSpelling = true)]
    private static extern uint PdhGetFormattedCounterValue(
        IntPtr counter,
        uint format,
        out uint counterType,
        out PdhFormattedCounterValue value);

    [DllImport("pdh.dll", EntryPoint = "PdhCloseQuery", ExactSpelling = true)]
    private static extern uint PdhCloseQuery(IntPtr query);
}
