namespace TacticalDisplay.Core.Models;

public enum TargetCategory
{
    Own,
    Friend,
    Enemy,
    Package,
    Support,
    Unknown,
    Stale
}

public enum ScopeOrientationMode
{
    NorthUp,
    HeadingUp
}

public enum DirectionReferenceMode
{
    True,
    Magnetic
}

public enum LabelMode
{
    Full,
    Minimal,
    Off
}

public enum CategoryFilterMode
{
    All,
    FriendlyOnly,
    PackageOnly,
    UnknownOnly
}

public sealed record OwnshipState(
    string Id,
    double LatitudeDeg,
    double LongitudeDeg,
    double AltitudeFt,
    double HeadingDeg,
    double? SpeedKt,
    DateTimeOffset Timestamp,
    double? MagneticVariationDeg = null,
    double? GroundTrackDeg = null,
    long SessionGeneration = 0,
    double? PressureAltitudeFt = null,
    /// <summary>Null when the simulator does not tell it.</summary>
    bool? IsOnGround = null,
    /// <summary>Nose up is positive.</summary>
    double? PitchDeg = null,
    /// <summary>Right wing down is positive.</summary>
    double? BankDeg = null,
    double? IndicatedAirspeedKt = null,
    double? Mach = null,
    /// <summary>One in level flight.</summary>
    double? GForce = null,
    double? AngleOfAttackDeg = null);

public sealed record TrafficContactState(
    string Id,
    string? Callsign,
    double LatitudeDeg,
    double LongitudeDeg,
    double AltitudeFt,
    double? HeadingDeg,
    double? SpeedKt,
    DateTimeOffset Timestamp,
    bool CallsignRevoked = false,
    long Generation = 0,
    double? GroundTrackDeg = null,
    TrackSource Source = TrackSource.SimConnect,
    double? VelocityNorthMps = null,
    double? VelocityEastMps = null,
    double? VelocityDownMps = null,
    string? AircraftType = null,
    string? SimulatorId = null,
    /// <summary>Names the flight, such as "HAWK 1-4", when the callsign is not known.</summary>
    string? FlightLabel = null,
    double? PitchDeg = null,
    double? BankDeg = null);

public sealed record PositionHistoryPoint(
    double LatitudeDeg,
    double LongitudeDeg,
    double AltitudeFt,
    DateTimeOffset Timestamp);

public sealed record TrafficSnapshot(
    OwnshipState Ownship,
    IReadOnlyList<TrafficContactState> Contacts,
    DateTimeOffset Timestamp)
{
    public IReadOnlyList<string> SuppressedDuplicateContactIds { get; init; } = [];
    public IReadOnlyList<string> SuppressedOwnshipContactIds { get; init; } = [];
}

public sealed record ComputedTarget(
    string Id,
    string DisplayName,
    TargetCategory Category,
    bool IsStale,
    double RangeNm,
    double BearingDegTrue,
    double RelativeBearingDeg,
    double RelativeAltitudeFt,
    double? HeadingDeg,
    double? SpeedKt,
    double? ClosureKt,
    IReadOnlyList<PositionHistoryPoint> History,
    DateTimeOffset Timestamp);

public sealed record TacticalPicture(
    OwnshipState Ownship,
    IReadOnlyList<ComputedTarget> Targets,
    DateTimeOffset Timestamp,
    /// <summary>Set only when the simulator has stopped supplying new ownship data.</summary>
    TimeSpan? OutdatedFor = null)
{
    public string? OutdatedText => OutdatedFor is { } age
        ? $"NO NEW SIMULATOR DATA {(age.TotalSeconds < 60 ? $"{age.TotalSeconds:0} s" : $"{System.Math.Floor(System.Math.Min(age.TotalMinutes, 999)):0} min")}"
        : null;
}

public sealed record InterceptSolution(
    bool HasSolution,
    double HeadingDeg,
    double TimeSeconds,
    double LatitudeDeg,
    double LongitudeDeg)
{
    public static InterceptSolution None { get; } = new(false, 0, 0, 0, 0);
}

public sealed record AirspaceArea(
    string Name,
    string Type,
    int? LowerFlightLevel,
    int? UpperFlightLevel,
    bool IsActive,
    int? ActiveLowerAltitudeFt,
    int? ActiveUpperAltitudeFt,
    IReadOnlyList<AirspacePolygon> Polygons,
    DateTimeOffset? ReservationStartUtc = null,
    DateTimeOffset? ReservationEndUtc = null,
    bool IsUpcoming = false,
    IReadOnlyList<AirspaceReservation>? Reservations = null);

public sealed record AirspaceReservation(
    int? LowerAltitudeFt,
    int? UpperAltitudeFt,
    IReadOnlyList<AirspacePolygon> Polygons,
    DateTimeOffset? StartUtc,
    DateTimeOffset? EndUtc,
    bool IsActiveStatus,
    bool IsCancelled = false);

public static class AirspaceBookingVisibility
{
    public static readonly TimeSpan UpcomingBookingWindow = TimeSpan.FromHours(3);

    public static int CountActive(IEnumerable<AirspaceArea> areas, DateTimeOffset nowUtc) =>
        areas.Count(area => Resolve(area, nowUtc, showUpcoming: false).IsActive);

    public static AirspaceArea Resolve(AirspaceArea area, DateTimeOffset nowUtc, bool showUpcoming)
    {
        var reservations = area.Reservations;
        if (reservations is null || reservations.Count == 0)
            return area;

        var eligible = reservations.Where(r => !r.IsCancelled &&
            (r.StartUtc.HasValue && r.EndUtc.HasValue && r.EndUtc > r.StartUtc || r.IsActiveStatus)).ToArray();
        var active = eligible.FirstOrDefault(r => r.IsActiveStatus || r.StartUtc <= nowUtc && r.EndUtc >= nowUtc);
        if (active is not null)
            return area with { IsActive = true, IsUpcoming = false, ActiveLowerAltitudeFt = active.LowerAltitudeFt, ActiveUpperAltitudeFt = active.UpperAltitudeFt, Polygons = active.Polygons.Count > 0 ? active.Polygons : area.Polygons, ReservationStartUtc = active.StartUtc, ReservationEndUtc = active.EndUtc };

        var upcoming = showUpcoming
            ? eligible.Where(r => r.StartUtc > nowUtc && r.StartUtc <= nowUtc + UpcomingBookingWindow).OrderBy(r => r.StartUtc).FirstOrDefault()
            : null;
        if (upcoming is null)
            return area with { IsActive = false, IsUpcoming = false, ActiveLowerAltitudeFt = null, ActiveUpperAltitudeFt = null, ReservationStartUtc = null, ReservationEndUtc = null };
        return area with { IsActive = false, IsUpcoming = true, ActiveLowerAltitudeFt = upcoming.LowerAltitudeFt, ActiveUpperAltitudeFt = upcoming.UpperAltitudeFt, Polygons = upcoming.Polygons.Count > 0 ? upcoming.Polygons : area.Polygons, ReservationStartUtc = upcoming.StartUtc, ReservationEndUtc = upcoming.EndUtc };
    }
}

public sealed record AirspacePolygon(
    IReadOnlyList<AirspaceCoordinate> Exterior);

public sealed record AirspaceCoordinate(
    double LatitudeDeg,
    double LongitudeDeg);
