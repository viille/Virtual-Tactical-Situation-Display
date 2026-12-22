using System.IO;

namespace TacticalDisplay.App.Services;

/// <summary>Tells the updater that the new version opened its main window, so that the previous version can be removed.</summary>
internal static class UpdateStartupSignal
{
    /// <summary>The updater passes this argument; keep it unchanged so that older updaters work with newer apps.</summary>
    internal const string ArgumentName = "--update-started-file";

    public static void Report(IReadOnlyList<string> arguments)
    {
        for (var index = 0; index < arguments.Count - 1; index++)
        {
            if (!string.Equals(arguments[index], ArgumentName, StringComparison.Ordinal)) continue;
            try
            {
                using var _ = new FileStream(arguments[index + 1], FileMode.CreateNew, FileAccess.Write);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Expected when the watchdog restarts the app: the first start already created the file or the updater removed its folder.
                DataSourceDebugLog.Info("Update", $"Startup confirmation was not written | {ex.Message}");
            }
            return;
        }
    }
}
