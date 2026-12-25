using System.ComponentModel;
using System.IO;

namespace G6ControlCenter.Services;

public sealed record PowerPlan(Guid Id, string Name)
{
    public override string ToString() => Name;
}
public sealed record PowerPlanControlResult(bool Succeeded, string Detail);

public interface IPowerPlanControlBackend
{
    IReadOnlyList<PowerPlan> EnumeratePowerPlans();
    Guid GetActivePowerPlan();
    void SetActivePowerPlan(Guid planId);
}

public sealed class PowerPlanControlService
{
    private readonly IPowerPlanControlBackend _backend;
    private readonly IControlAuditLog _auditLog;
    private IReadOnlyList<PowerPlan> _plans = [];
    private Guid? _activePlanId;
    private Guid? _previousPlanId;
    private string _status = "Power-plan controls have not been loaded.";

    public PowerPlanControlService(IPowerPlanControlBackend backend, IControlAuditLog auditLog)
    {
        _backend = backend;
        _auditLog = auditLog;
    }

    public event EventHandler? StateChanged;
    public IReadOnlyList<PowerPlan> Plans { get => _plans; private set { _plans = value; StateChanged?.Invoke(this, EventArgs.Empty); } }
    public Guid? ActivePlanId { get => _activePlanId; private set { _activePlanId = value; StateChanged?.Invoke(this, EventArgs.Empty); } }
    public Guid? PreviousPlanId { get => _previousPlanId; private set { _previousPlanId = value; StateChanged?.Invoke(this, EventArgs.Empty); } }
    public string Status { get => _status; private set { _status = value; StateChanged?.Invoke(this, EventArgs.Empty); } }
    public bool CanRevert => PreviousPlanId.HasValue;
    public void ReportStatus(string status) => Status = status;

    public void Refresh()
    {
        try
        {
            Plans = _backend.EnumeratePowerPlans();
            ActivePlanId = _backend.GetActivePowerPlan();
            Status = Plans.Any(plan => plan.Id == ActivePlanId)
                ? $"Active plan: {Plans.Single(plan => plan.Id == ActivePlanId).Name}."
                : $"Active plan {ActivePlanId} is not in the enumerated scheme list.";
        }
        catch (Win32Exception ex)
        {
            Plans = [];
            ActivePlanId = null;
            Status = ErrorDetail("Could not read Windows power plans", ex);
        }
        catch (DllNotFoundException ex)
        {
            Plans = [];
            ActivePlanId = null;
            Status = $"Power plan API unavailable: {ex.Message}";
        }
        catch (EntryPointNotFoundException ex)
        {
            Plans = [];
            ActivePlanId = null;
            Status = $"Power plan API unavailable: {ex.Message}";
        }
        catch (UnauthorizedAccessException ex)
        {
            Plans = [];
            ActivePlanId = null;
            Status = $"Access denied while reading Windows power plans: {ex.Message}";
        }
        catch (InvalidOperationException ex)
        {
            Plans = [];
            ActivePlanId = null;
            Status = $"Could not read Windows power plans: {ex.Message}";
        }
    }

    public PowerPlanControlResult SwitchTo(Guid targetPlanId)
    {
        var targetPlan = Plans.FirstOrDefault(plan => plan.Id == targetPlanId);
        if (targetPlan is null)
            return Fail("Select an available Windows power plan.");

        Guid previousPlan;
        try
        {
            previousPlan = _backend.GetActivePowerPlan();
            _auditLog.Write(Entry(ControlAction.Requested, NameOf(previousPlan), targetPlan.Name,
                "User requested Windows power-plan change."));
            _backend.SetActivePowerPlan(targetPlanId);
            var actualPlan = _backend.GetActivePowerPlan();
            if (actualPlan != targetPlanId)
            {
                _backend.SetActivePowerPlan(previousPlan);
                var restoredPlan = _backend.GetActivePowerPlan();
                var detail = restoredPlan == previousPlan
                    ? $"Windows reported active plan {actualPlan} instead of the requested plan; the previous plan was restored."
                    : $"Windows reported active plan {actualPlan} instead of the requested plan, and rollback verification reported {restoredPlan}.";
                ActivePlanId = restoredPlan;
                if (restoredPlan != previousPlan)
                    PreviousPlanId = previousPlan;
                _auditLog.Write(Entry(ControlAction.Failed, NameOf(previousPlan), targetPlan.Name, detail));
                return Fail(detail);
            }

            try
            {
                _auditLog.Write(Entry(ControlAction.Applied, NameOf(previousPlan), targetPlan.Name,
                    "PowerSetActiveScheme succeeded and PowerGetActiveScheme verified the target GUID."));
            }
            catch (IOException ex)
            {
                return RollBackAfterAuditFailure(previousPlan, targetPlanId, targetPlan.Name, ex.Message);
            }
            catch (UnauthorizedAccessException ex)
            {
                return RollBackAfterAuditFailure(previousPlan, targetPlanId, targetPlan.Name, ex.Message);
            }

            PreviousPlanId = previousPlan;
            ActivePlanId = targetPlanId;
            Status = $"Switched to {targetPlan.Name}; active scheme verified.";
            return new PowerPlanControlResult(true, Status);
        }
        catch (Win32Exception ex)
        {
            var detail = ErrorDetail("Could not switch Windows power plan", ex);
            AuditFailure(ActivePlanId?.ToString() ?? "Unknown", targetPlan.Name, detail);
            return Fail(detail);
        }
        catch (UnauthorizedAccessException ex)
        {
            var detail = $"Access denied while switching Windows power plan: {ex.Message}";
            AuditFailure(ActivePlanId?.ToString() ?? "Unknown", targetPlan.Name, detail);
            return Fail(detail);
        }
        catch (IOException ex)
        {
            return Fail($"Power-plan control or audit log failed: {ex.Message}");
        }
        catch (DllNotFoundException ex)
        {
            var detail = $"Power plan API unavailable: {ex.Message}";
            AuditFailure(ActivePlanId?.ToString() ?? "Unknown", targetPlan.Name, detail);
            return Fail(detail);
        }
        catch (EntryPointNotFoundException ex)
        {
            var detail = $"Power plan API unavailable: {ex.Message}";
            AuditFailure(ActivePlanId?.ToString() ?? "Unknown", targetPlan.Name, detail);
            return Fail(detail);
        }
        catch (InvalidOperationException ex)
        {
            var detail = $"Could not verify Windows power-plan change: {ex.Message}";
            AuditFailure(ActivePlanId?.ToString() ?? "Unknown", targetPlan.Name, detail);
            return Fail(detail);
        }
    }

