using System.Globalization;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Services;

public enum AreaWarningKind
{
    Entering,
    LeavingSide,
    LeavingLevel,
    Closing
}

/// <param name="Limit">The altitude limit ahead, only for <see cref="AreaWarningKind.LeavingLevel"/>.</param>
public sealed record AreaWarning(AreaWarningKind Kind, string Area, TimeSpan Time, string Limit = "")
{
    /// <summary>The second and last call before the reservation ends.</summary>
    public bool IsLastClosingCall => Kind == AreaWarningKind.Closing && Time <= AreaMonitor.LastClosingCall;

    public string Text
    {
        get
        {
            var time = Time.ToString(@"m\:ss", CultureInfo.InvariantCulture);
            return Kind switch
            {
                AreaWarningKind.Entering => $"{Area} ACTIVE - IN {time}",
                AreaWarningKind.LeavingSide => $"LEAVING {Area} IN {time}",
                AreaWarningKind.LeavingLevel => $"{Area} LIMIT {Limit} IN {time}",
                _ => $"{Area} CLOSES IN {time}"
            };
        }
    }
}

/// <summary>
/// Warns before the own aircraft flies into an active TSA or TRA, before it leaves the one it is in, and before the reservation ends.
/// VTSD does not know whose reservation it is, so these are calls to look at the map and not orders to turn.
/// </summary>
public sealed class AreaMonitor
{
    public static readonly TimeSpan EntryTime = TimeSpan.FromSeconds(60);
    /// <summary>Shorter than for entering: in an area the aircraft turns all the time, and most tracks towards the edge are never flown.</summary>
    public static readonly TimeSpan ExitTime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FirstClosingCall = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ClosingCallLength = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan LastClosingCall = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan HoldTime = TimeSpan.FromSeconds(3);

    private const double MovingSpeedKt = 40;
    // An aircraft that holds the lowest or highest level of the block is inside.
    private const double LevelToleranceFt = 200;
    private const double LevelFlightFpm = 500;
    // The Finnish transition altitude. Limits up to it are altitudes, and higher ones are flight levels.
    private const int TransitionAltitudeFt = 5000;
    // More than any weather can do, so the value is broken.
    private const double MaximumPressureErrorFt = 6000;
    private const int UnlimitedFt = 99900;
    private const int GapSeconds = 3;

    private readonly Queue<(DateTimeOffset Time, double AltitudeFt)> _altitudes = new();
    private readonly Dictionary<(AreaWarningKind, bool), DateTimeOffset> _soundedAt = [];
    private DateTimeOffset _evaluatedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _confirmedAt;
    private AreaWarning? _candidate;
    private AreaWarning? _shown;

    public void Reset()
    {
        _altitudes.Clear();
        _candidate = _shown = null;
        _evaluatedAt = DateTimeOffset.MinValue;
    }

    /// <param name="sounds">True once for each new warning.</param>
    public AreaWarning? Update(OwnshipState ownship, IReadOnlyList<AirspaceArea> airspaces, DateTimeOffset now, out bool sounds)
    {
        sounds = false;
        if (now >= _evaluatedAt && now - _evaluatedAt < Step) return _shown;
        _evaluatedAt = now;

        var warning = Evaluate(ownship, airspaces, now);
        // One heading in the middle of a turn is not a course.
        var isConfirmed = warning is not null && _candidate is not null && Key(warning) == Key(_candidate);
        _candidate = warning;
        if (!isConfirmed)
        {
            if (_shown is not null && now - _confirmedAt >= HoldTime) _shown = null;
            return _shown;
        }

        _confirmedAt = now;
        _shown = warning;
        var key = Key(warning!);
        if (!_soundedAt.TryGetValue(key, out var soundedAt) || now - soundedAt >= SoundRest(warning!.Kind))
        {
            sounds = true;
            _soundedAt[key] = now;
        }
        else if (warning.Kind != AreaWarningKind.Closing)
        {
            // As long as the warning stays, it is the same one.
            _soundedAt[key] = soundedAt > now - Step * 2 ? now : soundedAt;
        }

        return _shown;
    }

