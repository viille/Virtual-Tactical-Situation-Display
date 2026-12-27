using TacticalDisplay.App.TacticalLink;
using TacticalDisplay.App.ViewModels;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class TankerTrackTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(20000);
    private static readonly TankerTrack Left = new(60, 25, 90, 50, 10, false, 22000, 400);

    [Fact]
    public void LeftTrackTurnsNorthAfterAnEastboundInboundLeg()
    {
        Assert.Equal(90, Left.GetPoint(-20).CourseDeg, 3);
        Assert.Equal(60, Left.GetPoint(0).LatitudeDeg, 6);
        var outbound = Left.GetPoint(Math.PI * 5 + 1);
        Assert.Equal(270, outbound.CourseDeg, 3);
        Assert.Equal(60 + 10 / 60.0, outbound.LatitudeDeg, 2);
        Assert.True((Left with { TurnsRight = true }).GetPoint(Math.PI * 5 + 1).LatitudeDeg < 60);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryPointIsFoundAgainAndTheLineHasNoGaps(bool turnsRight)
    {
        var track = Left with { TurnsRight = turnsRight, InboundCourseDeg = 213, AnchorLatitudeDeg = 66 };
        for (var along = 0.0; along < track.LengthNm; along += 0.7)
        {
            var (here, next) = (track.GetPoint(along), track.GetPoint(along + 0.7));
            Assert.InRange(GeoMath.DistanceNm(here.LatitudeDeg, here.LongitudeDeg, next.LatitudeDeg, next.LongitudeDeg), 0.68, 0.72);
            Assert.Equal(along, track.Find(here.LatitudeDeg, here.LongitudeDeg, here.CourseDeg)!.Value, 2);
        }
    }

    [Fact]
    public void OtherAircraftAreNotOnTheTrack()
    {
        var on = Left.GetPoint(-20);
        Assert.Null(Left.Find(on.LatitudeDeg, on.LongitudeDeg, 270));
        Assert.Null(Left.Find(on.LatitudeDeg - 0.1, on.LongitudeDeg, 90));
    }

    [Fact]
    public void TimeToTheNextTurn()
    {
        AarMover At(double along) { var point = Left.GetPoint(along); return new(point.LatitudeDeg, point.LongitudeDeg, 22000, point.CourseDeg, 400, Now); }
        // 20 NM at 400 kt are 3 minutes; the turn is 15.7 NM long.
        Assert.Matches("^TURN IN (3:00|2:59)$", AarViewModel.DescribeTrack(Left, At(-20), Now));
        Assert.Matches("^TURNING 2:21$", AarViewModel.DescribeTrack(Left, At(0.001), Now));
        Assert.Equal("NOT ON TRACK", AarViewModel.DescribeTrack(Left, At(-20) with { TrackDeg = 200 }, Now));
        Assert.Equal("NO POSITION", AarViewModel.DescribeTrack(Left, At(-20), Now.AddSeconds(30)));
        Assert.Equal("NO POSITION", AarViewModel.DescribeTrack(Left, null, Now));
    }

    [Fact]
    public void ReceiverMeetsTheTankerAfterItsTurn()
    {
        var start = Left.GetPoint(-5);
        var tanker = new AarMover(start.LatitudeDeg, start.LongitudeDeg, 22000, start.CourseDeg, 400, Now);
        // Far to the west and slower than the tanker: without the track it could never catch it.
        var receiver = new AarMover(60.1, 21, 21000, 90, 380, Now);
        Assert.Equal(AarRendezvousState.NoSolution, AarRendezvous.Calculate(receiver, tanker, Now)!.State);
        var way = AarRendezvous.Calculate(receiver, tanker, Now, Left)!;
        Assert.Equal(AarRendezvousState.Joining, way.State);
        var join = Left.GetPoint(-5 + 400 * way.TimeSeconds!.Value / 3600 - 1);
        Assert.InRange(GeoMath.DistanceNm(join.LatitudeDeg, join.LongitudeDeg, way.MeetLatitudeDeg!.Value, way.MeetLongitudeDeg!.Value), 0, 0.01);
        Assert.InRange(GeoMath.DistanceNm(60.1, 21, join.LatitudeDeg, join.LongitudeDeg) - 380 * way.TimeSeconds.Value / 3600, -0.1, 0);
        Assert.True(way.IsReceiverInbound);
    }

    [Fact]
    public void TextKeepsTheTrack()
    {
        Assert.True(TankerTrack.TryParse(Left.ToString(), out var same));
        Assert.Equal(Left, same);
        foreach (var bad in new[] { null, "", "60;25;90;50;10;X;22000;400", "NaN;25;90;50;10;L;22000;400", "60;25;90;500;10;L;22000;400", "60;25;90;50;10;L;22000", "1e1;25;90;50;10;L;22000;400", new string('1', 200) })
            Assert.False(TankerTrack.TryParse(bad, out _), bad);
    }

    [Theory]
    [InlineData("603015N0253030E", 60.504167, 25.508333)]
    [InlineData(" 60°30'15\" N 025°30'30\" e ", 60.504167, 25.508333)]
    [InlineData("6030.25N02530.5E", 60.504167, 25.508333)]
    [InlineData("603015S0253030W", -60.504167, -25.508333)]
    [InlineData("60.504167, 25.508333", 60.504167, 25.508333)]
    [InlineData("60,504167 25,508333", 60.504167, 25.508333)]
    public void PositionsAreRead(string text, double latitude, double longitude)
    {
        Assert.True(TankerTrack.TryParsePosition(text, out var lat, out var lon));
        Assert.Equal(latitude, lat, 5);
        Assert.Equal(longitude, lon, 5);
    }

    [Theory]
    [InlineData("")]
    [InlineData("606015N0253030E")]
    [InlineData("603015N253030E")]
    [InlineData("99.5 25.5")]
    [InlineData("anchor")]
    public void WrongPositionsAreRefused(string text) => Assert.False(TankerTrack.TryParsePosition(text, out _, out _));

    [Fact]
    public void PositionTextIsReadBack()
    {
        Assert.Equal("603015N0253030E", TankerTrack.FormatPosition(60.504167, 25.508333));
        Assert.Equal("610000S0003030W", TankerTrack.FormatPosition(-60.99999, -0.508333));
    }

    [Theory]
    [InlineData(200, 7)]
    [InlineData(400, 10)]
    [InlineData(700, 20)]
    public void WidthFollowsTheSpeed(double speed, double width) => Assert.Equal(width, TankerTrack.GetWidthNm(speed));
}
