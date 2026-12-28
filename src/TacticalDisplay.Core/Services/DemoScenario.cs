using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Services;

/// <summary>
/// The made-up situation of Demo mode. Everything flies in circles east of Helsinki, where the airport, a TSA,
/// and the ADIZ all fit on the default scope, so nothing leaves it however long the demo runs.
/// </summary>
public static class DemoScenario
{
    private const double AirportLatitudeDeg = 60.3172;
    private const double AirportLongitudeDeg = 24.9633;
    private const string AirportId = "EFHK";
    /// <summary>About the real one at Helsinki, east positive. Without it, magnetic headings would be shown as true.</summary>
    private const double MagneticVariationDeg = 10;
    private const int DefaultLowerFlightLevel = 95;
    private const int DefaultUpperFlightLevel = 245;

    private static readonly Orbit Own = new(60.22, 25.75, 4, 380, 270, true, 23000);

    private static readonly (string Id, string Callsign, Orbit Orbit)[] Contacts =
    [
        ("A1", "VIPER11", new(60.42, 26.03, 6, 430, 40, false, 28000)),
        ("A5", "VIPER12", new(60.42, 26.03, 6, 430, 48, false, 28000)),
        ("A2", "HAMMER21", new(60.08, 25.11, 8, 360, 160, true, 26500, 1500)),
        ("A3", "TANKER1", new(60.58, 25.61, 9, 280, 0, false, 22000)),
        ("A4", "GHOST31", new(59.95, 25.90, 9, 440, 250, true, 31000)),
        ("A6", "FINNAIR7", new(60.32, 24.96, 7, 250, 120, true, 6000, 2500)),
        ("A7", "RAVEN41", new(60.22, 25.75, 20, 460, 310, false, 34000)),
        ("A8", "BORDER01", new(60.05, 26.25, 5, 320, 90, true, 18000))
    ];

    public const double FuelCapacityKg = 5000;

    /// <summary>Enough for about half an hour until bingo for the airport, and then the tanks are full again.</summary>
    public static double GetFuelKg(TimeSpan elapsed) => 2200 - elapsed.TotalSeconds % 2400 * 0.8;

    /// <param name="elapsed">The time since the demo started. Positions follow from it alone, so errors do not add up.</param>
    public static TrafficSnapshot GetTraffic(TimeSpan elapsed, DateTimeOffset timestamp)
    {
        var own = Own.At(elapsed);
        return new TrafficSnapshot(
            new OwnshipState("OWN", own.LatitudeDeg, own.LongitudeDeg, own.AltitudeFt, own.HeadingDeg, Own.SpeedKt, timestamp, MagneticVariationDeg),
            Contacts.Select(contact =>
            {
                var at = contact.Orbit.At(elapsed);
                return new TrafficContactState(contact.Id, contact.Callsign, at.LatitudeDeg, at.LongitudeDeg, at.AltitudeFt, at.HeadingDeg, contact.Orbit.SpeedKt, timestamp);
            }).ToList(),
            timestamp);
    }

    /// <summary>Makes the TSA nearest to the airport active, or adds a made-up one when no areas could be loaded.</summary>
    public static IReadOnlyList<AirspaceArea> WithActiveTsa(IReadOnlyList<AirspaceArea> areas)
    {
        var nearest = areas.Where(area => area.Type == "TSA" && area.Polygons.Any(polygon => polygon.Exterior.Count > 0)).MinBy(DistanceFromAirport);
        if (nearest is null)
        {
            AirspaceCoordinate[] outline = [new(60.36, 24.98), new(60.50, 24.98), new(60.50, 25.26), new(60.36, 25.26)];
            return [.. areas, Activate(new AirspaceArea("TSA DEMO", "TSA", null, null, false, null, null, [new(outline)]))];
        }

        return areas.Select(area => ReferenceEquals(area, nearest) ? Activate(area) : area).ToArray();
    }

    /// <summary>Opens the airport, unless it really is open on VATSIM.</summary>
    public static IReadOnlyList<AtcSector> WithOpenAirport(IReadOnlyList<AtcSector> sectors) =>
        sectors.Any(sector => sector.Id == AirportId)
            ? sectors
            : [.. sectors, new AtcSector(AirportId, [new("EFHK_TWR", "118.600"), new("EFHK_GND", "121.800")], [], new(AirportLatitudeDeg, AirportLongitudeDeg))];

    // The active status has no times, so the area stays active as long as the demo runs.
    private static AirspaceArea Activate(AirspaceArea area) => area with
    {
        Reservations = [new AirspaceReservation((area.LowerFlightLevel ?? DefaultLowerFlightLevel) * 100, (area.UpperFlightLevel ?? DefaultUpperFlightLevel) * 100, [], null, null, IsActiveStatus: true)]
    };

    private static double DistanceFromAirport(AirspaceArea area)
    {
        var points = area.Polygons.SelectMany(polygon => polygon.Exterior).ToArray();
        return Core.Math.GeoMath.DistanceNm(AirportLatitudeDeg, AirportLongitudeDeg, points.Average(point => point.LatitudeDeg), points.Average(point => point.LongitudeDeg));
    }

    /// <param name="StartBearingDeg">Where on the circle the aircraft starts, seen from the center.</param>
    /// <param name="AltitudeSwingFt">How far the altitude moves up and down during each circle.</param>
    private sealed record Orbit(double CenterLatitudeDeg, double CenterLongitudeDeg, double RadiusNm, double SpeedKt, double StartBearingDeg, bool Clockwise, double AltitudeFt, double AltitudeSwingFt = 0)
    {
        public (double LatitudeDeg, double LongitudeDeg, double AltitudeFt, double HeadingDeg) At(TimeSpan elapsed)
        {
            var side = Clockwise ? 1 : -1;
            var flownRad = SpeedKt * elapsed.TotalHours / RadiusNm;
            var bearingRad = StartBearingDeg * System.Math.PI / 180 + side * flownRad;
            var headingDeg = (bearingRad * 180 / System.Math.PI + side * 90) % 360;
            return (
                CenterLatitudeDeg + RadiusNm * System.Math.Cos(bearingRad) / 60,
                CenterLongitudeDeg + RadiusNm * System.Math.Sin(bearingRad) / (60 * System.Math.Cos(CenterLatitudeDeg * System.Math.PI / 180)),
                AltitudeFt + AltitudeSwingFt * System.Math.Sin(flownRad),
                headingDeg < 0 ? headingDeg + 360 : headingDeg);
        }
    }
}
