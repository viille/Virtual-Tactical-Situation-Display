using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Services;

/// <summary>Areas that pilots must not enter without a clearance. They stay visible whatever the display settings are.</summary>
public static class AdizAirspace
{
    public const string ForbiddenType = "FORBIDDEN";

    // Where the Russian border leaves the outline of the ADIZ: the border with Norway, and the Gulf of Finland.
    private static readonly AirspaceCoordinate BorderNorthEnd = new(69.051915, 28.929299);
    private static readonly AirspaceCoordinate BorderSouthEnd = new(60.200278, 27.293056);

    // Closes the area behind the border. These corners are approximate: around Suursaari, to the mouth of the Narva,
    // and then inland. They are not drawn as a border.
    private static readonly AirspaceCoordinate[] BehindTheBorder =
    [
        new(60.15, 26.75),
        new(59.95, 26.75),
        new(59.47, 28.05),
        new(59.40, 28.20),
        new(59.40, 36),
        new(69.05, 36)
    ];

    public static bool IsAdiz(AirspaceArea airspace) =>
        airspace.Name.Contains("ADIZ", StringComparison.OrdinalIgnoreCase) ||
        airspace.Name.Equals("EFR100", StringComparison.OrdinalIgnoreCase) ||
        airspace.Name.Equals("EFD400", StringComparison.OrdinalIgnoreCase) ||
        airspace.Type.Contains("ADIZ", StringComparison.OrdinalIgnoreCase);

    /// <summary>The Russian side of the border. No clearance allows flying there.</summary>
    public static bool IsForbidden(AirspaceArea airspace) => airspace.Type == ForbiddenType;

    public static bool IsAlwaysShown(AirspaceArea airspace) => IsAdiz(airspace) || IsForbidden(airspace);

    /// <summary>Makes the area behind the Russian border from an ADIZ outline that follows the border from north to south.</summary>
    public static AirspaceArea? CreateForbiddenArea(IReadOnlyList<AirspaceCoordinate> adizOutline)
    {
        var north = NearestIndex(adizOutline, BorderNorthEnd);
        var south = NearestIndex(adizOutline, BorderSouthEnd);
        if (north < 0 || south <= north) return null;
        AirspaceCoordinate[] outline = [.. adizOutline.Skip(north).Take(south - north + 1), .. BehindTheBorder, adizOutline[north]];
        return new AirspaceArea("RUSSIA", ForbiddenType, null, null, false, null, null, [new AirspacePolygon(outline)]);
    }

    private static int NearestIndex(IReadOnlyList<AirspaceCoordinate> outline, AirspaceCoordinate place)
    {
        const double toleranceDeg = 0.001;
        var (nearest, nearestDistance) = (-1, toleranceDeg);
        for (var i = 0; i < outline.Count; i++)
        {
            var distance = double.Hypot(outline[i].LatitudeDeg - place.LatitudeDeg, outline[i].LongitudeDeg - place.LongitudeDeg);
            if (distance < nearestDistance) (nearest, nearestDistance) = (i, distance);
        }

        return nearest;
    }
}
