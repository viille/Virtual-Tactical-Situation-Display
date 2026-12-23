using System.Text.RegularExpressions;

namespace TacticalDisplay.Core.Services;

/// <summary>Compares the aircraft type in a VATSIM flight plan with the model name in the simulator.</summary>
public static partial class AircraftTypeMatcher
{
    /// <summary>The bare type designator, such as F18 or A20N, or null when the text does not hold one.</summary>
    public static string? Normalize(string? type)
    {
        if (string.IsNullOrWhiteSpace(type)) return null;
        // MSFS often gives a translation key, such as "TT:ATCCOM.AC_MODEL_A20N.0.text".
        var match = ModelKey().Match(type.ToUpperInvariant());
        var text = match.Success ? match.Groups[1].Value : type.ToUpperInvariant();
        text = string.Concat(text.Where(char.IsAsciiLetterOrDigit));
        if (text.StartsWith("FA18", StringComparison.Ordinal)) text = "F" + text[2..];
        return text.Length is >= 2 and <= 8 ? text : null;
    }

    /// <summary>True for the same type and for its variants, such as F18 and F18S. Both must be normalized.</summary>
    public static bool IsSame(string? first, string? second) =>
        first is not null && second is not null &&
        (first == second || (System.Math.Min(first.Length, second.Length) >= 3 &&
            (first.StartsWith(second, StringComparison.Ordinal) || second.StartsWith(first, StringComparison.Ordinal))));

    [GeneratedRegex(@"AC_MODEL[_ ]([A-Z0-9\-]+)")]
    private static partial Regex ModelKey();
}