    public PowerPlanControlResult RevertToPrevious()
    {
        if (PreviousPlanId is not Guid previousPlanId)
            return Fail("There is no previous Windows power plan to restore.");

        var currentPlanId = ActivePlanId;
        var previousName = NameOf(previousPlanId);
        try
        {
            _auditLog.Write(Entry(ControlAction.Requested, NameOf(currentPlanId), previousName,
                "User requested restoration of the previous Windows power plan."));
            _backend.SetActivePowerPlan(previousPlanId);
            var actualPlan = _backend.GetActivePowerPlan();
            if (actualPlan != previousPlanId)
            {
                var detail = $"Windows reported active plan {actualPlan} instead of the previous plan.";
                _auditLog.Write(Entry(ControlAction.Failed, NameOf(currentPlanId), previousName, detail));
                return Fail(detail);
            }

            PreviousPlanId = currentPlanId;
            ActivePlanId = previousPlanId;
            try
            {
                _auditLog.Write(Entry(ControlAction.Reverted, NameOf(currentPlanId), previousName,
                    "Previous power plan restored and verified."));
            }
            catch (IOException ex)
            {
                return Fail($"Restored {previousName}, but the control audit log could not be written: {ex.Message}");
            }
            catch (UnauthorizedAccessException ex)
            {
                return Fail($"Restored {previousName}, but control audit log access was denied: {ex.Message}");
            }
            Status = $"Restored {previousName}; active scheme verified.";
            return new PowerPlanControlResult(true, Status);
        }
        catch (Win32Exception ex)
        {
            var detail = ErrorDetail("Could not restore previous Windows power plan", ex);
            AuditFailure(NameOf(currentPlanId), previousName, detail);
            return Fail(detail);
        }
        catch (UnauthorizedAccessException ex)
        {
            var detail = $"Access denied while restoring Windows power plan: {ex.Message}";
            AuditFailure(NameOf(currentPlanId), previousName, detail);
            return Fail(detail);
        }
        catch (IOException ex)
        {
            return Fail($"Power-plan revert or audit log failed: {ex.Message}");
        }
        catch (DllNotFoundException ex)
        {
            var detail = $"Power plan API unavailable: {ex.Message}";
            AuditFailure(NameOf(currentPlanId), previousName, detail);
            return Fail(detail);
        }
        catch (EntryPointNotFoundException ex)
        {
            var detail = $"Power plan API unavailable: {ex.Message}";
            AuditFailure(NameOf(currentPlanId), previousName, detail);
            return Fail(detail);
        }
        catch (InvalidOperationException ex)
        {
            var detail = $"Could not verify Windows power-plan restoration: {ex.Message}";
            AuditFailure(NameOf(currentPlanId), previousName, detail);
            return Fail(detail);
        }
    }

    private PowerPlanControlResult RollBackAfterAuditFailure(
        Guid previousPlanId,
        Guid targetPlanId,
        string targetName,
        string auditError)
    {
        try
        {
            _backend.SetActivePowerPlan(previousPlanId);
            var restoredPlan = _backend.GetActivePowerPlan();
            var detail = restoredPlan == previousPlanId
                ? $"Audit logging failed; the change to {targetName} was rolled back. {auditError}"
                : $"Audit logging failed and rollback verification returned {restoredPlan} after requesting {previousPlanId}. {auditError}";
            ActivePlanId = restoredPlan;
            PreviousPlanId = restoredPlan == previousPlanId ? null : previousPlanId;
            return Fail(detail);
        }
        catch (Win32Exception ex)
        {
            ActivePlanId = targetPlanId;
            PreviousPlanId = previousPlanId;
            return Fail($"Audit logging and rollback failed: {ErrorDetail("Could not restore previous Windows power plan", ex)} {auditError}");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            ActivePlanId = targetPlanId;
            PreviousPlanId = previousPlanId;
            return Fail($"Audit logging and rollback failed: {ex.Message} {auditError}");
        }
    }

    private string NameOf(Guid? id) =>
        id is Guid value
            ? Plans.FirstOrDefault(plan => plan.Id == value)?.Name ?? value.ToString("D")
            : "Unknown";

    private void AuditFailure(string previous, string target, string detail) =>
        _auditLog.Write(Entry(ControlAction.Failed, previous, target, detail));

    private ControlAuditEntry Entry(ControlAction action, string previous, string target, string detail) =>
        new(DateTimeOffset.UtcNow, "Windows Power Plan", action, previous, target, detail);

    private PowerPlanControlResult Fail(string detail)
    {
        Status = detail;
        return new PowerPlanControlResult(false, detail);
    }

    private static string ErrorDetail(string operation, Win32Exception exception) =>
        exception.NativeErrorCode == 5
            ? $"{operation}: access denied. Try an elevated Windows session if permitted."
            : $"{operation}: {exception.Message} (Win32 error {exception.NativeErrorCode}).";
}
