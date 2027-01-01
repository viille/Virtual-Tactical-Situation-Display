using Microsoft.Win32;

namespace TacticalDisplay.App.Services;

public static class LocalDumpConfigurator
{
    private const string LogSource = "LocalDumps";
    private const string LocalDumpsPath = @"Software\Microsoft\Windows\Windows Error Reporting\LocalDumps";
    private const string AppKeyPath = LocalDumpsPath + @"\TacticalDisplay.App.exe";

    /// <summary>
    /// Windows reads the dump settings only from HKLM, which needs administrator rights, so VTSD logs them and does not set them.
    /// Full dumps: set DumpType to 2 (REG_DWORD) in the key of the app under HKLM.
    /// </summary>
    public static void LogDumpSettings()
    {
        try
        {
            // Versions up to 0.17.0-rc.9 wrote settings here, where they have no effect.
            Registry.CurrentUser.DeleteSubKeyTree(AppKeyPath, throwOnMissingSubKey: false);

            using var app = Registry.LocalMachine.OpenSubKey(AppKeyPath);
            using var all = Registry.LocalMachine.OpenSubKey(LocalDumpsPath);
            var dumpType = app?.GetValue("DumpType") ?? all?.GetValue("DumpType");
            DataSourceDebugLog.Important(
                LogSource,
                $"Windows crash dumps | enabled={all is not null} type={dumpType ?? "default (small)"}");
        }
        catch (Exception ex)
        {
            DataSourceDebugLog.Important(LogSource, $"Dump settings could not be read | {ex.GetType().Name}: {ex.Message}");
        }
    }
}
