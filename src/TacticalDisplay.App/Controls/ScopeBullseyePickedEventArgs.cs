namespace TacticalDisplay.App.Controls;

public sealed class ScopeBullseyePickedEventArgs(double latitudeDeg, double longitudeDeg) : EventArgs
{
    public double LatitudeDeg { get; } = latitudeDeg;
    public double LongitudeDeg { get; } = longitudeDeg;
}
