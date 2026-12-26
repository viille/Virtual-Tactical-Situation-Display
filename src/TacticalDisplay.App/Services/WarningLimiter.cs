namespace TacticalDisplay.App.Services;

/// <summary>
/// Keeps a fault that repeats all the time, such as a simulator that is not running, from filling the log while debug logging is off.
/// Not thread safe.
/// </summary>
internal sealed class WarningLimiter(TimeProvider timeProvider)
{
    private const int MaxLinesPerWindow = 10;
    private const int MaxRememberedLines = 500;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RepeatInterval = TimeSpan.FromMinutes(10);
    private readonly Dictionary<(string Source, string Message), DateTimeOffset> _written = [];
    private readonly Dictionary<string, SourceState> _sources = new(StringComparer.Ordinal);

    /// <param name="leftOut">How many lines of the source were left out since the last one that was written.</param>
    public bool IsAllowed(string source, string message, out int leftOut)
    {
        leftOut = 0;
        var now = timeProvider.GetUtcNow();
        if (!_sources.TryGetValue(source, out var state)) _sources[source] = state = new SourceState { WindowStart = now };
        if (now - state.WindowStart >= Window) (state.WindowStart, state.Lines) = (now, 0);
        if (state.Lines >= MaxLinesPerWindow || (_written.TryGetValue((source, message), out var last) && now - last < RepeatInterval))
        {
            state.LeftOut++;
            return false;
        }

        if (_written.Count >= MaxRememberedLines) _written.Clear();
        _written[(source, message)] = now;
        state.Lines++;
        (leftOut, state.LeftOut) = (state.LeftOut, 0);
        return true;
    }

    private sealed class SourceState
    {
        public DateTimeOffset WindowStart { get; set; }
        public int Lines { get; set; }
        public int LeftOut { get; set; }
    }
}
