using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Services;

/// <summary>What the user has marked a target as, over what VTSD knows from the callsign lists.</summary>
public static class TargetMarks
{
    /// <summary>The mark after a click on a target that is shown as <paramref name="shown"/>.</summary>
    public static ManualAffiliation Next(TargetCategory shown) => shown switch
    {
        TargetCategory.Friend => ManualAffiliation.Enemy,
        TargetCategory.Enemy => ManualAffiliation.Package,
        TargetCategory.Package => ManualAffiliation.Support,
        TargetCategory.Support => ManualAffiliation.Unknown,
        _ => ManualAffiliation.Friendly
    };

    /// <summary>MSFS numbers its aircraft again on every flight, so what was saved for a number would be shown on another aircraft.</summary>
    public static void ForgetMsfsTargets(IDictionary<string, ManualTargetMetadata> targets)
    {
        foreach (var id in targets.Keys.Where(static id => id.Length > 0 && id.All(char.IsAsciiDigit)).ToArray()) targets.Remove(id);
    }

    public static TargetCategory Apply(TargetCategory automatic, ManualAffiliation mark) => mark switch
    {
        ManualAffiliation.Friendly => TargetCategory.Friend,
        ManualAffiliation.Enemy => TargetCategory.Enemy,
        ManualAffiliation.Package => TargetCategory.Package,
        ManualAffiliation.Support => TargetCategory.Support,
        ManualAffiliation.Unknown when automatic != TargetCategory.Stale => TargetCategory.Unknown,
        _ => automatic
    };

    /// <summary>Callsigns as the user typed them, separated by commas, spaces, or lines.</summary>
    public static IReadOnlyList<string> ParseCallsigns(string? text) =>
        (text ?? string.Empty)
            .Split(new[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(static callsign => callsign.ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
}
