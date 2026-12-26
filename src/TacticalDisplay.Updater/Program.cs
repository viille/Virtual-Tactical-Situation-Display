using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using TacticalDisplay.Updater;
using VirtualTacticalSituationDisplay;

const int maxAttempts = 60;
const int delayMs = 500;
const int gracefulExitMs = 15_000;
const int forcedExitMs = 5_000;
// The app looks for this argument (UpdateStartupSignal). Versions without it never confirm, and are then kept while they run.
const string startedFileArgument = "--update-started-file";
// Given when going back to an older version, which cannot confirm.
const string noConfirmationArgument = "--no-start-confirmation";
var acceptedRunTime = TimeSpan.FromSeconds(15);
const string watchdogProcessName = "TacticalDisplay.Watchdog";
var startupTimeout = TimeSpan.FromSeconds(90);
var exitTolerance = TimeSpan.FromSeconds(20);
WindowsAppIdentity.SetForCurrentProcess();
// Inherited from the closed app; passed on, it would make the updated app run without its watchdog.
Environment.SetEnvironmentVariable("TACTICALDISPLAY_WATCHDOG_ACTIVE", null);
Application.EnableVisualStyles();
Application.SetCompatibleTextRenderingDefault(false);
using var statusWindow = new UpdateStatusWindow();
statusWindow.Show();
Application.DoEvents();

try
{
    if (args.Length < 3)
    {
        return 2;
    }

    if (!int.TryParse(args[0], out var processId))
    {
        return 3;
    }

    var sourceExePath = Path.GetFullPath(args[1]);
    var targetExePath = Path.GetFullPath(args[2]);
    var targetDirectory = Path.GetDirectoryName(targetExePath);
    if (string.IsNullOrWhiteSpace(targetDirectory) ||
        !File.Exists(sourceExePath) ||
        !File.Exists(targetExePath))
    {
        return 4;
    }

    statusWindow.SetStatus("Waiting for app to close...");
    if (!EnsureProcessExited(processId))
    {
        statusWindow.SetStatus("Could not close old app.");
        Thread.Sleep(2500);
        return 6;
    }

    if (!UpdateInstallation.IsCompleteProgram(sourceExePath))
    {
        statusWindow.SetStatus("Update file is damaged. Keeping this version.");
        TryDelete(sourceExePath);
        PumpingWait(TimeSpan.FromMilliseconds(2500));
        StartUpdatedApp(targetExePath);
        return 8;
    }

    var installation = new UpdateInstallation(targetExePath);
    var installed = false;
    for (var attempt = 0; attempt < maxAttempts && !installed; attempt++)
    {
        try
        {
            statusWindow.SetStatus($"Installing update... ({attempt + 1}/{maxAttempts})");
            installation.Install(sourceExePath);
            installed = true;
        }
        catch
        {
            Thread.Sleep(delayMs);
        }
    }

    if (installed)
    {
        statusWindow.SetStatus("Starting updated app...");
        var startedFile = Path.Combine(Path.GetDirectoryName(sourceExePath)!, "app-started");
        TryDelete(startedFile);
        var result = StartupResult.Exited;
        try
        {
            var staysRunning = args.Skip(3).Contains(noConfirmationArgument)
                ? UpdateInstallation.StaysRunning(() => IsAppRunning(targetExePath), acceptedRunTime, () => TimeSpan.FromMilliseconds(Environment.TickCount64))
                : () => false;
            StartUpdatedApp(targetExePath, startedFileArgument, startedFile);
            result = UpdateInstallation.WaitForStartup(
                () => File.Exists(startedFile) || staysRunning(), () => IsAppRunning(targetExePath), PumpingWait, startupTimeout, exitTolerance);
        }
        catch
        {
            // The new file could not be started at all, for example because a virus scanner blocked it.
        }

        TryDelete(sourceExePath);
        if (result == StartupResult.Started)
        {
            installation.Commit();
            return 0;
        }

        // Running without a confirmation: do not touch it, but keep the previous version beside it.
        if (result == StartupResult.StillRunning) return 0;

        statusWindow.SetStatus("Update did not start. Restoring...");
        var restored = false;
        for (var attempt = 0; attempt < 10 && !restored; attempt++)
        {
            restored = installation.RollBack();
            if (!restored) PumpingWait(TimeSpan.FromMilliseconds(delayMs));
        }

        statusWindow.SetStatus(restored ? "Previous version restored." : "Update failed.");
        PumpingWait(TimeSpan.FromMilliseconds(2500));
        if (restored) StartUpdatedApp(targetExePath);
        return 7;
    }

    statusWindow.SetStatus("Update failed. Keeping this version.");
    PumpingWait(TimeSpan.FromMilliseconds(2500));
    // The app was closed for the update, so it must come back.
    if (File.Exists(targetExePath)) StartUpdatedApp(targetExePath);
    return 5;
}
catch
{
    statusWindow.SetStatus("Update failed.");
    Thread.Sleep(2500);
    return 1;
}

