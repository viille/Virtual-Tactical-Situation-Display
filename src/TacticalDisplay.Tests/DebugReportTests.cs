using TacticalDisplay.App.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class DebugReportTests : IDisposable
{
    private static readonly DateTime Now = new(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _directory = Directory.CreateTempSubdirectory("vtsd-report-test-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string AddFile(string name, int ageDays)
    {
        var path = Path.Combine(_directory, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, name);
        File.SetLastWriteTimeUtc(path, Now.AddDays(-ageDays));
        return path;
    }

    [Theory]
    [InlineData(true, false, "debug.log")]
    [InlineData(true, true, "debug.log,new.dmp")]
    [InlineData(false, true, "new.dmp")]
    public void CrashDumpIsIncludedOnlyWhenChosen(bool includeLogs, bool includeCrashDump, string expected)
    {
        AddFile("debug.log", 0);
        AddFile("old.dmp", 2);
        AddFile(Path.Combine("crashdumps", "new.dmp"), 1);

        var files = DebugReportUploadService.SelectFiles(_directory, new DebugReportOptions(includeLogs, false, false, "", includeCrashDump));

        Assert.Equal(expected, string.Join(",", files.Select(Path.GetFileName)));
    }

    [Fact]
    public void NewestCrashDumpIsKeptForTwoWeeks()
    {
        var log = AddFile("debug.log", 30);
        var old = AddFile("old.dmp", 2);
        var latest = AddFile("new.dmp", 1);

        WindowsErrorReportCollector.DeleteOldCrashFiles(_directory, Now);
        Assert.True(File.Exists(log) && File.Exists(latest));
        Assert.False(File.Exists(old));

        WindowsErrorReportCollector.DeleteOldCrashFiles(_directory, Now.AddDays(14));
        Assert.True(File.Exists(log));
        Assert.False(File.Exists(latest));
    }
}
