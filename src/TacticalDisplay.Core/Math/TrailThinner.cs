using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Math;

public static class TrailThinner
{
    /// <summary>
    /// Leaves out the points of a trail that are closer than this to the previous kept point. The simulator gives about ten a second,
    /// far more than can be seen. The ends always stay.
    /// </summary>
    public static List<PositionHistoryPoint> Thin(IReadOnlyList<PositionHistoryPoint> trail, double shortestStepNm)
    {
        var kept = new List<PositionHistoryPoint>();
        if (trail.Count == 0) return kept;

        kept.Add(trail[0]);
        var longitudeScale = System.Math.Cos(trail[0].LatitudeDeg * System.Math.PI / 180.0) * 60;
        var shortestSquared = shortestStepNm * shortestStepNm;
        for (var i = 1; i < trail.Count; i++)
        {
            var (point, last) = (trail[i], kept[^1]);
            var north = (point.LatitudeDeg - last.LatitudeDeg) * 60;
            var east = (point.LongitudeDeg - last.LongitudeDeg) * longitudeScale;
            if (north * north + east * east >= shortestSquared || i == trail.Count - 1) kept.Add(point);
        }

        return kept;
    }
}
