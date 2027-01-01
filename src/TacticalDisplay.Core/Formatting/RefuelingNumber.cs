namespace TacticalDisplay.Core.Formatting;

/// <summary>
/// The short number of a refueling in every log. It comes from the operation id that the server gives to all aircraft,
/// so each side works out the same one, also with an older server.
/// </summary>
public static class RefuelingNumber
{
    private const int Length = 6;

    public static string From(string? operationId)
    {
        if (string.IsNullOrEmpty(operationId)) return "none";
        var number = operationId[(operationId.IndexOf('_', StringComparison.Ordinal) + 1)..];
        return number[..System.Math.Min(Length, number.Length)].ToUpperInvariant();
    }
}
