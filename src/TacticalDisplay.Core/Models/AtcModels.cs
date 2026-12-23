namespace TacticalDisplay.Core.Models;

public sealed record AtcPosition(string Callsign, string Frequency)
{
    /// <summary>The last part of the callsign, such as TWR.</summary>
    public string Station => Callsign[(Callsign.LastIndexOf('_') + 1)..];
    public string Label => $"{Callsign} {Frequency}";
}

/// <summary>An area or airport with at least one open position. Airports have a location but no boundary.</summary>
public sealed record AtcSector(
    string Id,
    IReadOnlyList<AtcPosition> Positions,
    IReadOnlyList<AirspacePolygon> Polygons,
    AirspaceCoordinate? LabelPosition)
{
    /// <summary>The text on the scope, one item per line.</summary>
    public IReadOnlyList<string> Lines { get; init; } = Positions.Select(position => position.Label).ToArray();
}

/// <param name="Unplaced">Open positions whose location is not known.</param>
public sealed record AtcOverview(IReadOnlyList<AtcSector> Sectors, IReadOnlyList<AtcPosition> Unplaced);
