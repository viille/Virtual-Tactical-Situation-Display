using TacticalDisplay.App.Data;
using TacticalDisplay.App.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class ConnectionGuidanceTests
{
    [Theory]
    [InlineData(DataSourceModes.Msfs, false, false, "Start MSFS")]
    [InlineData(DataSourceModes.XPlane12, false, false, "Start X-Plane 12")]
    [InlineData(DataSourceModes.XPlaneLegacy, false, true, "XPUIPC")]
    [InlineData(DataSourceModes.Msfs, true, false, "Load a flight")]
    [InlineData(DataSourceModes.Msfs, true, true, null)]
    [InlineData(DataSourceModes.Demo, false, false, null)]
    [InlineData(DataSourceModes.Demo, true, true, null)]
    public void NextStepFitsTheSituation(string mode, bool connected, bool hasOwnship, string? expected)
    {
        var text = ConnectionGuidance.Describe(mode, connected, hasOwnship);

        if (expected is null) Assert.Null(text);
        else Assert.Contains(expected, text);
    }

    [Fact]
    public void RunningMsfsIsNotToldToStart() =>
        Assert.Contains("MSFS is running", ConnectionGuidance.Describe(DataSourceModes.Msfs, connected: false, hasOwnship: false, simulatorRunning: true));

    [Theory]
    [InlineData(DataSourceModes.Demo, true, "Demo traffic")]
    [InlineData(DataSourceModes.Msfs, true, "Simulator connected")]
    [InlineData(DataSourceModes.Msfs, false, "Waiting for simulator")]
    public void DemoIsNeverCalledConnected(string mode, bool connected, string expected) =>
        Assert.Equal(expected, ConnectionGuidance.DescribeStatus(mode, connected));
}
