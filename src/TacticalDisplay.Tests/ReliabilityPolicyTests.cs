using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using TacticalDisplay.Updater;
using TacticalDisplay.Watchdog;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class ReliabilityPolicyTests
{
    [Theory]
    [InlineData("v0.16.4", "0.16.4-rc.2+abc123", 1)]
    [InlineData("0.16.4-rc.2", "0.16.4-rc.1", 1)]
    [InlineData("0.16.4-rc.10", "0.16.4-rc.9", 1)]
    [InlineData("0.16.4-rc.1", "0.16.3", 1)]
    [InlineData("0.16.4-rc.1", "0.16.4-beta", 1)]
    [InlineData("0.16.4-rc.1", "0.16.4-rc", 1)]
    [InlineData("0.16.4+build1", "0.16.4+build2", 0)]
    [InlineData("0.16.4", "0.16.4.0", 0)]
    [InlineData("0.16.4", "0.16.5-rc.1", -1)]
    public void VersionsFollowSemanticPrecedence(string left, string right, int expected)
    {
        Assert.Equal(expected, System.Math.Sign(SemanticVersion.Parse(left)!.CompareTo(SemanticVersion.Parse(right))));
        Assert.Equal(-expected, System.Math.Sign(SemanticVersion.Parse(right)!.CompareTo(SemanticVersion.Parse(left))));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("0.16.4-")]
    public void UnusableVersionIsRejected(string? value) => Assert.Null(SemanticVersion.Parse(value));

    [Fact]
    public void VersionTextKeepsPrerelease() => Assert.Equal("0.16.4-rc.2", SemanticVersion.Parse("v0.16.4-rc.2+abc")!.ToString());

    [Fact]
    public void BackoffGrowsAndStartsOverAfterStableSession()
    {
        var backoff = new ReconnectBackoff([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)], TimeSpan.FromSeconds(30));
        Assert.Equal([1, 5, 5], Enumerable.Range(0, 3).Select(_ => backoff.NextDelay().TotalSeconds));
        backoff.SessionEnded(TimeSpan.FromSeconds(29));
        Assert.Equal(5, backoff.NextDelay().TotalSeconds);
        backoff.SessionEnded(TimeSpan.FromSeconds(30));
        Assert.Equal(1, backoff.NextDelay().TotalSeconds);
    }

    [Theory]
    [InlineData(0, 8)]
    [InlineData(1, 12)]
    public void BackoffJitterStaysWithinItsShare(double random, double expectedSeconds) =>
        Assert.Equal(expectedSeconds, new ReconnectBackoff([TimeSpan.FromSeconds(10)], TimeSpan.Zero, 0.2, () => random).NextDelay().TotalSeconds, 3);

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(-1, false)]
    [InlineData(CrashRestartPolicy.FatalErrorExitCode, true)]
    [InlineData(unchecked((int)0xE0434352), true)]
    [InlineData(unchecked((int)0xC0000005), true)]
    [InlineData(unchecked((int)0xC000013A), false)]
    public void OnlyCrashesAreRestarted(int exitCode, bool expected) =>
        Assert.Equal(expected, new CrashRestartPolicy().ShouldRestart(exitCode, DateTimeOffset.UtcNow));

    [Fact]
    public void CrashLoopStopsAfterThreeRestartsInTenMinutes()
    {
        var policy = new CrashRestartPolicy();
        var now = DateTimeOffset.UtcNow;
        Assert.All(Enumerable.Range(0, 3), index => Assert.True(policy.ShouldRestart(70, now.AddMinutes(index))));
        Assert.False(policy.ShouldRestart(70, now.AddMinutes(4)));
        Assert.True(policy.ShouldRestart(70, now.AddMinutes(10.5)));
    }

    [Fact]
    public void UpdateKeepsPreviousVersionUntilCommit()
    {
        var (target, source, previous) = CreateInstallation();
        var installation = new UpdateInstallation(target);
        installation.Install(source);
        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal("old", File.ReadAllText(previous));
        installation.Commit();
        Assert.False(File.Exists(previous));
    }

    [Fact]
    public void FailedStartRestoresPreviousVersion()
    {
        var (target, source, previous) = CreateInstallation();
        var installation = new UpdateInstallation(target);
        installation.Install(source);
        Assert.True(installation.RollBack());
        Assert.Equal("old", File.ReadAllText(target));
        Assert.Equal(["app.exe"], Directory.GetFiles(Path.GetDirectoryName(target)!).Select(Path.GetFileName));
        Assert.False(File.Exists(previous));
    }

    [Fact]
    public void DamagedUpdateIsFoundBeforeItIsStarted()
    {
        var (_, source, _) = CreateInstallation();
        Assert.False(UpdateInstallation.IsCompleteProgram(source));
        Assert.False(UpdateInstallation.IsCompleteProgram(source + ".missing"));

        File.WriteAllBytes(source, CreateProgram(Machine.Amd64));
        Assert.True(UpdateInstallation.IsCompleteProgram(source));
        File.WriteAllBytes(source, CreateProgram(Machine.Amd64)[..^64]);
        Assert.False(UpdateInstallation.IsCompleteProgram(source));
        File.WriteAllBytes(source, CreateProgram(Machine.I386));
        Assert.False(UpdateInstallation.IsCompleteProgram(source));
    }

    private static byte[] CreateProgram(Machine machine)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("app"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        var program = new BlobBuilder();
        new ManagedPEBuilder(new PEHeaderBuilder(machine, imageCharacteristics: Characteristics.ExecutableImage), new MetadataRootBuilder(metadata), new BlobBuilder()).Serialize(program);
        return program.ToArray();
    }

    [Fact]
    public void RetryNeverDeletesTheOnlyWorkingCopy()
    {
        var (target, source, previous) = CreateInstallation();
        File.Move(target, previous);
        var installation = new UpdateInstallation(target);
        Assert.Throws<FileNotFoundException>(() => installation.Install(source + ".missing"));
        Assert.Equal("old", File.ReadAllText(target));
        File.Move(target, previous);
        installation.Install(source);
        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal("old", File.ReadAllText(previous));
    }

    [Theory]
    [InlineData(40, 0, 1000, "Started")]     // Confirms after 10 s.
    [InlineData(9999, 0, 1000, "StillRunning")]
    [InlineData(9999, 0, 0, "Exited")]
    [InlineData(200, 20, 60, "Started")]     // Gap of 10 s while the watchdog restarts the app.
    public void StartupIsJudgedByConfirmationThenByProcess(int confirmedAt, int gapStart, int gapEnd, string expected)
    {
        var step = 0;
        var isGap = gapStart > 0;
        var result = UpdateInstallation.WaitForStartup(
            () => step >= confirmedAt,
            () => isGap ? step < gapStart || step >= gapEnd : step < gapEnd,
            _ => step++, TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(20));
        Assert.Equal(expected, result.ToString());
    }

    [Fact]
    public void VersionThatCannotConfirmIsAcceptedAfterRunningWithoutABreak()
    {
        var now = TimeSpan.Zero;
        var running = true;
        var accepted = UpdateInstallation.StaysRunning(() => running, TimeSpan.FromSeconds(15), () => now);
        Assert.False(accepted());
        now = TimeSpan.FromSeconds(14);
        Assert.False(accepted());
        running = false;
        Assert.False(accepted());
        running = true;
        now = TimeSpan.FromSeconds(20);
        Assert.False(accepted());
        now = TimeSpan.FromSeconds(35);
        Assert.True(accepted());
    }

    [Fact]
    public void StartupSignalWritesOnlyTheRequestedFile()
    {
        var path = Path.Combine(CreateDirectory(), "app-started");
        UpdateStartupSignal.Report([]);
        UpdateStartupSignal.Report([UpdateStartupSignal.ArgumentName]);
        UpdateStartupSignal.Report([UpdateStartupSignal.ArgumentName, path]);
        Assert.True(File.Exists(path));
        File.WriteAllText(path, "kept");
        UpdateStartupSignal.Report([UpdateStartupSignal.ArgumentName, path]);
        Assert.Equal("kept", File.ReadAllText(path));
    }

    [Fact]
    public void OldLogArchivesArePruned()
    {
        var directory = CreateDirectory();
        for (var index = 0; index < 13; index++) File.WriteAllText(Path.Combine(directory, $"debug-20260101-0000{index:00}.log"), "");
        File.WriteAllText(Path.Combine(directory, "debug.log"), "");
        DataSourceDebugLog.PruneArchives(directory);
        var left = Directory.GetFiles(directory).Select(Path.GetFileName).Order().ToArray();
        Assert.Equal(11, left.Length);
        Assert.Contains("debug.log", left);
        Assert.DoesNotContain("debug-20260101-000002.log", left);
        Assert.Contains("debug-20260101-000003.log", left);
    }

    private static (string Target, string Source, string Previous) CreateInstallation()
    {
        var directory = CreateDirectory();
        var source = Path.Combine(CreateDirectory(), "download.exe");
        var target = Path.Combine(directory, "app.exe");
        File.WriteAllText(target, "old");
        File.WriteAllText(source, "new");
        return (target, source, Path.Combine(directory, "app.previous.exe"));
    }

    private static string CreateDirectory() =>
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "VTSD-tests", Guid.NewGuid().ToString("N"))).FullName;
}
