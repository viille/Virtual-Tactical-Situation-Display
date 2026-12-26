using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Services;

public sealed record MapColor(string Name, byte Red, byte Green, byte Blue)
{
    /// <summary>For CSS, such as "247,200,115".</summary>
    public string Rgb => FormattableString.Invariant($"{Red},{Green},{Blue}");
}

/// <summary>The colors that a pilot can choose for the map. Red is not among them: it means the ADIZ and danger for everyone.</summary>
public static class MapColors
{
    public const string DefaultReservation = "Yellow";
    public const string DefaultAtc = "Blue";

    public static IReadOnlyList<MapColor> All { get; } =
    [
        new("Yellow", 247, 200, 115),
        new("Green", 110, 225, 130),
        new("Cyan", 80, 225, 230),
        new("Blue", 120, 190, 255),
        new("Violet", 195, 155, 255),
        new("White", 230, 238, 240)
    ];

    public static MapColor Active(TacticalDisplaySettings settings) => Find(settings.ActiveAirspaceColor, DefaultReservation);
    public static MapColor Upcoming(TacticalDisplaySettings settings) => Find(settings.UpcomingAirspaceColor, DefaultReservation);
    public static MapColor Atc(TacticalDisplaySettings settings) => Find(settings.AtcColor, DefaultAtc);

    private static MapColor Find(string? name, string fallback) =>
        All.FirstOrDefault(color => string.Equals(color.Name, name, StringComparison.OrdinalIgnoreCase)) ?? All.First(color => color.Name == fallback);
}
