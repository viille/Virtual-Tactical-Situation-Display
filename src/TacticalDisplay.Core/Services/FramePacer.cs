namespace TacticalDisplay.Core.Services;

/// <summary>Picks which monitor frames to draw, so that the picture moves evenly near the wanted rate on any monitor.</summary>
public sealed class FramePacer
{
    // Whole monitor frames are used: 60 Hz is every frame at 60 to 90 Hz, and every second one at 120 to 165 Hz.
    private const double ShortestGapInIntervals = 0.65;

    private TimeSpan? _last;

    /// <param name="frameTime">The time of the monitor frame. The same frame can be offered many times.</param>
    public bool ShouldDraw(TimeSpan frameTime, double rateHz)
    {
        if (_last is { } last && frameTime >= last && frameTime - last < TimeSpan.FromSeconds(ShortestGapInIntervals / rateHz)) return false;
        _last = frameTime;
        return true;
    }
}
