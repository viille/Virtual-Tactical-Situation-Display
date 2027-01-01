using System.Windows;
using System.Windows.Threading;
using TacticalDisplay.App.Services;
using TacticalDisplay.App.Cloud;
using VirtualTacticalSituationDisplay;
using Microsoft.Extensions.DependencyInjection;

namespace TacticalDisplay.App;

public partial class App : Application
{
    /// <summary>Tells the watchdog that the app crashed and may be started again (CrashRestartPolicy.FatalErrorExitCode).</summary>
    private const int FatalErrorExitCode = 70;
    private static readonly TimeSpan FatalErrorExitLimit = TimeSpan.FromSeconds(5);
    private static bool _isEndingAfterError;
    private MainWindow? _mainWindow;
    private readonly CancellationTokenSource _cloudStartupCancellation = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        WindowsAppIdentity.SetForCurrentProcess();
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        LocalDumpConfigurator.EnsureLocalDumpsConfigured();
        if (AppWatchdogLauncher.TryRelaunchUnderWatchdog(e.Args))
        {
            Shutdown(0);
            return;
        }

        var startupCrashReportMessage = WindowsErrorReportCollector.LogExistingReports();

        base.OnStartup(e);
        _mainWindow = new MainWindow();
        _mainWindow.ContentRendered += (_, _) => UpdateStartupSignal.Report(e.Args);
        _mainWindow.Show();
        var cloudStartup = CloudBootstrapper.Provider.GetRequiredService<CloudStartupService>()
            .RunUntilInitializedAsync(_cloudStartupCancellation.Token);
        _ = cloudStartup.ContinueWith(task =>
            DataSourceDebugLog.Warn("Cloud", $"Cloud startup failed | {task.Exception?.GetBaseException().Message}"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

        if (!string.IsNullOrWhiteSpace(startupCrashReportMessage))
        {
            var message =
                startupCrashReportMessage +
                $"{Environment.NewLine}{Environment.NewLine}" +
                "Please send a debug report so this crash can be investigated. Open Settings > Support > SEND REPORT, keep the logs selected, and tick the crash dump if you agree to include it. Nothing is sent before you confirm it.";
            MessageBox.Show(
                _mainWindow,
                message,
                "Crash log recovered",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _cloudStartupCancellation.Cancel();
        _cloudStartupCancellation.Dispose();
        base.OnExit(e);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        // Closing the windows of a broken app raises the same error again for each of them.
        if (_isEndingAfterError) return;
        _isEndingAfterError = true;
        DataSourceDebugLog.Crash("App.Dispatcher", "Unhandled UI exception", e.Exception);

        // The watchdog starts the app again, unless the user was closing it anyway.
        var exitCode = (Current as App)?._mainWindow?.IsClosing == true ? 0 : FatalErrorExitCode;
        EndProcessAfter(FatalErrorExitLimit, exitCode);
        Current.Shutdown(exitCode);
    }

    /// <summary>Last resort for a blocked UI thread. An invisible process would hold the web port and the executable.</summary>
    internal static void EndProcessAfter(TimeSpan limit, int exitCode)
    {
        var thread = new Thread(() =>
        {
            Thread.Sleep(limit);
            DataSourceDebugLog.Important("App", $"Shutdown did not finish in time; ending the process | exitCode={exitCode}");
            Environment.Exit(exitCode);
        })
        {
            IsBackground = true,
            Name = "Shutdown limit"
        };
        thread.Start();
    }

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var exception = e.ExceptionObject as Exception;
        DataSourceDebugLog.Crash(
            "AppDomain",
            $"Unhandled app-domain exception | terminating={e.IsTerminating}",
            exception);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        DataSourceDebugLog.Crash("TaskScheduler", "Unobserved task exception", e.Exception);
        e.SetObserved();
    }
}
