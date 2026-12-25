using System.IO;
using System.Text.Json;
using System.Windows.Input;
using G6ControlCenter.Diagnostics;
using G6ControlCenter.Infrastructure;
using G6ControlCenter.Services;

namespace G6ControlCenter.UI;

public sealed class DiagnosticsWorkspaceViewModel : ObservableObject
{
    private const string DriverInventoryFileName = "driver-inventory.json";
    private readonly DiagnosticLogService _logService;
    private readonly DriverInventoryLoader _inventoryLoader = new();
    private readonly DriverInventoryAnalyzer _inventoryAnalyzer = new();
    private DiagnosticLogKind _selectedLog = DiagnosticLogKind.HardwareSensors;
    private string _logContent = string.Empty;
    private string _logStatus = "Select a log and refresh to load its latest contents.";
    private string _driverInventoryStatus = "Driver inventory has not been checked yet.";
    private IReadOnlyList<InventoryFinding> _driverInventoryFindings = [];

    public DiagnosticsWorkspaceViewModel(DiagnosticLogService? logService = null)
    {
        _logService = logService ?? new DiagnosticLogService();
        SelectHardwareSensorsLogCommand = new RelayCommand(
            _ => SelectLog(DiagnosticLogKind.HardwareSensors),
            _ => true);
        SelectStartupLogCommand = new RelayCommand(
            _ => SelectLog(DiagnosticLogKind.Startup),
            _ => true);
        SelectControlAuditLogCommand = new RelayCommand(
            _ => SelectLog(DiagnosticLogKind.ControlAudit),
            _ => true);
        RefreshCommand = new RelayCommand(_ => Refresh(), _ => true);
    }

    public DiagnosticLogKind SelectedLog { get => _selectedLog; private set => SetProperty(ref _selectedLog, value); }
    public bool IsHardwareSensorsLogSelected => SelectedLog == DiagnosticLogKind.HardwareSensors;
    public bool IsStartupLogSelected => SelectedLog == DiagnosticLogKind.Startup;
    public bool IsControlAuditLogSelected => SelectedLog == DiagnosticLogKind.ControlAudit;
    public string LogContent { get => _logContent; private set => SetProperty(ref _logContent, value); }
    public string LogStatus { get => _logStatus; private set => SetProperty(ref _logStatus, value); }
    public string LogsDirectory => _logService.LogsDirectory;
    public string DriverInventoryPath => Path.Combine(LogsDirectory, DriverInventoryFileName);
    public string DriverInventoryStatus { get => _driverInventoryStatus; private set => SetProperty(ref _driverInventoryStatus, value); }
    public IReadOnlyList<InventoryFinding> DriverInventoryFindings { get => _driverInventoryFindings; private set => SetProperty(ref _driverInventoryFindings, value); }
    public ICommand SelectHardwareSensorsLogCommand { get; }
    public ICommand SelectStartupLogCommand { get; }
    public ICommand SelectControlAuditLogCommand { get; }
    public ICommand RefreshCommand { get; }

    public void Refresh()
    {
        RefreshLog();
        RefreshDriverInventory();
    }

    private void SelectLog(DiagnosticLogKind logKind)
    {
        if (SelectedLog != logKind)
        {
            SelectedLog = logKind;
            OnPropertyChanged(nameof(IsHardwareSensorsLogSelected));
            OnPropertyChanged(nameof(IsStartupLogSelected));
            OnPropertyChanged(nameof(IsControlAuditLogSelected));
        }
        RefreshLog();
    }

    private void RefreshLog()
    {
        try
        {
            var result = _logService.ReadTail(SelectedLog);
            LogContent = result.Content;
            LogStatus = result.Exists ? result.Status : $"{result.FileName} · {result.Status}";
        }
        catch (UnauthorizedAccessException ex)
        {
            LogContent = string.Empty;
            LogStatus = $"Log access denied: {ex.Message}";
        }
        catch (IOException ex)
        {
            LogContent = string.Empty;
            LogStatus = $"Log read failed: {ex.Message}";
        }
    }

    private void RefreshDriverInventory()
    {
        DriverInventoryFindings = [];
        try
        {
            using var stream = File.OpenRead(DriverInventoryPath);
            var inventory = _inventoryLoader.Load(stream);
            DriverInventoryFindings = _inventoryAnalyzer.Analyze(inventory);
            DriverInventoryStatus = DriverInventoryFindings.Count == 0
                ? "Inventory loaded · no findings."
                : $"Inventory loaded · {DriverInventoryFindings.Count} finding(s).";
        }
        catch (FileNotFoundException)
        {
            DriverInventoryStatus = $"No driver inventory loaded. Optional file: {DriverInventoryPath}";
        }
        catch (DirectoryNotFoundException)
        {
            DriverInventoryStatus = $"No driver inventory loaded. Optional file: {DriverInventoryPath}";
        }
        catch (UnauthorizedAccessException ex)
        {
            DriverInventoryStatus = $"Driver inventory access denied: {ex.Message}";
        }
        catch (IOException ex)
        {
            DriverInventoryStatus = $"Driver inventory read failed: {ex.Message}";
        }
        catch (JsonException ex)
        {
            DriverInventoryStatus = $"Driver inventory is invalid: {ex.Message}";
        }
    }
}
