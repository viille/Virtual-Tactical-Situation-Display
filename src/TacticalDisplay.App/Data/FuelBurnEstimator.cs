namespace TacticalDisplay.App.Data;

/// <summary>
/// Estimates how fast the engines burn fuel from readings taken while no fuel was written,
/// so that a transfer can be measured apart from the fuel burned while it is being verified.
/// </summary>
internal sealed class FuelBurnEstimator(TimeProvider clock)
{
    /// <summary>Above any engine set in the simulators; a faster drop is something other than fuel burn.</summary>
    internal const double MaximumBurnKgPerSecond = 30;
    private static readonly TimeSpan MinimumWindow = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan MaximumWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan EstimateLifetime = TimeSpan.FromSeconds(15);
    private readonly object _gate = new();
    private (long Timestamp, double FuelKg)? _reference;
    private (long Timestamp, double KgPerSecond)? _estimate;

    public void AddReading(double fuelKg)
    {
        lock (_gate)
        {
            var now = clock.GetTimestamp();
            if (_reference is not { } reference)
            {
                _reference = (now, fuelKg);
                return;
            }
            var elapsed = clock.GetElapsedTime(reference.Timestamp, now);
            if (elapsed < MinimumWindow) return;
            _reference = (now, fuelKg);
            if (elapsed <= MaximumWindow && ToBurnRate(reference.FuelKg - fuelKg, elapsed) is { } rate) _estimate = (now, rate);
        }
    }

    /// <summary>Keeps a burn rate that was measured in another way, for example between two readings after a write.</summary>
    public void SetEstimate(double kgPerSecond)
    {
        lock (_gate) _estimate = (clock.GetTimestamp(), kgPerSecond);
    }

    /// <summary>Starts a new series after fuel was written or the aircraft changed.</summary>
    public void Restart(bool forgetEstimate = false)
    {
        lock (_gate)
        {
            _reference = null;
            if (forgetEstimate) _estimate = null;
        }
    }

    public double? CurrentKgPerSecond
    {
        get
        {
            lock (_gate)
                return _estimate is { } estimate && clock.GetElapsedTime(estimate.Timestamp) <= EstimateLifetime ? estimate.KgPerSecond : null;
        }
    }

    /// <summary>Returns null when the change cannot be fuel burn, for example because fuel was added.</summary>
    internal static double? ToBurnRate(double burnedKg, TimeSpan elapsed)
    {
        var rate = burnedKg / elapsed.TotalSeconds;
        return rate is >= -0.05 and <= MaximumBurnKgPerSecond ? Math.Max(0, rate) : null;
    }
}
