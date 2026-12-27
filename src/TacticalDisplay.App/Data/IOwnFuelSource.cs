namespace TacticalDisplay.App.Data;

/// <summary>The fuel on board for the pilot's own information. Unlike refueling, it does not need the MSFS AAR Bridge.</summary>
public interface IOwnFuelSource
{
    AarFuelReading? ReadOwnFuel();
}
