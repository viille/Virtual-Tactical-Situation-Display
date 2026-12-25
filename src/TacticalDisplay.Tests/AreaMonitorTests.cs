using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class AreaMonitorTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    // At 60° N a degree of longitude is 30 NM. The aircraft flies 6 NM a minute, 0.2 degrees.
    private const double DegreesPerSecond = 0.2 / 60;

    private static AirspaceArea Area(string name, double west, double east, string type = "TSA", double? endMinutes = 600, double startMinutes = -60, bool activeStatus = false) =>
        new(name, type, 95, 285, false, null, null, [new([new(59, west), new(61, west), new(61, east), new(59, east), new(59, west)])],
            Reservations: [new(9500, 28500, [], Start.AddMinutes(startMinutes), endMinutes is { } end ? Start.AddMinutes(end) : null, activeStatus)]);

    /// <summary>Flies east from a longitude and notes each change of the warning, and the seconds that sounded.</summary>
    private static (List<AreaWarning> Warnings, List<(int Second, AreaWarningKind Kind)> Sounds) Fly(
        AirspaceArea[] areas, double longitude, int seconds, double altitude = 20000, double climbFpm = 0, Func<int, double>? track = null, double speed = 360)
    {
        var monitor = new AreaMonitor();
        var warnings = new List<AreaWarning>();
        var sounds = new List<(int, AreaWarningKind)>();
        for (var tick = 0; tick < seconds * 10; tick++)
        {
            var second = tick / 10.0;
            var heading = track?.Invoke((int)second) ?? 90;
            var own = new OwnshipState("OWN", 60, longitude, altitude, heading, speed, Start.AddSeconds(second));
            var warning = monitor.Update(own, areas, Start.AddSeconds(second), out var isSounding);
            if (warning is not null && (warnings.Count == 0 || warnings[^1].Kind != warning.Kind)) warnings.Add(warning);
            if (isSounding) sounds.Add(((int)second, warning!.Kind));
            longitude += DegreesPerSecond / 10 * speed / 360 * Math.Sin(heading * Math.PI / 180);
            altitude += climbFpm / 600;
        }

        return (warnings, sounds);
    }

    [Fact]
    public void CallsOnceBeforeEnteringAndOnceBeforeLeaving()
    {
        // Two minutes to the area, five minutes in it.
        var (warnings, sounds) = Fly([Area("TSA1", 26, 27)], 25.6, 600);

        Assert.Equal([AreaWarningKind.Entering, AreaWarningKind.LeavingSide], warnings.Select(warning => warning.Kind));
        Assert.Equal(2, sounds.Count);
        Assert.InRange(sounds[0].Second, 60, 63);
        Assert.InRange(sounds[1].Second, 390, 393);
        Assert.StartsWith("TSA1 ACTIVE - IN 0:5", warnings[0].Text);
        Assert.StartsWith("LEAVING TSA1 IN 0:", warnings[1].Text);
    }

    [Theory]
    [InlineData("TRA", 1)]
    [InlineData("Local TRA", 1)]
    [InlineData("Reservation", 1)]
    [InlineData("Danger", 0)]
    [InlineData("CBO", 0)]
    public void OnlyReservableAreasCall(string type, int calls) => Assert.Equal(calls, Fly([Area("A", 26, 27, type)], 25.8, 60).Sounds.Count);

    [Fact]
    public void ReservationThatIsNotActiveDoesNotCall() => Assert.Empty(Fly([Area("A", 26, 27, startMinutes: 30)], 25.8, 120).Warnings);

    [Fact]
    public void AreasSideBySideAreOne()
    {
        var (warnings, sounds) = Fly([Area("A", 26, 26.3), Area("B", 26.3, 26.6), Area("C", 26.605, 26.9)], 26.1, 230);
        Assert.Equal((AreaWarningKind.LeavingSide, "C"), (Assert.Single(warnings).Kind, warnings[0].Area));
        Assert.Single(sounds);
    }

    [Fact]
    public void AltitudeLimitsAreFollowed()
    {
        // Below and above the block there is nothing to enter.
        Assert.Empty(Fly([Area("A", 26, 27)], 25.8, 120, altitude: 8000).Warnings);
        Assert.Empty(Fly([Area("A", 26, 27)], 25.8, 120, altitude: 30000).Warnings);
        // Holding the lowest level is inside, also when it wanders a little.
        Assert.Empty(Fly([Area("A", 26, 27)], 26.2, 60, altitude: 9450).Warnings);

        var up = Assert.Single(Fly([Area("A", 26, 27)], 26.1, 60, altitude: 26000, climbFpm: 4000).Warnings, warning => warning.Kind == AreaWarningKind.LeavingLevel);
        Assert.StartsWith("A LIMIT FL285 IN 0:", up.Text);
        var down = Assert.Single(Fly([Area("A", 26, 27)], 26.1, 60, altitude: 12000, climbFpm: -4000).Warnings, warning => warning.Kind == AreaWarningKind.LeavingLevel);
        Assert.StartsWith("A LIMIT FL095 IN 0:", down.Text);
        Assert.Equal(AreaWarningKind.Entering, Fly([Area("A", 26, 27)], 26.1, 60, altitude: 6000, climbFpm: 4000).Warnings[0].Kind);
    }

    [Fact]
    public void ReservationCallsFiveMinutesAndOneMinuteBeforeItsEnd()
    {
        var (warnings, sounds) = Fly([Area("A", 20, 32, endMinutes: 7)], 24, 460);
        Assert.Equal([AreaWarningKind.Closing, AreaWarningKind.Closing], sounds.Select(sound => sound.Kind));
        Assert.InRange(sounds[0].Second, 120, 123);
        Assert.InRange(sounds[1].Second, 360, 363);
        Assert.StartsWith("A CLOSES IN 4:5", warnings[0].Text);
    }

    [Fact]
    public void NextReservationContinuesTheArea()
    {
        var area = Area("A", 20, 32, endMinutes: 2);
        area = area with { Reservations = [.. area.Reservations!, new(9500, 28500, [], Start.AddMinutes(2), Start.AddMinutes(60), false)] };
        Assert.Empty(Fly([area], 24, 200).Warnings);
        // The controller keeps the area active past its end.
        Assert.Empty(Fly([Area("A", 20, 32, endMinutes: -5, activeStatus: true)], 24, 60).Warnings);
    }

    [Fact]
    public void TurningInAnAreaDoesNotCallAllTheTime()
    {
        // Ten minutes of circles, 2 minutes each, that point at the edge 3 NM away every time.
        var (_, sounds) = Fly([Area("A", 25.9, 26.6)], 26.3, 600, track: second => second * 3 % 360);
        Assert.InRange(sounds.Count, 0, 6);
        Assert.DoesNotContain(sounds, sound => sound.Kind == AreaWarningKind.Entering);
    }

    [Fact]
    public void ParkedAircraftGetsNoCalls() => Assert.Empty(Fly([Area("A", 26, 27)], 26.99, 60, speed: 10).Warnings);

    [Fact]
    public async Task DemoStaysCalm()
    {
        var areas = DemoScenario.WithActiveTsa(await AirspaceDataService.LoadLocalAdizAsync());
        var monitor = new AreaMonitor();
        var sounds = 0;
        for (var second = 0; second < 1800; second++)
        {
            monitor.Update(DemoScenario.GetTraffic(TimeSpan.FromSeconds(second), Start).Ownship!, areas, Start.AddSeconds(second), out var isSounding);
            if (isSounding) sounds++;
        }

        Assert.Equal(0, sounds);
    }
}
