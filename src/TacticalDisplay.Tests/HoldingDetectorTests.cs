using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class HoldingDetectorTests
{
    private readonly HoldingDetector _detector = new();
    private double _latitude = 60, _longitude = 25, _course = 90, _windNorthKt;
    private DateTimeOffset _time = DateTimeOffset.UnixEpoch.AddDays(20000);
    private TankerTrack? _found;
    private double? _wanted;
    private int _step;

    /// <summary>A leg to a distance, or a turn to a heading, with a little weaving as from an autopilot. The wind moves the aircraft sideways.</summary>
    private void Fly(double speedKt, double seconds, double turnDeg = 0)
    {
        _found = null;
        for (var second = 0; second < seconds; second++)
        {
            _course += turnDeg / seconds;
            var heading = (_course + 1.5 * Math.Sin(_step++ / 9.0)) * Math.PI / 180;
            var (north, east) = (speedKt * Math.Cos(heading) + _windNorthKt, speedKt * Math.Sin(heading));
            var (track, speed) = (GeoMath.NormalizeDegrees(Math.Atan2(east, north) * 180 / Math.PI), Math.Sqrt(north * north + east * east));
            (_latitude, _longitude) = GeoMath.DestinationPoint(_latitude, _longitude, track, speed / 3600);
            _time = _time.AddSeconds(1);
            var own = new OwnshipState("own", _latitude, _longitude, 22100, track, speed, _time, GroundTrackDeg: track);
            if (_detector.Add(own, _wanted) is { } found) _found = found;
        }
    }

    [Theory]
    [InlineData(90, 1)]
    [InlineData(355, 1)]
    [InlineData(90, -1)]
    [InlineData(182, -1)]
    public void HoldingIsFoundInTheSecondTurn(double course, int side)
    {
        _course = course;
        Fly(400, 300);
        var (latitude, longitude) = (_latitude, _longitude);
        Fly(400, 141, side * 180);
        Assert.Null(_found);
        Fly(400, 270);
        Assert.Null(_found);
        Fly(400, 141, side * 180);
        Assert.NotNull(_found);
        Assert.Equal(side > 0, _found.TurnsRight);
        Assert.InRange(GeoMath.DistanceNm(latitude, longitude, _found.AnchorLatitudeDeg, _found.AnchorLongitudeDeg), 0, 0.5);
        Assert.InRange(Math.Abs(GeoMath.SignedRelativeBearingDeg(course, _found.InboundCourseDeg)), 0, 1.5);
        Assert.InRange(_found.LegNm, 29.2, 30.8);
        Assert.InRange(_found.WidthNm, 9.3, 10.7);
        Assert.Equal((22000, 400), (_found.AltitudeFt, _found.SpeedKt));
        Assert.NotNull(_found.Find(_latitude, _longitude, _course));
    }

    /// <summary>The next laps give the same track, with the same leg as the inbound one.</summary>
    [Fact]
    public void LaterLapsGiveTheSameTrack()
    {
        TankerTrack? first = null;
        for (var half = 0; half < 8; half++)
        {
            Fly(400, 270);
            Fly(400, 141, 180);
            if (half == 0) continue;
            Assert.NotNull(_found);
            first ??= _found;
            _wanted = first.InboundCourseDeg;
            Assert.True(_found.IsCloseTo(first), $"{_found} {first}");
        }
    }

    /// <summary>
    /// As a flight management system flies it: an inbound leg along the course to the fix, and an outbound heading with three times the drift.
    /// The wind makes one turn wide and the other one narrow.
    /// </summary>
    [Theory]
    [InlineData(30)]
    [InlineData(-60)]
    public void AnchorStaysAtTheFixInACrosswind(double windNorthKt)
    {
        const double Speed = 420;
        _windNorthKt = windNorthKt;
        var drift = Math.Asin(windNorthKt / Speed) * 180 / Math.PI;
        var (fixLatitude, fixLongitude) = (60.0, 25.0);
        TankerTrack? track = null;
        _longitude = 24;
        for (var lap = 0; lap < 4; lap++)
        {
            while (_longitude < fixLongitude)
            {
                // Back to the course line with at most 30 degrees.
                var aim = 90 + drift + Math.Clamp((_latitude - fixLatitude) * 60 * 20, -30, 30);
                Fly(Speed, 1, Math.Clamp(GeoMath.SignedRelativeBearingDeg(_course, aim), -1.3, 1.3));
            }
            TankerTrack? atFix = null;
            var outbound = 270 - 3 * drift;
            void TurnRightTo(double heading)
            {
                while (Math.Abs(GeoMath.SignedRelativeBearingDeg(_course, heading)) > 1.3) { Fly(Speed, 1, 1.3); atFix ??= _found; }
            }
            TurnRightTo(outbound);
            if (atFix is not null)
            {
                Assert.InRange(GeoMath.DistanceNm(fixLatitude, fixLongitude, atFix.AnchorLatitudeDeg, atFix.AnchorLongitudeDeg), 0, 1);
                track ??= atFix;
                Assert.True(atFix.IsCloseTo(track), $"{atFix} {track}");
            }
            Fly(Speed, 240);
            atFix = null;
            TurnRightTo(90 + drift - 20);
            Assert.NotNull(atFix);
            _wanted = 90;
            Assert.InRange(GeoMath.DistanceNm(fixLatitude, fixLongitude, atFix.AnchorLatitudeDeg, atFix.AnchorLongitudeDeg), 0, 1);
            Assert.True(atFix.TurnsRight);
        }
        Assert.NotNull(track);
    }

    [Fact]
    public void SmallCorrectionOnALegDoesNotHideTheHolding()
    {
        Fly(400, 300);
        Fly(400, 141, 180);
        Fly(400, 120);
        Fly(400, 8, 9);
        Fly(400, 30);
        Fly(400, 8, -9);
        Fly(400, 120);
        Fly(400, 141, 180);
        Assert.NotNull(_found);
        Assert.InRange(_found.LegNm, 30, 33);
    }

    [Fact]
    public void OtherFlyingIsNoHolding()
    {
        // Back the way it came, a turn to the other side, a route with corners, and a jump.
        Fly(400, 300);
        Fly(400, 141, 180);
        Fly(400, 300);
        Fly(400, 141, -180);
        Assert.Null(_found);
        foreach (var turn in new[] { 70, 60, -80, 100 })
        {
            Fly(400, 200);
            Fly(400, 60, turn);
            Assert.Null(_found);
        }
        Fly(400, 300);
        Fly(400, 141, 180);
        Fly(400, 300);
        _latitude += 1;
        Fly(400, 141, 180);
        Assert.Null(_found);
    }
}
