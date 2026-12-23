using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class UpcomingAirspaceLabelTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 23, 22, 30, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(9500, 24500, "to 01:00Z FL095-FL245")]
    [InlineData(0, 99900, "to 01:00Z SFC-UNL")]
    [InlineData(null, null, "to 01:00Z")]
    [InlineData(null, 24500, "to 01:00Z ?-FL245")]
    public void TitleIsShortAndDetailHoldsTheRest(int? lower, int? upper, string detail)
    {
        var area = Area(lower, upper);
        Assert.Equal("EFD123 22:30Z", UpcomingAirspaceLabel.Title(area));
        Assert.Equal(detail, UpcomingAirspaceLabel.Detail(area));
    }

    [Fact]
    public void ExtentIsTheSmallerSideOfTheArea()
    {
        Assert.Equal(30, UpcomingAirspaceLabel.SmallestExtentNm(Area(null, null)), 0);
        Assert.Equal(0, UpcomingAirspaceLabel.SmallestExtentNm(Area(null, null) with { Polygons = [] }));
    }

    private static AirspaceArea Area(int? lower, int? upper) => new("EFD123", "D", null, null, false, lower, upper,
        [new AirspacePolygon([new(59.5, 24), new(60.5, 24), new(60.5, 25), new(59.5, 25)])], Start, Start.AddHours(2.5), true);
}
