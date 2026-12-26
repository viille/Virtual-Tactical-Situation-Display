using System.Text.Json;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class BingoTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private readonly FuelUseMeter _use = new();
    private readonly BingoMonitor _monitor = new();
    private DateTimeOffset _now = Start;
    private double _fuel = 5000;
    private double _nm;

    /// <summary>Flies straight east with a steady use.</summary>
    private void Fly(double minutes, double kgPerNm, double speedKt = 420, bool isTransferring = false, double addedKgPerSecond = 0, double capacityKg = 6000)
    {
        for (var second = 0; second < minutes * 60; second += 2)
        {
            _now += TimeSpan.FromSeconds(2);
            var nm = speedKt * 2 / 3600;
            _nm += nm;
            _fuel += addedKgPerSecond * 2 - nm * kgPerNm;
            var (latitude, longitude) = GeoMath.DestinationPoint(62, 20, 90, _nm);
            _use.Update(_fuel, capacityKg, latitude, longitude, isTransferring, _now);
        }
    }

    [Fact]
    public void UseIsMeasuredAfterTenMiles()
    {
        Fly(1, 6);
        Assert.Null(_use.KgPerNm);
        Fly(2, 6);
        Assert.InRange(_use.KgPerNm!.Value, 5.9, 6.1);
    }

    [Fact]
    public void DescentDoesNotPromiseTooMuch()
    {
        Fly(30, 6);
        Fly(11, 1);
        Assert.InRange(_use.KgPerNm!.Value, 4, 6);
    }

    [Fact]
    public void RecentHighUseCounts()
    {
        Fly(60, 4);
        Fly(11, 8);
        Assert.InRange(_use.KgPerNm!.Value, 7.9, 8.1);
    }

    [Fact]
    public void TransferredFuelIsNotUsedFuel()
    {
        Fly(5, 6);
        Fly(5, 6, isTransferring: true, addedKgPerSecond: -10);
        Fly(5, 6);
        Assert.InRange(_use.KgPerNm!.Value, 5.9, 6.1);
        Fly(2, 6, addedKgPerSecond: 20); // added by the simulator
        Assert.InRange(_use.KgPerNm!.Value, 5.9, 6.1);
    }

    [Fact]
    public void PauseTaxiAndNewPositionDoNotCount()
    {
        Fly(5, 6);
        Fly(5, 300, speedKt: 15);
        _nm += 200;
        Fly(5, 6);
        _now += TimeSpan.FromMinutes(20);
        Fly(2, 6);
        Assert.InRange(_use.KgPerNm!.Value, 5.9, 6.1);
    }

    [Fact]
    public void AnotherAircraftStartsAgain()
    {
        Fly(5, 6);
        Fly(1, 6, capacityKg: 90000);
        Assert.Null(_use.KgPerNm);
    }

    [Fact]
    public void LeavingAtBingoArrivesWithTheReserve()
    {
        var bingo = BingoFuel.Calculate(3000, 500, 6, 100, 420);
        Assert.Equal(1100, bingo.BingoKg);
        // 1900 kg at 2520 kg an hour.
        Assert.Equal(45.2, bingo.TimeLeft.TotalMinutes, 1);
        Assert.Equal(TimeSpan.Zero, BingoFuel.Calculate(900, 500, 6, 100, 420).TimeLeft);
        Assert.True(BingoFuel.Calculate(900, 500, 0, 100, 420).TimeLeft > TimeSpan.FromHours(10));
    }

    [Fact]
    public void CallsFiveMinutesBeforeAndAtBingoUntilAcknowledged()
    {
        Assert.Equal(new(BingoLevel.Enough, false, false), At(1400));
        Assert.Equal(new(BingoLevel.Soon, true, true), At(1300));
        Assert.Equal(new(BingoLevel.Soon, true, false), At(1290, 10));
        Assert.Equal(new(BingoLevel.Soon, false, false), At(1280, 30));
        Assert.Equal(new(BingoLevel.Bingo, true, true), At(1100));
        Assert.Equal(new(BingoLevel.Bingo, true, false), At(1095, 10));
        Assert.Equal(new(BingoLevel.Bingo, true, true), At(1090, 30));
        _monitor.Acknowledge();
        Assert.Equal(new(BingoLevel.Bingo, false, false), At(1080, 60));
        // Worse than what was acknowledged.
        Assert.Equal(new(BingoLevel.OutOfReach, true, true), At(590, 60));
        // After refueling, everything starts again.
        Assert.Equal(BingoLevel.Enough, At(4000).Level);
        Assert.True(At(1300).Sounds);
        Assert.True(At(1100).Sounds);
    }

    [Fact]
    public void SmallChangesDoNotRepeatTheCall()
    {
        Assert.True(At(1100).Sounds);
        _monitor.Acknowledge();
        for (var i = 0; i < 20; i++) Assert.False(At(i % 2 == 0 ? 1110 : 1095, 5).IsShown);
    }

    [Fact]
    public void OnTheWayAndNearTheDestinationItIsQuiet()
    {
        Assert.False(_monitor.Update(Fuel(1300), true, false, Start).Sounds);
        Assert.False(_monitor.Update(Fuel(1090), true, false, Start).IsShown);
        Assert.False(_monitor.Update(Fuel(1090), false, true, Start).IsShown);
        Assert.False(_monitor.Update(Fuel(300), true, true, Start).IsShown);
        // Out of reach is told also on the way.
        Assert.True(_monitor.Update(Fuel(300), true, false, Start).Sounds);
    }

    [Fact]
    public void DemoReachesBingoInAboutHalfAnHour()
    {
        Assert.InRange(DemoScenario.GetFuelKg(TimeSpan.Zero), 2000, DemoScenario.FuelCapacityKg);
        Assert.InRange(DemoScenario.GetFuelKg(TimeSpan.FromHours(30.6)), 200, DemoScenario.FuelCapacityKg);
        double Bingo(double minutes) => BingoFuel.Calculate(DemoScenario.GetFuelKg(TimeSpan.FromMinutes(minutes)), 500, 7.6, 24, 380).TimeLeft.TotalMinutes;
        Assert.InRange(Bingo(3), 20, 35);
    }

    [Fact]
    public void AirportsAreFoundByCodeAndDistance()
    {
        using var boundaries = JsonDocument.Parse("""{"type":"FeatureCollection","features":[{"type":"Feature","properties":{"id":"EFIN"},"geometry":{"type":"Polygon","coordinates":[[[20,60],[30,60],[30,70],[20,60]]]}}]}""");
        var catalog = AtcSectorCatalog.Parse("""
            [Airports]
            EFHK|Helsinki-Vantaa|60.317222|24.963333|HEL|EFIN|0
            EFTP|Tampere-Pirkkala|61.414|23.604||EFIN|0
            EF12|Strip|60.31|24.96||EFIN|0
            EFRO|Rovaniemi|66.561667|25.830833||EFIN|0
            [FIRs]
            EFIN|Finland||EFIN
            """, boundaries.RootElement);
        Assert.Equal("Helsinki-Vantaa", catalog.FindAirport("hel")!.Name);
        Assert.Null(catalog.FindAirport("XXXX"));
        Assert.Equal(["EFHK", "EFTP"], catalog.FindNearestAirports(60.4, 25, 2).Select(airport => airport.Id));
    }

    private static BingoFuel Fuel(double kg) => BingoFuel.Calculate(kg, 500, 6, 100, 420);

    private BingoStatus At(double kg, double secondsLater = 60)
    {
        _now += TimeSpan.FromSeconds(secondsLater);
        return _monitor.Update(Fuel(kg), false, false, _now);
    }
}
