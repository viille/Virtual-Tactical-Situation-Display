using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Services;

public enum FlightEvent
{
    None,
    TookOff,
    Landed,
    /// <summary>Parked after the landing. The report is ready.</summary>
    Finished,
    /// <summary>The simulator jumped to another place, or stopped sending data.</summary>
    Lost
}

/// <summary>Finds the takeoff and the landing of the own aircraft, and measures the flight between them.</summary>
public sealed class FlightTracker
{
    /// <summary>A bounce or a bump is shorter.</summary>
    private static readonly TimeSpan Confirmed = TimeSpan.FromSeconds(3);
    /// <summary>A stop while taxiing is usually shorter.</summary>
    private static readonly TimeSpan Parked = TimeSpan.FromMinutes(2);
    /// <summary>After this, moving again is a new flight and not a wait before the runway.</summary>
    private static readonly TimeSpan NewStart = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LongestGap = TimeSpan.FromMinutes(10);
    private const double MovingKt = 3;
    private const double JumpNm = 5;

    private bool _isAirborne;
    private bool _hasSeenGround;
    private DateTimeOffset? _changedAt;
    private DateTimeOffset? _movingSince;
    private DateTimeOffset? _stoppedSince;
    /// <summary>The start of the last long stop. A shorter one after it may be a wait before the runway.</summary>
    private DateTimeOffset? _settledAt;
    private double? _fieldAltitudeFt;
    private OwnshipState? _last;

    /// <summary>The flight in the air, or the last one.</summary>
    public FlightRecord? Current { get; private set; }
    public bool IsAirborne => _isAirborne;
    /// <summary>From the start of taxiing until the aircraft is parked.</summary>
    public bool IsUnderWay => _isAirborne || _movingSince is not null;

    /// <summary>Continues a flight after VTSD was restarted.</summary>
    public void Resume(FlightRecord flight, DateTimeOffset now)
    {
        if (flight.IsFinished) return;
        if (now - flight.LastSeenUtc > LongestGap)
        {
            flight.IsFinished = true;
            return;
        }

        Current = flight;
        _hasSeenGround = true;
        _isAirborne = flight.LandingUtc is null;
        if (!_isAirborne) _movingSince = flight.LastSeenUtc;
        _last = new OwnshipState("OWN", flight.LastLatitudeDeg, flight.LastLongitudeDeg, 0, 0, null, flight.LastSeenUtc);
    }

    /// <summary>The data ended. After a landing, that is the end of the flight.</summary>
    /// <returns>True when the report became ready.</returns>
    public bool EndAfterLanding()
    {
        if (Current is not { IsFinished: false, LandingUtc: not null } flight) return false;
        flight.OnBlockUtc ??= _stoppedSince ?? flight.LastSeenUtc;
        Stop();
        return true;
    }

    /// <summary>Another simulator. The next data starts from the beginning.</summary>
    public void Stop()
    {
        if (Current is { } flight) flight.IsFinished = true;
        Current = null;
        _isAirborne = _hasSeenGround = false;
        _changedAt = _movingSince = _stoppedSince = _settledAt = null;
        _fieldAltitudeFt = null;
        _last = null;
    }

