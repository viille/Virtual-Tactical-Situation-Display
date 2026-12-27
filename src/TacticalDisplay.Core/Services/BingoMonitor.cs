namespace TacticalDisplay.Core.Services;

public enum BingoLevel
{
    Enough,
    /// <summary>Five minutes or less until bingo.</summary>
    Soon,
    /// <summary>Time to leave: the fuel is just enough for the way and the reserve.</summary>
    Bingo,
    /// <summary>Not enough for the way, even without a reserve.</summary>
    OutOfReach
}

/// <summary>The fuel for the way to a destination.</summary>
/// <param name="TimeLeft">How long the aircraft can stay at this distance before it must leave.</param>
public sealed record BingoFuel(double FuelKg, double BingoKg, double WayKg, TimeSpan TimeLeft)
{
    private static readonly TimeSpan LongestTime = TimeSpan.FromHours(24);

    public static BingoFuel Calculate(double fuelKg, double reserveKg, double kgPerNm, double distanceNm, double speedKt)
    {
        var way = kgPerNm * distanceNm;
        var margin = fuelKg - way - reserveKg;
        var kgPerHour = kgPerNm * speedKt;
        var time = margin <= 0 ? TimeSpan.Zero : kgPerHour * LongestTime.TotalHours <= margin ? LongestTime : TimeSpan.FromHours(margin / kgPerHour);
        return new(fuelKg, way + reserveKg, way, time);
    }
}

/// <param name="IsShown">A message is due. After that, only the readout tells the fuel.</param>
/// <param name="Sounds">Play the call now.</param>
public sealed record BingoStatus(BingoLevel Level, bool IsShown, bool Sounds);

/// <summary>Decides when the pilot is told about bingo fuel: five minutes before, at bingo until it is noticed, and when the destination is out of reach.</summary>
public sealed class BingoMonitor
{
    public static readonly TimeSpan Notice = TimeSpan.FromMinutes(5);
    /// <summary>The notice comes again only after the pilot has gained some time.</summary>
    private static readonly TimeSpan NoticeAgain = TimeSpan.FromMinutes(8);
    private static readonly TimeSpan NoticeShown = TimeSpan.FromSeconds(20);

    private BingoLevel _level;
    private BingoLevel _acknowledged;
    private bool _noticeGiven;
    private DateTimeOffset _noticeAt;
    private DateTimeOffset _playedAt = DateTimeOffset.MinValue;

    public void Reset()
    {
        _level = _acknowledged = BingoLevel.Enough;
        _noticeGiven = false;
        _playedAt = DateTimeOffset.MinValue;
    }

    /// <summary>Hides the message and stops the call. A worse situation is told again.</summary>
    public void Acknowledge()
    {
        if (_level > _acknowledged) _acknowledged = _level;
    }

    /// <param name="isOnTheWay">The aircraft already flies to the destination.</param>
    /// <param name="isQuiet">Near the destination, on the ground, or while refueling, nobody needs to be told to leave.</param>
    public BingoStatus Update(BingoFuel fuel, bool isOnTheWay, bool isQuiet, DateTimeOffset now)
    {
        var before = _level;
        _level = fuel.FuelKg < fuel.WayKg ? BingoLevel.OutOfReach :
            // The measured use changes a little all the time, so bingo ends only with a clear margin.
            fuel.FuelKg <= fuel.BingoKg * (before >= BingoLevel.Bingo ? 1.05 : 1) ? BingoLevel.Bingo :
            fuel.TimeLeft <= Notice ? BingoLevel.Soon : BingoLevel.Enough;
        if (_level < BingoLevel.Bingo && _acknowledged >= BingoLevel.Bingo) _acknowledged = BingoLevel.Enough;
        if (fuel.TimeLeft >= NoticeAgain)
        {
            _noticeGiven = false;
            _acknowledged = BingoLevel.Enough;
        }
        if (isQuiet || _level == BingoLevel.Enough) return new(_level, false, false);

        if (_level == BingoLevel.Soon)
        {
            // On the way, the time left stays the same.
            if (isOnTheWay) return new(_level, false, false);
            var isNew = !_noticeGiven;
            if (isNew)
            {
                _noticeGiven = true;
                _noticeAt = now;
            }
            return new(_level, _acknowledged < BingoLevel.Soon && now - _noticeAt < NoticeShown, isNew);
        }

        if (_acknowledged >= _level || _level == BingoLevel.Bingo && isOnTheWay) return new(_level, false, false);
        var interval = TimeSpan.FromSeconds(_level == BingoLevel.OutOfReach ? 15 : 30);
        var sounds = _level > before && before < BingoLevel.Bingo || now - _playedAt >= interval;
        if (sounds) _playedAt = now;
        return new(_level, true, sounds);
    }
}
