using System.Globalization;
using System.Text.RegularExpressions;

namespace TacticalDisplay.Core.Services;

/// <summary>Reads an amount of fuel that a pilot typed, such as "1500", "1,500", "1.500", "1 500", or "0,5".</summary>
public static partial class FuelAmount
{
    /// <summary>A separator before exactly three digits separates thousands, because nobody types fuel to a thousandth.</summary>
    public static bool TryParse(string? text, out double amount)
    {
        amount = 0;
        var typed = (text ?? string.Empty).Trim();
        var thousands = Thousands().Match(typed);
        var plain = thousands.Success
            ? string.Concat(thousands.Groups["whole"].Value.Where(char.IsAsciiDigit)) + thousands.Groups["part"].Value
            : Plain().IsMatch(typed) ? typed : null;
        return plain is not null && double.TryParse(plain.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount);
    }

    [GeneratedRegex(@"^(?<whole>[1-9][0-9]{0,2}(?<separator>[ \u00a0\u202f.,'])[0-9]{3}(\k<separator>[0-9]{3})*)(?<part>[.,][0-9]{1,2})?$")]
    private static partial Regex Thousands();

    [GeneratedRegex("^[0-9]+([.,][0-9]+)?$")]
    private static partial Regex Plain();
}
