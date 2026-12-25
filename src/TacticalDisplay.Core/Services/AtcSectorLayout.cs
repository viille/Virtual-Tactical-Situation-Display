using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Services;

/// <summary>Cuts sectors to the area around the ownship, so that large regions stay cheap to draw, and lists the frequencies nearby.</summary>
public static class AtcSectorLayout
{
    // Wider than the scope, so that the cut edges stay outside a wide window.
    private const double DrawnRanges = 4;
    private const int MaxListedAirports = 30;

    public static IReadOnlyList<AtcSector> Arrange(IReadOnlyList<AtcSector> sectors, double latitudeDeg, double longitudeDeg, double rangeNm)
    {
        var frame = new LocalFrame(latitudeDeg, longitudeDeg);
        var arranged = new List<AtcSector>();
        foreach (var sector in sectors)
        {
            if (sector.Polygons.Count == 0)
            {
                if (sector.Location is { } location && frame.DistanceNm(location) <= rangeNm) arranged.Add(sector);
                continue;
            }

            var polygons = sector.Polygons.Select(polygon => Clip(frame.ToLocal(polygon.Exterior), rangeNm * DrawnRanges))
                .Where(points => points.Count >= 3)
                .Select(points => new AirspacePolygon(points.Select(frame.ToGeographic).ToArray()))
                .ToArray();
            if (polygons.Length > 0) arranged.Add(sector with { Polygons = polygons });
        }
        return arranged;
    }

    /// <summary>The own sector first, then the airports in range from the nearest, then the other sectors in range.</summary>
    public static IReadOnlyList<AtcListGroup> List(IReadOnlyList<AtcSector> sectors, double latitudeDeg, double longitudeDeg, double rangeNm)
    {
        var frame = new LocalFrame(latitudeDeg, longitudeDeg);
        var airports = sectors.Where(sector => sector.Polygons.Count == 0 && sector.Location is not null)
            .Select(sector => (Sector: sector, Distance: frame.DistanceNm(sector.Location!)))
            .Where(item => item.Distance <= rangeNm)
            .OrderBy(item => item.Distance)
            .Take(MaxListedAirports)
            .ToArray();
        // Approach is listed with its airport, and by its area only when the airport is out of range or not known.
        var listed = airports.SelectMany(item => item.Sector.Positions).ToHashSet();
        var own = FindPositionsAt(sectors, latitudeDeg, longitudeDeg).Where(position => !listed.Contains(position)).ToArray();
        var others = sectors.Where(sector => sector.Polygons.Any(polygon => Clip(frame.ToLocal(polygon.Exterior), rangeNm).Count >= 3))
            .SelectMany(sector => sector.Positions)
            .DistinctBy(position => position.Callsign)
            .Except(own)
            .Except(listed)
            .ToArray();
        var groups = new List<AtcListGroup>();
        if (own.Length > 0) groups.Add(new("YOUR SECTOR", own));
        groups.AddRange(airports.Select(item => new AtcListGroup($"{item.Sector.Id} {item.Distance:0} NM", item.Sector.Positions)));
        if (others.Length > 0) groups.Add(new("OTHER SECTORS", others));
        return groups;
    }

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

    /// <summary>Flat coordinates in nautical miles around the ownship. Converting back uses the same scale, so points do not move.</summary>
    private readonly record struct LocalFrame(double LatitudeDeg, double LongitudeDeg)
    {
        private double LongitudeScale => 60 * System.Math.Max(0.02, System.Math.Cos(LatitudeDeg * System.Math.PI / 180));

        public (double X, double Y) ToLocal(AirspaceCoordinate point) =>
            (WrapLongitude(point.LongitudeDeg - LongitudeDeg) * LongitudeScale, (point.LatitudeDeg - LatitudeDeg) * 60);

        public double DistanceNm(AirspaceCoordinate point)
        {
            var (x, y) = ToLocal(point);
            return System.Math.Sqrt(x * x + y * y);
        }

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
