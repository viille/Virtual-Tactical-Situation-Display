using System.Globalization;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Services;

/// <summary>In order of severity.</summary>
public enum AdizWarningLevel
{
    ApproachingAdiz,
    InsideAdiz,
    ApproachingBorder,
    AcrossBorder
}

/// <param name="TimeToEntry">Time until the current track enters the area. Null when only the distance caused the warning.</param>
public sealed record AdizWarning(AdizWarningLevel Level, double DistanceNm = 0, TimeSpan? TimeToEntry = null)
{
    public bool IsUrgent => Level != AdizWarningLevel.ApproachingAdiz;

    /// <summary>A clearance silences only the ADIZ, never the Russian border.</summary>
    public bool CanBeCleared => Level is AdizWarningLevel.ApproachingAdiz or AdizWarningLevel.InsideAdiz;

    public string Text => Level switch
    {
        AdizWarningLevel.InsideAdiz => "ADIZ - TURN AWAY",
        AdizWarningLevel.AcrossBorder => "RUSSIAN AIRSPACE - TURN AWAY",
        AdizWarningLevel.ApproachingBorder => Approach("RUSSIAN BORDER"),
        _ => Approach("ADIZ")
    };

    private string Approach(string area)
    {
        var distance = DistanceNm.ToString("0.0", CultureInfo.InvariantCulture);
        return TimeToEntry is { } time
            ? $"{area} IN {time.ToString(@"m\:ss", CultureInfo.InvariantCulture)} - {distance} NM"
            : $"{area} NEAR - {distance} NM";
    }
}

/// <summary>Warns before the own aircraft enters the ADIZ or crosses the Russian border, and while it is there.</summary>
public sealed class AdizMonitor
{
    public static readonly TimeSpan WarningTime = TimeSpan.FromMinutes(2);
    public const double WarningDistanceNm = 5;

    // Slower than this the aircraft is parked or taxiing: some Finnish airfields are inside the ADIZ.
    private const double MovingSpeedKt = 40;
    // Along the border the distance changes all the time. Only a real approach counts.
    private const double ApproachSpeedKt = 20;
    // Keeps the text from blinking when the aircraft flies right at a limit.
    private static readonly TimeSpan HoldTime = TimeSpan.FromSeconds(3);

    private IReadOnlyList<AirspaceArea>? _source;
    private AirspacePolygon[] _adiz = [];
    private AirspacePolygon[] _forbidden = [];
    private AdizWarning? _shown;
    private DateTimeOffset _confirmedAt;

    public void Reset() => _shown = null;

    /// <param name="hasClearance">Silences the ADIZ. The Russian border always warns.</param>
    public AdizWarning? Update(OwnshipState ownship, IReadOnlyList<AirspaceArea> airspaces, bool hasClearance, DateTimeOffset now)
    {
        if (!ReferenceEquals(_source, airspaces))
        {
            _source = airspaces;
            _adiz = airspaces.Where(AdizAirspace.IsAdiz).SelectMany(area => area.Polygons).ToArray();
            _forbidden = airspaces.Where(AdizAirspace.IsForbidden).SelectMany(area => area.Polygons).ToArray();
        }

        var warning = Evaluate(ownship, hasClearance);
        if (_shown is { } shown && (warning is null || warning.Level < shown.Level) && now - _confirmedAt < HoldTime && now >= _confirmedAt)
            return shown;

        _confirmedAt = now;
        return _shown = warning;
    }

    private AdizWarning? Evaluate(OwnshipState ownship, bool hasClearance)
    {
        if (ownship.SpeedKt < MovingSpeedKt) return null;

        var border = Measure(ownship, _forbidden);
        if (border.IsInside) return new AdizWarning(AdizWarningLevel.AcrossBorder);
        if (GetApproach(border, AdizWarningLevel.ApproachingBorder) is { } approachingBorder) return approachingBorder;
        if (hasClearance) return null;

        var adiz = Measure(ownship, _adiz);
        return adiz.IsInside ? new AdizWarning(AdizWarningLevel.InsideAdiz) : GetApproach(adiz, AdizWarningLevel.ApproachingAdiz);
    }

    private static AdizWarning? GetApproach(Measurement area, AdizWarningLevel level)
    {
        if (area.TimeToEntry is { } time && time <= WarningTime) return new AdizWarning(level, area.EntryDistanceNm, time);
        return area.NearestNm < WarningDistanceNm && area.ClosingKt >= ApproachSpeedKt ? new AdizWarning(level, area.NearestNm) : null;
    }

    private readonly record struct Measurement(bool IsInside, double NearestNm, double ClosingKt, double EntryDistanceNm, TimeSpan? TimeToEntry);

    /// <summary>Uses a flat map around the aircraft, which is exact enough for the few miles that matter.</summary>
    private static Measurement Measure(OwnshipState ownship, IReadOnlyList<AirspacePolygon> polygons)
    {
        var longitudeScale = 60 * System.Math.Cos(ownship.LatitudeDeg * System.Math.PI / 180);
        var track = (ownship.GroundTrackDeg ?? ownship.HeadingDeg) * System.Math.PI / 180;
        var (east, north) = (System.Math.Sin(track), System.Math.Cos(track));
        var speed = ownship.SpeedKt ?? 0;
        var isInside = false;
        var (nearest, nearestX, nearestY, entry) = (double.PositiveInfinity, 0.0, 0.0, double.PositiveInfinity);

        foreach (var polygon in polygons)
        {
            var points = polygon.Exterior;
            var isInsidePolygon = false;
            for (var i = 0; i < points.Count; i++)
            {
                // From the last point back to the first one, in case the outline is not closed.
                var (from, to) = (points[i == 0 ? points.Count - 1 : i - 1], points[i]);
                var (ax, ay) = ((from.LongitudeDeg - ownship.LongitudeDeg) * longitudeScale, (from.LatitudeDeg - ownship.LatitudeDeg) * 60);
                var (bx, by) = ((to.LongitudeDeg - ownship.LongitudeDeg) * longitudeScale, (to.LatitudeDeg - ownship.LatitudeDeg) * 60);
                var (dx, dy) = (bx - ax, by - ay);

                if (ay > 0 != by > 0 && ax - ay * dx / dy > 0) isInsidePolygon = !isInsidePolygon;

                var length = dx * dx + dy * dy;
                var part = length == 0 ? 0 : System.Math.Clamp(-(ax * dx + ay * dy) / length, 0, 1);
                var (x, y) = (ax + part * dx, ay + part * dy);
                var distance = double.Hypot(x, y);
                if (distance < nearest) (nearest, nearestX, nearestY) = (distance, x, y);

                // Where the track line crosses this side: the points of the side are on different sides of the track.
                var (sideA, sideB) = (ax * north - ay * east, bx * north - by * east);
                if (sideA > 0 == sideB > 0) continue;
                var crossing = sideA / (sideA - sideB);
                var ahead = (ax + crossing * dx) * east + (ay + crossing * dy) * north;
                if (ahead >= 0 && ahead < entry) entry = ahead;
            }

            isInside |= isInsidePolygon;
        }

        var closing = nearest is > 0 and < double.PositiveInfinity ? speed * (nearestX * east + nearestY * north) / nearest : 0;
        var hours = speed > 0 ? entry / speed : double.PositiveInfinity;
        return new Measurement(isInside, nearest, closing, entry, hours < 1 ? TimeSpan.FromHours(hours) : null);
    }
}
