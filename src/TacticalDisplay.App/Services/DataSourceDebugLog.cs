using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace TacticalDisplay.App.Services;

public static class DataSourceDebugLog
{
    /// <summary>Debug logging turns itself off after this, so that it cannot be left on by accident.</summary>
    public static readonly TimeSpan MaxEnabledDuration = TimeSpan.FromMinutes(30);

    private static readonly object FileSync = new();
    // Held only while adding to memory. The disk must never delay the simulator feed.
    private static readonly object PendingSync = new();
    private static readonly LogLineBuffer Pending = new(MaxLinesPerSource);
    private static readonly WarningLimiter Warnings = new(TimeProvider.System);
    // Separate, so that events never use up the lines of the warnings.
    private static readonly WarningLimiter Events = new(TimeProvider.System);
    private static readonly Timer WriteTimer = new(static _ => Flush());
    private static readonly Timer DisableTimer = new(static _ => DisableAfterTimeLimit());
    private static readonly ConcurrentDictionary<string, DateTimeOffset> LastWriteByKey = new(StringComparer.Ordinal);
    private static readonly string LogFilePath = ResolveLogFilePath();
    private static readonly string FallbackCrashLogFilePath = Path.Combine(Path.GetTempPath(), "TacticalDisplay-crash.log");
    private const long MaxLogBytes = 1_000_000;
    private const int MaxArchivedLogs = 10;
    private const int MaxLinesPerSource = 25;
    private static readonly TimeSpan WriteInterval = TimeSpan.FromSeconds(1);
    private const int MaxThrottleKeys = 2048;
    private static readonly TimeSpan ThrottleKeyRetention = TimeSpan.FromMinutes(30);
    private static volatile bool _isEnabled;

    public static string CurrentLogFilePath => LogFilePath;
    public static string CurrentLogDirectoryPath => Path.GetDirectoryName(LogFilePath)!;
    public static string CurrentFallbackCrashLogFilePath => FallbackCrashLogFilePath;
    public static bool IsEnabled => _isEnabled;

    /// <summary>Raised on a background thread when the time limit has turned logging off.</summary>
    public static event Action? DisabledByTimeLimit;

    public static void SetEnabled(bool enabled)
    {
        _isEnabled = enabled;
        DisableTimer.Change(enabled ? MaxEnabledDuration : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        if (!enabled) Flush();
    }

    private static void DisableAfterTimeLimit()
    {
        if (!_isEnabled) return;
        Info("App", $"Debug logging turned off after {MaxEnabledDuration.TotalMinutes:0} minutes");
        SetEnabled(false);
        DisabledByTimeLimit?.Invoke();
    }

    /// <summary>Writes the lines that are still in memory to the log file.</summary>
    public static void Flush() => WriteToFile(string.Empty, flushToDisk: false, writeFallbackOnFailure: false);

    public static void EnsureLogDirectoryExists()
    {
        Directory.CreateDirectory(CurrentLogDirectoryPath);
    }

    public static void Debug(string source, string message) => Write("DEBUG", source, message);
    /// <summary>Events, warnings, and errors are also written while debug logging is off, because problems are often noticed only afterwards.</summary>
    public static void Info(string source, string message) => WriteLimited("INFO", source, message, Events);
    public static void Warn(string source, string message) => WriteLimited("WARN", source, message, Warnings);
    public static void Error(string source, string message, Exception? ex = null)
    {
        var details = ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}";
        WriteLimited("ERROR", source, details, Warnings);
    }

    private static void WriteLimited(string level, string source, string message, WarningLimiter limiter)
    {
        if (!_isEnabled)
        {
            int leftOut;
            lock (limiter)
            {
                if (!limiter.IsAllowed(source, message, out leftOut)) return;
            }
            if (leftOut > 0) message += $" | {leftOut} earlier lines from this source left out";
        }

        Write(level, source, message, force: true);
    }

    public static void Important(string source, string message)
    {
        Write("INFO", source, message, force: true, flushToDisk: true);
    }

    public static void MarkCleanShutdown()
    {
        Important("App", "Clean shutdown completed");
    }

    public static void Crash(string source, string message, Exception? ex = null)
    {
        var details = ex is null
            ? message
            : $"{message}{Environment.NewLine}{ex}";
        Write("CRASH", source, details, force: true, flushToDisk: true, writeFallbackOnFailure: true);
    }

    public static void ThrottledDebug(string source, string key, TimeSpan interval, Func<string> messageFactory)
    {
        if (!_isEnabled)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        PruneThrottleKeysIfNeeded(now);
        if (LastWriteByKey.TryGetValue(key, out var lastWrite) && now - lastWrite < interval)
        {
            return;
        }

        LastWriteByKey[key] = now;
        Debug(source, messageFactory());
    }

