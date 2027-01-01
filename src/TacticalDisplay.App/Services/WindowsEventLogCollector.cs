using System.Diagnostics.Eventing.Reader;

namespace TacticalDisplay.App.Services;

public static class WindowsEventLogCollector
{
    private const string AppFileName = "TacticalDisplay.App.exe";

    /// <summary>The crashes of VTSD that Windows has written down, also those after which VTSD itself could write nothing.</summary>
    public static IReadOnlyList<Crash> ReadCrashes(TimeSpan period)
    {
        var crashes = new List<Crash>();
        try
        {
            var query = new EventLogQuery("Application", PathType.LogName,
                $"*[System[Provider[@Name='Application Error'] and (EventID=1000) and TimeCreated[timediff(@SystemTime) <= {(long)period.TotalMilliseconds}]]]");
            using var reader = new EventLogReader(query);
            while (true)
            {
                using var record = reader.ReadEvent();
                if (record is null) break;
                // The values are in a fixed order, while the text is in the language of Windows: app, version, time stamp, module, version, time stamp, error, offset.
                var values = record.Properties;
                if (values.Count < 8 || record.TimeCreated is not { } time || !string.Equals(values[0].Value as string, AppFileName, StringComparison.OrdinalIgnoreCase)) continue;
                crashes.Add(new(time, CrashHistory.DescribeWindowsCrash(values[3].Value as string, values[6].Value, values[7].Value), CrashOrigin.Windows));
            }
        }
        catch (Exception ex)
        {
            DataSourceDebugLog.Important("WindowsEventLog", $"Failed to read Windows Event Log | {ex.GetType().Name}: {ex.Message}");
        }
        return crashes;
    }
}
