using TacticalDisplay.App.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class CrashHistoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.FromHours(2));
    private const string Library = "SimConnect.dll_unloaded, error 0xc0000005 at 0x31f6";

    // The first has the times of a Finnish Windows.
    private static readonly string[] Log =
    [
        "2026-12-27 10.00.00.000 +02:00 [INFO] [App] Application startup | version=0.17.0-rc.8",
        "2026-12-27 10.00.05.000 +02:00 [CRASH] [TaskScheduler] Unobserved task exception",
        "System.IO.IOException: not a crash",
        "2026-12-27 10.00.35.768 +02:00 [CRASH] [Watchdog] Watched app exited unexpectedly | app=C:\\x.exe pid=1 exitCode=-1073741819 exitTime=2026-12-27 10.00.35.000 +02:00",
        "2026-12-27 11:00:00.000 +02:00 [CRASH] [Watchdog] Watched app exited unexpectedly | app=C:\\x.exe pid=1 exitCode=1 exitTime=2026-12-27 11:00:00.000 +02:00",
        "2026-12-27 12:00:00.000 +02:00 [CRASH] [App.Dispatcher] Unhandled UI exception",
        "System.InvalidOperationException: The file of Somebody is missing",
        "   at TacticalDisplay.App.MainWindow.Load(String path) in C:\\src\\MainWindow.xaml.cs:line 5",
        "   at TacticalDisplay.App.MainWindow.Start()",
        "2026-12-27 12:00:02.000 +02:00 [CRASH] [Watchdog] Watched app exited unexpectedly | app=C:\\x.exe pid=1 exitCode=-532462766 exitTime=2026-12-27 12:00:02.000 +02:00",
        "2026-12-27 13:00:00.000 +02:00 [INFO] [App] Application startup | version=0.17.0-rc.9",
    ];

    [Fact]
    public void OneCrashIsCountedOnceAndNamedByItsPlaceOnly()
    {
        var windows = new Crash(new(2026, 12, 27, 10, 0, 31, TimeSpan.FromHours(2)), CrashHistory.DescribeWindowsCrash("SimConnect.dll_unloaded", "c0000005", "00000000000031f6"), CrashOrigin.Windows);

        var crashes = CrashHistory.Merge([.. CrashHistory.ParseLog(Log), windows]);

        Assert.Equal([Library, "System.InvalidOperationException in TacticalDisplay.App.MainWindow.Load"], crashes.Select(crash => crash.Signature));
        Assert.Equal(Library, CrashHistory.DescribeWindowsCrash("SimConnect.dll_unloaded", 0xc0000005u, 0x31f6ul));
    }

    [Fact]
    public void WatchdogAloneStillTellsOfTheCrash() =>
        Assert.Equal("VTSD stopped, error 0xc0000005", CrashHistory.Merge(CrashHistory.ParseLog(Log))[0].Signature);

    [Fact]
    public void EqualCrashesAreGroupedAndAskedAboutOnlyOnce()
    {
        Crash At(double daysAgo, string signature) => new(Now.AddDays(-daysAgo), signature, CrashOrigin.Windows);
        Crash[] crashes = [At(40, Library), At(19, Library), At(3, "other"), At(1, Library)];

        var group = Assert.Single(CrashHistory.GroupNew(crashes, Now.AddDays(-2), Now));

        Assert.Equal((Library, 2, Now.AddDays(-19)), (group.Signature, group.Count, group.First));
        Assert.Empty(CrashHistory.GroupNew(crashes, group.Last, Now));
    }

    [Fact]
    public void ReportHoldsTheLogUntilTheCrashAndTheVersionThatCrashed()
    {
        var time = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.FromHours(2));

        var report = CrashHistory.BuildReport("0.17.0-rc.10", [new("place", 1, time, time)], Log);

        Assert.Contains("Start before the crash: 2026-12-27 10.00.00.000 +02:00 [INFO] [App] Application startup | version=0.17.0-rc.8", report);
        Assert.Contains("MainWindow.Start()", report);
        Assert.DoesNotContain("rc.9", report);
    }

    [Fact]
    public void StartWithoutAnEndIsNotAnOrderlyShutdown()
    {
        const string start = "x [INFO] [App] Application startup | version=1", end = "x [INFO] [App] Clean shutdown completed";
        Assert.True(WindowsErrorReportCollector.EndsCleanly([start, end]));
        Assert.False(WindowsErrorReportCollector.EndsCleanly([start, end, start]));
        Assert.False(WindowsErrorReportCollector.EndsCleanly([start, "x [CRASH] [AppDomain] y"]));
    }
}