    /// <summary>The active TSA or TRA that the aircraft is in, or null.</summary>
    public static string? FindArea(OwnshipState ownship, IReadOnlyList<AirspaceArea> airspaces, DateTimeOffset now)
    {
        var pressureErrorFt = FindPressureError(ownship);
        return airspaces.Where(area => IsReservable(area.Type) && IsOver(area, ownship.LatitudeDeg, ownship.LongitudeDeg))
            .Select(area => AirspaceBookingVisibility.Resolve(area, now, showUpcoming: false))
            .FirstOrDefault(area => area.IsActive && IsAtLevel(area, ownship.AltitudeFt, pressureErrorFt))?.Name;
    }

    private static double FindPressureError(OwnshipState ownship) =>
        ownship.PressureAltitudeFt - ownship.AltitudeFt is { } error && System.Math.Abs(error) <= MaximumPressureErrorFt ? error : 0;

    // Without the name: a reservation often covers many small areas side by side, and each of them must not call on its own.
    private static (AreaWarningKind Kind, bool IsLastCall) Key(AreaWarning warning) =>
        (warning.Kind, warning.IsLastClosingCall);

    // "Local TRA" is in the Finnish data, and "Reservation" is a booking with an outline of its own.
    private static bool IsReservable(string type) => type is "TSA" or "TRA" or "Local TRA" or "Reservation";

    private static TimeSpan SoundRest(AreaWarningKind kind) => kind switch
    {
        AreaWarningKind.Entering => TimeSpan.FromMinutes(2),
        AreaWarningKind.Closing => TimeSpan.FromMinutes(10),
        _ => TimeSpan.FromSeconds(60)
    };

    private AreaWarning? Evaluate(OwnshipState ownship, IReadOnlyList<AirspaceArea> airspaces, DateTimeOffset now)
    {
        var climbFpm = MeasureClimb(ownship.AltitudeFt, now);
        var pressureErrorFt = FindPressureError(ownship);
        if (ownship.SpeedKt is not { } speed || speed < MovingSpeedKt) return null;

        var active = airspaces.Where(area => IsReservable(area.Type))
            .Select(area => AirspaceBookingVisibility.Resolve(area, now, showUpcoming: false))
            .Where(area => area.IsActive).ToArray();
        if (active.Length == 0) return null;

        var longitudeScale = 60 * System.Math.Cos(ownship.LatitudeDeg * System.Math.PI / 180);
        var track = (ownship.GroundTrackDeg ?? ownship.HeadingDeg) * System.Math.PI / 180;
        var (east, north) = (speed / 3600 * System.Math.Sin(track) / longitudeScale, speed / 3600 * System.Math.Cos(track) / 60);
        (double Latitude, double Longitude, double Altitude) At(int second) =>
            (ownship.LatitudeDeg + north * second, ownship.LongitudeDeg + east * second, ownship.AltitudeFt + climbFpm / 60 * second);
        AirspaceArea? AreaAt((double Latitude, double Longitude, double Altitude) place) =>
            active.FirstOrDefault(area => IsAtLevel(area, place.Altitude, pressureErrorFt) && IsOver(area, place.Latitude, place.Longitude));

        var seconds = Enumerable.Range(1, GapSeconds).ToArray();
        var current = AreaAt(At(0));
        // In the gap itself: an area just ahead and another one just behind.
        if (current is null && seconds.Any(second => AreaAt(At(second)) is not null))
            current = seconds.Select(second => AreaAt(At(-second))).FirstOrDefault(area => area is not null);
        var horizon = (int)(current is null ? EntryTime : ExitTime).TotalSeconds;
        var last = current;
        for (var second = 1; second <= horizon; second++)
        {
            var place = At(second);
            var next = AreaAt(place);
            var time = TimeSpan.FromSeconds(second);
            if (current is null && next is not null) return new AreaWarning(AreaWarningKind.Entering, next.Name, time);
            // The outlines of areas side by side do not always meet exactly, so a gap of a few seconds is not free airspace.
            if (current is not null && next is null && seconds.All(later => AreaAt(At(second + later)) is null))
            {
                // Reservations often cover several areas side by side, so only the last one before the free airspace counts.
                return IsOver(last!, place.Latitude, place.Longitude)
                    ? new AreaWarning(AreaWarningKind.LeavingLevel, last!.Name, time, climbFpm > 0 ? AirspaceLabel.Limit(Upper(last)) : AirspaceLabel.Limit(Lower(last)))
                    : new AreaWarning(AreaWarningKind.LeavingSide, last!.Name, time);
            }

            last = next ?? last;
        }

        if (current is null || EndOf(current, now) is not { } end) return null;
        var left = end - now;
        var isCalled = new[] { FirstClosingCall, LastClosingCall }.Any(call => left <= call && left > call - ClosingCallLength);
        return isCalled ? new AreaWarning(AreaWarningKind.Closing, current.Name, left) : null;
    }

