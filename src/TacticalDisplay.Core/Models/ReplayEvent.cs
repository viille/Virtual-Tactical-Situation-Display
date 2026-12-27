namespace TacticalDisplay.Core.Models;

/// <summary>Something that VTSD noted during a recorded flight, such as a warning.</summary>
/// <param name="Second">Since the start of the recording.</param>
/// <param name="IsImportant">Contact and breakaway in a refueling, takeoff, and landing.</param>
public sealed record ReplayEvent(double Second, string Text, bool IsImportant);
