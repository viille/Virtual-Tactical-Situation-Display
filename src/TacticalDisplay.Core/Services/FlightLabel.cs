namespace TacticalDisplay.Core.Services;

/// <summary>Names an aircraft whose flight is known when its own callsign is not.</summary>
public static class FlightLabel
{
    /// <summary>For example "HAWK 1-4", "HAWK 1/3" or, when only one is left, "HAWK3?". Null when the callsigns have no common name.</summary>
    public static string? Create(IEnumerable<string> callsigns)
    {
        var parts = callsigns.Distinct(StringComparer.OrdinalIgnoreCase).Select(Split).ToArray();
        if (parts.Length == 0) return null;
        if (parts.Length == 1) return $"{parts[0].Name}{parts[0].Digits}?";
        if (parts.Any(part => part.Digits.Length == 0 || !string.Equals(part.Name, parts[0].Name, StringComparison.OrdinalIgnoreCase))) return null;
        var numbers = parts.OrderBy(part => part.Digits.Length).ThenBy(part => part.Digits, StringComparer.Ordinal).ToArray();
        var first = int.Parse(numbers[0].Digits, System.Globalization.CultureInfo.InvariantCulture);
        var isRange = numbers.Length > 2 && numbers.Select((part, index) =>
            int.Parse(part.Digits, System.Globalization.CultureInfo.InvariantCulture) == first + index).All(matches => matches);
        if (isRange) return $"{parts[0].Name} {numbers[0].Digits}-{numbers[^1].Digits}";
        return numbers.Length <= 4 ? $"{parts[0].Name} {string.Join('/', numbers.Select(part => part.Digits))}" : null;
    }

    private static (string Name, string Digits) Split(string callsign)
    {
        var text = callsign.Trim().ToUpperInvariant();
        var start = text.Length;
        while (start > 0 && text.Length - start < 6 && char.IsAsciiDigit(text[start - 1])) start--;
        return start == 0 ? (text, "") : (text[..start], text[start..]);
    }
}
