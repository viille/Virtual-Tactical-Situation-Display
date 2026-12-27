using System.IO;

namespace TacticalDisplay.App.Services;

public static class AppDataPaths
{
    private const string ApplicationDirectoryName = "VirtualTacticalSituationDisplay";

    public static string ApplicationDataDirectory => Path.Combine(GetRoamingAppDataDirectory(), ApplicationDirectoryName);
    public static string WebViewUserDataDirectory => Path.Combine(ApplicationDataDirectory, "WebView2");
    /// <summary>
    /// The map needs a browser of its own: WebView2 refuses (0x8007139F) to open the windowed kneepad pages in the browser
    /// that draws the composited map. The kneepad keeps the older folder, which has the sign-ins of its web pages.
    /// </summary>
    public static string MapWebViewUserDataDirectory => Path.Combine(ApplicationDataDirectory, "WebView2-map");
    public static string FlightLogFilePath => Path.Combine(ApplicationDataDirectory, "flights.json");
    public static string RecordingsDirectory => Path.Combine(ApplicationDataDirectory, "recordings");
    public static string CacheDirectory => Path.Combine(ApplicationDataDirectory, "cache");
    public static string AirspaceCacheDirectory => Path.Combine(CacheDirectory, "airspace");
    public static string DataSourceDebugLogFilePath => Path.Combine(ApplicationDataDirectory, "logs", "debug.log");

    public static void MigrateLegacyConfigIfNeeded()
    {
        var targetDirectory = ApplicationDataDirectory;
        if (Directory.Exists(targetDirectory))
        {
            return;
        }

        var legacyDirectory = ResolveLegacyConfigDirectory();
        if (legacyDirectory is null || !Directory.Exists(legacyDirectory))
        {
            return;
        }

        try
        {
            CopyDirectory(legacyDirectory, targetDirectory);
        }
        catch
        {
            // Legacy config migration is best-effort; startup will create clean files if migration fails.
        }
    }

    private static string GetRoamingAppDataDirectory()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return string.IsNullOrWhiteSpace(appData) ? Path.GetTempPath() : appData;
    }

    private static string? ResolveLegacyConfigDirectory()
    {
        var baseDir = AppContext.BaseDirectory;
        var repoConfig = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "config"));
        if (Directory.Exists(repoConfig))
        {
            return repoConfig;
        }

        var executableConfig = Path.Combine(baseDir, "config");
        return Directory.Exists(executableConfig) ? executableConfig : null;
    }

    private static void CopyDirectory(string sourceDirectory, string targetDirectory)
    {
        Directory.CreateDirectory(targetDirectory);

        foreach (var sourceFile in Directory.EnumerateFiles(sourceDirectory))
        {
            var targetFile = Path.Combine(targetDirectory, Path.GetFileName(sourceFile));
            File.Copy(sourceFile, targetFile, overwrite: false);
        }

        foreach (var sourceSubdirectory in Directory.EnumerateDirectories(sourceDirectory))
        {
            var targetSubdirectory = Path.Combine(targetDirectory, Path.GetFileName(sourceSubdirectory));
            CopyDirectory(sourceSubdirectory, targetSubdirectory);
        }
    }
}
