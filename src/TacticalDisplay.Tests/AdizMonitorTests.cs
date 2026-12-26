using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class AdizMonitorTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    // The ADIZ is east of 26° E and the forbidden area east of 27° E. At 60° N a degree of longitude is 30 NM.
    private static readonly AirspaceArea[] Areas =
    [
        Box("EFD400", "", 26, 27),
        Box("RUSSIA", AdizAirspace.ForbiddenType, 27, 28)
    ];

    private static AirspaceArea Box(string name, string type, double west, double east) =>
        new(name, type, null, null, false, null, null, [new([new(59, west), new(61, west), new(61, east), new(59, east), new(59, west)])]);

    private static OwnshipState Own(double longitude, double track, double? speed = 300, double latitude = 60, double? heading = null) =>
        new("OWN", latitude, longitude, 10000, heading ?? track, speed, Now, GroundTrackDeg: track);

    private static AdizWarning? Warn(OwnshipState own, bool clearance = false) => new AdizMonitor().Update(own, Areas, clearance, Now);

    [Theory]
    [InlineData(25.70, 90, 300.0, AdizWarningLevel.ApproachingAdiz)] // 9 NM, 1:48
    [InlineData(25.60, 90, 300.0, null)] // 12 NM, 2:24
    [InlineData(25.70, 270, 300.0, null)] // away from it
    [InlineData(25.90, 0, 300.0, null)] // 3 NM away, along it
    [InlineData(25.90, 20, 100.0, AdizWarningLevel.ApproachingAdiz)] // 3 NM away and closing slowly
    [InlineData(26.30, 90, 300.0, AdizWarningLevel.InsideAdiz)]
    [InlineData(26.30, 270, 300.0, AdizWarningLevel.InsideAdiz)]
    [InlineData(26.80, 90, 300.0, AdizWarningLevel.ApproachingBorder)]
    [InlineData(27.50, 270, 300.0, AdizWarningLevel.AcrossBorder)]
    [InlineData(26.30, 90, 10.0, null)] // taxiing
    [InlineData(26.30, 90, null, AdizWarningLevel.InsideAdiz)] // the simulator gives no speed
    public void WarnsByTimeAndDistance(double longitude, double track, double? speed, AdizWarningLevel? expected) =>
        Assert.Equal(expected, Warn(Own(longitude, track, speed))?.Level);

    [Theory]
    [InlineData(25.70, null)]
    [InlineData(26.30, null)]
    [InlineData(26.80, AdizWarningLevel.ApproachingBorder)]
    [InlineData(27.50, AdizWarningLevel.AcrossBorder)]
    public void ClearanceSilencesOnlyTheAdiz(double longitude, AdizWarningLevel? expected) =>
        Assert.Equal(expected, Warn(Own(longitude, 90), clearance: true)?.Level);

    [Fact]
    public void FollowsTheTrackAndNotTheNose()
    {
        Assert.NotNull(Warn(Own(25.70, track: 90, heading: 0)));
        Assert.Null(Warn(Own(25.70, track: 0, heading: 90)));
    }

    [Fact]
    public void TextsTellTheTimeAndDistance()
    {
        Assert.Equal("ADIZ IN 1:48 - 9.0 NM", Warn(Own(25.70, 90))!.Text);
        Assert.Equal("ADIZ NEAR - 3.0 NM", Warn(Own(25.90, 25, 60))!.Text);
        Assert.Equal("ADIZ - TURN AWAY", Warn(Own(26.30, 90))!.Text);
        Assert.StartsWith("RUSSIAN BORDER IN 1:15 - ", Warn(Own(26.79, 90))!.Text);
        Assert.Equal("RUSSIAN AIRSPACE - TURN AWAY", Warn(Own(27.5, 90))!.Text);
        Assert.All([25.7, 26.3], longitude => Assert.True(Warn(Own(longitude, 90))!.CanBeCleared));
        Assert.All([26.79, 27.5], longitude => Assert.False(Warn(Own(longitude, 90))!.CanBeCleared));
        Assert.False(Warn(Own(25.70, 90))!.IsUrgent);
        Assert.True(Warn(Own(26.30, 90))!.IsUrgent);
    }

    [Fact]
    public void WarningDoesNotBlinkAndGetsWorseAtOnce()
    {
        var monitor = new AdizMonitor();
        AdizWarningLevel? At(double second, double longitude, double track) => monitor.Update(Own(longitude, track), Areas, false, Now.AddSeconds(second))?.Level;

        Assert.Equal(AdizWarningLevel.ApproachingAdiz, At(0, 25.7, 90));
        Assert.Equal(AdizWarningLevel.ApproachingAdiz, At(1, 25.7, 270));
        Assert.Equal(AdizWarningLevel.InsideAdiz, At(1.1, 26.1, 90));
        Assert.Equal(AdizWarningLevel.InsideAdiz, At(2, 25.7, 270));
        Assert.Null(At(5, 25.7, 270));

        Assert.NotNull(At(6, 26.3, 90));
        monitor.Reset();
        Assert.Null(monitor.Update(Own(26.3, 90), Areas, true, Now.AddSeconds(6.1)));
    }

    [Theory]
    [InlineData("Helsinki", 60.32, 24.96, null)]
    [InlineData("Ivalo", 68.61, 27.41, null)]
    [InlineData("Kirkenes", 69.73, 29.89, null)]
    [InlineData("Tallinn", 59.41, 24.83, null)]
    [InlineData("Tartu", 58.31, 26.69, null)]
    [InlineData("Vyborg", 60.71, 28.75, AdizWarningLevel.AcrossBorder)]
    [InlineData("Suursaari", 60.05, 26.99, AdizWarningLevel.AcrossBorder)]
    [InlineData("Saint Petersburg", 59.80, 30.26, AdizWarningLevel.AcrossBorder)]
    [InlineData("Sortavala", 61.70, 30.69, AdizWarningLevel.AcrossBorder)]
    [InlineData("Kostomuksha", 64.59, 30.60, AdizWarningLevel.AcrossBorder)]
    [InlineData("Murmansk", 68.78, 32.75, AdizWarningLevel.AcrossBorder)]
    public async Task BuiltInAreasCoverTheRightPlaces(string place, double latitude, double longitude, AdizWarningLevel? expected)
    {
        var areas = await AirspaceDataService.LoadLocalAdizAsync();
        Assert.Single(areas, AdizAirspace.IsForbidden);
        var warning = new AdizMonitor().Update(Own(longitude, 270, null, latitude), areas, false, Now);
        Assert.True(expected == warning?.Level, $"{place}: {warning?.Level}");
    }

    [Fact]
    public async Task EveryPlaceAlongTheBorderIsAdizOnOneSideAndForbiddenOnTheOther()
    {
        var areas = await AirspaceDataService.LoadLocalAdizAsync();
        // Straight east at each latitude: inside the ADIZ first, then across the border, with no gap between them.
        for (var latitude = 60.6; latitude < 68.9; latitude += 0.05)
        {
            var levels = new List<AdizWarningLevel?>();
            for (var longitude = 26.0; longitude < 33; longitude += 0.02)
            {
                var level = new AdizMonitor().Update(Own(longitude, 90, null, latitude), areas, false, Now)?.Level;
                if (levels.Count == 0 || levels[^1] != level) levels.Add(level);
            }

            Assert.Equal(AdizWarningLevel.AcrossBorder, levels[^1]);
            Assert.DoesNotContain((AdizWarningLevel?)null, levels.SkipWhile(level => level is null).SkipWhile(level => level != AdizWarningLevel.AcrossBorder));
        }
    }

    [Fact]
    public async Task DemoFliesClearOfTheAdiz()
    {
        var areas = await AirspaceDataService.LoadLocalAdizAsync();
        var monitor = new AdizMonitor();
        for (var second = 0; second < 600; second += 5)
        {
            var own = DemoScenario.GetTraffic(TimeSpan.FromSeconds(second), Now).Ownship!;
            Assert.Null(monitor.Update(own, areas, false, Now.AddSeconds(second)));
        }
    }
}
