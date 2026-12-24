using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class TrailThinnerTests
{
    [Fact]
    public void KeepsTheShapeAndBothEndsWithFarFewerPoints()
    {
        // 90 seconds at 450 knots, ten points a second, in a turn of three degrees a second.
        var trail = new List<PositionHistoryPoint>();
        var (latitude, longitude) = (60.0, 25.0);
        for (var i = 0; i < 900; i++)
        {
            trail.Add(new PositionHistoryPoint(latitude, longitude, 20000, DateTimeOffset.UnixEpoch.AddSeconds(i / 10.0)));
            var heading = i * 0.3 * Math.PI / 180;
            latitude += 0.0125 * Math.Cos(heading) / 60;
            longitude += 0.0125 * Math.Sin(heading) / 60 / Math.Cos(latitude * Math.PI / 180);
        }

        var thinned = TrailThinner.Thin(trail, 0.2);
        Assert.InRange(thinned.Count, 50, 60);
        Assert.Equal(trail[0], thinned[0]);
        Assert.Equal(trail[^1], thinned[^1]);
        Assert.All(thinned.Zip(thinned.Skip(1)).SkipLast(1), pair => Assert.InRange(
            double.Hypot((pair.Second.LatitudeDeg - pair.First.LatitudeDeg) * 60, (pair.Second.LongitudeDeg - pair.First.LongitudeDeg) * 30), 0.19, 0.23));
        Assert.Empty(TrailThinner.Thin([], 0.2));
        Assert.Equal(2, TrailThinner.Thin([trail[0], trail[1]], 0.2).Count);
    }
}
