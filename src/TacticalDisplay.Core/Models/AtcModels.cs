namespace TacticalDisplay.Core.Models;

public sealed record AtcPosition(string Callsign, string Frequency)
{
    public string Label => $"{Callsign} {Frequency}";
}

/// <summary>An area with at least one open position. Approach positions have a location but no boundary.</summary>
public sealed record AtcSector(
    string Id,
    IReadOnlyList<AtcPosition> Positions,
    IReadOnlyList<AirspacePolygon> Polygons,
    AirspaceCoordinate? LabelPosition);
