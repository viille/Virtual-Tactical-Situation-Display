namespace TacticalDisplay.Core.Models;

public enum ManualAffiliation
{
    /// <summary>VTSD chooses the symbol itself. The numbers are in saved files, so new marks go last.</summary>
    Neutral,
    Friendly,
    Enemy,
    Package,
    Support,
    Unknown
}

public sealed class ManualTargetMetadata
{
    public string Id { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public ManualAffiliation Affiliation { get; set; } = ManualAffiliation.Neutral;
    public double LabelOffsetX { get; set; }
    public double LabelOffsetY { get; set; }
    public bool LabelHidden { get; set; }
}
