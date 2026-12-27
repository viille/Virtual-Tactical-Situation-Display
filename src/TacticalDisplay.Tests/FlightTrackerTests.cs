using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class FlightTrackerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private readonly FlightTracker _tracker = new();
    private readonly List<(FlightEvent Event, double Minute)> _events = [];
    private double _seconds;
    private double _latitude = 60;
    private bool _tellsGround = true;

    /// <summary>One position each second.</summary>
    private void Fly(double minutes, double speedKt, bool isOnGround, double altitudeFt = 300, double? fuelKg = null, string? area = null)
    {
        for (var i = 0; i < minutes * 60; i++)
        {
            _seconds++;
            _latitude += speedKt / 3600 / 60;
            var result = _tracker.Update(new OwnshipState("OWN", _latitude, 25, altitudeFt, 0, speedKt, Start, IsOnGround: _tellsGround ? isOnGround : null), fuelKg, area, Start.AddSeconds(_seconds));
            if (result != FlightEvent.None) _events.Add((result, _seconds / 60));
        }
    }

    private double? Minute(DateTimeOffset? time) => (time - Start)?.TotalMinutes;

    private void FlyAWholeFlight()
    {
        Fly(5, 0, true, fuelKg: 4000);
        Fly(6, 15, true, fuelKg: 3900);
        Fly(44, 300, false, 20000, 3000);
        Fly(4, 15, true, fuelKg: 2000);
        Fly(3, 0, true, fuelKg: 1990);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MeasuresAFlightFromBlockToBlock(bool tellsGround)
    {
        _tellsGround = tellsGround;
        FlyAWholeFlight();
        var flight = _tracker.Current!;
        Assert.Equal(5, Minute(flight.OffBlockUtc)!.Value, 0.1);
        Assert.Equal(11, Minute(flight.TakeoffUtc)!.Value, 0.1);
        Assert.Equal(55, Minute(flight.LandingUtc)!.Value, 0.1);
        Assert.Equal(59, Minute(flight.OnBlockUtc)!.Value, 0.1);
        Assert.Equal([FlightEvent.TookOff, FlightEvent.Landed, FlightEvent.Finished], _events.Select(item => item.Event));
        Assert.True(flight.IsFinished);
        Assert.False(flight.StartedInAir);
        Assert.Equal(20000, flight.MaxAltitudeFt);
        Assert.Equal(220, flight.DistanceNm, 1.0);
        Assert.False(_tracker.IsUnderWay);
    }

    [Fact]
    public void AHelicopterThatLandsTwiceStopsAtTheSecondLanding()
    {
        Fly(3, 0, true);
        Fly(5, 80, false);
        Fly(0.5, 0, true);
        Fly(15, 80, false);
        Fly(3, 0, true);
        var flight = _tracker.Current!;
        Assert.True(flight.IsFinished);
        Assert.Equal(23.5, Minute(flight.OnBlockUtc)!.Value, 0.1);
        Assert.Equal(FlightEvent.Finished, _events[^1].Event);
    }

    [Fact]
    public void FuelUsedLeavesOutTheRefueling()
    {
        FlyAWholeFlight();
        var flight = _tracker.Current!;
        Assert.Equal(1010, flight.FuelUsedKg!.Value, 0.1);
        flight.Received["A"] = 500;
        flight.Given["B"] = 200;
        Assert.Equal(1310, flight.FuelUsedKg!.Value, 0.1);
    }

    [Fact]
    public void ATouchAndGoIsTheSameFlight()
    {
        Fly(1, 15, true);
        Fly(10, 200, false, 2000);
        Fly(0.5, 120, true);
        Fly(10, 200, false, 2000);
        Fly(1, 15, true);
        Fly(3, 0, true);
        Assert.Equal(2, _tracker.Current!.Landings);
        Assert.Equal(21.5, Minute(_tracker.Current.LandingUtc)!.Value, 0.1);
        Assert.Equal(1, Minute(_tracker.Current.TakeoffUtc)!.Value, 0.1);
        Assert.Equal(1, _events.Count(item => item.Event == FlightEvent.Finished));
    }

    [Fact]
    public void ABumpIsNotATakeoffAndABounceIsNotALanding()
    {
        Fly(1, 100, true);
        Fly(1 / 60.0, 100, false);
        Fly(1, 100, true);
        Assert.Null(_tracker.Current);
        Fly(1, 200, false, 2000);
        Fly(1 / 60.0, 140, true);
        Fly(1, 140, false, 2000);
        Assert.Equal(0, _tracker.Current!.Landings);
    }

    [Fact]
    public void TheNextFlightHasItsOwnTimes()
    {
        FlyAWholeFlight();
        var first = _tracker.Current!;
        // Out again after five minutes, with a wait of three minutes before the runway.
        Fly(2, 0, true);
        Fly(4, 15, true);
        Fly(3, 0, true);
        Fly(1, 15, true);
        Assert.True(_tracker.IsUnderWay);
        Fly(10, 300, false, 5000);
        Assert.NotSame(first, _tracker.Current);
        Assert.Equal(59, Minute(first.OnBlockUtc)!.Value, 0.1);
        Assert.Equal(64, Minute(_tracker.Current!.OffBlockUtc)!.Value, 0.1);
        Assert.Equal(72, Minute(_tracker.Current.TakeoffUtc)!.Value, 0.1);
        Assert.Null(_tracker.Current.LandingUtc);
    }

    [Fact]
    public void AWaitAfterTheLandingIsNotTheParkingPlace()
    {
        FlyAWholeFlight();
        Fly(2, 15, true);
        Fly(20, 0, true);
        Assert.Equal(64, Minute(_tracker.Current!.OnBlockUtc)!.Value, 0.1);
        Fly(2, 15, true);
        Fly(5, 300, false, 5000);
        Assert.Equal(84, Minute(_tracker.Current!.OffBlockUtc)!.Value, 0.1);
    }

    [Fact]
    public void AFlightThatWasAlreadyInTheAirHasNoTakeoff()
    {
        Fly(10, 300, false, 20000);
        Fly(1, 15, true);
        Fly(3, 0, true);
        var flight = _tracker.Current!;
        Assert.True(flight.StartedInAir);
        Assert.Null(flight.TakeoffUtc);
        Assert.Null(flight.OffBlockUtc);
        Assert.Equal(10, Minute(flight.LandingUtc)!.Value, 0.1);
    }

    [Fact]
    public void AJumpToAnotherPlaceEndsTheFlight()
    {
        Fly(1, 15, true);
        Fly(10, 300, false, 20000);
        var flight = _tracker.Current!;
        _latitude += 3;
        Fly(5, 0, true);
        Assert.True(flight.IsFinished);
        Assert.Null(flight.LandingUtc);
        Assert.Null(_tracker.Current);
        Assert.Contains(_events, item => item.Event == FlightEvent.Lost);
    }

    [Fact]
    public void ContinuesAfterARestart()
    {
        Fly(1, 15, true);
        Fly(10, 300, false, 20000);
        var saved = _tracker.Current!;
        var next = new FlightTracker();
        next.Resume(saved, Start.AddSeconds(_seconds + 60));
        Assert.Equal(FlightEvent.None, next.Update(new OwnshipState("OWN", _latitude + 0.08, 25, 20000, 0, 300, Start, IsOnGround: false), null, null, Start.AddSeconds(_seconds + 60)));
        Assert.Same(saved, next.Current);
        var late = new FlightTracker();
        late.Resume(saved, Start.AddHours(5));
        Assert.Null(late.Current);
        Assert.True(saved.IsFinished);
    }

    [Fact]
    public void ClosingTheSimulatorAfterTheLandingEndsTheFlight()
    {
        Fly(1, 15, true);
        Fly(10, 300, false, 20000);
        Assert.False(_tracker.EndAfterLanding());
        Fly(2, 15, true);
        Fly(0.5, 0, true);
        var flight = _tracker.Current!;
        Assert.True(_tracker.EndAfterLanding());
        Assert.True(flight.IsFinished);
        Assert.Equal(13, Minute(flight.OnBlockUtc)!.Value, 0.1);
    }

    [Fact]
    public void MeasuresTheTimeInAreas()
    {
        Fly(1, 15, true);
        Fly(5, 300, false, 20000);
        Fly(10, 300, false, 20000, area: "TSA1");
        Fly(2, 300, false, 20000, area: "TSA2");
        Fly(5, 300, false, 20000);
        Assert.Equal(720, _tracker.Current!.AreaSeconds, 5.0);
        Assert.Equal(["TSA1", "TSA2"], _tracker.Current.Areas);
    }
}