    private static void PruneThrottleKeysIfNeeded(DateTimeOffset now)
    {
        if (LastWriteByKey.Count <= MaxThrottleKeys)
        {
            return;
        }

        var cutoff = now - ThrottleKeyRetention;
        foreach (var pair in LastWriteByKey)
        {
            if (pair.Value < cutoff)
            {
                LastWriteByKey.TryRemove(pair.Key, out _);
            }
        }
    }

    private static void Write(
        string level,
        string source,
        string message,
        bool force = false,
        bool flushToDisk = false,
        bool writeFallbackOnFailure = false)
    {
        if (!_isEnabled && !force)
        {
            return;
        }

        var line = FormatLine(level, source, message);
        if (flushToDisk)
        {
            WriteToFile(line, flushToDisk, writeFallbackOnFailure);
            return;
        }

        lock (PendingSync)
        {
            // Warnings and errors are rare and always kept.
            if (Pending.Add(source, line, limited: level is "DEBUG" or "INFO")) WriteTimer.Change(WriteInterval, Timeout.InfiniteTimeSpan);
        }
    }

    private static string FormatLine(string level, string source, string message) =>
        $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] [{source}] {message}{Environment.NewLine}";

    private static void WriteToFile(string line, bool flushToDisk, bool writeFallbackOnFailure)
    {
        try
        {
            lock (FileSync)
            {
                string text;
                lock (PendingSync)
                {
                    text = Pending.Take((source, count) => FormatLine("DEBUG", source, $"{count} more lines left out")) + line;
                }

                if (text.Length == 0) return;
                Directory.CreateDirectory(Path.GetDirectoryName(LogFilePath)!);
                RotateIfNeeded();
                if (flushToDisk) AppendAllTextAndFlush(LogFilePath, text);
                else File.AppendAllText(LogFilePath, text);
            }
        }
        catch (Exception ex)
        {
            if (writeFallbackOnFailure)
            {
                WriteFallbackCrashLog(line, ex);
            }

            // Debug logging must never break the data feed.
        }
    }

    /// <summary>Lines waiting for the next write. Each source has a limit, and the rest are only counted. Not thread safe.</summary>
    internal sealed class LogLineBuffer(int maxLinesPerSource)
    {
        private readonly StringBuilder _text = new();
        private readonly Dictionary<string, int> _linesBySource = new(StringComparer.Ordinal);

        /// <returns>True when this is the first line after the previous write.</returns>
        public bool Add(string source, string line, bool limited)
        {
            var isFirst = _text.Length == 0;
            if (limited)
            {
                var count = _linesBySource[source] = _linesBySource.GetValueOrDefault(source) + 1;
                if (count > maxLinesPerSource) return false;
            }

            _text.Append(line);
            return isFirst;
        }

        public string Take(Func<string, int, string> formatLeftOut)
        {
            foreach (var (source, count) in _linesBySource.Where(pair => pair.Value > maxLinesPerSource))
                _text.Append(formatLeftOut(source, count - maxLinesPerSource));
            var text = _text.ToString();
            _text.Clear();
            _linesBySource.Clear();
            return text;
        }
    }

    private static void AppendAllTextAndFlush(string path, string text)
    {
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        using var writer = new StreamWriter(stream);
        writer.Write(text);
        writer.Flush();
        stream.Flush(flushToDisk: true);
    }

    private static void WriteFallbackCrashLog(string line, Exception primaryLogException)
    {
        try
        {
            var fallbackLine =
                line +
                $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [CRASH] [Logger] Primary crash log write failed | {primaryLogException}{Environment.NewLine}";
            AppendAllTextAndFlush(FallbackCrashLogFilePath, fallbackLine);
        }
        catch
        {
            // Nothing else is safe to do during a crash.
        }
    }

    private static void RotateIfNeeded()
    {
        if (!File.Exists(LogFilePath))
        {
            return;
        }

        var info = new FileInfo(LogFilePath);
        if (info.Length < MaxLogBytes)
        {
            return;
        }

        var archivePath = Path.Combine(
            Path.GetDirectoryName(LogFilePath)!,
            $"debug-{DateTime.Now:yyyyMMdd-HHmmss}.log");

        if (File.Exists(archivePath))
        {
            File.Delete(archivePath);
        }

        File.Move(LogFilePath, archivePath);
        PruneArchives(Path.GetDirectoryName(LogFilePath)!);
    }

    internal static void PruneArchives(string directory)
    {
        // The timestamp in the name sorts oldest first.
        foreach (var path in Directory.GetFiles(directory, "debug-*.log").Order(StringComparer.Ordinal).SkipLast(MaxArchivedLogs))
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string ResolveLogFilePath()
    {
        return AppDataPaths.DataSourceDebugLogFilePath;
    }
}
