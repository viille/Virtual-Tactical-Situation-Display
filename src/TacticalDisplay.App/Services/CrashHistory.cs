using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace TacticalDisplay.App.Services;

public enum CrashOrigin { App, Windows, Watchdog }

/// <param name="Signature">The same for every crash at the same place, and without anything about the user.</param>
public sealed record Crash(DateTimeOffset Time, string Signature, CrashOrigin Origin);

public sealed record CrashGroup(string Signature, int Count, DateTimeOffset First, DateTimeOffset Last)
{
    public string Text => Count == 1 ? $"{Signature}\n{Last:g}" : $"{Signature}\n{Count} times since {First:d}, last {Last:g}";
}

/// <param name="Report">Everything that is sent, word for word.</param>
public sealed record CrashNotice(IReadOnlyList<CrashGroup> Groups, string Description, string Report, string? DumpPath);

/// <summary>Finds the crashes that the user has not been asked about yet.</summary>
public static partial class CrashHistory
{
    internal static readonly TimeSpan CountedTime = TimeSpan.FromDays(30);
    private static readonly TimeSpan FirstLookBack = TimeSpan.FromDays(14);
    /// <summary>One crash is written down by the app, by Windows, and by the watchdog, which waits until Windows has saved its dump.</summary>
    private static readonly TimeSpan SameCrash = TimeSpan.FromMinutes(2);
    private const int LinesBeforeCrash = 120;
    private const int MaxLineLength = 500;

    private static string HandledFilePath => Path.Combine(AppDataPaths.ApplicationDataDirectory, "crash-notice.txt");