static bool EnsureProcessExited(int processId)
{
    try
    {
        using var process = Process.GetProcessById(processId);
        if (process.HasExited)
        {
            return true;
        }

        try
        {
            if (process.MainWindowHandle != IntPtr.Zero)
            {
                process.CloseMainWindow();
            }
        }
        catch
        {
        }

        if (process.WaitForExit(gracefulExitMs))
        {
            return true;
        }

        try
        {
            // Not the whole tree: this updater is a child of the app, and killing a tree that contains the caller throws.
            process.Kill();
        }
        catch
        {
        }

        return process.WaitForExit(forcedExitMs);
    }
    catch
    {
        // The app process may already be gone.
        return true;
    }
}

static void StartUpdatedApp(string targetExePath, params string[] arguments)
{
    var startInfo = new ProcessStartInfo
    {
        FileName = targetExePath,
        WorkingDirectory = Path.GetDirectoryName(targetExePath),
        UseShellExecute = true
    };
    foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
    Process.Start(startInfo)?.Dispose();
}

// The watchdog counts as running: it starts the app, and starts it again after a crash.
static bool IsAppRunning(string targetExePath) =>
    IsProcessRunning(Path.GetFileNameWithoutExtension(targetExePath)) || IsProcessRunning(watchdogProcessName);

static bool IsProcessRunning(string name)
{
    var processes = Process.GetProcessesByName(name);
    foreach (var process in processes) process.Dispose();
    return processes.Length > 0;
}

static void PumpingWait(TimeSpan duration)
{
    var until = Environment.TickCount64 + (long)duration.TotalMilliseconds;
    do
    {
        Application.DoEvents();
        Thread.Sleep(50);
    } while (Environment.TickCount64 < until);
}

static void TryDelete(string path)
{
    try
    {
        File.Delete(path);
    }
    catch
    {
    }
}

internal sealed class UpdateStatusWindow : Form
{
    private readonly Label _statusLabel = new()
    {
        AutoSize = false,
        Dock = DockStyle.Top,
        Height = 44,
        TextAlign = ContentAlignment.MiddleLeft,
        ForeColor = Color.FromArgb(217, 242, 236),
        Font = new Font("Consolas", 10, FontStyle.Regular)
    };

    private readonly ProgressBar _progress = new()
    {
        Dock = DockStyle.Top,
        Height = 18,
        Style = ProgressBarStyle.Marquee,
        MarqueeAnimationSpeed = 25
    };

    public UpdateStatusWindow()
    {
        Text = "Updating Tactical Display";
        Width = 420;
        Height = 145;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(7, 16, 21);
        ShowInTaskbar = true;

        var panel = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(14),
            BackColor = Color.FromArgb(16, 32, 40)
        };
        var title = new Label
        {
            AutoSize = false,
            Dock = DockStyle.Top,
            Height = 28,
            Text = "Installing update",
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(154, 250, 215),
            Font = new Font("Consolas", 12, FontStyle.Bold)
        };

        panel.Controls.Add(_progress);
        panel.Controls.Add(_statusLabel);
        panel.Controls.Add(title);
        Controls.Add(panel);
        SetStatus("Preparing update...");
    }

    public void SetStatus(string text)
    {
        _statusLabel.Text = text;
        Application.DoEvents();
    }
}
