using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class DemoScenarioTests
{
    [Fact]
    public void EverythingKeepsFlyingOnTheScopeForHours()
    {
        for (var second = 0; second < 4 * 3600; second += 7)
        {
            var now = DemoScenario.GetTraffic(TimeSpan.FromSeconds(second), DateTimeOffset.UnixEpoch);
            var next = DemoScenario.GetTraffic(TimeSpan.FromSeconds(second + 1), DateTimeOffset.UnixEpoch);
            foreach (var contact in now.Contacts)
                Assert.InRange(GeoMath.DistanceNm(now.Ownship!.LatitudeDeg, now.Ownship.LongitudeDeg, contact.LatitudeDeg, contact.LongitudeDeg), 0.5, 50);

            var speed = now.Ownship!.SpeedKt!.Value;
            // The aircraft move where they point, at the speed they report.
            Assert.InRange(GeoMath.DistanceNm(now.Ownship.LatitudeDeg, now.Ownship.LongitudeDeg, next.Ownship!.LatitudeDeg, next.Ownship.LongitudeDeg), speed / 3600 - 0.003, speed / 3600 + 0.003);
            var track = GeoMath.InitialBearingDeg(now.Ownship.LatitudeDeg, now.Ownship.LongitudeDeg, next.Ownship.LatitudeDeg, next.Ownship.LongitudeDeg);
            Assert.InRange(System.Math.Abs(GeoMath.SignedRelativeBearingDeg(now.Ownship.HeadingDeg, track)), 0, 2);
            Assert.InRange(now.Ownship.HeadingDeg, 0, 360);
        }
    }

    [Fact]
    public void TheOwnAircraftHasAMagneticVariation() =>
        Assert.Equal(10, DemoScenario.GetTraffic(TimeSpan.Zero, DateTimeOffset.UnixEpoch).Ownship!.MagneticVariationDeg);

    [Theory]
    [InlineData(1820, 10.0)]
    [InlineData(-1820, -10.0)]
    [InlineData(0, null)]
    public void TheVariationOfXpuipcIsReadInDegreesEast(short raw, double? expected)
    {
        var actual = TacticalDisplay.App.Data.XPlaneTrafficFeed.ToMagneticVariationDeg(raw);
        Assert.Equal(expected.HasValue, actual.HasValue);
        if (expected is { } degrees) Assert.Equal(degrees, actual!.Value, 1);
    }

    [Fact]
    public void TheNearestTsaIsActiveAndStaysActive()
    {
        AirspaceArea Area(string name, string type, double latitude) => new(name, type, 95, 285, false, null, null, [new([new(latitude, 25), new(latitude + 0.1, 25), new(latitude, 25.2)])]);
        AirspaceArea[] areas = [Area("FAR", "TSA", 62), Area("NEAR", "TSA", 60.4), Area("DANGER", "Danger", 60.3)];

        var shown = DemoScenario.WithActiveTsa(areas).Select(area => AirspaceBookingVisibility.Resolve(area, DateTimeOffset.UtcNow.AddDays(3), showUpcoming: true)).ToArray();

        var active = Assert.Single(shown, area => area.IsActive);
        Assert.Equal(("NEAR", 9500, 28500), (active.Name, active.ActiveLowerAltitudeFt, active.ActiveUpperAltitudeFt));
        Assert.Single(DemoScenario.WithActiveTsa([]), area => AirspaceBookingVisibility.Resolve(area, DateTimeOffset.UtcNow, false).IsActive);
    }

    [Fact]
    public void TheAirportIsOpenUnlessItReallyIs()
    {
        var added = Assert.Single(DemoScenario.WithOpenAirport([]));
        Assert.Equal("EFHK", added.Id);
        AtcSector[] real = [new("EFHK", [new("EFHK_APP", "119.100")], [], new(60.3, 24.9))];
        Assert.Same(real, DemoScenario.WithOpenAirport(real));
    }
}
