using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class FuelAmountTests
{
    [Theory]
    [InlineData("1500", 1500)]
    [InlineData(" 1,500 ", 1500)]
    [InlineData("1.500", 1500)]
    [InlineData("1 500", 1500)]
    [InlineData("1\u00a0500", 1500)]
    [InlineData("12,500", 12500)]
    [InlineData("1,250,000", 1250000)]
    [InlineData("1,500.5", 1500.5)]
    [InlineData("0,5", 0.5)]
    [InlineData("0.500", 0.5)]
    [InlineData("1500.25", 1500.25)]
    [InlineData("0", 0)]
    public void ReadsWhatPilotsType(string text, double expected)
    {
        Assert.True(FuelAmount.TryParse(text, out var amount));
        Assert.Equal(expected, amount, 6);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1,")]
    [InlineData("-5")]
    [InlineData("15 00")]
    [InlineData("1,500.000,5")]
    [InlineData("1500 LB")]
    [InlineData("1e5")]
    public void RefusesTheRest(string? text) => Assert.False(FuelAmount.TryParse(text, out _));
}
