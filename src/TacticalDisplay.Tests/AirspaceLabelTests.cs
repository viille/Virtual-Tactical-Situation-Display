using System.Globalization;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class AirspaceLabelTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 23, 22, 30, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(9500, 24500, "FL095-FL245")]
    [InlineData(0, 99900, "SFC-UNL")]
    [InlineData(null, 24500, "?-FL245")]
    [InlineData(null, null, "SFC-FL660")]
    public void BlockIsTheBookedOneOrElseThePublishedOne(int? lower, int? upper, string block)
    {
        Assert.Equal(block, AirspaceLabel.Block(Area(lower, upper)));
        Assert.Equal(block, AirspaceLabel.Block(Area(lower, upper) with { IsUpcoming = false, IsActive = true }));
    }

    [Fact]
    public void BlockIsEmptyWhenNothingIsKnown() =>
        Assert.Empty(AirspaceLabel.Block(Area(null, null) with { LowerFlightLevel = null, UpperFlightLevel = null }));

    [Theory]
    [InlineData("en-US")]
    [InlineData("fi-FI")]
    public void UpcomingTitlesGetShorterAndLookTheSameInEveryLanguage(string culture)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(culture) { DateTimeFormat = { TimeSeparator = culture == "fi-FI" ? "." : ":" } };
            Assert.Equal(["EFD123 22:30Z-01:00Z", "EFD123 22:30Z", "EFD123"], AirspaceLabel.UpcomingTitles(Area(null, null)));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void ExtentIsTheSmallerSideOfTheArea()
    {
        Assert.Equal(30, AirspaceLabel.SmallestExtentNm(Area(null, null)), 0);
        Assert.Equal(0, AirspaceLabel.SmallestExtentNm(Area(null, null) with { Polygons = [] }));
    }

    private static AirspaceArea Area(int? lower, int? upper) => new("EFD123", "D", 0, 660, false, lower, upper,
        [new AirspacePolygon([new(59.5, 24), new(60.5, 24), new(60.5, 25), new(59.5, 25)])], Start, Start.AddHours(2.5), true);
}
