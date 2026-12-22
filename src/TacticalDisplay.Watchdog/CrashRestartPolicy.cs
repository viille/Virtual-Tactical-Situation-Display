namespace TacticalDisplay.Watchdog;

/// <summary>Decides whether the watched app is started again after it ended.</summary>
internal sealed class CrashRestartPolicy
{
    /// <summary>Exit code the app uses after it caught and logged a fatal error. App.xaml.cs uses the same value.</summary>
    public const int FatalErrorExitCode = 70;
    private const int MaxRestarts = 3;
    private const int KilledByDotNet = -1;
    private const int ControlC = unchecked((int)0xC000013A);
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private readonly Queue<DateTimeOffset> _restarts = new();

    /// <summary>
    /// Crashes end with the fatal exit code or a negative system error code. Exit code 1 (Task Manager) and -1 (the updater)
    /// mean that someone closed the app on purpose.
    /// </summary>
    public static bool IsCrash(int exitCode) =>
        exitCode == FatalErrorExitCode || exitCode < 0 && exitCode is not (KilledByDotNet or ControlC);

    public bool ShouldRestart(int exitCode, DateTimeOffset now)
    {
        if (!IsCrash(exitCode)) return false;
        while (_restarts.TryPeek(out var oldest) && now - oldest > Window) _restarts.Dequeue();
        if (_restarts.Count >= MaxRestarts) return false;
        _restarts.Enqueue(now);
        return true;
    }
}
