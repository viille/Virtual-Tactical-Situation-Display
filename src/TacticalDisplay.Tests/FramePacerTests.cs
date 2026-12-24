using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class FramePacerTests
{
    [Theory]
    [InlineData(60, 60, 60)]
    [InlineData(75, 60, 75)]
    [InlineData(120, 60, 60)]
    [InlineData(144, 60, 72)]
    [InlineData(60, 30, 30)]
    [InlineData(60, 120, 60)]
    public void DrawsEvenlySpacedMonitorFrames(double monitorHz, double rateHz, double expectedHz)
    {
        var pacer = new FramePacer();
        var drawn = Enumerable.Range(0, (int)monitorHz * 4).Where(frame => pacer.ShouldDraw(TimeSpan.FromSeconds(frame / monitorHz), rateHz)).ToArray();
        Assert.Single(drawn.Zip(drawn.Skip(1), (a, b) => b - a).Distinct());
        Assert.Equal(expectedHz, drawn.Length / 4.0, 0.5);
        Assert.False(pacer.ShouldDraw(TimeSpan.FromSeconds(drawn[^1] / monitorHz), rateHz));
    }

    [Fact]
    public void TurnRateMovesFromTheOldDefaultButKeepsAChoice()
    {
        Assert.Equal(60, new TacticalDisplaySettings().EffectiveTurnRateHz);
        Assert.Equal(60, new TacticalDisplaySettings { RenderRateFps = 24 }.EffectiveTurnRateHz);
        Assert.Equal(40, new TacticalDisplaySettings { RenderRateFps = 40 }.EffectiveTurnRateHz);
        Assert.Equal(24, new TacticalDisplaySettings { TurnRateHz = 24 }.EffectiveTurnRateHz);
        Assert.Equal(60, new TacticalDisplaySettings { TurnRateHz = double.NaN }.EffectiveTurnRateHz);
        Assert.Equal(120, new TacticalDisplaySettings { TurnRateHz = 900 }.EffectiveTurnRateHz);
    }
}
