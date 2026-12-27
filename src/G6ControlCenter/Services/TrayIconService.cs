using System.Runtime.InteropServices;
using G6ControlCenter.Models;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace G6ControlCenter.Services;

public enum WindowCloseOutcome
{
    HiddenToTray,
    ExitAllowed,
    RevertScheduled,
    IgnoredAlreadyClosing,
    ExitBlocked
}

/// <summary>
/// Thread-safe, non-reentrant state machine coordinating tray minimize,
/// auto-revert on exit, and single-shot shutdown without calling Window.Close()
/// or Window.Show() while WPF is inside OnClosing.
/// </summary>
public sealed class WindowExitLifecycle
{
    private readonly object _gate = new();
    private bool _isClosing;
    private bool _isExplicitExit;
    private bool _autoRevertCompleted;
    private bool _isShutdownScheduled;
    private bool _isExitFlowRunning;

    public bool IsClosing { get { lock (_gate) return _isClosing; } }
    public bool IsExplicitExit { get { lock (_gate) return _isExplicitExit; } }
    public bool AutoRevertCompleted { get { lock (_gate) return _autoRevertCompleted; } }
    public bool IsShutdownScheduled { get { lock (_gate) return _isShutdownScheduled; } }

    public bool CanShowFromTray()
    {
        lock (_gate)
            return !_isClosing && !_isExplicitExit && !_isShutdownScheduled;
    }

    public bool CanHideToTray()
    {
        lock (_gate)
            return !_isClosing && !_isExplicitExit && !_isShutdownScheduled;
    }

    public bool TryShowFromTray(Action showWindow)
    {
        ArgumentNullException.ThrowIfNull(showWindow);
        if (!CanShowFromTray())
            return false;

        showWindow();
        return true;
    }

    /// <summary>
    /// Decides what Window.OnClosing must do synchronously. Never invokes Close() or Show().
    /// </summary>
    public WindowCloseOutcome DecideClosing(
        bool minimizeToTrayOnClose,
        bool hasSessionOverride,
        bool autoRevertOnExit,
        Func<bool> revertPendingDisplay,
        out bool shouldCancelEvent,
        out bool shouldDisposeTrayImmediately)
    {
        ArgumentNullException.ThrowIfNull(revertPendingDisplay);
        shouldCancelEvent = false;
        shouldDisposeTrayImmediately = false;

        lock (_gate)
        {
            if (_isShutdownScheduled || _autoRevertCompleted)
            {
                _isClosing = true;
                shouldCancelEvent = false;
                shouldDisposeTrayImmediately = true;
                return WindowCloseOutcome.ExitAllowed;
            }

            if (_isClosing || _isExitFlowRunning)
            {
                shouldCancelEvent = true;
                return WindowCloseOutcome.IgnoredAlreadyClosing;
            }

            if (minimizeToTrayOnClose && !_isExplicitExit)
            {
                shouldCancelEvent = true;
                return WindowCloseOutcome.HiddenToTray;
            }

            if (autoRevertOnExit && hasSessionOverride && !_autoRevertCompleted)
            {
                _isClosing = true;
                _isExitFlowRunning = true;
                shouldCancelEvent = true;
                return WindowCloseOutcome.RevertScheduled;
            }

            if (!revertPendingDisplay())
            {
                shouldCancelEvent = true;
                return WindowCloseOutcome.ExitBlocked;
            }

            _isClosing = true;
            shouldCancelEvent = false;
            shouldDisposeTrayImmediately = true;
            return WindowCloseOutcome.ExitAllowed;
        }
    }

