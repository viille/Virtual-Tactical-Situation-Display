using TacticalDisplay.App.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class DataSourceDebugLogTests
{
    [Fact]
    public void EventsWarningsAndErrorsAreWrittenWhileLoggingIsDisabled()
    {
        var wasEnabled = DataSourceDebugLog.IsEnabled;
        var id = Guid.NewGuid().ToString("N");
        try
        {
            DataSourceDebugLog.SetEnabled(false);
            DataSourceDebugLog.Warn("Test-" + id, "warning");
            DataSourceDebugLog.Error("Test-" + id, "error", new InvalidOperationException("reason"));
            // More events than the limit must not take the place of a warning.
            for (var index = 0; index < 20; index++) DataSourceDebugLog.Info("Test-" + id, $"event {index}");
            DataSourceDebugLog.Warn("Test-" + id, "last warning");
            DataSourceDebugLog.Debug("Test-" + id, "detail");
            DataSourceDebugLog.Flush();

            // Other tests write to the same file.
            using var stream = new FileStream(DataSourceDebugLog.CurrentLogFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var lines = reader.ReadToEnd().Split(Environment.NewLine).Where(line => line.Contains(id, StringComparison.Ordinal)).ToArray();
            Assert.Equal(13, lines.Length);
            Assert.Contains("[WARN]", lines[0]);
            Assert.EndsWith("error | InvalidOperationException: reason", lines[1]);
            Assert.Equal(10, lines.Count(line => line.Contains("[INFO]", StringComparison.Ordinal)));
            Assert.EndsWith("last warning", lines[^1]);
        }
        finally
        {
            DataSourceDebugLog.SetEnabled(wasEnabled);
        }
    }

    [Fact]
    public void WarningThatRepeatsDoesNotFillTheLog()
    {
        var clock = new ManualClock();
        var limiter = new WarningLimiter(clock);
        Assert.True(limiter.IsAllowed("MSFS", "not running", out _));
        for (var index = 0; index < 20; index++)
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            Assert.False(limiter.IsAllowed("MSFS", "not running", out _));
        }
        Assert.True(limiter.IsAllowed("Cloud", "not running", out var leftOut));
        Assert.Equal(0, leftOut);
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.True(limiter.IsAllowed("MSFS", "not running", out leftOut));
        Assert.Equal(20, leftOut);

        // The same fault with another number in each line.
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(10, Enumerable.Range(0, 100).Count(index => limiter.IsAllowed("MSFS", $"failed {index}", out _)));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(limiter.IsAllowed("MSFS", "failed again", out leftOut));
        Assert.Equal(90, leftOut);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan time) => _now += time;
    }

    [Fact]
    public void ThrottledDebug_DoesNotBuildMessageWhenLoggingIsDisabled()
    {
        var wasEnabled = DataSourceDebugLog.IsEnabled;
        var messageBuilt = false;
        try
        {
            DataSourceDebugLog.SetEnabled(false);

            DataSourceDebugLog.ThrottledDebug(
                "Test",
                $"disabled-{Guid.NewGuid():N}",
                TimeSpan.FromSeconds(5),
                () =>
                {
                    messageBuilt = true;
                    return "unused";
                });

            Assert.False(messageBuilt);
        }
        finally
        {
            DataSourceDebugLog.SetEnabled(wasEnabled);
        }
    }
}
