using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Services;

/// <summary>
/// Finds the racetrack that the own aircraft flies, from its positions. Aircraft do not tell the holding in their flight management system.
/// The holding is known in the second turn in the same direction, and again in each turn after it.
/// </summary>
public sealed class HoldingDetector
{
    // A turn stays this close to one course for a shorter time than a leg takes.
    private const double StraightDeg = 5;
    private const double ShortestLegNm = 3;
    private const double ShortestLegHours = 30 / 3600.0;
    private const int KeptLegs = 6;

    // Courses go on past 360, so that the difference between two legs is the turn between them.
    private sealed record Leg(double StartLatitude, double StartLongitude, double EndLatitude, double EndLongitude, double CourseDeg, double SpeedKt);

    private readonly List<Leg> _legs = [];
    private readonly List<(double Latitude, double Longitude, double CourseDeg, double SpeedKt)> _run = [];
    private OwnshipState? _last;
    private double _course;
    private double _runCourse;
    private bool _isLastLegUsed;

    /// <summary>Returns the track when it is known again. Of the two legs, the inbound one is the one closest to the given course.</summary>
    public TankerTrack? Add(OwnshipState own, double? inboundCourseDeg = null)
    {
        var flown = own.GroundTrackDeg ?? own.HeadingDeg;
        if (own.SpeedKt is not (>= 60 and var speed)) { Reset(); return null; }
        if (_last is { } last)
        {
            var moved = GeoMath.DistanceNm(last.LatitudeDeg, last.LongitudeDeg, own.LatitudeDeg, own.LongitudeDeg);
            if (moved < 0.05) return null;
            // The aircraft was moved, or the simulator started again.
            if (moved > 3 || last.SessionGeneration != own.SessionGeneration) Reset();
        }
        _course = _last is null ? flown : _course + GeoMath.SignedRelativeBearingDeg(_course, flown);
        _last = own;

        if (_run.Count > 0 && System.Math.Abs(_course - _runCourse) > StraightDeg) EndRun();
        _run.Add((own.LatitudeDeg, own.LongitudeDeg, _course, speed));
        _runCourse += (_course - _runCourse) / _run.Count;

        // A small correction on a leg does not end it. A real turn does.
        if (_isLastLegUsed || _legs.Count < 2 || System.Math.Abs(_course - _legs[^1].CourseDeg) < 90) return null;
        _isLastLegUsed = true;
        return Measure(own, inboundCourseDeg);
    }

    public void Reset()
    {
        _legs.Clear();
        _run.Clear();
        _last = null;
        _isLastLegUsed = false;
    }

    private void EndRun()
    {
        var (first, final) = (_run[0], _run[^1]);
        var length = GeoMath.DistanceNm(first.Latitude, first.Longitude, final.Latitude, final.Longitude);
        var speed = _run.Average(point => point.SpeedKt);
        if (length >= System.Math.Max(ShortestLegNm, speed * ShortestLegHours))
        {
            // The leg ends where the turn starts, a little before the run does.
            var end = _run.FindLastIndex(point => System.Math.Abs(point.CourseDeg - _runCourse) <= StraightDeg / 3);
            if (end > 0) final = _run[end];
            if (_legs.Count == KeptLegs) _legs.RemoveAt(0);
            _legs.Add(new(first.Latitude, first.Longitude, final.Latitude, final.Longitude, _runCourse, speed));
            _isLastLegUsed = false;
        }
        _run.Clear();
    }

    private TankerTrack? Measure(OwnshipState own, double? inboundCourseDeg)
    {
        var second = _legs[^1];
        var first = _legs.FindLast(leg => System.Math.Abs(second.CourseDeg - leg.CourseDeg) is >= 155 and <= 205);
        // The second turn goes on around, and not back.
        if (first is null || second.CourseDeg > first.CourseDeg != _course > second.CourseDeg) return null;
        var (inbound, outbound) = inboundCourseDeg is { } wanted && Difference(second.CourseDeg, wanted) < Difference(first.CourseDeg, wanted) ? (second, first) : (first, second);
        var turnsRight = second.CourseDeg > first.CourseDeg;
        var course = GeoMath.NormalizeDegrees(inbound.CourseDeg);
        var (endBehind, endSide) = FromAnchor(outbound.EndLatitude, outbound.EndLongitude);
        var (_, startSide) = FromAnchor(outbound.StartLatitude, outbound.StartLongitude);
        var track = new TankerTrack(inbound.EndLatitude, inbound.EndLongitude, course, endBehind, (endSide + startSide) / 2, turnsRight,
            System.Math.Round((own.PressureAltitudeFt ?? own.AltitudeFt) / 1000) * 1000, System.Math.Round((first.SpeedKt + second.SpeedKt) / 20) * 10);
        return TankerTrack.TryParse(track.ToString(), out var result) ? result : null;

        static double Difference(double a, double b) => System.Math.Abs(GeoMath.SignedRelativeBearingDeg(a, b));

        (double BehindNm, double SideNm) FromAnchor(double latitude, double longitude)
        {
            var distance = GeoMath.DistanceNm(inbound.EndLatitude, inbound.EndLongitude, latitude, longitude);
            var angle = GeoMath.SignedRelativeBearingDeg(course, GeoMath.InitialBearingDeg(inbound.EndLatitude, inbound.EndLongitude, latitude, longitude)) * System.Math.PI / 180;
            return (-distance * System.Math.Cos(angle), (turnsRight ? 1 : -1) * distance * System.Math.Sin(angle));
        }
    }
}