    /// <param name="area">The active training area that the aircraft is in.</param>
    public FlightEvent Update(OwnshipState own, double? fuelKg, string? area, DateTimeOffset now)
    {
        var lost = false;
        var elapsed = TimeSpan.Zero;
        var distance = 0.0;
        if (_last is { } last)
        {
            elapsed = now - last.Timestamp;
            if (elapsed < TimeSpan.FromSeconds(0.5)) return FlightEvent.None;
            distance = GeoMath.DistanceNm(last.LatitudeDeg, last.LongitudeDeg, own.LatitudeDeg, own.LongitudeDeg);
            // The simulation can run faster than real time.
            var possible = System.Math.Max(JumpNm, System.Math.Max(own.SpeedKt ?? 0, 100) * elapsed.TotalHours * 5);
            if (elapsed > LongestGap || distance > possible)
            {
                lost = Current is { IsFinished: false };
                Stop();
                (elapsed, distance) = (TimeSpan.Zero, 0);
            }
        }

        _last = own with { Timestamp = now };
        var isOnGround = own.IsOnGround ?? EstimateIsOnGround(own);
        if (isOnGround != _isAirborne) _changedAt = null;
        else _changedAt ??= now;

        var result = FlightEvent.None;
        if (_changedAt is { } since && now - since >= Confirmed)
        {
            _changedAt = null;
            _isAirborne = !isOnGround;
            if (_isAirborne)
            {
                TakeOff(own, since, fuelKg);
                result = FlightEvent.TookOff;
            }
            else
            {
                _movingSince ??= since;
                if (Current is { } landed)
                {
                    landed.LandingUtc = since;
                    landed.Landings++;
                    result = FlightEvent.Landed;
                }
            }
        }

        if (isOnGround) _hasSeenGround = true;
        if (Current is { } flight && (_isAirborne || !flight.IsFinished))
        {
            flight.LastSeenUtc = now;
            (flight.LastLatitudeDeg, flight.LastLongitudeDeg) = (own.LatitudeDeg, own.LongitudeDeg);
            if (fuelKg is { } fuel)
            {
                flight.FuelAtStartKg ??= fuel;
                flight.FuelAtEndKg = fuel;
            }
        }

        if (_isAirborne) Measure(own, distance, area, elapsed);
        else if (isOnGround && Taxi(own, now)) result = FlightEvent.Finished;
        return lost && result == FlightEvent.None ? FlightEvent.Lost : result;
    }

    private void TakeOff(OwnshipState own, DateTimeOffset since, double? fuelKg)
    {
        // Without parking in between, it is a touch-and-go.
        if (Current is { IsFinished: false } flight)
        {
            flight.LandingUtc = flight.OnBlockUtc = null;
            flight.LandingAirport = string.Empty;
            // A helicopter can land again without rolling, and the next stop must not count from this one.
            _stoppedSince = null;
            return;
        }

        if (Current is { } previous && _settledAt is { } parked) previous.OnBlockUtc = parked;
        Current = new FlightRecord
        {
            StartedInAir = !_hasSeenGround,
            OffBlockUtc = _hasSeenGround ? _movingSince : null,
            TakeoffUtc = _hasSeenGround ? since : null,
            TakeoffLatitudeDeg = _hasSeenGround ? own.LatitudeDeg : null,
            TakeoffLongitudeDeg = _hasSeenGround ? own.LongitudeDeg : null,
            FuelAtStartKg = fuelKg
        };
        _movingSince = _stoppedSince = _settledAt = null;
    }

    private void Measure(OwnshipState own, double distance, string? area, TimeSpan elapsed)
    {
        if (Current is not { } flight) return;
        flight.MaxAltitudeFt = System.Math.Max(flight.MaxAltitudeFt, own.AltitudeFt);
        flight.DistanceNm += distance;
        if (area is null) return;
        // After a gap, nobody knows how long the aircraft was in the area.
        flight.AreaSeconds += System.Math.Min(elapsed.TotalSeconds, 5);
        if (!flight.Areas.Contains(area)) flight.Areas.Add(area);
    }

    /// <returns>True once, when the aircraft is parked after a flight.</returns>
    private bool Taxi(OwnshipState own, DateTimeOffset now)
    {
        if (own.SpeedKt >= MovingKt)
        {
            _movingSince ??= now;
            _stoppedSince = null;
            return false;
        }

        _stoppedSince ??= now;
        var stopped = now - _stoppedSince.Value;
        if (stopped >= NewStart)
        {
            _movingSince = null;
            if (Current is { IsFinished: true }) _settledAt = Current.OnBlockUtc;
        }

        if (stopped < Parked || Current is not { LandingUtc: not null } flight || _movingSince is null || flight.OnBlockUtc == _stoppedSince) return false;
        flight.OnBlockUtc = _stoppedSince;
        var isFirst = !flight.IsFinished;
        flight.IsFinished = true;
        if (isFirst)
        {
            _settledAt = _stoppedSince;
            _movingSince = null;
        }

        return isFirst;
    }

    /// <summary>For the simulators that do not tell it: from the speed, and the height above the place of the last stop.</summary>
    private bool EstimateIsOnGround(OwnshipState own)
    {
        if (own.SpeedKt is not { } speed) return !_isAirborne;
        if (_isAirborne) return speed < 50;
        if (speed < 30) _fieldAltitudeFt = own.AltitudeFt;
        return _fieldAltitudeFt is { } field ? speed < 60 || own.AltitudeFt < field + 80 : speed < 100;
    }
}
