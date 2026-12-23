using TacticalDisplay.Core.Math;

namespace TacticalDisplay.App.Data;

/// <summary>
/// Derives ground speed and track from successive positions, for simulators that report only indicated airspeed.
/// Indicated airspeed is far below ground speed at altitude, which distorts closure and intercept results.
/// </summary>
public sealed class GroundTrackEstimator
{
    private static readonly TimeSpan MinimumBaseline = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaximumBaseline = TimeSpan.FromSeconds(3);
    private const double MaximumPlausibleSpeedKt = 3000;
    private const double MinimumTrackSpeedKt = 5;
    private readonly Queue<(double Latitude, double Longitude, DateTimeOffset Time)> _positions = new();

    public (double? GroundSpeedKt, double? TrackDeg) Add(double latitudeDeg, double longitudeDeg, DateTimeOffset time)
    {
        if (_positions.Count > 0 && (time <= _positions.Last().Time || time - _positions.Last().Time > MaximumBaseline)) _positions.Clear();
        _positions.Enqueue((latitudeDeg, longitudeDeg, time));
        while (_positions.Count > 2 && time - _positions.Peek().Time > MaximumBaseline) _positions.Dequeue();

        var oldest = _positions.Peek();
        var elapsed = time - oldest.Time;
        if (elapsed < MinimumBaseline) return (null, null);
        var speedKt = GeoMath.DistanceNm(oldest.Latitude, oldest.Longitude, latitudeDeg, longitudeDeg) / elapsed.TotalHours;
        if (speedKt > MaximumPlausibleSpeedKt)
        {
            // The aircraft was moved to another place.
            _positions.Clear();
            _positions.Enqueue((latitudeDeg, longitudeDeg, time));
            return (null, null);
        }

        return (speedKt, speedKt >= MinimumTrackSpeedKt
            ? GeoMath.InitialBearingDeg(oldest.Latitude, oldest.Longitude, latitudeDeg, longitudeDeg)
            : null);
    }

    public void Reset() => _positions.Clear();
}
