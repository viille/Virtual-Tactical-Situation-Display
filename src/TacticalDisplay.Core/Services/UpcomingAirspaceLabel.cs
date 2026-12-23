using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Services;

/// <summary>Short map text for a booking that has not started: the name and start time, and the rest only where it fits.</summary>
public static class UpcomingAirspaceLabel
{
    /// <summary>Smallest size of an area on the screen, in pixels, that has room for the detail line.</summary>
    public const double DetailMinimumPixels = 130;

    // Upcoming bookings start within a few hours, so the date would only repeat what is known.
    public static string Title(AirspaceArea area) =>
        area.ReservationStartUtc is { } start ? $"{area.Name} {start.UtcDateTime:HH:mm}Z" : area.Name;

    /// <summary>For example "to 16:00Z FL095-FL245".</summary>
    public static string Detail(AirspaceArea area)
    {
        var end = area.ReservationEndUtc is { } endUtc ? $"to {endUtc.UtcDateTime:HH:mm}Z" : string.Empty;
        var lower = area.ActiveLowerAltitudeFt is { } low ? low <= 0 ? "SFC" : $"FL{low / 100:000}" : null;
        var upper = area.ActiveUpperAltitudeFt is { } high ? high >= 99900 ? "UNL" : $"FL{high / 100:000}" : null;
        var levels = lower is null && upper is null ? string.Empty : $"{lower ?? "?"}-{upper ?? "?"}";
        return $"{end} {levels}".Trim();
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
}
