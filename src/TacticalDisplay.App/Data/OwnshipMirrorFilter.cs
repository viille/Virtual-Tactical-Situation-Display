using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App.Data;

public sealed class OwnshipMirrorFilter
{
    private const int RequiredSamples = 3;
    private static readonly TimeSpan MinimumEvidenceSpan = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan MaximumSampleSkew = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaximumEvidenceGap = TimeSpan.FromMilliseconds(1500);

    // Samples are timed when they are read, up to one 50 ms polling step after the simulator took them.
    private static readonly TimeSpan SampleTimingError = TimeSpan.FromMilliseconds(50);
    private const double PositionToleranceNm = 0.003;
    private const double UserAircraftRadiusNm = 0.27; // 500 m

    private readonly Dictionary<uint, Evidence> _evidence = [];

    /// <summary>
    /// Returns true when the contact is the user's own aircraft: at once when the simulator says so
    /// and it is near the ownship, and otherwise when another object has followed the ownship exactly for several samples.
    /// </summary>
    public bool Observe(uint objectId, OwnshipState? ownship, TrafficContactState contact, bool isUserAircraft = false)
    {
        if (isUserAircraft && (ownship is null || IsNear(ownship, contact)))
        {
            _evidence[objectId] = new Evidence(
                RequiredSamples, contact.Timestamp, contact.Timestamp, ownship?.Timestamp ?? contact.Timestamp, true);
            return true;
        }

        if (ownship is null || !IsCoincident(ownship, contact))
        {
            _evidence.Remove(objectId);
            return false;
        }

        if (!_evidence.TryGetValue(objectId, out var previous) ||
            contact.Timestamp - previous.LastTrafficTime > MaximumEvidenceGap)
        {
            _evidence[objectId] = new Evidence(1, contact.Timestamp, contact.Timestamp, ownship.Timestamp, false);
            return false;
        }

        if (contact.Timestamp <= previous.LastTrafficTime || ownship.Timestamp <= previous.LastOwnshipTime)
            return previous.Suppressed;

        var samples = System.Math.Min(RequiredSamples, previous.Samples + 1);
        var suppressed = samples == RequiredSamples &&
            contact.Timestamp - previous.FirstTrafficTime >= MinimumEvidenceSpan;
        _evidence[objectId] = new Evidence(samples, previous.FirstTrafficTime, contact.Timestamp, ownship.Timestamp, suppressed);
        return suppressed;
    }

    public IReadOnlyList<string> GetSuppressedIds(DateTimeOffset now)
    {
        foreach (var id in _evidence.Where(pair => now - pair.Value.LastTrafficTime > MaximumEvidenceGap)
                     .Select(pair => pair.Key).ToArray())
        {
            _evidence.Remove(id);
        }

        return _evidence.Where(pair => pair.Value.Suppressed).Select(pair => pair.Key.ToString()).ToArray();
    }

    public void Remove(uint objectId) => _evidence.Remove(objectId);
    public void Clear() => _evidence.Clear();

    /// <summary>A wrong user flag must not hide other players far away.</summary>
    private static bool IsNear(OwnshipState ownship, TrafficContactState contact) =>
        GeoMath.DistanceNm(ownship.LatitudeDeg, ownship.LongitudeDeg, contact.LatitudeDeg, contact.LongitudeDeg) <=
            UserAircraftRadiusNm + (ownship.SpeedKt ?? 0) * (contact.Timestamp - ownship.Timestamp).Duration().TotalHours;

    private static bool IsCoincident(OwnshipState ownship, TrafficContactState contact) =>
        (ownship.Timestamp - contact.Timestamp).Duration() <= MaximumSampleSkew &&
        ownship.SpeedKt is double ownshipSpeed && contact.SpeedKt is double contactSpeed &&
        contact.HeadingDeg is double heading &&
        IsSamePosition(ownship, ownshipSpeed, contact) &&
        System.Math.Abs(ownship.AltitudeFt - contact.AltitudeFt) <= 15 &&
        System.Math.Abs(ownshipSpeed - contactSpeed) <= 4 &&
        System.Math.Abs(GeoMath.SignedRelativeBearingDeg(ownship.HeadingDeg, heading)) <= 5;

    /// <summary>
    /// Compares the positions at the same moment. A fast aircraft flies past the tolerance between two samples,
    /// so the timing error is allowed along the track, but not to the side, where a wingman flies.
    /// </summary>
    private static bool IsSamePosition(OwnshipState ownship, double speedKt, TrafficContactState contact)
    {
        var distanceNm = GeoMath.DistanceNm(ownship.LatitudeDeg, ownship.LongitudeDeg, contact.LatitudeDeg, contact.LongitudeDeg);
        if (distanceNm <= PositionToleranceNm) return true;

        var bearingDeg = GeoMath.InitialBearingDeg(ownship.LatitudeDeg, ownship.LongitudeDeg, contact.LatitudeDeg, contact.LongitudeDeg);
        var offTrackRad = (bearingDeg - (ownship.GroundTrackDeg ?? ownship.HeadingDeg)) * System.Math.PI / 180;
        var flownNm = speedKt * (contact.Timestamp - ownship.Timestamp).TotalHours;
        return System.Math.Abs(distanceNm * System.Math.Sin(offTrackRad)) <= PositionToleranceNm &&
            System.Math.Abs(distanceNm * System.Math.Cos(offTrackRad) - flownNm) <=
                PositionToleranceNm + speedKt * SampleTimingError.TotalHours;
    }

    private readonly record struct Evidence(
        int Samples, DateTimeOffset FirstTrafficTime, DateTimeOffset LastTrafficTime,
        DateTimeOffset LastOwnshipTime, bool Suppressed);
}
