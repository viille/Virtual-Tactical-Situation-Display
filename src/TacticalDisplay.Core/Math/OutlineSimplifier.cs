using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Math;

public static class OutlineSimplifier
{
    /// <summary>Removes points from a closed outline so that the line never moves more than the tolerance (Douglas-Peucker).</summary>
    public static IReadOnlyList<AirspaceCoordinate> Simplify(IReadOnlyList<AirspaceCoordinate> outline, double toleranceNm)
    {
        if (outline.Count <= 4) return outline;

        // A degree of longitude is longest nearest the equator; using that length everywhere never understates a distance.
        var longitudeScale = System.Math.Cos(outline.Min(point => System.Math.Abs(point.LatitudeDeg)) * System.Math.PI / 180.0);
        var points = outline.Select(point => (X: point.LongitudeDeg * 60 * longitudeScale, Y: point.LatitudeDeg * 60)).ToArray();
        // The ends of a closed outline are the same point, so it is first split at the point farthest from them.
        var farthest = Enumerable.Range(0, points.Length).MaxBy(index => Distance(points[index], points[0], points[0]));
        var keep = new bool[points.Length];
        keep[0] = keep[farthest] = keep[^1] = true;
        var parts = new Stack<(int First, int Last)>([(0, farthest), (farthest, points.Length - 1)]);
        while (parts.TryPop(out var part))
        {
            var (worst, worstDistance) = (-1, toleranceNm);
            for (var index = part.First + 1; index < part.Last; index++)
            {
                var distance = Distance(points[index], points[part.First], points[part.Last]);
                if (distance > worstDistance) (worst, worstDistance) = (index, distance);
            }

            if (worst < 0) continue;
            keep[worst] = true;
            parts.Push((part.First, worst));
            parts.Push((worst, part.Last));
        }

        return outline.Where((_, index) => keep[index]).ToArray();
    }

    private static double Distance((double X, double Y) point, (double X, double Y) start, (double X, double Y) end)
    {
        var (dx, dy) = (end.X - start.X, end.Y - start.Y);
        var lengthSquared = dx * dx + dy * dy;
        var along = lengthSquared == 0 ? 0 : System.Math.Clamp(((point.X - start.X) * dx + (point.Y - start.Y) * dy) / lengthSquared, 0, 1);
        return double.Hypot(point.X - start.X - along * dx, point.Y - start.Y - along * dy);
    }
}
