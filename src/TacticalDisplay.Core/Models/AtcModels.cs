namespace TacticalDisplay.Core.Models;

public sealed record AtcPosition(string Callsign, string Frequency)
{
    /// <summary>The short number that everyone on TacticalLink has for this station.</summary>
    public int? PushNumber { get; init; }
    /// <summary>The last part of the callsign, such as TWR.</summary>
    public string Station => Callsign[(Callsign.LastIndexOf('_') + 1)..];
    public string Label => $"{Callsign} {Frequency}";
}

/// <summary>An area or airport with at least one open position. Airports have a location but no boundary.</summary>
/// <param name="IsApproach">An approach area. Its positions are also part of their airport when that is known.</param>
public sealed record AtcSector(
    string Id,
    IReadOnlyList<AtcPosition> Positions,
    IReadOnlyList<AirspacePolygon> Polygons,
    AirspaceCoordinate? Location,
    bool IsApproach = false)
{
    /// <summary>The open services for the map: D delivery, G ground, T tower, A approach. The list has the other stations.</summary>
    public string Services { get; } = string.Join(' ', new[] { ("D", "DEL"), ("G", "GND"), ("T", "TWR"), ("A", "APP"), ("A", "DEP") }
        .Where(service => Positions.Any(position => position.Station == service.Item2))
        .Select(service => service.Item1)
        .Distinct());
}

/// <param name="Qnh">As reported: Q1013 in hPa, or A2992 in hundredths of an inch of mercury.</param>
public sealed record QnhReport(Airport Airport, string Qnh, DateTimeOffset Time);

/// <summary>One heading of the frequency list with its positions. The QNH list uses the same rows.</summary>
public sealed record AtcListGroup(string Title, IReadOnlyList<AtcPosition> Positions);

/// <param name="Unplaced">Open positions whose location is not known.</param>
public sealed record AtcOverview(IReadOnlyList<AtcSector> Sectors, IReadOnlyList<AtcPosition> Unplaced);

public sealed record Airport(string Id, string Name, AirspaceCoordinate Location);
