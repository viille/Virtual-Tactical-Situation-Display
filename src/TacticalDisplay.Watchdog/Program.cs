using System.Diagnostics;
using TacticalDisplay.Watchdog;
using VirtualTacticalSituationDisplay;

const string watchdogEnvironmentVariable = "TACTICALDISPLAY_WATCHDOG_ACTIVE";
const string applicationDirectoryName = "VirtualTacticalSituationDisplay";
WindowsAppIdentity.SetForCurrentProcess();

try
{
    if (args.Length < 2)
    {
        return 2;
    }

    if (!int.TryParse(args[0], out var parentProcessId))
    {
        return 3;
    }

    var appExePath = Path.GetFullPath(args[1]);
    if (!File.Exists(appExePath))
    {
        return 4;
    }

    WaitForProcessExit(parentProcessId);

    var restartPolicy = new CrashRestartPolicy();
    var isRestart = false;
    while (true)
    {
        using var appProcess = StartApp(appExePath, args.Skip(2), isRestart);
        if (appProcess is null)
        {
            WriteCrashLog($"Failed to start watched app | app={appExePath}");
            return 5;
        }

        appProcess.WaitForExit();
        var exitCode = appProcess.ExitCode;
        if (exitCode == 0) return 0;

        var restart = restartPolicy.ShouldRestart(exitCode, DateTimeOffset.UtcNow);
        WriteCrashLog(
            $"Watched app exited unexpectedly | app={appExePath} pid={appProcess.Id} exitCode={exitCode} exitTime={appProcess.ExitTime:yyyy-MM-dd HH:mm:ss.fff zzz} restarting={restart}");
        if (!restart) return exitCode;
        isRestart = true;

        // Let Windows finish the crash dump and release the web display port.
        Thread.Sleep(TimeSpan.FromSeconds(2));
    }
}
catch (Exception ex)
{
    WriteCrashLog($"Watchdog failed | {ex}");
    return 1;
}

static void WaitForProcessExit(int processId)
{
    try
    {
        using var process = Process.GetProcessById(processId);
        if (!process.HasExited)
        {
            process.WaitForExit(30_000);
        }
    }
    catch
    {
        // The bootstrap app process may already be gone.
    }
}

static Process? StartApp(string appExePath, IEnumerable<string> appArguments, bool isRestart)
{
    var startInfo = new ProcessStartInfo
    {
        FileName = appExePath,
        WorkingDirectory = Path.GetDirectoryName(appExePath),
        UseShellExecute = false
    };
    startInfo.Environment[watchdogEnvironmentVariable] = "1";
    if (isRestart) startInfo.Environment["TACTICALDISPLAY_RESTARTED_AFTER_CRASH"] = "1";
    foreach (var argument in appArguments)
    {
        startInfo.ArgumentList.Add(argument);
    }

    return Process.Start(startInfo);
}

static void WriteCrashLog(string message)
{
    var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [CRASH] [Watchdog] {message}{Environment.NewLine}";
    var logPath = Path.Combine(GetApplicationDataDirectory(), "logs", "debug.log");
    try
    {
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        using var stream = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        using var writer = new StreamWriter(stream);
        writer.Write(line);
        writer.Flush();
        stream.Flush(flushToDisk: true);
    }
    catch
    {
        WriteFallbackCrashLog(line);
    }
}

static void WriteFallbackCrashLog(string line)
{
    try
    {
        var fallbackPath = Path.Combine(Path.GetTempPath(), "TacticalDisplay-crash.log");
        using var stream = new FileStream(fallbackPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        using var writer = new StreamWriter(stream);
        writer.Write(line);
        writer.Flush();
        stream.Flush(flushToDisk: true);
    }
    catch
    {
    }
}

static string GetApplicationDataDirectory()
{
    var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    return Path.Combine(string.IsNullOrWhiteSpace(appData) ? Path.GetTempPath() : appData, applicationDirectoryName);
}
