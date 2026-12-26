using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Services;

/// <summary>Lets one sound play at a time. A more important one interrupts, and the others wait for their turn.</summary>
public sealed class AlertSoundQueue
{
    /// <summary>A later call would tell about a situation that is over.</summary>
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(8);

    private readonly List<(AlertSound Sound, DateTimeOffset OfferedAt)> _waiting = [];
    private AlertSound _playing;
    private DateTimeOffset _playsUntil = DateTimeOffset.MinValue;

    public static bool IsRefueling(AlertSound sound) => sound is AlertSound.RefuelingRequest or AlertSound.Contact or AlertSound.Disconnect or
        AlertSound.RefuelingComplete or AlertSound.Breakaway or AlertSound.FuelFlow or AlertSound.RefuelingStopped or AlertSound.RefuelingContinues;

    public void Offer(AlertSound sound, DateTimeOffset now)
    {
        // These can follow each other quickly, and only the last one is true.
        _waiting.RemoveAll(waiting => waiting.Sound == sound || sound switch
        {
            AlertSound.Contact => waiting.Sound is AlertSound.Disconnect,
            AlertSound.Disconnect => waiting.Sound is AlertSound.Contact or AlertSound.FuelFlow,
            AlertSound.RefuelingStopped => waiting.Sound is AlertSound.Contact or AlertSound.FuelFlow or AlertSound.RefuelingContinues,
            AlertSound.FuelFlow or AlertSound.RefuelingContinues => waiting.Sound is AlertSound.RefuelingStopped,
            _ => false
        });
        _waiting.Add((sound, now));
    }

    /// <returns>The sound to start now, or null.</returns>
    public AlertSound? Next(DateTimeOffset now, Func<AlertSound, TimeSpan> length)
    {
        _waiting.RemoveAll(waiting => now - waiting.OfferedAt > LongestWait);
        if (_waiting.Count == 0) return null;
        var next = _waiting.MaxBy(waiting => Priority(waiting.Sound));
        if (now < _playsUntil && Priority(next.Sound) <= Priority(_playing)) return null;
        _waiting.Remove(next);
        _playing = next.Sound;
        _playsUntil = now + length(next.Sound);
        return next.Sound;
    }

    /// <summary>Forgets the waiting sounds of a kind.</summary>
    /// <returns>True when the sound that plays now is of that kind too, and must be stopped.</returns>
    public bool Silence(Func<AlertSound, bool> isKind, DateTimeOffset now)
    {
        _waiting.RemoveAll(waiting => isKind(waiting.Sound));
        if (now >= _playsUntil || !isKind(_playing)) return false;
        _playsUntil = DateTimeOffset.MinValue;
        return true;
    }

    private static int Priority(AlertSound sound) => sound switch
    {
        AlertSound.Breakaway => 4,
        AlertSound.TurnAway or AlertSound.BorderTurnAway => 3,
        AlertSound.AdizTurnAway => 2,
        AlertSound.AdizAhead or AlertSound.Bingo or AlertSound.RefuelingStopped => 1,
        _ => 0
    };
}
