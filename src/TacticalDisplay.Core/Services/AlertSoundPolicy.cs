namespace TacticalDisplay.Core.Services;

/// <summary>Decides when an alert sounds: at once when the situation gets worse, then again until the pilot acknowledges it.</summary>
public sealed class AlertSoundPolicy
{
    /// <summary>Flying along the limit of the ADIZ starts the same warning again and again.</summary>
    private static readonly TimeSpan ApproachRest = TimeSpan.FromSeconds(30);
    /// <summary>An acknowledged flight across the border must not stay silent for good.</summary>
    private static readonly TimeSpan BorderReminder = TimeSpan.FromSeconds(60);

    private AdizWarningLevel? _level;
    private AdizWarningLevel? _acknowledged;
    private DateTimeOffset _acknowledgedAt;
    private DateTimeOffset _playedAt = DateTimeOffset.MinValue;

    /// <summary>There is an alert that the pilot has not acknowledged.</summary>
    public bool NeedsAcknowledgement => _level is not null && _acknowledged != _level;

    private static TimeSpan? RepeatInterval(AdizWarningLevel level) => level switch
    {
        AdizWarningLevel.ApproachingAdiz => null,
        AdizWarningLevel.AcrossBorder => TimeSpan.FromSeconds(10),
        _ => TimeSpan.FromSeconds(15)
    };

    /// <summary>Silences the current alert. A worse one still sounds.</summary>
    public void Acknowledge(DateTimeOffset now)
    {
        _acknowledged = _level;
        _acknowledgedAt = now;
    }

    /// <returns>The alert to play now, or null.</returns>
    public AdizWarningLevel? Update(AdizWarningLevel? current, DateTimeOffset now)
    {
        if (current is not { } level)
        {
            _level = _acknowledged = null;
            return null;
        }

        var isWorse = _level is null || level > _level;
        _level = level;
        // Back from a worse situation: if that one comes again, it is a new alert.
        if (_acknowledged > level) _acknowledged = level;
        if (_acknowledged == level)
        {
            if (level != AdizWarningLevel.AcrossBorder || now - _acknowledgedAt < BorderReminder) return null;
            _acknowledged = null;
        }

        if (isWorse)
        {
            if (level == AdizWarningLevel.ApproachingAdiz && now - _playedAt < ApproachRest) return null;
        }
        else if (RepeatInterval(level) is not { } interval || now - _playedAt < interval) return null;

        _playedAt = now;
        return level;
    }
}
