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

    // A color of the pilot's own: every hue except the reds, and bright enough for the dark map.
    public const double MinHue = 30;
    public const double MaxHue = 320;
    public const double MinBrightness = 0.5;

    /// <summary>A color of the pilot's own, named "#RRGGBB". Strength and brightness are from 0 to 1.</summary>
    public static MapColor CreateCustom(double hue, double strength, double brightness)
    {
        hue = System.Math.Clamp(hue, MinHue, MaxHue);
        strength = System.Math.Clamp(strength, 0, 1);
        brightness = System.Math.Clamp(brightness, MinBrightness, 1);
        byte Channel(double offset)
        {
            var k = (offset + hue / 60) % 6;
            var share = System.Math.Clamp(System.Math.Min(k, 4 - k), 0, 1);
            return (byte)System.Math.Round(255 * brightness * (1 - strength * share));
        }

        return FromRgb(Channel(5), Channel(3), Channel(1));
    }

    public static (double Hue, double Strength, double Brightness) Describe(MapColor color)
    {
        double red = color.Red, green = color.Green, blue = color.Blue;
        var max = System.Math.Max(red, System.Math.Max(green, blue));
        var range = max - System.Math.Min(red, System.Math.Min(green, blue));
        if (range == 0) return (MinHue, 0, max / 255);
        var hue = max == red ? (green - blue) / range : max == green ? 2 + (blue - red) / range : 4 + (red - green) / range;
        return ((hue * 60 + 360) % 360, range / max, max / 255);
    }

    public static bool IsCustom(MapColor color) => color.Name.StartsWith('#');

    private static MapColor FromRgb(byte red, byte green, byte blue) => new($"#{red:X2}{green:X2}{blue:X2}", red, green, blue);

    private static MapColor Find(string? name, string fallback) =>
        All.FirstOrDefault(color => string.Equals(color.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? ReadCustom(name)
        ?? All.First(color => color.Name == fallback);

    /// <summary>Null for text that is not a color, and for a color that an edited file could make look like danger or too dark.</summary>
    private static MapColor? ReadCustom(string? name)
    {
        if (name is not ['#', _, _, _, _, _, _] ||
            !int.TryParse(name.AsSpan(1), System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var rgb)) return null;
        var color = FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        var (hue, strength, brightness) = Describe(color);
        // Whole numbers of red, green and blue move the hue a little. A pale color is close to white at any hue.
        var looksRed = strength > 0.25 && (hue < MinHue - 3 || hue > MaxHue + 3);
        return looksRed || brightness < MinBrightness - 0.01 ? null : color;
    }
}
