using TacticalDisplay.App.Data;

namespace TacticalDisplay.App.Services;

/// <summary>Tells in plain words what the pilot has to do before live traffic can appear.</summary>
public static class ConnectionGuidance
{
    public const string DemoBanner = "DEMO - NOT REAL TRAFFIC";

    /// <returns>The next step, or null when nothing needs doing.</returns>
    public static string? Describe(string? dataSourceMode, bool connected, bool hasOwnship, bool simulatorRunning = false)
    {
        if (!DataSourceModes.UsesSimulatorConnection(dataSourceMode)) return null;
        if (connected)
            return hasOwnship ? null : "Connected to the simulator. Load a flight to see the display.";
        if (DataSourceModes.IsXPlane12(dataSourceMode))
            return "Start X-Plane 12. VTSD connects by itself. If it does not, check that X-Plane's web server is allowed under its network settings.";
        if (DataSourceModes.IsXPlaneLegacy(dataSourceMode))
            return "Start X-Plane with the XPUIPC plugin. VTSD connects by itself.";
        return simulatorRunning
            ? "MSFS is running. VTSD connects by itself, which can take a few minutes while MSFS loads."
            : "Start MSFS and load a flight. VTSD connects by itself.";
    }

    public static string DescribeStatus(string? dataSourceMode, bool connected) =>
        dataSourceMode == DataSourceModes.Replay ? "Replay" :
        !DataSourceModes.UsesSimulatorConnection(dataSourceMode) ? "Demo traffic" :
        connected ? "Simulator connected" : "Waiting for simulator";
}
