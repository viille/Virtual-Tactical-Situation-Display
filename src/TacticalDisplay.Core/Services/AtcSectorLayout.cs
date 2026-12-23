using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Services;

/// <summary>Cuts sectors to the area around the ownship, so that large regions stay cheap to draw and get a label that is in view.</summary>
public static class AtcSectorLayout
{
    // Wider than the scope, so that the cut edges stay outside a wide window.
    private const double DrawnRanges = 4;
    private const double LabelRanges = 0.75;
    // Farther out, the airports are so close to each other that their frequencies would cover the traffic.
    private const double AirportFrequencyRangeNm = 80;

    public static IReadOnlyList<AtcSector> Arrange(IReadOnlyList<AtcSector> sectors, double latitudeDeg, double longitudeDeg, double rangeNm)
    {
        var frame = new LocalFrame(latitudeDeg, longitudeDeg);
        var arranged = new List<AtcSector>();
        foreach (var sector in sectors)
        {
            if (sector.Polygons.Count == 0)
            {
                if (sector.LabelPosition is { } position && frame.ToLocal(position) is var (x, y) && System.Math.Sqrt(x * x + y * y) <= rangeNm)
                    arranged.Add(rangeNm > AirportFrequencyRangeNm ? sector with { Lines = [Summarize(sector)] } : sector);
                continue;
            }

            var local = sector.Polygons.Select(polygon => frame.ToLocal(polygon.Exterior)).ToArray();
            var polygons = local.Select(points => Clip(points, rangeNm * DrawnRanges))
                .Where(points => points.Count >= 3)
                .Select(points => new AirspacePolygon(points.Select(frame.ToGeographic).ToArray()))
                .ToArray();
            if (polygons.Length == 0) continue;

            // The middle of the visible part. A sector around the ownship is named separately, so its label must not cover the ownship.
            var visible = local.Select(points => Clip(points, rangeNm * LabelRanges)).Where(points => points.Count >= 3)
                .Select(points => (Points: points, Area: Area(points))).OrderByDescending(item => item.Area).FirstOrDefault();
            AirspaceCoordinate? label = null;
            if (visible.Points is not null && visible.Area > 0)
            {
                var center = Centroid(visible.Points);
                if (System.Math.Sqrt(center.X * center.X + center.Y * center.Y) > rangeNm * 0.15) label = frame.ToGeographic(center);
            }
            arranged.Add(sector with { Polygons = polygons, LabelPosition = label });
        }
        return arranged;
    }

    private static string Summarize(AtcSector airport) =>
        $"{airport.Id} {string.Join(' ', airport.Positions.Select(position => position.Station).Distinct())}";

    /// <summary>Positions whose sector the ownship is in. Altitude limits are not part of the data.</summary>
    public static IReadOnlyList<AtcPosition> FindPositionsAt(IReadOnlyList<AtcSector> sectors, double latitudeDeg, double longitudeDeg)
    {
        var frame = new LocalFrame(latitudeDeg, longitudeDeg);
        return sectors.Where(sector => sector.Polygons.Any(polygon => ContainsOrigin(frame.ToLocal(polygon.Exterior))))
            .SelectMany(sector => sector.Positions)
            .DistinctBy(position => position.Callsign)
            .ToArray();
    }

    private static bool ContainsOrigin(IReadOnlyList<(double X, double Y)> points)
    {
        var inside = false;
        for (int i = 0, j = points.Count - 1; i < points.Count; j = i++)
        {
            var (a, b) = (points[i], points[j]);
            if (a.Y > 0 != b.Y > 0 && 0 < (b.X - a.X) * -a.Y / (b.Y - a.Y) + a.X) inside = !inside;
        }
        return inside;
    }

    /// <summary>Sutherland-Hodgman against a square around the ownship.</summary>
    private static IReadOnlyList<(double X, double Y)> Clip(IReadOnlyList<(double X, double Y)> points, double limit)
    {
        var result = points;
        foreach (var (nx, ny) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
        {
            if (result.Count == 0) break;
            var output = new List<(double X, double Y)>(result.Count + 4);
            var previous = result[^1];
            var previousDistance = previous.X * nx + previous.Y * ny - limit;
            foreach (var point in result)
            {
                var distance = point.X * nx + point.Y * ny - limit;
                if (distance <= 0 != previousDistance <= 0)
                {
                    var share = previousDistance / (previousDistance - distance);
                    output.Add((previous.X + (point.X - previous.X) * share, previous.Y + (point.Y - previous.Y) * share));
                }
                if (distance <= 0) output.Add(point);
                (previous, previousDistance) = (point, distance);
            }
            result = output;
        }
        return result;
    }

    private static double Area(IReadOnlyList<(double X, double Y)> points) => System.Math.Abs(SignedArea(points));

    private static double SignedArea(IReadOnlyList<(double X, double Y)> points)
    {
        double sum = 0;
        for (int i = 0, j = points.Count - 1; i < points.Count; j = i++) sum += points[j].X * points[i].Y - points[i].X * points[j].Y;
        return sum / 2;
    }

    private static (double X, double Y) Centroid(IReadOnlyList<(double X, double Y)> points)
    {
        double x = 0, y = 0;
        for (int i = 0, j = points.Count - 1; i < points.Count; j = i++)
        {
            var cross = points[j].X * points[i].Y - points[i].X * points[j].Y;
            x += (points[j].X + points[i].X) * cross;
            y += (points[j].Y + points[i].Y) * cross;
        }
        var scale = 6 * SignedArea(points);
        return (x / scale, y / scale);
    }

    /// <summary>Flat coordinates in nautical miles around the ownship. Converting back uses the same scale, so points do not move.</summary>
    private readonly record struct LocalFrame(double LatitudeDeg, double LongitudeDeg)
    {
        private double LongitudeScale => 60 * System.Math.Max(0.02, System.Math.Cos(LatitudeDeg * System.Math.PI / 180));

        public (double X, double Y) ToLocal(AirspaceCoordinate point) =>
            (WrapLongitude(point.LongitudeDeg - LongitudeDeg) * LongitudeScale, (point.LatitudeDeg - LatitudeDeg) * 60);

        /// <summary>Follows the ring from point to point, so that one crossing the 180th meridian stays in one piece.</summary>
        public IReadOnlyList<(double X, double Y)> ToLocal(IReadOnlyList<AirspaceCoordinate> ring)
        {
            var points = new (double X, double Y)[ring.Count];
            double offset = 0;
            for (var i = 0; i < ring.Count; i++)
            {
                offset = i == 0
                    ? WrapLongitude(ring[0].LongitudeDeg - LongitudeDeg)
                    : offset + WrapLongitude(ring[i].LongitudeDeg - ring[i - 1].LongitudeDeg);
                points[i] = (offset * LongitudeScale, (ring[i].LatitudeDeg - LatitudeDeg) * 60);
            }
            return points;
        }

        public AirspaceCoordinate ToGeographic((double X, double Y) point) =>
            new(LatitudeDeg + point.Y / 60, WrapLongitude(LongitudeDeg + point.X / LongitudeScale));

        private static double WrapLongitude(double degrees) => degrees - 360 * System.Math.Floor((degrees + 180) / 360);
    }
}