    /// <summary>
    /// Single idempotent explicit exit path (e.g., tray "Exit (Auto-Revert)" or OS session ending).
    /// Sets IsExplicitExit immediately and never calls Window.Close().
    /// </summary>
    public Task<WindowCloseOutcome> RequestExplicitExitAsync(
        bool hasSessionOverride,
        bool autoRevertOnExit,
        Func<Task<bool>> restoreAutomaticAsync,
        Func<bool> revertPendingDisplay,
        Action disposeTray,
        Action scheduleShutdown)
    {
        ArgumentNullException.ThrowIfNull(restoreAutomaticAsync);
        ArgumentNullException.ThrowIfNull(revertPendingDisplay);
        ArgumentNullException.ThrowIfNull(disposeTray);
        ArgumentNullException.ThrowIfNull(scheduleShutdown);

        lock (_gate)
        {
            _isExplicitExit = true;
            if (_isShutdownScheduled || _isClosing || _isExitFlowRunning)
                return Task.FromResult(WindowCloseOutcome.IgnoredAlreadyClosing);

            _isClosing = true;
            _isExitFlowRunning = true;
        }

        return ExecuteExitSequenceAsync(
            hasSessionOverride,
            autoRevertOnExit,
            restoreAutomaticAsync,
            revertPendingDisplay,
            disposeTray,
            scheduleShutdown);
    }

    /// <summary>
    /// Completes a deferred exit flow started when DecideClosing returned RevertScheduled.
    /// </summary>
    public Task<WindowCloseOutcome> CompleteDeferredExitAsync(
        bool hasSessionOverride,
        bool autoRevertOnExit,
        Func<Task<bool>> restoreAutomaticAsync,
        Func<bool> revertPendingDisplay,
        Action disposeTray,
        Action scheduleShutdown)
    {
        ArgumentNullException.ThrowIfNull(restoreAutomaticAsync);
        ArgumentNullException.ThrowIfNull(revertPendingDisplay);
        ArgumentNullException.ThrowIfNull(disposeTray);
        ArgumentNullException.ThrowIfNull(scheduleShutdown);

        return ExecuteExitSequenceAsync(
            hasSessionOverride,
            autoRevertOnExit,
            restoreAutomaticAsync,
            revertPendingDisplay,
            disposeTray,
            scheduleShutdown);
    }

    private async Task<WindowCloseOutcome> ExecuteExitSequenceAsync(
        bool hasSessionOverride,
        bool autoRevertOnExit,
        Func<Task<bool>> restoreAutomaticAsync,
        Func<bool> revertPendingDisplay,
        Action disposeTray,
        Action scheduleShutdown)
    {
        try
        {
            bool shouldRevert;
            lock (_gate)
                shouldRevert = autoRevertOnExit && hasSessionOverride && !_autoRevertCompleted;

            if (shouldRevert)
            {
                var reverted = await restoreAutomaticAsync();
                if (!reverted)
                {
                    ResetAfterBlockedExit();
                    return WindowCloseOutcome.ExitBlocked;
                }

                lock (_gate)
                    _autoRevertCompleted = true;
            }

            if (!revertPendingDisplay())
            {
                ResetAfterBlockedExit();
                return WindowCloseOutcome.ExitBlocked;
            }

            lock (_gate)
            {
                _isShutdownScheduled = true;
                _isExitFlowRunning = false;
            }

            disposeTray();
            scheduleShutdown();
            return WindowCloseOutcome.ExitAllowed;
        }
        catch
        {
            ResetAfterBlockedExit();
            throw;
        }
    }

    private void ResetAfterBlockedExit()
    {
        lock (_gate)
        {
            _isClosing = false;
            _isExplicitExit = false;
            _isExitFlowRunning = false;
            _isShutdownScheduled = false;
        }
    }
}

public static class WindowShutdownCoordinator
{
    public static async Task<WindowCloseOutcome> HandleCloseRequestAsync(
        bool minimizeToTrayOnClose,
        bool forceExit,
        bool hasSessionOverride,
        bool autoRevertOnExit,
        Func<Task<bool>> restoreAutomaticAsync,
        Func<bool> revertPendingDisplay,
        Action hideToTray)
    {
        ArgumentNullException.ThrowIfNull(restoreAutomaticAsync);
        ArgumentNullException.ThrowIfNull(revertPendingDisplay);
        ArgumentNullException.ThrowIfNull(hideToTray);

        var lifecycle = new WindowExitLifecycle();
        if (forceExit)
        {
            return await lifecycle.RequestExplicitExitAsync(
                hasSessionOverride,
                autoRevertOnExit,
                restoreAutomaticAsync,
                revertPendingDisplay,
                disposeTray: static () => { },
                scheduleShutdown: static () => { });
        }

        var outcome = lifecycle.DecideClosing(
            minimizeToTrayOnClose,
            hasSessionOverride,
            autoRevertOnExit,
            revertPendingDisplay,
            out _,
            out _);

        if (outcome == WindowCloseOutcome.HiddenToTray)
        {
            hideToTray();
            return WindowCloseOutcome.HiddenToTray;
        }

        if (outcome == WindowCloseOutcome.RevertScheduled)
        {
            return await lifecycle.CompleteDeferredExitAsync(
                hasSessionOverride,
                autoRevertOnExit,
                restoreAutomaticAsync,
                revertPendingDisplay,
                disposeTray: static () => { },
                scheduleShutdown: static () => { });
        }

        return outcome;
    }
}