    public static CrashNotice? FindNew()
    {
        try
        {
            var now = DateTimeOffset.Now;
            var directory = DataSourceDebugLog.CurrentLogDirectoryPath;
            var lines = ReadLogs(Directory.Exists(directory)
                ? [.. Directory.GetFiles(directory, "debug-*.log").Order(StringComparer.Ordinal), DataSourceDebugLog.CurrentLogFilePath]
                : []);
            var crashes = Merge([.. ParseLog(lines), .. ParseLog(ReadLogs([DataSourceDebugLog.CurrentFallbackCrashLogFilePath])), .. WindowsEventLogCollector.ReadCrashes(CountedTime)]);
            var groups = GroupNew(crashes, ReadHandled(HandledFilePath) ?? now - FirstLookBack, now);
            if (groups.Count == 0) return null;

            foreach (var group in groups) DataSourceDebugLog.Important("CrashNotice", $"Crash not asked about yet | {group.Signature} count={group.Count} last={group.Last:O}");
            // The newest dump may be of an older crash.
            var dump = WindowsErrorReportCollector.FindLatestCrashDump(directory);
            if (dump is not null && File.GetLastWriteTimeUtc(dump) < groups[0].Last.UtcDateTime - SameCrash) dump = null;
            return new CrashNotice(groups, "Crash notice: " + string.Join("; ", groups.Select(group => $"{group.Signature} ({group.Count})")), BuildReport(UpdateCheckService.GetCurrentVersion()?.ToString() ?? "unknown", groups, lines), dump);
        }
        catch (Exception ex)
        {
            DataSourceDebugLog.Important("CrashNotice", $"Crashes could not be read | {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    public static void MarkHandled(CrashNotice notice)
    {
        try { File.WriteAllText(HandledFilePath, notice.Groups[0].Last.ToString("O", CultureInfo.InvariantCulture)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { DataSourceDebugLog.Warn("CrashNotice", $"Answer could not be saved | {ex.Message}"); }
    }

    internal static DateTimeOffset? ReadHandled(string path) =>
        File.Exists(path) && DateTimeOffset.TryParse(File.ReadAllText(path), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time) ? time : null;

    internal static List<Crash> ParseLog(IReadOnlyList<string> lines)
    {
        var crashes = new List<Crash>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (!lines[i].Contains("] [", StringComparison.Ordinal) || CrashLine().Match(lines[i]) is not { Success: true } match || ReadTime(lines[i]) is not { } time) continue;
            if (match.Groups["source"].Value == "Watchdog")
            {
                // Only an error status of Windows is a crash. The Task Manager and a shutdown of Windows give other codes.
                if (ExitCode().Match(lines[i]) is { Success: true } code && int.TryParse(code.Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var exitCode) && exitCode < 0)
                    crashes.Add(new(time, $"VTSD stopped, error 0x{exitCode:x8}", CrashOrigin.Watchdog));
                continue;
            }

            // The message of the exception can hold names and paths, so only its type and its place count.
            var details = lines.Skip(i + 1).Take(200).TakeWhile(line => ReadTime(line) is null).ToArray();
            var type = details.Length == 0 ? "Unknown error" : details[0].Split(':', ' ')[0];
            var place = details.Select(line => line.TrimStart()).FirstOrDefault(line => line.StartsWith("at ", StringComparison.Ordinal))?[3..].Split('(')[0];
            crashes.Add(new(time, place is null ? type : $"{type} in {place}", CrashOrigin.App));
        }
        return crashes;
    }

    internal static string DescribeWindowsCrash(string? module, object? code, object? offset) => $"{module ?? "unknown module"}, error 0x{Hex(code)} at 0x{Hex(offset)}";

    /// <summary>Windows gives these as text or as a number, depending on its version.</summary>
    private static string Hex(object? value)
    {
        var text = (value as string ?? string.Format(CultureInfo.InvariantCulture, "{0:x}", value)).Trim().ToLowerInvariant();
        if (text.StartsWith("0x", StringComparison.Ordinal)) text = text[2..];
        return text.TrimStart('0') is { Length: > 0 } digits ? digits : "0";
    }

    /// <summary>Leaves one entry of each crash, the one that says most.</summary>
    internal static IReadOnlyList<Crash> Merge(IReadOnlyCollection<Crash> crashes) =>
        [.. crashes.Where(crash => !crashes.Any(other => other.Origin < crash.Origin && crash.Time - other.Time >= TimeSpan.FromSeconds(-2) && crash.Time - other.Time < SameCrash))
            .OrderBy(crash => crash.Time)];

    /// <summary>The kinds of crash that have happened again after the last answer, newest first.</summary>
    internal static IReadOnlyList<CrashGroup> GroupNew(IEnumerable<Crash> crashes, DateTimeOffset handled, DateTimeOffset now) =>
        [.. crashes.Where(crash => now - crash.Time < CountedTime)
            .GroupBy(crash => crash.Signature, StringComparer.OrdinalIgnoreCase)
            .Select(group => new CrashGroup(group.Key, group.Count(), group.Min(crash => crash.Time), group.Max(crash => crash.Time)))
            .Where(group => group.Last > handled)
            .OrderByDescending(group => group.Last)];

    internal static string BuildReport(string appVersion, IReadOnlyList<CrashGroup> groups, IReadOnlyList<string> lines)
    {
        var end = lines.Count;
        while (end > 0 && !(ReadTime(lines[end - 1]) <= groups[0].Last.AddSeconds(1))) end--;
        // The lines after that one have no time of their own: they are the rest of the same entry.
        while (end > 0 && end < lines.Count && ReadTime(lines[end]) is null) end++;
        var text = new StringBuilder();
        text.AppendLine($"VTSD now: {appVersion}");
        text.AppendLine($"Start before the crash: {lines.Take(end).LastOrDefault(line => line.Contains("Application startup", StringComparison.Ordinal)) ?? "not in the log"}");
        text.AppendLine();
        foreach (var group in groups) text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{group.Signature} | count={group.Count} first={group.First:O} last={group.Last:O}"));
        text.AppendLine().AppendLine("Log before the last crash:");
        foreach (var line in lines.Take(end).TakeLast(LinesBeforeCrash)) text.AppendLine(line.Length > MaxLineLength ? line[..MaxLineLength] + "..." : line);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length > 3 ? text.ToString().Replace(home, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase) : text.ToString();
    }

    private static List<string> ReadLogs(IEnumerable<string> paths)
    {
        var lines = new List<string>();
        foreach (var path in paths.Where(File.Exists))
        {
            // The watchdog can be writing to it.
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            while (reader.ReadLine() is { } line) lines.Add(line);
        }
        return lines;
    }

    /// <summary>The log uses the time separator of Windows, which is a period in Finnish.</summary>
    private static DateTimeOffset? ReadTime(string line) =>
        LineTime().Match(line) is { Success: true } match &&
        DateTimeOffset.TryParseExact($"{match.Groups[1].Value} {match.Groups[2].Value}:{match.Groups[3].Value}:{match.Groups[4].Value} {match.Groups[5].Value}:{match.Groups[6].Value}",
            "yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;

    [GeneratedRegex(@"^(\d{4}-\d\d-\d\d) (\d\d)\D(\d\d)\D(\d\d\.\d{3}) ([+-]\d\d)\D(\d\d) \[")]
    private static partial Regex LineTime();

    [GeneratedRegex(@"^\S+ \S+ \S+ \[CRASH\] \[(?<source>App\.Dispatcher|AppDomain|Watchdog)\]")]
    private static partial Regex CrashLine();

    [GeneratedRegex(@"exitCode=(-?\d+)")]
    private static partial Regex ExitCode();
}
