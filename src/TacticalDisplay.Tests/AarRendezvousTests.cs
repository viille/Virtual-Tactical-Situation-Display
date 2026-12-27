using TacticalDisplay.App.TacticalLink;
using TacticalDisplay.Core.Math;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class AarRendezvousTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly AarMover Tanker = new(66, 26, 20000, 90, 300, Now);

    /// <summary>Places a receiver by distance and direction from the tanker.</summary>
    private static AarMover Receiver(double fromTankerDeg, double distanceNm, double trackDeg, double speedKt, double altitudeFt = 19000)
    {
        var (latitude, longitude) = GeoMath.DestinationPoint(Tanker.Latitude, Tanker.Longitude, fromTankerDeg, distanceNm);
        return new(latitude, longitude, altitudeFt, trackDeg, speedKt, Now);
    }

    [Fact]
    public void ReceiverFromBehindJoinsOneMileBehind()
    {
        // 21 NM behind and 100 kt faster: 20 NM to gain takes 12 minutes.
        var way = AarRendezvous.Calculate(Receiver(270, 21, 90, 400), Tanker, Now)!;
        Assert.Equal(AarRendezvousState.Joining, way.State);
        Assert.InRange(way.TimeSeconds!.Value, 700, 740);
        Assert.InRange(way.CourseDeg!.Value, 88, 92);
        Assert.True(way.IsReceiverInbound);
        Assert.Equal(-1000, way.HeightAboveTankerFt);
    }

    /// <summary>Flies the given course and measures where the tanker is then. The course is for a flat map, which is a little off over a long way.</summary>
    [Theory]
    [InlineData(0, 40)]
    [InlineData(90, 60)]
    [InlineData(200, 25)]
    public void CourseAndTimeLeadToTheJoinPoint(double fromTankerDeg, double distanceNm)
    {
        var receiver = Receiver(fromTankerDeg, distanceNm, 0, 420);
        var way = AarRendezvous.Calculate(receiver, Tanker, Now)!;
        var hours = way.TimeSeconds!.Value / 3600;
        var end = GeoMath.DestinationPoint(receiver.Latitude, receiver.Longitude, way.CourseDeg!.Value, 420 * hours);
        var tanker = GeoMath.DestinationPoint(Tanker.Latitude, Tanker.Longitude, 90, 300 * hours);
        Assert.InRange(GeoMath.DistanceNm(end.latitudeDeg, end.longitudeDeg, tanker.latitudeDeg, tanker.longitudeDeg), 0.5, 1.5);
    }

    [Fact]
    public void SlowOrParkedReceiverGetsNoCourse()
    {
        Assert.Equal(AarRendezvousState.NoSolution, AarRendezvous.Calculate(Receiver(270, 20, 90, 280), Tanker, Now)!.State);
        Assert.Equal(AarRendezvousState.NoSolution, AarRendezvous.Calculate(Receiver(90, 20, 90, 0), Tanker, Now)!.State);
    }

    [Theory]
    [InlineData(90, 1.0, 90, "Overrun")]
    [InlineData(90, 1.0, 270, "Joining")] // opposite direction: it only passes
    [InlineData(270, 1.0, 90, "InPosition")]
    [InlineData(0, 0.05, 90, "InPosition")] // beside the wing
    [InlineData(60, 0.1, 90, "InPosition")] // a little in front of the wing in formation
    public void NearTheTankerThePositionDecides(double fromTankerDeg, double distanceNm, double trackDeg, string expected) =>
        Assert.Equal(expected, AarRendezvous.Calculate(Receiver(fromTankerDeg, distanceNm, trackDeg, 320), Tanker, Now)!.State.ToString());

    [Fact]
    public void OldPositionIsNotUsed() => Assert.Null(AarRendezvous.Calculate(Receiver(270, 20, 90, 400), Tanker with { At = Now.AddSeconds(-6) }, Now));

    [Fact]
    public void ChannelsAreAPairAndStayTheSame()
    {
        var (tanker, receiver) = AarRendezvous.GetChannels("participant-1");
        Assert.Equal((tanker, receiver), AarRendezvous.GetChannels("participant-1"));
        Assert.InRange(tanker, 29, 63);
        Assert.Equal(tanker + 63, receiver);
    }
}
