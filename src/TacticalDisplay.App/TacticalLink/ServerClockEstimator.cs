namespace TacticalDisplay.App.TacticalLink;

/// <summary>Measures how far the server clock is from the clock of this PC with ping round trips.</summary>
internal sealed class ServerClockEstimator(TimeProvider? timeProvider = null)
{
    private const int MaximumSamples = 12;
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Queue<(TimeSpan RoundTrip, TimeSpan Offset)> _samples = new();
    private (long Timestamp, DateTimeOffset Utc)? _outstanding;
    private TimeSpan _offset;

    /// <summary>Server time minus local time; zero until it has been measured.</summary>
    public TimeSpan Offset { get { lock (_gate) return _offset; } }

    public void Reset()
    {
        lock (_gate)
        {
            _samples.Clear();
            _outstanding = null;
        }
    }

    public void PingSending()
    {
        // A reply to an older ping would look like a very fast round trip, so only one ping is measured at a time.
        lock (_gate) _outstanding = _outstanding is null ? (_clock.GetTimestamp(), _clock.GetUtcNow()) : null;
    }

    public void PongReceived(DateTimeOffset serverTime)
    {
        lock (_gate)
        {
            if (_outstanding is not { } ping) return;
            _outstanding = null;
            var roundTrip = _clock.GetElapsedTime(ping.Timestamp);
            _samples.Enqueue((roundTrip, serverTime - (ping.Utc + roundTrip / 2)));
            while (_samples.Count > MaximumSamples) _samples.Dequeue();
            // The error is at most half of the round trip, so the fastest one is the most accurate.
            _offset = _samples.MinBy(sample => sample.RoundTrip).Offset;
        }
    }
}
