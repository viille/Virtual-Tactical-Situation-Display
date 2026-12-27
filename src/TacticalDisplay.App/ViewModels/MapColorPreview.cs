using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.ViewModels;

/// <summary>A made-up picture for the settings, drawn by the real scope so that it always looks like the map.</summary>
public static class MapColorPreview
{
    private const double Latitude = 61;
    private const double Longitude = 25;
    private const int RangeNm = 20;

    public static TacticalPicture CreatePicture(DateTimeOffset now) => new(
        new OwnshipState("preview", Latitude, Longitude, 20000, 0, 400, now),
        [
            CreateTarget("ENEMY", TargetCategory.Enemy, 8, 0, now),
            CreateTarget("SUPPORT", TargetCategory.Support, 11, 90, now),
            CreateTarget("FRIEND", TargetCategory.Friend, 8, 180, now),
            CreateTarget("PACKAGE", TargetCategory.Package, 11, 270, now)
        ],
        now);

    public static IReadOnlyList<AirspaceArea> CreateAirspaces(DateTimeOffset now) =>
    [
        CreateArea("ACTIVE", "TSA", -11, 9) with { IsActive = true, ReservationStartUtc = now.AddHours(-1), ReservationEndUtc = now.AddHours(12) },
        CreateArea("UPCOMING", "TSA", 11, 9) with { IsUpcoming = true, ReservationStartUtc = now.AddHours(2), ReservationEndUtc = now.AddHours(4) },
        CreateArea("ADIZ", "ADIZ", 11, -9)
    ];

    public static IReadOnlyList<AtcSector> AtcSectors { get; } =
    [
        new("preview", [new AtcPosition("ATC_TWR", "118.000"), new AtcPosition("ATC_APP", "119.000")], [CreateBox(-11, -9)], At(-11, -9), IsApproach: true)
    ];

    /// <summary>Only what a pilot can change about the colors comes from the real settings.</summary>
    public static TacticalDisplaySettings CreateSettings(TacticalDisplaySettings settings) => new()
    {
        ActiveAirspaceColor = settings.ActiveAirspaceColor,
        UpcomingAirspaceColor = settings.UpcomingAirspaceColor,
        AtcColor = settings.AtcColor,
        AirspaceOpacity = settings.AirspaceOpacity,
        SelectedRangeNm = RangeNm,
        OrientationMode = ScopeOrientationMode.NorthUp,
        LabelMode = LabelMode.Off,
        ShowMapLayer = false,
        ShowRangeRings = false,
        ShowBullseye = false,
        TrailsEnabled = false,
        Declutter = false,
        ShowAirspaceBoundaries = true,
        ShowUpcomingAirspaceBookings = true,
        ShowAtcSectors = true
    };

    private static ComputedTarget CreateTarget(string name, TargetCategory category, double rangeNm, double bearing, DateTimeOffset now) =>
        new(name, name, category, false, rangeNm, bearing, bearing, 0, bearing, 400, null, [], now);

    private static AirspaceArea CreateArea(string name, string type, double eastNm, double northNm) =>
        new(name, type, null, null, false, null, null, [CreateBox(eastNm, northNm)]);

    private static AirspacePolygon CreateBox(double eastNm, double northNm) => new(
    [
        At(eastNm - 8, northNm - 5),
        At(eastNm - 8, northNm + 5),
        At(eastNm + 8, northNm + 5),
        At(eastNm + 8, northNm - 5)
    ]);

    private static AirspaceCoordinate At(double eastNm, double northNm) =>
        new(Latitude + northNm / 60, Longitude + eastNm / 60 / Math.Cos(Latitude * Math.PI / 180));
}
