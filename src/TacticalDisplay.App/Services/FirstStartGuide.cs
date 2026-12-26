using TacticalDisplay.App.Cloud;
using TacticalDisplay.App.Data;

namespace TacticalDisplay.App.Services;

public enum GuideCheckState { Ok, Waiting, NotUsed, Problem }

/// <summary>One line of the connection test.</summary>
public sealed record GuideCheck(string Title, string Text, GuideCheckState State);

public sealed record GuideSimulator(string Mode, string Name, string Text);

/// <summary>The texts and rules of the first-start guide. The window is <see cref="FirstStartWindow"/>.</summary>
public static class FirstStartGuide
{
    public static IReadOnlyList<GuideSimulator> Simulators { get; } =
    [
        new(DataSourceModes.Msfs, "Microsoft Flight Simulator", "2020 or 2024. Nothing extra is needed."),
        new(DataSourceModes.XPlane12, "X-Plane 12", "Nothing extra is needed. VTSD uses the web server inside X-Plane."),
        new(DataSourceModes.XPlaneLegacy, "Older X-Plane", "Needs the XPUIPC plugin."),
        new(DataSourceModes.Demo, "No simulator now", "VTSD shows made-up traffic. You can choose a simulator later.")
    ];

    /// <returns>The simulator that is running, or null. X-Plane 12 and older versions have the same process name.</returns>
    public static string? FindRunningSimulator(Func<string, bool> isRunning) =>
        isRunning("FlightSimulator2024") || isRunning("FlightSimulator") ? DataSourceModes.Msfs :
        isRunning("X-Plane") ? DataSourceModes.XPlane12 : null;

    /// <param name="linkAnswers">Null while the TacticalLink server is being asked.</param>
    public static IReadOnlyList<GuideCheck> Check(string? mode, bool connected, bool hasOwnship, string guidance, string traffic, AuthStatus account, bool? linkAnswers)
    {
        var checks = new List<GuideCheck>();
        if (!DataSourceModes.UsesSimulatorConnection(mode))
        {
            checks.Add(new("Simulator", "Demo, with made-up traffic.", GuideCheckState.NotUsed));
        }
        else
        {
            checks.Add(connected
                ? new("Simulator", "Connected.", GuideCheckState.Ok)
                : new("Simulator", guidance, GuideCheckState.Waiting));
            checks.Add(connected && hasOwnship
                ? new("Your flight", $"VTSD sees your aircraft. Traffic around you: {traffic}.", GuideCheckState.Ok)
                : new("Your flight", connected ? "Load a flight in the simulator." : "Waits for the simulator.", GuideCheckState.Waiting));
        }

        checks.Add(account switch
        {
            AuthStatus.SignedIn => new("VTSD Cloud", "Signed in.", GuideCheckState.Ok),
            AuthStatus.OfflineUnknown => new("VTSD Cloud", "Your sign-in could not be checked. Check the internet connection.", GuideCheckState.Problem),
            AuthStatus.SigningIn => new("VTSD Cloud", "Waiting for the sign-in in your browser.", GuideCheckState.Waiting),
            _ => new("VTSD Cloud", "Not signed in. Only shared content and TacticalLink need it.", GuideCheckState.NotUsed)
        });
        checks.Add(account != AuthStatus.SignedIn
            ? new("TacticalLink", "Needs the sign-in.", GuideCheckState.NotUsed)
            : linkAnswers switch
            {
                null => new("TacticalLink", "Asking the server...", GuideCheckState.Waiting),
                true => new("TacticalLink", "The server answers. Your position is not shared until you press TAC and connect.", GuideCheckState.Ok),
                false => new("TacticalLink", "The server does not answer. The rest of VTSD works without it.", GuideCheckState.Problem)
            });
        return checks;
    }

    public static string Summarize(string? mode, bool connected, bool hasOwnship) =>
        !DataSourceModes.UsesSimulatorConnection(mode) ? "You are ready to look around. When you want to fly, choose your simulator in the settings." :
        connected && hasOwnship ? "You are ready to fly." :
        "You can finish now. VTSD connects by itself when the simulator is ready.";
}
