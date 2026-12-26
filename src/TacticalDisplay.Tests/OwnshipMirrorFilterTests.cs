using TacticalDisplay.App.Data;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class OwnshipMirrorFilterTests
{
    [Fact]
    public void Observe_SuppressesMirrorButKeepsCloseWingman()
    {
        var filter = new OwnshipMirrorFilter();
        var start = DateTimeOffset.UtcNow;
        for (var index = 0; index < 3; index++)
        {
            var time = start.AddMilliseconds(index * 500);
            var ownship = new OwnshipState("OWN", 60 + index * 0.001, 24, 5000 + index * 10, 90 + index, 250 + index, time);
            var mirror = new TrafficContactState("10", null, ownship.LatitudeDeg, ownship.LongitudeDeg,
                ownship.AltitudeFt, ownship.HeadingDeg, ownship.SpeedKt, time);
            var offset = GeoMath.DestinationPoint(ownship.LatitudeDeg, ownship.LongitudeDeg, 120, 0.025);
            var wingman = mirror with { Id = "11", LatitudeDeg = offset.latitudeDeg, LongitudeDeg = offset.longitudeDeg };

            Assert.Equal(index == 2, filter.Observe(10, ownship, mirror));
            Assert.False(filter.Observe(11, ownship, wingman));
        }

        Assert.Equal("10", Assert.Single(filter.GetSuppressedIds(start.AddSeconds(1))));
    }

    [Fact]
    public void Observe_RepeatedOwnshipSampleDoesNotConfirmAndSeparationClearsSuppression()
    {
        var filter = new OwnshipMirrorFilter();
        var time = DateTimeOffset.UtcNow;
        var ownship = new OwnshipState("OWN", 60, 24, 5000, 90, 250, time);
        var contact = new TrafficContactState("10", null, 60, 24, 5000, 90, 250, time);
        Assert.False(filter.Observe(10, ownship, contact));
        Assert.False(filter.Observe(10, ownship, contact with { Timestamp = time.AddMilliseconds(100) }));
        Assert.False(filter.Observe(10, ownship, contact with { Timestamp = time.AddMilliseconds(200) }));
        var second = time.AddMilliseconds(500);
        var third = time.AddSeconds(1);
        Assert.False(filter.Observe(10, ownship with { Timestamp = second }, contact with { Timestamp = second }));
        Assert.True(filter.Observe(10, ownship with { Timestamp = third }, contact with { Timestamp = third }));
        var fourth = time.AddMilliseconds(1500);
        Assert.False(filter.Observe(10, ownship with { Timestamp = fourth }, contact with { Timestamp = fourth, LatitudeDeg = 60.001 }));
        Assert.Empty(filter.GetSuppressedIds(fourth));
    }

    [Fact]
    public void Observe_SuppressesUserAircraftAtOnce()
    {
        var filter = new OwnshipMirrorFilter();
        var time = DateTimeOffset.UtcNow;
        var contact = new TrafficContactState("3211264", null, 60, 24, 36000, 218, 471, time);

        Assert.True(filter.Observe(3211264, null, contact, isUserAircraft: true));
        Assert.Equal("3211264", Assert.Single(filter.GetSuppressedIds(time)));
    }

    [Fact]
    public void Observe_TrustsUserFlagOnlyNearOwnship()
    {
        var filter = new OwnshipMirrorFilter();
        var time = DateTimeOffset.UtcNow;
        var ownship = new OwnshipState("OWN", 60, 24, 36000, 218, 471, time);
        // One second at 471 kt is 0.13 NM.
        var own = GeoMath.DestinationPoint(60, 24, 218, 0.13);
        var other = GeoMath.DestinationPoint(60, 24, 218, 1);
        var contact = new TrafficContactState("10", null, own.latitudeDeg, own.longitudeDeg, 36000, 218, 471, time.AddSeconds(1));
        var player = contact with { Id = "11", LatitudeDeg = other.latitudeDeg, LongitudeDeg = other.longitudeDeg };

        Assert.True(filter.Observe(10, ownship, contact, isUserAircraft: true));
        Assert.False(filter.Observe(11, ownship, player, isUserAircraft: true));
        Assert.Equal("10", Assert.Single(filter.GetSuppressedIds(time.AddSeconds(1))));
    }

    [Fact]
    public void Observe_SuppressesFastMirrorSampledLaterButKeepsAircraftBeside()
    {
        var filter = new OwnshipMirrorFilter();
        var start = DateTimeOffset.UtcNow;
        const double speedKt = 471;
        // The timestamps differ by 100 ms, but the positions by 60 ms.
        var flownNm = speedKt * TimeSpan.FromMilliseconds(60).TotalHours;
        for (var index = 0; index < 3; index++)
        {
            var time = start.AddMilliseconds(index * 500);
            var position = GeoMath.DestinationPoint(60, 24, 218, speedKt * (time - start).TotalHours);
            var ownship = new OwnshipState("OWN", position.latitudeDeg, position.longitudeDeg, 36000, 218, speedKt, time);
            TrafficContactState At(string id, double bearingDeg, double distanceNm)
            {
                var point = GeoMath.DestinationPoint(ownship.LatitudeDeg, ownship.LongitudeDeg, bearingDeg, distanceNm);
                return new TrafficContactState(id, null, point.latitudeDeg, point.longitudeDeg, 36000, 218, speedKt, time.AddMilliseconds(100));
            }

            Assert.Equal(index == 2, filter.Observe(10, ownship, At("10", 218, flownNm)));
            Assert.False(filter.Observe(11, ownship, At("11", 308, 0.008)));
            Assert.False(filter.Observe(12, ownship, At("12", 38, 0.015)));
        }
    }

    [Fact]
    public void ApplySnapshot_RemovesSuppressedMirrorImmediately()
    {
        var repository = new TrafficRepository();
        var settings = new TacticalDisplaySettings();
        var classification = new ClassificationConfig();
        var time = DateTimeOffset.UtcNow;
        var ownship = new OwnshipState("OWN", 60, 24, 5000, 90, 250, time);
        var mirror = new TrafficContactState("10", null, 60, 24, 5000, 90, 250, time);
        var wingman = mirror with { Id = "11", LatitudeDeg = 60.0004 };
        repository.ApplySnapshot(new TrafficSnapshot(ownship, [mirror, wingman], time), classification, settings);
        Assert.Equal(2, repository.Count);

        var next = time.AddSeconds(1);
        var snapshot = new TrafficSnapshot(ownship with { Timestamp = next },
            [wingman with { Timestamp = next }], next)
        {
            SuppressedOwnshipContactIds = ["10"]
        };
        repository.ApplySnapshot(snapshot, classification, settings);

        Assert.Null(repository.GetTrackedContact("10"));
        Assert.NotNull(repository.GetTrackedContact("11"));
    }
}
