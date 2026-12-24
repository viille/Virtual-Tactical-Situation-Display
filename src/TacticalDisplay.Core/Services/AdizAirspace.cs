using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Services;

/// <summary>Areas that pilots must not enter without a clearance. They stay visible whatever the display settings are.</summary>
public static class AdizAirspace
{
    public static bool IsAdiz(AirspaceArea airspace) =>
        airspace.Name.Contains("ADIZ", StringComparison.OrdinalIgnoreCase) ||
        airspace.Name.Equals("EFR100", StringComparison.OrdinalIgnoreCase) ||
        airspace.Name.Equals("EFD400", StringComparison.OrdinalIgnoreCase) ||
        airspace.Type.Contains("ADIZ", StringComparison.OrdinalIgnoreCase);
}
