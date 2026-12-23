using TacticalDisplay.Core.Math;

namespace TacticalDisplay.Core.Services;

/// <summary>
/// Turns the heading samples of the simulator, about ten a second, into a heading that changes evenly from frame to frame.
/// It shows the heading of a moment ago, so that there is nearly always a newer sample to move toward. Not thread safe.
/// </summary>
public sealed class HeadingSmoother
{
    private static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(1);
    private const int MaxSamples = 32;
    private const double DelayInIntervals = 1.5;

    private readonly List<(DateTimeOffset Time, double HeadingDeg)> _samples = [];
    private long _session;
    private double _intervalSeconds = 0.1;

    /// <param name="sampledAt">When the newest heading was read. The same sample can be given many times.</param>
    public double GetHeading(double headingDeg, DateTimeOffset sampledAt, long session, DateTimeOffset now)
    {
        if (_samples.Count > 0 && (session != _session || sampledAt < _samples[^1].Time || sampledAt - _samples[^1].Time > MaxGap)) _samples.Clear();
        _session = session;
        if (_samples.Count == 0 || sampledAt > _samples[^1].Time)
        {
            if (_samples.Count > 0) _intervalSeconds += ((sampledAt - _samples[^1].Time).TotalSeconds - _intervalSeconds) * 0.1;
            _samples.Add((sampledAt, headingDeg));
            if (_samples.Count > MaxSamples) _samples.RemoveAt(0);
        }

        var shownTime = now - TimeSpan.FromSeconds(_intervalSeconds * DelayInIntervals);
        for (var i = _samples.Count - 1; i > 0; i--)
        {
            var (from, to) = (_samples[i - 1], _samples[i]);
            if (shownTime >= to.Time) return to.HeadingDeg;
            if (shownTime < from.Time) continue;
            var fraction = (shownTime - from.Time) / (to.Time - from.Time);
            return GeoMath.NormalizeDegrees(from.HeadingDeg + GeoMath.SignedRelativeBearingDeg(from.HeadingDeg, to.HeadingDeg) * fraction);
        }
        return _samples[0].HeadingDeg;
    }
}
