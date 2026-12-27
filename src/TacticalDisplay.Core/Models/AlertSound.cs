namespace TacticalDisplay.Core.Models;

/// <summary>A sound to play.</summary>
/// <param name="Station">The boom or hose that is said first, for a tanker with several receivers.</param>
public readonly record struct AlertCall(AlertSound Sound, string? Station = null)
{
    public static implicit operator AlertCall(AlertSound sound) => new(sound);
}

/// <summary>The sounds that are built into the program.</summary>
public enum AlertSound
{
    AdizAhead,
    AdizTurnAway,
    BorderTurnAway,
    TurnAway,
    AreaAhead,
    AreaLimit,
    Altitude,
    AreaClosing15,
    AreaClosing5,
    RefuelingRequest,
    Contact,
    Disconnect,
    RefuelingComplete,
    Breakaway,
    BingoSoon,
    Bingo,
    FuelFlow,
    RefuelingStopped,
    RefuelingContinues
}
