namespace TacticalDisplay.Core.Services;

/// <summary>Produces growing reconnect delays and starts over after a connection has proved stable.</summary>
public sealed class ReconnectBackoff
{
    private readonly TimeSpan[] _delays;
    private readonly TimeSpan _stableAfter;
    private readonly double _jitter;
    private readonly Func<double> _random;
    private int _attempt;

    /// <param name="delays">Delays in order; the last one repeats.</param>
    /// <param name="stableAfter">A session at least this long resets the sequence.</param>
    /// <param name="jitter">Largest relative deviation, so that clients do not reconnect in step after a server restart.</param>
    /// <param name="random">Returns values from 0 to 1; replaceable in tests.</param>
    public ReconnectBackoff(IEnumerable<TimeSpan> delays, TimeSpan stableAfter, double jitter = 0, Func<double>? random = null)
    {
        _delays = delays.ToArray();
        if (_delays.Length == 0) throw new ArgumentException("At least one delay is required.", nameof(delays));
        _stableAfter = stableAfter;
        _jitter = System.Math.Clamp(jitter, 0, 1);
        _random = random ?? Random.Shared.NextDouble;
    }

    public TimeSpan NextDelay()
    {
        var delay = _delays[System.Math.Min(_attempt, _delays.Length - 1)];
        if (_attempt < _delays.Length) _attempt++;
        return delay * (1 + _jitter * (_random() * 2 - 1));
    }

    public void SessionEnded(TimeSpan duration)
    {
        if (duration >= _stableAfter) _attempt = 0;
    }
}
