namespace TacticalDisplay.App.Data;

/// <summary>One part of the way from VTSD to the fuel tanks and the server.</summary>
/// <param name="IsOk">Null when it was not checked, because an earlier part has a fault.</param>
public sealed record FuelLinkStep(string Name, bool? IsOk, string Text)
{
    public string Line => $"{(IsOk switch { true => "OK", false => "FAULT", null => "-" })} · {Name}: {Text}";

    /// <summary>The answer for a data source that has no way to the tanks.</summary>
    public static IReadOnlyList<FuelLinkStep> NotSupported { get; } = [new("Simulator", false, "Choose MSFS 2024 or X-Plane 12 in the settings. The others cannot move fuel.")];

    public static FuelLinkStep NotChecked(string name) => new(name, null, "not checked");
}

/// <summary>A simulator whose link to the fuel tanks can be checked. The check only reads, so the fuel stays as it is.</summary>
public interface IFuelLinkSource
{
    Task<IReadOnlyList<FuelLinkStep>> CheckFuelLinkAsync(CancellationToken cancellationToken);
}