public interface ITrayIconService : IDisposable
{
    event EventHandler? OpenRequested;
    event EventHandler? AutomaticModeRequested;
    event EventHandler? MaximumModeRequested;
    event EventHandler? RestoreAutomaticRequested;
    event EventHandler? SmartAutoToggleRequested;
    event EventHandler? ExitRequested;

    bool IsVisible { get; }
    bool IsDisposed { get; }
    bool IsTearingDown { get; }
    string CurrentTooltip { get; }
    void Initialize();
    void Show();
    void Hide();
    void BeginTeardown();
    void CancelTeardown();
    void UpdateTooltip(string cpuTemp, string gpuEcTemp, string cpuFanRpm, string gpuFanRpm, bool isArmed, string? smartAutoTier = null);
    void UpdateMenuState(bool canControl, bool canRestoreAutomatic, Clv0001FanMode? activeMode, bool smartAutoEnabled = false);
}

public sealed class TrayIconService : ITrayIconService
{
    public const int MaxTooltipLength = 63;

    private readonly object _stateGate = new();
    private WinForms.NotifyIcon? _notifyIcon;
    private WinForms.ContextMenuStrip? _contextMenu;
    private WinForms.ToolStripMenuItem? _openItem;
    private WinForms.ToolStripMenuItem? _automaticItem;
    private WinForms.ToolStripMenuItem? _maximumItem;
    private WinForms.ToolStripMenuItem? _restoreAutomaticItem;
    private WinForms.ToolStripMenuItem? _smartAutoItem;
    private WinForms.ToolStripMenuItem? _exitItem;
    private Drawing.Icon? _icon;
    private bool _disposed;
    private bool _initialized;
    private bool _isTearingDown;

    public event EventHandler? OpenRequested;
    public event EventHandler? AutomaticModeRequested;
    public event EventHandler? MaximumModeRequested;
    public event EventHandler? RestoreAutomaticRequested;
    public event EventHandler? SmartAutoToggleRequested;
    public event EventHandler? ExitRequested;

    public bool IsVisible => _notifyIcon?.Visible ?? false;
    public bool IsDisposed { get { lock (_stateGate) return _disposed; } }
    public bool IsTearingDown { get { lock (_stateGate) return _isTearingDown; } }
    public string CurrentTooltip { get; private set; } = "G6 Control Center · Locked";

    public void Initialize()
    {
        lock (_stateGate)
        {
            if (_disposed || _initialized || _isTearingDown)
                return;
        }

        _icon = CreateTrayIcon();
        _contextMenu = new WinForms.ContextMenuStrip();

        _openItem = new WinForms.ToolStripMenuItem("Open Control Center");
        _openItem.Font = new Drawing.Font(_openItem.Font, Drawing.FontStyle.Bold);
        _openItem.Click += OnOpenClicked;

        _automaticItem = new WinForms.ToolStripMenuItem("Mode: Automatic") { Enabled = false };
        _automaticItem.Click += OnAutomaticClicked;

        _maximumItem = new WinForms.ToolStripMenuItem("Mode: Maximum") { Enabled = false };
        _maximumItem.Click += OnMaximumClicked;

        _restoreAutomaticItem = new WinForms.ToolStripMenuItem("Restore Automatic") { Enabled = false };
        _restoreAutomaticItem.Click += OnRestoreAutomaticClicked;

        _smartAutoItem = new WinForms.ToolStripMenuItem("Smart Auto: Off") { CheckOnClick = false };
        _smartAutoItem.Click += OnSmartAutoClicked;

        _exitItem = new WinForms.ToolStripMenuItem("Exit (Auto-Revert)");
        _exitItem.Click += OnExitClicked;

        _contextMenu.Items.Add(_openItem);
        _contextMenu.Items.Add(_smartAutoItem);
        _contextMenu.Items.Add(_automaticItem);
        _contextMenu.Items.Add(_maximumItem);
        _contextMenu.Items.Add(_restoreAutomaticItem);
        _contextMenu.Items.Add(new WinForms.ToolStripSeparator());
        _contextMenu.Items.Add(_exitItem);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _icon,
            Text = CurrentTooltip,
            ContextMenuStrip = _contextMenu,
            Visible = true
        };
        _notifyIcon.DoubleClick += OnOpenClicked;