    /// <summary>When the area becomes free, over reservations that follow each other without a gap.</summary>
    private static DateTimeOffset? EndOf(AirspaceArea area, DateTimeOffset now)
    {
        var reservations = (area.Reservations ?? []).Where(reservation => !reservation.IsCancelled).ToArray();
        // Active without an end, or past it: the controller ends it by hand.
        if (reservations.Any(reservation => reservation.IsActiveStatus && (reservation.EndUtc is null || reservation.EndUtc <= now))) return null;
        DateTimeOffset? end = null;
        foreach (var reservation in reservations.Where(reservation => reservation.EndUtc > now).OrderBy(reservation => reservation.StartUtc))
        {
            if (end is null ? reservation.StartUtc <= now || reservation.IsActiveStatus : reservation.StartUtc <= end + TimeSpan.FromMinutes(1))
                end = end > reservation.EndUtc ? end : reservation.EndUtc;
        }

        return end;
    }

    private double MeasureClimb(double altitudeFt, DateTimeOffset now)
    {
        if (_altitudes.TryPeek(out var first) && now < first.Time) _altitudes.Clear();
        _altitudes.Enqueue((now, altitudeFt));
        while (now - _altitudes.Peek().Time > TimeSpan.FromSeconds(4.5)) _altitudes.Dequeue();
        var oldest = _altitudes.Peek();
        var minutes = (now - oldest.Time).TotalMinutes;
        if (minutes < 1.5 / 60) return 0;
        var climb = (altitudeFt - oldest.AltitudeFt) / minutes;
        return System.Math.Abs(climb) < LevelFlightFpm ? 0 : climb;
    }

    private static int? Lower(AirspaceArea area) => area.ActiveLowerAltitudeFt ?? area.LowerFlightLevel * 100;
    private static int? Upper(AirspaceArea area) => area.ActiveUpperAltitudeFt ?? area.UpperFlightLevel * 100;

    private static bool IsAtLevel(AirspaceArea area, double altitudeFt, double pressureErrorFt)
    {
        double AltitudeFor(int limitFt) => limitFt > TransitionAltitudeFt ? altitudeFt + pressureErrorFt : altitudeFt;
        return (Lower(area) is not { } lower || lower <= 0 || AltitudeFor(lower) >= lower - LevelToleranceFt) &&
            (Upper(area) is not { } upper || upper >= UnlimitedFt || AltitudeFor(upper) <= upper + LevelToleranceFt);
    }

    private static bool IsOver(AirspaceArea area, double latitude, double longitude)
    {
        foreach (var polygon in area.Polygons)
        {
            var points = polygon.Exterior;
            var isInside = false;
            for (var i = 0; i < points.Count; i++)
            {
                var (from, to) = (points[i == 0 ? points.Count - 1 : i - 1], points[i]);
                if (from.LatitudeDeg > latitude != to.LatitudeDeg > latitude &&
                    longitude < from.LongitudeDeg + (latitude - from.LatitudeDeg) * (to.LongitudeDeg - from.LongitudeDeg) / (to.LatitudeDeg - from.LatitudeDeg))
                    isInside = !isInside;
            }

            if (isInside) return true;
        }

        return false;
    }
}
