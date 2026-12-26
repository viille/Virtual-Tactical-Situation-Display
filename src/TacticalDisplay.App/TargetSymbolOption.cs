using System.Windows.Media;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App;

/// <summary>A target symbol as the scope draws it, for the settings and the target window.</summary>
public sealed record TargetSymbolOption(ManualAffiliation Mark, string Name, string Meaning, Geometry Shape, Brush? Line, Brush? Fill)
{
    public static IReadOnlyList<TargetSymbolOption> All { get; } =
    [
        Create(ManualAffiliation.Friendly, "Friend", "On your side", "M 0,5 A 5,5 0 1 1 10,5 A 5,5 0 1 1 0,5 Z", "#78DCFF"),
        Create(ManualAffiliation.Enemy, "Enemy", "Hostile", "M 0,0 L 10,10 M 0,10 L 10,0", "#FF5F5F"),
        Create(ManualAffiliation.Package, "Package", "Flies the mission with you", "M 6,0 L 12,6 L 6,12 L 0,6 Z", "#50F0AA"),
        Create(ManualAffiliation.Support, "Support", "Helps the mission, such as a tanker", "M 0,0 H 8 V 8 H 0 Z", "#F0C864"),
        Create(ManualAffiliation.Unknown, "Unknown", "Not marked yet. Most traffic starts like this; it does not mean enemy", "M 0,2.5 A 2.5,2.5 0 1 1 5,2.5 A 2.5,2.5 0 1 1 0,2.5 Z", "#FF6464", isFilled: true),
    ];

    private static TargetSymbolOption Create(ManualAffiliation mark, string name, string meaning, string shape, string color, bool isFilled = false)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        var geometry = Geometry.Parse(shape);
        geometry.Freeze();
        return new TargetSymbolOption(mark, name, meaning, geometry, isFilled ? null : brush, isFilled ? brush : null);
    }
}
