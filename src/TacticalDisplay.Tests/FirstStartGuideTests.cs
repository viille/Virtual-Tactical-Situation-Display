using TacticalDisplay.App.Cloud;
using TacticalDisplay.App.Data;
using TacticalDisplay.App.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class FirstStartGuideTests
{
    [Theory]
    [InlineData("FlightSimulator2024", DataSourceModes.Msfs)]
    [InlineData("FlightSimulator", DataSourceModes.Msfs)]
    [InlineData("X-Plane", DataSourceModes.XPlane12)]
    [InlineData("notepad", null)]
    public void RunningSimulatorIsFound(string process, string? expected) =>
        Assert.Equal(expected, FirstStartGuide.FindRunningSimulator(name => name == process));

    [Fact]
    public void EveryDataSourceCanBeChosen() =>
        Assert.Equal([DataSourceModes.Demo, DataSourceModes.Msfs, DataSourceModes.XPlane12, DataSourceModes.XPlaneLegacy],
            FirstStartGuide.Simulators.Select(simulator => DataSourceModes.Normalize(simulator.Mode)).Order(StringComparer.Ordinal));

    [Fact]
    public void WaitingForTheSimulatorTellsWhatToDo()
    {
        var checks = Check(DataSourceModes.Msfs, connected: false, hasOwnship: false);
        Assert.Equal(("Start MSFS", GuideCheckState.Waiting), (checks[0].Text, checks[0].State));
        Assert.Equal(GuideCheckState.Waiting, checks[1].State);
        Assert.Contains("connects by itself", FirstStartGuide.Summarize(DataSourceModes.Msfs, false, false));
    }

    [Fact]
    public void ConnectedWithoutAFlightIsNotReady()
    {
        var checks = Check(DataSourceModes.Msfs, connected: true, hasOwnship: false);
        Assert.Equal(GuideCheckState.Ok, checks[0].State);
        Assert.Contains("Load a flight", checks[1].Text);
        Assert.NotEqual("You are ready to fly.", FirstStartGuide.Summarize(DataSourceModes.Msfs, true, false));
        Assert.Equal("You are ready to fly.", FirstStartGuide.Summarize(DataSourceModes.Msfs, true, true));
    }

    [Fact]
    public void SkippedPartsAreNotFaults()
    {
        var checks = Check(DataSourceModes.Demo, connected: true, hasOwnship: true);
        Assert.Equal(["Simulator", "VTSD Cloud", "TacticalLink"], checks.Select(check => check.Title));
        Assert.All(checks, check => Assert.Equal(GuideCheckState.NotUsed, check.State));
    }

    [Theory]
    [InlineData(null, "Waiting")]
    [InlineData(true, "Ok")]
    [InlineData(false, "Problem")]
    public void LinkServerIsTestedOnlyAfterTheSignIn(bool? answers, string expected)
    {
        Assert.Equal(expected, Check(DataSourceModes.Msfs, true, true, AuthStatus.SignedIn, answers)[^1].State.ToString());
        Assert.Equal(GuideCheckState.NotUsed, Check(DataSourceModes.Msfs, true, true, AuthStatus.SignedOut, answers)[^1].State);
    }

    private static IReadOnlyList<GuideCheck> Check(string mode, bool connected, bool hasOwnship, AuthStatus account = AuthStatus.SignedOut, bool? answers = null) =>
        FirstStartGuide.Check(mode, connected, hasOwnship, "Start MSFS", "4 contacts", account, answers);
}
