using TacticalDisplay.Core.Models;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class TurnRateSettingTests
{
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
