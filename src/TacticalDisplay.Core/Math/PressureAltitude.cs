namespace TacticalDisplay.Core.Math;

/// <summary>The altitude in the standard atmosphere, which is what flight levels are.</summary>
public static class PressureAltitude
{
    private const double TropopauseHpa = 226.32;
    private const double TropopauseFt = 36089;

    /// <returns>Feet, or null when the pressure cannot be real.</returns>
    public static double? FromPressure(double pressureHpa) =>
        !double.IsFinite(pressureHpa) || pressureHpa is < 10 or > 1100 ? null
        : pressureHpa >= TropopauseHpa ? 145442.15 * (1 - System.Math.Pow(pressureHpa / 1013.25, 0.190263))
        : TropopauseFt + 20805.8 * System.Math.Log(TropopauseHpa / pressureHpa);
}
