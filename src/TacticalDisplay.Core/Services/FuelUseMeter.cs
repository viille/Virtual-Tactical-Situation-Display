using TacticalDisplay.Core.Math;

namespace TacticalDisplay.Core.Services;

/// <summary>
/// Measures how much fuel the aircraft uses for a nautical mile over the ground. Distance and not time, so that pausing
/// or speeding up the simulator does not change the result.
/// </summary>
public sealed class FuelUseMeter
{
    private const double FlyingKt = 60;
    /// <summary>More than any aircraft, also with the simulator at four times its speed.</summary>
    private const double LongestNmPerSecond = 1;
    private const double HighestBurnKgPerSecond = 120;
    private const double NeededNm = 10;
    private static readonly TimeSpan ShortestStep = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan LongestStep = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Recent = TimeSpan.FromMinutes(10);

    private readonly Queue<(DateTimeOffset At, double Kg, double Nm)> _recent = new();
    private (DateTimeOffset At, double FuelKg, double Latitude, double Longitude)? _last;
    private double _capacityKg;
    private double _totalKg;
    private double _totalNm;

    /// <summary>
    /// The higher of the last ten minutes and the whole flight, so that a descent with idle engines does not promise too much.
    /// Null until enough has been flown.
    /// </summary>
    public double? KgPerNm => _totalNm < NeededNm ? null :
        System.Math.Max(_totalKg / _totalNm, _recent.Sum(step => step.Nm) is > NeededNm / 2 and var nm ? _recent.Sum(step => step.Kg) / nm : 0);

    public void Reset()
    {
        _recent.Clear();
        _last = null;
        _capacityKg = _totalKg = _totalNm = 0;
    }

    /// <param name="isTransferring">Fuel moves between aircraft, so a change is not what the engines use.</param>
    public void Update(double fuelKg, double capacityKg, double latitude, double longitude, bool isTransferring, DateTimeOffset now)
    {
        // Another aircraft.
        if (_capacityKg > 0 && System.Math.Abs(capacityKg - _capacityKg) > _capacityKg * 0.02) Reset();
        _capacityKg = capacityKg;
        while (_recent.TryPeek(out var oldest) && now - oldest.At > Recent) _recent.Dequeue();
        if (isTransferring || _last is not { } last)
        {
            _last = (now, fuelKg, latitude, longitude);
            return;
        }

        var elapsed = now - last.At;
        if (elapsed < ShortestStep) return;
        _last = (now, fuelKg, latitude, longitude);
        var nm = GeoMath.DistanceNm(last.Latitude, last.Longitude, latitude, longitude);
        var kg = last.FuelKg - fuelKg;
        // A pause, a new position, or fuel added by the simulator says nothing about the engines.
        if (elapsed > LongestStep || nm < FlyingKt * elapsed.TotalHours || nm > LongestNmPerSecond * elapsed.TotalSeconds ||
            kg < 0 || kg > HighestBurnKgPerSecond * elapsed.TotalSeconds) return;
        _recent.Enqueue((now, kg, nm));
        _totalKg += kg;
        _totalNm += nm;
    }
}