        lock (_stateGate)
            _initialized = true;
    }

    public void Show()
    {
        lock (_stateGate)
        {
            if (_disposed || _isTearingDown)
                return;
        }

        if (!_initialized)
            Initialize();

        if (_notifyIcon is not null && !IsDisposed && !IsTearingDown)
            _notifyIcon.Visible = true;
    }

    public void Hide()
    {
        if (_notifyIcon is not null && !IsDisposed)
            _notifyIcon.Visible = false;
    }

    public void BeginTeardown()
    {
        lock (_stateGate)
            _isTearingDown = true;
    }

    public void CancelTeardown()
    {
        lock (_stateGate)
        {
            if (!_disposed)
                _isTearingDown = false;
        }
    }

    public void UpdateTooltip(
        string cpuTemp,
        string gpuEcTemp,
        string cpuFanRpm,
        string gpuFanRpm,
        bool isArmed,
        string? smartAutoTier = null)
    {
        var formatted = FormatTooltip(cpuTemp, gpuEcTemp, cpuFanRpm, gpuFanRpm, isArmed, smartAutoTier);
        if (string.Equals(CurrentTooltip, formatted, StringComparison.Ordinal))
            return;

        CurrentTooltip = formatted;
        if (!IsDisposed && !IsTearingDown && _notifyIcon is not null)
            _notifyIcon.Text = CurrentTooltip;
    }

    public void UpdateMenuState(bool canControl, bool canRestoreAutomatic, Clv0001FanMode? activeMode, bool smartAutoEnabled = false)
    {
        if (IsDisposed || IsTearingDown || !_initialized)
            return;

        if (_smartAutoItem is not null)
        {
            _smartAutoItem.Checked = smartAutoEnabled;
            _smartAutoItem.Text = smartAutoEnabled ? "Smart Auto: On" : "Smart Auto: Off";
        }

        if (_automaticItem is not null)
        {
            _automaticItem.Enabled = canControl;
            _automaticItem.Checked = activeMode == Clv0001FanMode.Automatic;
        }

        if (_maximumItem is not null)
        {
            _maximumItem.Enabled = canControl;
            _maximumItem.Checked = activeMode == Clv0001FanMode.Maximum;
        }

        if (_restoreAutomaticItem is not null)
            _restoreAutomaticItem.Enabled = canRestoreAutomatic;
    }

    internal bool TryTriggerOpenRequest()
    {
        lock (_stateGate)
        {
            if (_disposed || _isTearingDown)
                return false;
        }

        OpenRequested?.Invoke(this, EventArgs.Empty);
        return true;
    }

    internal bool TryTriggerExitRequest()
    {
        lock (_stateGate)
        {
            if (_disposed || _isTearingDown)
                return false;
            _isTearingDown = true;
        }

        ExitRequested?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void OnOpenClicked(object? sender, EventArgs e) => TryTriggerOpenRequest();

    private void OnAutomaticClicked(object? sender, EventArgs e)
    {
        if (!IsDisposed && !IsTearingDown)
            AutomaticModeRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnMaximumClicked(object? sender, EventArgs e)
    {
        if (!IsDisposed && !IsTearingDown)
            MaximumModeRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnRestoreAutomaticClicked(object? sender, EventArgs e)
    {
        if (!IsDisposed && !IsTearingDown)
            RestoreAutomaticRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnSmartAutoClicked(object? sender, EventArgs e)
    {
        if (!IsDisposed && !IsTearingDown)
            SmartAutoToggleRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnExitClicked(object? sender, EventArgs e) => TryTriggerExitRequest();

    public static string FormatTooltip(
        string cpuTemp,
        string gpuEcTemp,
        string cpuFanRpm,
        string gpuFanRpm,
        bool isArmed,
        string? smartAutoTier = null)
    {
        var cpu = CompactToken(cpuTemp, "N/A");
        var gpu = gpuEcTemp.Contains("gated", StringComparison.OrdinalIgnoreCase) ||
                  gpuEcTemp.Contains("Unavailable", StringComparison.OrdinalIgnoreCase)
            ? "N/A"
            : CompactToken(gpuEcTemp, "N/A");
        var cpuRpm = CompactRpm(cpuFanRpm);
        var gpuRpm = CompactRpm(gpuFanRpm);
        var lockState = isArmed ? "Armed" : "Locked";

        var text = string.IsNullOrWhiteSpace(smartAutoTier)
            ? $"G6 · C {cpu} · G {gpu} · {cpuRpm}/{gpuRpm} · {lockState}"
            : $"G6 · {smartAutoTier} · C {cpu} · {cpuRpm}/{gpuRpm}";
        return text.Length <= MaxTooltipLength
            ? text
            : text[..MaxTooltipLength];
    }

    private static string CompactToken(string value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Contains("Detecting", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("Waiting", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("Unavailable", StringComparison.OrdinalIgnoreCase))
            return fallback;
        return value.Trim();
    }

    private static string CompactRpm(string value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Contains("Waiting", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("Unavailable", StringComparison.OrdinalIgnoreCase))
            return "—";
        return value.Replace(" RPM", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
    }

    private static Drawing.Icon CreateTrayIcon()
    {
        using var bitmap = new Drawing.Bitmap(32, 32);
        using (var graphics = Drawing.Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            graphics.Clear(Drawing.Color.Transparent);

            using var bgBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(0x0C, 0x10, 0x17));
            using var accentBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(0xA3, 0xE6, 0x35));
            using var accentPen = new Drawing.Pen(Drawing.Color.FromArgb(0xA3, 0xE6, 0x35), 2f);
            graphics.FillEllipse(bgBrush, 1, 1, 29, 29);
            graphics.DrawEllipse(accentPen, 2, 2, 27, 27);

            using var font = new Drawing.Font("Segoe UI", 10.5f, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel);
            using var sf = new Drawing.StringFormat
            {
                Alignment = Drawing.StringAlignment.Center,
                LineAlignment = Drawing.StringAlignment.Center
            };
            graphics.DrawString("G6", font, accentBrush, new Drawing.RectangleF(0, 1, 32, 31), sf);
        }

        var hIcon = bitmap.GetHicon();
        try
        {
            using var temp = Drawing.Icon.FromHandle(hIcon);
            return (Drawing.Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    public void Dispose()
    {
        lock (_stateGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _isTearingDown = true;
        }

        if (_notifyIcon is not null)
        {
            _notifyIcon.DoubleClick -= OnOpenClicked;
            _notifyIcon.Visible = false;
            _notifyIcon.ContextMenuStrip = null;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }

        if (_openItem is not null)
            _openItem.Click -= OnOpenClicked;
        if (_automaticItem is not null)
            _automaticItem.Click -= OnAutomaticClicked;
        if (_maximumItem is not null)
            _maximumItem.Click -= OnMaximumClicked;
        if (_restoreAutomaticItem is not null)
            _restoreAutomaticItem.Click -= OnRestoreAutomaticClicked;
        if (_smartAutoItem is not null)
            _smartAutoItem.Click -= OnSmartAutoClicked;
        if (_exitItem is not null)
            _exitItem.Click -= OnExitClicked;

        _contextMenu?.Dispose();
        _contextMenu = null;
        _openItem = null;
        _smartAutoItem = null;
        _automaticItem = null;
        _maximumItem = null;
        _restoreAutomaticItem = null;
        _exitItem = null;

        _icon?.Dispose();
        _icon = null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
