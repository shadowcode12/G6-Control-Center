using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using G6ControlCenter.Models;
using G6ControlCenter.Security;

namespace G6ControlCenter.Services;

public enum Clv0001ProviderStatus
{
    Available,
    AccessDenied,
    Unavailable
}

public sealed record Clv0001TelemetryProviderSnapshot(
    Clv0001ProviderStatus Status,
    string StatusMessage,
    Clv0001SensorSnapshot? Sensors);

public sealed class Clv0001ReadOnlyTelemetryProvider : IDisposable, IClv0001FanControlChannel, IClv0001SystemControlChannel
{
    private const uint CmGetDeviceInterfaceListPresent = 0;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint ErrorAccessDenied = 5;
    private const uint ErrorIoPending = 997;
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 258;
    private const uint WaitFailed = 0xFFFFFFFF;
    private const uint Infinite = 0xFFFFFFFF;
    private static readonly Guid InterfaceClassGuid = new("86994c74-ad43-4812-b7e7-0c420b5c5fd7");
    private static readonly TimeSpan IoctlTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly string DiagnosticPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "G6ControlCenter",
        "Logs",
        "startup.log");

    private readonly object _gate = new();
    private readonly SemaphoreSlim _ecBusLock = new(1, 1);
    private SafeFileHandle? _deviceHandle;
    private Clv0001ProviderStatus? _lastLoggedStatus;
    private bool _deviceHandleCanWrite;
    private bool _disposed;
    private readonly string? _writeBlockReason;
    private readonly IDgpuOffStateStore _offStateStore;

    public Clv0001ReadOnlyTelemetryProvider(
        IDgpuOffStateStore? dgpuOffStateStore = null,
        Func<string?>? writeBlockReasonOverride = null)
    {
        _offStateStore = dgpuOffStateStore ?? new FileDgpuOffStateStore();
        _writeBlockReason = writeBlockReasonOverride is not null
            ? writeBlockReasonOverride()
            : HardwareModelGate.GetBlockReasonForThisMachine();
    }

    string? IClv0001FanControlChannel.WriteBlockReason => _writeBlockReason;

    bool IClv0001FanControlChannel.HasWriteAccess
    {
        get
        {
            lock (_gate)
                return _writeBlockReason is null && !_disposed && _deviceHandleCanWrite &&
                       _deviceHandle is { IsInvalid: false, IsClosed: false };
        }
    }

    bool IClv0001SystemControlChannel.HasWriteAccess => ((IClv0001FanControlChannel)this).HasWriteAccess;
    string? IClv0001SystemControlChannel.WriteBlockReason => _writeBlockReason;
    public SemaphoreSlim EcBusLock => _ecBusLock;
    SemaphoreSlim? IClv0001SystemControlChannel.EcBusLock => _ecBusLock;

    public Clv0001TelemetryProviderSnapshot ReadSnapshot()
    {
        _ecBusLock.Wait();
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                try
                {
                    var result = ReadCommandLocked(Clv0001TelemetryPacketParser.ReadOnlyCommandId);
                    if (!result.Succeeded)
                        return SetState(result.Status, result.Message, null);

                    if (result.Payload is null ||
                        !Clv0001TelemetryPacketParser.TryParseTelemetryPayload(result.Payload, out var sensors))
                    {
                        return SetState(
                            Clv0001ProviderStatus.Unavailable,
                            "CLV0001 returned an invalid or incomplete telemetry packet.",
                            null);
                    }

                    return SetState(
                        Clv0001ProviderStatus.Available,
                        "Available · CPU/GPU Fans & Temp",
                        sensors);
                }
                catch (Exception ex) when (
                    ex is DllNotFoundException or EntryPointNotFoundException or Win32Exception or
                        IOException or InvalidOperationException or OverflowException)
                {
                    _deviceHandle?.Dispose();
                    _deviceHandle = null;
                    _deviceHandleCanWrite = false;
                    return SetState(
                        Clv0001ProviderStatus.Unavailable,
                        $"CLV0001 telemetry failed: {ex.GetType().Name}: {ex.Message}",
                        null);
                }
            }
        }
        finally
        {
            _ecBusLock.Release();
        }
    }

    Clv0001IoctlResult IClv0001FanControlChannel.ReadCommand(int commandId)
    {
        var input = Clv0001TelemetryPacketParser.BuildReadOnlyDsmInput(commandId);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                return ReadCommandLocked(commandId, input);
            }
            catch (Exception ex) when (
                ex is DllNotFoundException or EntryPointNotFoundException or Win32Exception or
                    IOException or InvalidOperationException or OverflowException)
            {
                CloseDeviceHandle();
                return new Clv0001IoctlResult(
                    ex is Win32Exception { NativeErrorCode: 5 }
                        ? Clv0001ProviderStatus.AccessDenied
                        : Clv0001ProviderStatus.Unavailable,
                    $"CLV0001 read command failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    Clv0001IoctlResult IClv0001FanControlChannel.SetFanMode(Clv0001FanMode mode) =>
        ExecuteWrite(Clv0001FanControlPacketBuilder.SetFanCommandId,
            Clv0001FanControlPacketBuilder.BuildSetFanModeInput(mode));

    Clv0001IoctlResult IClv0001FanControlChannel.SetFanIncrement(int percent) =>
        ExecuteWrite(Clv0001FanControlPacketBuilder.SetFanCommandId,
            Clv0001FanControlPacketBuilder.BuildSetFanIncrementInput(percent));

    Clv0001IoctlResult IClv0001FanControlChannel.ApplyCustomCurves(
        FanCurveProfile cpuCurve,
        FanCurveProfile gpuCurve) =>
        ExecuteWrite(Clv0001FanControlPacketBuilder.CustomCurveCommandId,
            Clv0001FanControlPacketBuilder.BuildCustomCurveInput(cpuCurve, gpuCurve));

    Clv0001IoctlResult IClv0001SystemControlChannel.ReadSystemCommand(byte subCommand)
    {
        var input = Clv0001SystemControlPacketBuilder.BuildReadSystemCommandInput(subCommand);
        if (!Clv0001SystemControlPacketBuilder.IsAllowedReadInput(
                Clv0001SystemControlPacketBuilder.SystemControlCommandId, input))
            throw new InvalidOperationException($"CLV0001 cmd=4 read subcommand 0x{subCommand:X2} is outside the allowlist.");

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                return ReadCommandLocked(Clv0001SystemControlPacketBuilder.SystemControlCommandId, input);
            }
            catch (Exception ex) when (
                ex is DllNotFoundException or EntryPointNotFoundException or Win32Exception or
                    IOException or InvalidOperationException or OverflowException)
            {
                CloseDeviceHandle();
                return new Clv0001IoctlResult(
                    ex is Win32Exception { NativeErrorCode: 5 }
                        ? Clv0001ProviderStatus.AccessDenied
                        : Clv0001ProviderStatus.Unavailable,
                    $"CLV0001 cmd=4 read 0x{subCommand:X2} failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    Clv0001IoctlResult IClv0001SystemControlChannel.WriteSystemCommand(byte subCommand, ReadOnlySpan<byte> arguments)
    {
        if (_writeBlockReason is not null)
            return new Clv0001IoctlResult(Clv0001ProviderStatus.Unavailable, _writeBlockReason);

        return WriteSystemCommandUnchecked(subCommand, arguments);
    }

    Clv0001IoctlResult IClv0001SystemControlChannel.WriteRecoveryDgpuOn()
    {
        if (!_offStateStore.IsDisabledByApp)
        {
            return new Clv0001IoctlResult(
                Clv0001ProviderStatus.AccessDenied,
                "Recovery dGPU ON denied: no record that this app turned the dGPU OFF.");
        }

        return WriteSystemCommandUnchecked(
            Clv0001SystemControlPacketBuilder.SetDgpuPowerSubCommand,
            [0x01],
            allowBlockedRecoveryWrite: true);
    }

    private Clv0001IoctlResult WriteSystemCommandUnchecked(
        byte subCommand,
        ReadOnlySpan<byte> arguments,
        bool allowBlockedRecoveryWrite = false)
    {
        var input = Clv0001SystemControlPacketBuilder.BuildWriteSystemCommandInput(subCommand, arguments);
        if (!Clv0001SystemControlPacketBuilder.IsAllowedWriteInput(
                Clv0001SystemControlPacketBuilder.SystemControlCommandId, input))
            throw new InvalidOperationException($"CLV0001 cmd=4 write subcommand 0x{subCommand:X2} is outside the allowlist.");

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var openedTempRecoveryHandle = false;
            try
            {
                if (allowBlockedRecoveryWrite && _writeBlockReason is not null && _deviceHandle is not null && !_deviceHandleCanWrite)
                {
                    CloseDeviceHandle();
                    openedTempRecoveryHandle = true;
                }

                var openResult = EnsureDeviceOpen(requireWriteAccess: true, allowWriteWhenModelBlocked: allowBlockedRecoveryWrite);
                if (openResult is not null)
                    return new Clv0001IoctlResult(openResult.Value.Status, openResult.Value.Message);

                if (allowBlockedRecoveryWrite && _writeBlockReason is not null)
                    openedTempRecoveryHandle = true;

                var output = new byte[Clv0001TelemetryPacketParser.OutputBufferLength];
                if (!TryDeviceIoControl(input, output, out var bytesReturned, out var ioctlError))
                {
                    var accessDenied = ioctlError.Contains("(Win32 5)", StringComparison.Ordinal);
                    return new Clv0001IoctlResult(
                        accessDenied ? Clv0001ProviderStatus.AccessDenied : Clv0001ProviderStatus.Unavailable,
                        ioctlError);
                }

                byte[]? payload = null;
                _ = Clv0001TelemetryPacketParser.TryExtractAcpiBufferPayload(output, bytesReturned, out payload);
                return new Clv0001IoctlResult(Clv0001ProviderStatus.Available, $"CLV0001 cmd=4 0x{subCommand:X2} applied.", payload);
            }
            catch (Exception ex) when (
                ex is DllNotFoundException or EntryPointNotFoundException or Win32Exception or
                    IOException or InvalidOperationException or OverflowException)
            {
                return new Clv0001IoctlResult(
                    ex is Win32Exception { NativeErrorCode: 5 }
                        ? Clv0001ProviderStatus.AccessDenied
                        : Clv0001ProviderStatus.Unavailable,
                    $"CLV0001 cmd=4 write 0x{subCommand:X2} failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                if (openedTempRecoveryHandle)
                    CloseDeviceHandle();
            }
        }
    }

    Clv0001IoctlResult IClv0001SystemControlChannel.WriteKeyboardInput(int commandId, byte[] dsmInput)
    {
        if (_writeBlockReason is not null)
            return new Clv0001IoctlResult(Clv0001ProviderStatus.Unavailable, _writeBlockReason);

        ArgumentNullException.ThrowIfNull(dsmInput);
        if (!Clv0001KeyboardPacketBuilder.IsAllowedWriteInput(commandId, dsmInput))
            throw new InvalidOperationException($"CLV0001 keyboard packet for cmd=0x{commandId:X2} is outside the allowlist.");

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                var openResult = EnsureDeviceOpen(requireWriteAccess: true);
                if (openResult is not null)
                    return new Clv0001IoctlResult(openResult.Value.Status, openResult.Value.Message);

                var output = new byte[Clv0001TelemetryPacketParser.OutputBufferLength];
                if (!TryDeviceIoControl(dsmInput, output, out _, out var ioctlError))
                {
                    var accessDenied = ioctlError.Contains("(Win32 5)", StringComparison.Ordinal);
                    return new Clv0001IoctlResult(
                        accessDenied ? Clv0001ProviderStatus.AccessDenied : Clv0001ProviderStatus.Unavailable,
                        ioctlError);
                }

                return new Clv0001IoctlResult(Clv0001ProviderStatus.Available, $"CLV0001 keyboard cmd=0x{commandId:X2} applied.");
            }
            catch (Exception ex) when (
                ex is DllNotFoundException or EntryPointNotFoundException or Win32Exception or
                    IOException or InvalidOperationException or OverflowException)
            {
                return new Clv0001IoctlResult(
                    ex is Win32Exception { NativeErrorCode: 5 }
                        ? Clv0001ProviderStatus.AccessDenied
                        : Clv0001ProviderStatus.Unavailable,
                    $"CLV0001 keyboard write cmd=0x{commandId:X2} failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private Clv0001IoctlResult ExecuteWrite(int commandId, byte[] input)
    {
        if (_writeBlockReason is not null)
            return new Clv0001IoctlResult(Clv0001ProviderStatus.Unavailable, _writeBlockReason);

        if (!Clv0001FanControlPacketBuilder.IsAllowedWriteInput(commandId, input))
            throw new InvalidOperationException("CLV0001 write packet is outside the fan-control allowlist.");

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                var openResult = EnsureDeviceOpen(requireWriteAccess: true);
                if (openResult is not null)
                    return new Clv0001IoctlResult(openResult.Value.Status, openResult.Value.Message);

                var output = new byte[Clv0001TelemetryPacketParser.OutputBufferLength];
                if (!TryDeviceIoControl(input, output, out _, out var ioctlError))
                {
                    var accessDenied = ioctlError.Contains("(Win32 5)", StringComparison.Ordinal);
                    return new Clv0001IoctlResult(
                        accessDenied ? Clv0001ProviderStatus.AccessDenied : Clv0001ProviderStatus.Unavailable,
                        ioctlError);
                }

                return new Clv0001IoctlResult(Clv0001ProviderStatus.Available, "Fan command applied.");
            }
            catch (Exception ex) when (
                ex is DllNotFoundException or EntryPointNotFoundException or Win32Exception or
                    IOException or InvalidOperationException or OverflowException)
            {
                return new Clv0001IoctlResult(
                    ex is Win32Exception { NativeErrorCode: 5 }
                        ? Clv0001ProviderStatus.AccessDenied
                        : Clv0001ProviderStatus.Unavailable,
                    $"CLV0001 fan command failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private Clv0001IoctlResult ReadCommandLocked(int commandId) =>
        ReadCommandLocked(commandId, Clv0001TelemetryPacketParser.BuildReadOnlyDsmInput(commandId));

    private Clv0001IoctlResult ReadCommandLocked(int commandId, byte[] input)
    {
        var openResult = EnsureDeviceOpen();
        if (openResult is not null)
            return new Clv0001IoctlResult(openResult.Value.Status, openResult.Value.Message);

        var output = new byte[Clv0001TelemetryPacketParser.OutputBufferLength];
        if (!TryDeviceIoControl(input, output, out var bytesReturned, out var ioctlError))
        {
            var accessDenied = ioctlError.Contains("(Win32 5)", StringComparison.Ordinal);
            CloseDeviceHandle();
            return new Clv0001IoctlResult(
                accessDenied ? Clv0001ProviderStatus.AccessDenied : Clv0001ProviderStatus.Unavailable,
                ioctlError);
        }

        return Clv0001TelemetryPacketParser.TryExtractAcpiBufferPayload(output, bytesReturned, out var payload)
            ? new Clv0001IoctlResult(Clv0001ProviderStatus.Available, "Read command completed.", payload)
            : new Clv0001IoctlResult(
                Clv0001ProviderStatus.Unavailable,
                $"CLV0001 command {commandId} returned an invalid or incomplete packet.");
    }

    internal static uint GetDesiredAccessForOpen(string? writeBlockReason, bool allowWriteWhenModelBlocked) =>
        writeBlockReason is null || allowWriteWhenModelBlocked
            ? GenericRead | GenericWrite
            : GenericRead;

    private (Clv0001ProviderStatus Status, string Message)? EnsureDeviceOpen(
        bool requireWriteAccess = false,
        bool allowWriteWhenModelBlocked = false)
    {
        var canAttemptWrite = _writeBlockReason is null || allowWriteWhenModelBlocked;
        if (_deviceHandle is { IsInvalid: false, IsClosed: false })
        {
            if (requireWriteAccess && !_deviceHandleCanWrite)
                return (Clv0001ProviderStatus.AccessDenied, "Access Denied — Run Elevated");
            return null;
        }

        var paths = EnumerateDevicePaths(out var enumerationError);
        if (paths is null)
            return (Clv0001ProviderStatus.Unavailable, enumerationError);
        if (paths.Length == 0)
            return (Clv0001ProviderStatus.Unavailable, "CLV0001 interface is unavailable.");

        var accessDenied = false;
        foreach (var path in paths)
        {
            if (canAttemptWrite)
            {
                var rwHandle = CreateFileW(
                    path,
                    GenericRead | GenericWrite,
                    FileShareRead | FileShareWrite,
                    IntPtr.Zero,
                    OpenExisting,
                    FileFlagOverlapped,
                    IntPtr.Zero);
                if (!rwHandle.IsInvalid)
                {
                    _deviceHandle = rwHandle;
                    _deviceHandleCanWrite = true;
                    return null;
                }

                var readWriteError = Marshal.GetLastWin32Error();
                rwHandle.Dispose();
                accessDenied |= readWriteError == ErrorAccessDenied;
                if (requireWriteAccess)
                    continue;
            }
            else if (requireWriteAccess)
            {
                return (Clv0001ProviderStatus.Unavailable, _writeBlockReason!);
            }

            var handle = CreateFileW(
                path,
                GenericRead,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                FileFlagOverlapped,
                IntPtr.Zero);
            if (!handle.IsInvalid)
            {
                _deviceHandle = handle;
                _deviceHandleCanWrite = false;
                return null;
            }

            var readError = Marshal.GetLastWin32Error();
            handle.Dispose();
            accessDenied |= readError == ErrorAccessDenied;
        }

        return accessDenied
            ? (Clv0001ProviderStatus.AccessDenied, "Access Denied — Run Elevated")
            : (Clv0001ProviderStatus.Unavailable, "CLV0001 device could not be opened.");
    }

    private void CloseDeviceHandle()
    {
        _deviceHandle?.Dispose();
        _deviceHandle = null;
        _deviceHandleCanWrite = false;
    }

    private static string[]? EnumerateDevicePaths(out string error)
    {
        var guid = InterfaceClassGuid;
        var status = CM_Get_Device_Interface_List_SizeW(
            out var requiredChars, ref guid, null, CmGetDeviceInterfaceListPresent);
        if (status != 0)
        {
            error = $"CLV0001 interface enumeration failed (CONFIGRET 0x{status:X8}).";
            return null;
        }

        if (requiredChars <= 1)
        {
            error = string.Empty;
            return [];
        }

        if (requiredChars > 32768)
        {
            error = "Windows returned an unexpectedly large CLV0001 interface list.";
            return null;
        }

        var buffer = new char[(int)requiredChars];
        guid = InterfaceClassGuid;
        status = CM_Get_Device_Interface_ListW(
            ref guid, null, buffer, requiredChars, CmGetDeviceInterfaceListPresent);
        if (status != 0)
        {
            error = $"CLV0001 interface enumeration failed (CONFIGRET 0x{status:X8}).";
            return null;
        }

        error = string.Empty;
        return new string(buffer)
            .Split((char)0, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(path => path.Contains("ACPI#CLV0001#", StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private bool TryDeviceIoControl(
        byte[] input,
        byte[] output,
        out int bytesReturned,
        out string error)
    {
        bytesReturned = 0;
        error = string.Empty;
        var deviceHandle = _deviceHandle;
        if (deviceHandle is null || deviceHandle.IsInvalid || deviceHandle.IsClosed)
        {
            error = "CLV0001 device handle is unavailable.";
            return false;
        }

        using var completionEvent = new EventWaitHandle(false, EventResetMode.ManualReset);
        var overlapped = new NativeOverlapped
        {
            EventHandle = completionEvent.SafeWaitHandle.DangerousGetHandle()
        };
        var inputPin = GCHandle.Alloc(input, GCHandleType.Pinned);
        var outputPin = GCHandle.Alloc(output, GCHandleType.Pinned);
        try
        {
            var succeeded = DeviceIoControl(
                deviceHandle,
                Clv0001TelemetryPacketParser.IoControlCode,
                inputPin.AddrOfPinnedObject(),
                (uint)input.Length,
                outputPin.AddrOfPinnedObject(),
                (uint)output.Length,
                out var returned,
                ref overlapped);
            if (succeeded)
            {
                bytesReturned = checked((int)returned);
                return true;
            }

            var errorCode = Marshal.GetLastWin32Error();
            if (errorCode != ErrorIoPending)
            {
                error = $"CLV0001 IOCTL failed: {new Win32Exception(errorCode).Message} (Win32 {errorCode}).";
                return false;
            }

            var waitResult = WaitForSingleObject(
                completionEvent.SafeWaitHandle.DangerousGetHandle(),
                (uint)IoctlTimeout.TotalMilliseconds);
            if (waitResult == WaitTimeout)
            {
                CancelPendingIo(deviceHandle, completionEvent, ref overlapped);
                error = "CLV0001 telemetry IOCTL timed out.";
                return false;
            }

            if (waitResult == WaitFailed)
            {
                var waitError = Marshal.GetLastWin32Error();
                CancelPendingIo(deviceHandle, completionEvent, ref overlapped);
                error = $"Waiting for CLV0001 telemetry failed: {new Win32Exception(waitError).Message}.";
                return false;
            }

            if (waitResult != WaitObject0)
            {
                CancelPendingIo(deviceHandle, completionEvent, ref overlapped);
                error = $"CLV0001 telemetry returned unexpected wait result 0x{waitResult:X8}.";
                return false;
            }

            if (!GetOverlappedResult(deviceHandle, ref overlapped, out returned, false))
            {
                var completionError = Marshal.GetLastWin32Error();
                error = $"CLV0001 IOCTL completion failed: {new Win32Exception(completionError).Message} (Win32 {completionError}).";
                return false;
            }

            bytesReturned = checked((int)returned);
            return true;
        }
        finally
        {
            outputPin.Free();
            inputPin.Free();
        }
    }

    private static void CancelPendingIo(
        SafeFileHandle deviceHandle,
        EventWaitHandle completionEvent,
        ref NativeOverlapped overlapped)
    {
        CancelIoEx(deviceHandle, ref overlapped);
        var waitHandle = completionEvent.SafeWaitHandle.DangerousGetHandle();
        WaitForSingleObject(waitHandle, Infinite);
        GetOverlappedResult(deviceHandle, ref overlapped, out _, false);
    }

    private Clv0001TelemetryProviderSnapshot SetState(
        Clv0001ProviderStatus status,
        string message,
        Clv0001SensorSnapshot? sensors)
    {
        if (_lastLoggedStatus != status)
        {
            WriteStateTransition(status, message);
            _lastLoggedStatus = status;
        }

        return new Clv0001TelemetryProviderSnapshot(status, message, sensors);
    }

    private static void WriteStateTransition(Clv0001ProviderStatus status, string message)
    {
        try
        {
            SafeLocalFileGuard.SafeAppendAllText(
                DiagnosticPath,
                $"[{DateTimeOffset.Now:O}] CLV0001 Read-Only Telemetry · {status}: {message}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            Trace.WriteLine($"Could not write CLV0001 provider state to the diagnostic log: {ex.Message}");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            CloseDeviceHandle();
        }

        _ecBusLock.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeOverlapped
    {
        public IntPtr Internal;
        public IntPtr InternalHigh;
        public uint Offset;
        public uint OffsetHigh;
        public IntPtr EventHandle;
    }

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_List_SizeW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_Interface_List_SizeW(
        out uint length, ref Guid interfaceClassGuid, string? deviceInstanceId, uint flags);

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_ListW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_Interface_ListW(
        ref Guid interfaceClassGuid,
        string? deviceInstanceId,
        [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2, SizeParamIndex = 3)] char[] buffer,
        uint bufferLength,
        uint flags);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint controlCode,
        IntPtr inputBuffer,
        uint inputBufferSize,
        IntPtr outputBuffer,
        uint outputBufferSize,
        out uint bytesReturned,
        ref NativeOverlapped overlapped);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CancelIoEx(SafeFileHandle device, ref NativeOverlapped overlapped);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOverlappedResult(
        SafeFileHandle device,
        ref NativeOverlapped overlapped,
        out uint bytesTransferred,
        [MarshalAs(UnmanagedType.Bool)] bool wait);
}
