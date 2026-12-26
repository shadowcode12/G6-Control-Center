using System.ComponentModel;
using System.IO;

namespace G6ControlCenter.Services;

public interface IDisplayRefreshService
{
    uint GetCurrentRefreshRate();
    IReadOnlyList<uint> GetSupportedRefreshRates();
    uint? GetAlternateRefreshRate();
    Task<DisplayControlResult> SwitchRefreshRateAsync(uint targetRefreshRate, CancellationToken cancellationToken = default);
    Task<DisplayControlResult> TogglePrimaryRefreshRateAsync(CancellationToken cancellationToken = default);
}

public sealed class Win32DisplayRefreshService : IDisplayRefreshService
{
    private const int DispChangeSuccessful = 0;

    private readonly IDisplayControlBackend _backend;
    private readonly IControlAuditLog _auditLog;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public Win32DisplayRefreshService(
        IDisplayControlBackend? backend = null,
        IControlAuditLog? auditLog = null)
    {
        _backend = backend ?? new WindowsDisplayControlBackend();
        _auditLog = auditLog ?? new FileControlAuditLog();
    }

    public uint GetCurrentRefreshRate() => _backend.GetCurrentMode().RefreshRate;

    public IReadOnlyList<uint> GetSupportedRefreshRates()
    {
        var current = _backend.GetCurrentMode();
        return _backend.EnumerateModes()
            .Where(mode => mode.Width == current.Width &&
                           mode.Height == current.Height &&
                           mode.BitsPerPel == current.BitsPerPel &&
                           mode.RefreshRate > 0)
            .Select(mode => mode.RefreshRate)
            .Distinct()
            .Order()
            .ToArray();
    }

    public uint? GetAlternateRefreshRate()
    {
        var current = GetCurrentRefreshRate();
        var supported = GetSupportedRefreshRates();
        if (supported.Count < 2)
            return null;

        if (current == 60u && supported.Contains(165u))
            return 165u;
        if (current == 165u && supported.Contains(60u))
            return 60u;

        var highest = supported[^1];
        var lowest = supported[0];
        return current == highest ? lowest : highest;
    }

    public Task<DisplayControlResult> TogglePrimaryRefreshRateAsync(CancellationToken cancellationToken = default)
    {
        var alternate = GetAlternateRefreshRate();
        return alternate is uint target
            ? SwitchRefreshRateAsync(target, cancellationToken)
            : Task.FromResult(new DisplayControlResult(false, "Only one refresh rate is supported for the current resolution."));
    }

    public async Task<DisplayControlResult> SwitchRefreshRateAsync(
        uint targetRefreshRate,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var current = _backend.GetCurrentMode();
            var previous = $"{current.RefreshRate} Hz";
            var target = $"{targetRefreshRate} Hz";

            if (current.RefreshRate == targetRefreshRate)
                return new DisplayControlResult(true, $"Primary display is already at {target}.");

            var supported = _backend.EnumerateModes().Any(mode =>
                mode.Width == current.Width &&
                mode.Height == current.Height &&
                mode.BitsPerPel == current.BitsPerPel &&
                mode.RefreshRate == targetRefreshRate);

            WriteAudit(ControlAction.Requested, previous, target, "1-click display refresh rate switch requested.");
            if (!supported)
            {
                var detail = $"Refresh rate {target} is not supported at {current.Width}x{current.Height}.";
                WriteAudit(ControlAction.Failed, previous, target, detail);
                return new DisplayControlResult(false, detail);
            }

            var testCode = _backend.TestRefreshRate(targetRefreshRate);
            if (testCode != DispChangeSuccessful)
            {
                var detail = $"CDS_TEST rejected {target} (DISP_CHANGE {testCode}).";
                WriteAudit(ControlAction.Failed, previous, target, detail);
                return new DisplayControlResult(false, detail);
            }

            var applyCode = _backend.ApplyRefreshRate(targetRefreshRate);
            if (applyCode != DispChangeSuccessful)
            {
                _ = _backend.ApplyRefreshRate(current.RefreshRate);
                var detail = $"Switching to {target} failed (DISP_CHANGE {applyCode}); reverted to {previous}.";
                WriteAudit(ControlAction.Failed, previous, target, detail);
                return new DisplayControlResult(false, detail);
            }

            WriteAudit(ControlAction.Applied, previous, target, "1-click display refresh rate switched (DISP_CHANGE_SUCCESSFUL).");
            return new DisplayControlResult(true, $"Switched display to {target}.");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            return new DisplayControlResult(false, $"Display refresh switch failed: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    private void WriteAudit(ControlAction action, string previous, string target, string detail) =>
        _auditLog.Write(new ControlAuditEntry(
            DateTimeOffset.UtcNow,
            "Display Refresh Rate (1-Click)",
            action,
            previous,
            target,
            detail));
}
