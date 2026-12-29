namespace TacticalDisplay.App.Cloud;

/// <summary>Tells the account that VTSD Cloud no longer accepts a session. Shared, because every service has its own client.</summary>
public sealed class CloudSessionMonitor
{
    /// <summary>Gets the refused token, because the user may have signed in again meanwhile.</summary>
    public Func<string, Task>? Rejected { get; set; }
}
