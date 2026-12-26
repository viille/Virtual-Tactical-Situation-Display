using System.Globalization;
using System.Text.Json;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Services;

/// <summary>Finds the area of a VATSIM controller from its callsign, using the files of the VAT-Spy Data Project and the SimAware TRACON Project.</summary>
public sealed class AtcSectorCatalog
{
    private readonly Dictionary<string, Airport> _airports = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _boundaryIdsByPrefix = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _boundaryIdsByIcao = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string[]> _upperRegions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<AirspacePolygon>> _boundaries = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, string> _approachKeysByCallsign = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Id, List<AirspacePolygon> Polygons)> _approaches = new(StringComparer.OrdinalIgnoreCase);

    private AtcSectorCatalog() { }

    /// <exception cref="InvalidDataException">The files do not contain any sectors.</exception>
    public static AtcSectorCatalog Parse(string vatSpyData, JsonElement boundaries)
    {
        var catalog = new AtcSectorCatalog();
        catalog.ReadBoundaries(boundaries);
        catalog.ReadVatSpyData(vatSpyData);
        if (catalog._boundaries.Count == 0 || catalog._boundaryIdsByIcao.Count == 0)
            throw new InvalidDataException("The VAT-Spy data does not contain any sectors.");
        return catalog;
    }

    /// <summary>Adds the approach areas of the SimAware TRACON Project. Without them, approach is shown only at its airport.</summary>
    /// <exception cref="InvalidDataException">The file does not contain any approach areas.</exception>
    public void AddApproaches(JsonElement boundaries)
    {
        foreach (var (id, properties, polygons) in ReadFeatures(boundaries))
        {
            if (polygons.Count == 0 || !properties.TryGetProperty("prefix", out var prefixes) || prefixes.ValueKind != JsonValueKind.Array) continue;
            // An area without a suffix is for approach. TWR is for towers that also give radar service, such as EFRO_R_TWR.
            var suffix = properties.TryGetProperty("suffix", out var node) && node.ValueKind == JsonValueKind.String ? node.GetString() : "APP";
            var callsigns = prefixes.EnumerateArray().Select(prefix => $"{prefix.GetString()}_{suffix}").Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (callsigns.Length == 0) continue;
            // The first callsign names the area, because different areas can have the same ID.
            var key = _approachKeysByCallsign.GetValueOrDefault(callsigns[0], callsigns[0]);
            if (!_approaches.TryGetValue(key, out var area)) _approaches[key] = area = (id, []);
            area.Polygons.AddRange(polygons);
            foreach (var callsign in callsigns) _approachKeysByCallsign.TryAdd(callsign, key);
        }
        if (_approaches.Count == 0) throw new InvalidDataException("The approach data does not contain any areas.");
    }

    /// <param name="code">ICAO or IATA.</param>
    public Airport? FindAirport(string code) => _airports.GetValueOrDefault(code.Trim());

    public IReadOnlyList<Airport> FindNearestAirports(double latitudeDeg, double longitudeDeg, int count) =>
        _airports.Values.DistinctBy(airport => airport.Id)
            // Others are made-up places or small fields without a code of their own.
            .Where(airport => airport.Id.Length == 4 && airport.Id.All(char.IsAsciiLetterUpper))
            .OrderBy(airport => GeoMath.DistanceNm(latitudeDeg, longitudeDeg, airport.Location.LatitudeDeg, airport.Location.LongitudeDeg))
            .Take(count).ToArray();

    public IReadOnlyList<AtcSector> Resolve(IEnumerable<AtcPosition> positions) => Locate(positions).Sectors;

    /// <summary>Groups center positions by sector and all others, from clearance delivery to approach, by airport.</summary>
    public AtcOverview Locate(IEnumerable<AtcPosition> positions)
    {
        var sectors = new Dictionary<string, List<AtcPosition>>(StringComparer.OrdinalIgnoreCase);
        var airports = new Dictionary<string, List<AtcPosition>>(StringComparer.OrdinalIgnoreCase);
        var approaches = new Dictionary<string, List<AtcPosition>>(StringComparer.OrdinalIgnoreCase);
        var unplaced = new List<AtcPosition>();
        foreach (var position in positions.OrderBy(position => position.Callsign, StringComparer.Ordinal))
        {
            var parts = position.Callsign.Split('_', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length >= 2 && parts[^1].ToUpperInvariant() is "CTR" or "FSS")
            {
                var ids = FindBoundaryIds(parts[..^1]);
                foreach (var id in ids) Add(sectors, id, position);
                if (ids.Count == 0) unplaced.Add(position);
            }
            else
            {
                var approach = parts.Length >= 2 ? FindApproach(parts[..^1], parts[^1]) : null;
                if (approach is not null) Add(approaches, approach, position);
                if (parts.Length >= 2 && _airports.TryGetValue(parts[0], out var airport)) Add(airports, airport.Id, position);
                else if (approach is null) unplaced.Add(position);
            }
        }

        var located = sectors.Select(pair => new AtcSector(pair.Key, pair.Value, _boundaries[pair.Key], null))
            .Concat(approaches.Select(pair => new AtcSector(_approaches[pair.Key].Id, pair.Value, _approaches[pair.Key].Polygons, null, IsApproach: true)))
            .Concat(airports.Select(pair => new AtcSector(pair.Key, pair.Value.OrderBy(StationOrder).ToArray(), [], _airports[pair.Key].Location)))
            .OrderBy(sector => sector.Id, StringComparer.Ordinal)
            .ToArray();
        return new AtcOverview(located, unplaced);

        static void Add(Dictionary<string, List<AtcPosition>> target, string id, AtcPosition position)
        {
            if (!target.TryGetValue(id, out var list)) target[id] = list = [];
            list.Add(position);
        }
    }

    /// <summary>The order in which a departing pilot needs them.</summary>
    private static int StationOrder(AtcPosition position) => position.Station switch
    {
        "ATIS" => 0,
        "DEL" => 1,
        "GND" => 2,
        "TWR" => 3,
        "DEP" => 5,
        "APP" => 6,
        _ => 4
    };

    /// <summary>The longest known prefix wins: EFIN_C_CTR is sector C, and an unknown EFIN_X_CTR is the whole region.</summary>
    private IReadOnlyList<string> FindBoundaryIds(string[] parts)
    {
        for (var length = parts.Length; length > 0; length--)
        {
            var prefix = string.Join('_', parts[..length]);
            if ((_boundaryIdsByPrefix.TryGetValue(prefix, out var id) || _boundaryIdsByIcao.TryGetValue(prefix, out id)) &&
                _boundaries.ContainsKey(id))
                return [id];
            if (_upperRegions.TryGetValue(prefix, out var members))
                return members.Select(member => _boundaryIdsByIcao.GetValueOrDefault(member, member))
                    .Where(_boundaries.ContainsKey).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        return [];
    }

    /// <summary>EFHK_E_APP is the area of EFHK_E when it has one, or else that of EFHK. Departure without its own area uses the approach area.</summary>
    private string? FindApproach(string[] parts, string station)
    {
        string[] suffixes = station.Equals("DEP", StringComparison.OrdinalIgnoreCase) ? ["DEP", "APP"] : [station];
        foreach (var suffix in suffixes)
        {
            for (var length = parts.Length; length > 0; length--)
            {
                var callsign = $"{string.Join('_', parts[..length])}_{suffix}";
                if (_approachKeysByCallsign.TryGetValue(callsign, out var key)) return key;
            }
        }
        return null;
    }

    private void ReadVatSpyData(string text)
    {
        var section = string.Empty;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == ';') continue;
            if (line[0] == '[')
            {
                section = line.Trim('[', ']').ToUpperInvariant();
                continue;
            }

            var fields = line.Split('|', StringSplitOptions.TrimEntries);
            switch (section)
            {
                // ICAO|Name|Latitude|Longitude|IATA/LID|FIR|IsPseudo
                case "AIRPORTS" when fields.Length >= 5 &&
                    TryReadCoordinate(fields[2], 90, out var latitude) && TryReadCoordinate(fields[3], 180, out var longitude):
                    // Both EFHK and HEL lead to the same airport.
                    var airport = new Airport(fields[0], fields[1], new AirspaceCoordinate(latitude, longitude));
                    _airports.TryAdd(fields[0], airport);
                    if (fields[4].Length > 0) _airports.TryAdd(fields[4], airport);
                    break;
                // ICAO|Name|Callsign prefix|Boundary
                case "FIRS" when fields.Length >= 4 && fields[3].Length > 0:
                    _boundaryIdsByIcao.TryAdd(fields[0], fields[3]);
                    if (fields[2].Length > 0) _boundaryIdsByPrefix.TryAdd(fields[2], fields[3]);
                    break;
                // Code|Name|FIR,FIR
                case "UIRS" when fields.Length >= 3:
                    _upperRegions.TryAdd(fields[0], fields[2].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    break;
            }
        }
    }

    private void ReadBoundaries(JsonElement root)
    {
        foreach (var (id, _, polygons) in ReadFeatures(root))
        {
            if (!_boundaries.TryGetValue(id, out var list)) _boundaries[id] = list = [];
            list.AddRange(polygons);
        }
    }

    private static IEnumerable<(string Id, JsonElement Properties, IReadOnlyList<AirspacePolygon> Polygons)> ReadFeatures(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("features", out var features) || features.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The sector boundaries are not a GeoJSON feature collection.");
        foreach (var feature in features.EnumerateArray())
        {
            if (!feature.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object ||
                !properties.TryGetProperty("id", out var idNode) || idNode.GetString() is not { Length: > 0 } id ||
                !feature.TryGetProperty("geometry", out var geometry) || geometry.ValueKind != JsonValueKind.Object ||
                !geometry.TryGetProperty("coordinates", out var coordinates))
                continue;
            var polygons = geometry.GetProperty("type").GetString() switch
            {
                "Polygon" => [coordinates],
                "MultiPolygon" => coordinates.EnumerateArray().ToArray(),
                _ => Array.Empty<JsonElement>()
            };
            var list = new List<AirspacePolygon>();
            foreach (var polygon in polygons)
            {
                if (polygon.GetArrayLength() == 0) continue;
                var exterior = polygon[0].EnumerateArray()
                    .Where(point => point.GetArrayLength() >= 2)
                    .Select(point => new AirspaceCoordinate(point[1].GetDouble(), point[0].GetDouble()))
                    .ToArray();
                if (exterior.Length >= 3) list.Add(new AirspacePolygon(exterior));
            }
            yield return (id, properties, list);
        }
    }

    private static bool TryReadCoordinate(string text, double limit, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && System.Math.Abs(value) <= limit;
}
