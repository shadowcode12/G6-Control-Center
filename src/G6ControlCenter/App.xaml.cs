using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using G6ControlCenter.Security;

namespace G6ControlCenter;

public partial class App : Application
{
    static App()
    {
        NativeSecurityBootstrap.EnforceSafeDllSearchOrder();
    }
    private static readonly string LogDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "G6ControlCenter", "Logs");

    private static readonly string LogFile = Path.Combine(LogDirectory, "startup.log");
    private static int _shutdownInProgress;
    public const string RelaunchArgument = "--relaunch";
    private Mutex? _instanceMutex;

    // Two copies would both write to the hardware, so only one may run.
    private bool TryBecomeSingleInstance(bool relaunching)
    {
        try
        {
            _instanceMutex = new Mutex(false, @"Local\G6ControlCenter.SingleInstance");
            // A relaunch as Administrator waits for the old copy to finish its revert and exit.
            return _instanceMutex.WaitOne(TimeSpan.FromSeconds(relaunching ? 15 : 0));
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool IsShutdownInProgress => Volatile.Read(ref _shutdownInProgress) != 0;

    public static void MarkShutdownInProgress() =>
        Interlocked.Exchange(ref _shutdownInProgress, 1);

    public static void ClearShutdownInProgress()
    {
        if (Current?.Dispatcher.HasShutdownStarted == true)
            return;

        Interlocked.Exchange(ref _shutdownInProgress, 0);
    }

    public static void LogLifecycleException(string context, Exception ex) =>
        WriteLog($"LIFECYCLE EXCEPTION ({context}): {ex}");

    protected override void OnStartup(StartupEventArgs e)
    {
        NativeSecurityBootstrap.EnforceSafeDllSearchOrder();

        if (!TryBecomeSingleInstance(e.Args.Contains(RelaunchArgument)))
        {
            MessageBox.Show("G6 Control Center is already running. Open it from the tray icon.", "G6 Control Center");
            Environment.Exit(0);
        }

        // Force pure-software WPF rendering BEFORE creating MainWindow to avoid
        // ~100+ MB Intel UHD D3D9/WPF VRAM/RAM allocation and guarantee 0.0% GPU usage.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        Interlocked.Exchange(ref _shutdownInProgress, 0);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        SessionEnding += OnSessionEnding;

        WriteLog("------------------------------------------------------------");
        WriteLog($"Startup entered. Version={System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version}");
        WriteLog($"OS={Environment.OSVersion}; 64-bit process={Environment.Is64BitProcess}");
        WriteLog("Using WPF StartupUri=MainWindow.xaml.");

        base.OnStartup(e);
    }

    private void OnSessionEnding(object? sender, SessionEndingCancelEventArgs e)
    {
        MarkShutdownInProgress();
        WriteLog($"Windows session ending ({e.ReasonSessionEnding}); waiting up to 2000ms for safe hardware revert.");
        if (MainWindow is MainWindow mainWindow)
            mainWindow.RunSessionEndingRevertBounded(TimeSpan.FromMilliseconds(2000));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        MarkShutdownInProgress();
        if (MainWindow is MainWindow mainWindow)
            mainWindow.DisposeTrayIconSafely();
        WriteLog($"Application exiting. ExitCode={e.ApplicationExitCode}");
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteLog("DISPATCHER EXCEPTION: " + e.Exception);

        var closingOrShuttingDown =
            IsShutdownInProgress ||
            Dispatcher.HasShutdownStarted ||
            Dispatcher.HasShutdownFinished ||
            MainWindow is MainWindow { IsClosingOrClosed: true };

        if (closingOrShuttingDown)
        {
            WriteLog("Suppressing UI Error dialog because window close or application shutdown is already in progress.");
            if (MainWindow is MainWindow mainWindow)
                mainWindow.DisposeTrayIconSafely();
            e.Handled = true;
            return;
        }

        MessageBox.Show(
            $"An unexpected UI error occurred.\n\n{e.Exception.GetType().Name}: {e.Exception.Message}\n\nLog: {LogFile}",
            "G6 Control Center - UI Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        // Leave the exception unhandled so WPF does not continue in an unknown state.
        e.Handled = false;
    }

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        WriteLog("UNHANDLED APPDOMAIN EXCEPTION: " + e.ExceptionObject);
    }

    private static void WriteLog(string message)
    {
        try
        {
            G6ControlCenter.Services.SafeLocalFileGuard.SafeAppendAllText(
                LogFile,
                $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ssf zzz}] {message}{Environment.NewLine}");
        }
        catch
        {
            // Logging must never prevent the application from starting.
        }
    }
}
