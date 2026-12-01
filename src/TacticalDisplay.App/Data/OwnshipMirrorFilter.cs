using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App.Data;

public sealed class OwnshipMirrorFilter
{
    private const int RequiredSamples = 3;
    private static readonly TimeSpan MinimumEvidenceSpan = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan MaximumSampleSkew = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaximumEvidenceGap = TimeSpan.FromMilliseconds(1500);

    private readonly Dictionary<uint, Evidence> _evidence = [];

    public bool Observe(uint objectId, OwnshipState? ownship, TrafficContactState contact)
    {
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

    private static bool IsCoincident(OwnshipState ownship, TrafficContactState contact) =>
        (ownship.Timestamp - contact.Timestamp).Duration() <= MaximumSampleSkew &&
        ownship.SpeedKt is double ownshipSpeed && contact.SpeedKt is double contactSpeed &&
        contact.HeadingDeg is double heading &&
        GeoMath.DistanceNm(ownship.LatitudeDeg, ownship.LongitudeDeg, contact.LatitudeDeg, contact.LongitudeDeg) <= 0.003 &&
        System.Math.Abs(ownship.AltitudeFt - contact.AltitudeFt) <= 15 &&
        System.Math.Abs(ownshipSpeed - contactSpeed) <= 4 &&
        System.Math.Abs(GeoMath.SignedRelativeBearingDeg(ownship.HeadingDeg, heading)) <= 5;

    private readonly record struct Evidence(
        int Samples, DateTimeOffset FirstTrafficTime, DateTimeOffset LastTrafficTime,
        DateTimeOffset LastOwnshipTime, bool Suppressed);
}
