using System.Globalization;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Services;

/// <summary>Map texts of reserved airspace. The altitude block is always part of them.</summary>
public static class AirspaceLabel
{
    /// <summary>Smallest size of an area on the screen, in pixels, that has room for the end time of a booking.</summary>
    public const double EndTimeMinimumPixels = 130;

    /// <summary>For example "FL095-FL245": the booked block, or the published one when the booking has none.</summary>
    public static string Block(AirspaceArea area)
    {
        var booked = (area.IsActive || area.IsUpcoming) && (area.ActiveLowerAltitudeFt.HasValue || area.ActiveUpperAltitudeFt.HasValue);
        var lower = booked ? area.ActiveLowerAltitudeFt / 100 : area.LowerFlightLevel;
        var upper = booked ? area.ActiveUpperAltitudeFt / 100 : area.UpperFlightLevel;
        return lower is null && upper is null ? string.Empty : $"{Level(lower)}-{Level(upper)}";
    }

    /// <summary>
    /// First lines for a booking that has not started, longest first; the map uses the first one that fits.
    /// Upcoming bookings start within a few hours, so the date is left out.
    /// </summary>
    public static IReadOnlyList<string> UpcomingTitles(AirspaceArea area)
    {
        if (area.ReservationStartUtc is not { } start) return [area.Name];
        var title = $"{area.Name} {Time(start)}";
        return area.ReservationEndUtc is { } end ? [$"{title}-{Time(end)}", title, area.Name] : [title, area.Name];
    }

    /// <summary>The smaller of the north-south and east-west sizes. It does not change when the map turns, so the text does not flicker.</summary>
    public static double SmallestExtentNm(AirspaceArea area)
    {
        var points = area.Polygons.SelectMany(polygon => polygon.Exterior).ToArray();
        if (points.Length == 0) return 0;
        var south = points.Min(point => point.LatitudeDeg);
        var north = points.Max(point => point.LatitudeDeg);
        var width = (points.Max(point => point.LongitudeDeg) - points.Min(point => point.LongitudeDeg)) * 60 *
            System.Math.Cos((south + north) / 2 * System.Math.PI / 180);
        return System.Math.Min((north - south) * 60, width);
    }

    // Some languages of Windows would write 14.30.
    private static string Time(DateTimeOffset time) => time.UtcDateTime.ToString("HH:mm'Z'", CultureInfo.InvariantCulture);

    public static string Limit(int? altitudeFt) => Level(altitudeFt / 100);

    private static string Level(int? flightLevel) => flightLevel switch
    {
        null => "?",
        <= 0 => "SFC",
        >= 999 => "UNL",
        { } level => $"FL{level:000}"
    };
}
