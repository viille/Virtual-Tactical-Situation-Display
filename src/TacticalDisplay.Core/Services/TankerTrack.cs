using System.Globalization;
using System.Text.RegularExpressions;
using TacticalDisplay.Core.Math;

namespace TacticalDisplay.Core.Services;

/// <summary>
/// The racetrack a tanker flies. The inbound leg ends at the anchor point, where the first turn starts.
/// Distances along the track count from the anchor point.
/// </summary>
public sealed partial record TankerTrack(double AnchorLatitudeDeg, double AnchorLongitudeDeg, double InboundCourseDeg, double LegNm, double WidthNm,
    bool TurnsRight, double AltitudeFt, double SpeedKt)
{
    private const int LongestText = 100;
    private double TurnRadiusNm => WidthNm / 2;
    private double TurnNm => System.Math.PI * TurnRadiusNm;
    public double LengthNm => 2 * (LegNm + TurnNm);

    /// <summary>The form in which TacticalLink carries it.</summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{AnchorLatitudeDeg:0.#####};{AnchorLongitudeDeg:0.#####};{InboundCourseDeg:0.#};{LegNm:0.#};{WidthNm:0.#};{(TurnsRight ? "R" : "L")};{AltitudeFt:0};{SpeedKt:0}");

    public static bool TryParse(string? text, out TankerTrack track)
    {
        track = null!;
        if (text is null || text.Length > LongestText) return false;
        var parts = text.Split(';');
        if (parts.Length != 8 || parts[5] is not ("L" or "R")) return false;
        var numbers = new double[8];
        for (var i = 0; i < 8; i++)
            if (i != 5 && !double.TryParse(parts[i], NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out numbers[i])) return false;
        var result = new TankerTrack(numbers[0], numbers[1], numbers[2], numbers[3], numbers[4], parts[5] == "R", numbers[6], numbers[7]);
        if (!result.IsValid) return false;
        track = result;
        return true;
    }

    public bool IsValid => AnchorLatitudeDeg is >= -85 and <= 85 && AnchorLongitudeDeg is >= -180 and <= 180 && InboundCourseDeg is >= 0 and <= 360 &&
        LegNm is >= 5 and <= 100 && WidthNm is >= 2 and <= 30 && AltitudeFt is >= 1000 and <= 60000 && SpeedKt is >= 60 and <= 700;

    /// <summary>Whether both show the same holding, apart from the small differences between two laps.</summary>
    public bool IsCloseTo(TankerTrack other) => TurnsRight == other.TurnsRight && AltitudeFt == other.AltitudeFt && System.Math.Abs(SpeedKt - other.SpeedKt) <= 20 &&
        System.Math.Abs(LegNm - other.LegNm) <= 1 && System.Math.Abs(WidthNm - other.WidthNm) <= 1 &&
        System.Math.Abs(GeoMath.SignedRelativeBearingDeg(InboundCourseDeg, other.InboundCourseDeg)) <= 2 &&
        GeoMath.DistanceNm(AnchorLatitudeDeg, AnchorLongitudeDeg, other.AnchorLatitudeDeg, other.AnchorLongitudeDeg) <= 1;

    /// <summary>The distance between the legs for turns with 25 degrees of bank, within the usual 7 to 20 NM.</summary>
    public static double GetWidthNm(double speedKt) => System.Math.Clamp(System.Math.Round(2 * 3.125e-5 * speedKt * speedKt), 7, 20);

    public (double LatitudeDeg, double LongitudeDeg, double CourseDeg) GetPoint(double alongNm)
    {
        var along = alongNm % LengthNm;
        if (along < 0) along += LengthNm;
        double x, y, turned;
        if (along < TurnNm)
        {
            turned = along / TurnRadiusNm;
            (x, y) = (TurnRadiusNm * System.Math.Sin(turned), TurnRadiusNm * (1 - System.Math.Cos(turned)));
        }
        else if ((along -= TurnNm) < LegNm) (x, y, turned) = (-along, WidthNm, System.Math.PI);
        else if ((along -= LegNm) < TurnNm)
        {
            turned = along / TurnRadiusNm;
            (x, y) = (-LegNm - TurnRadiusNm * System.Math.Sin(turned), TurnRadiusNm * (1 + System.Math.Cos(turned)));
            turned += System.Math.PI;
        }
        else (x, y, turned) = (along - TurnNm - LegNm, 0, 0);
        var side = TurnsRight ? 1 : -1;
        var (latitude, longitude) = GeoMath.DestinationPoint(AnchorLatitudeDeg, AnchorLongitudeDeg, InboundCourseDeg + side * ToDegrees(System.Math.Atan2(y, x)), System.Math.Sqrt(x * x + y * y));
        return (latitude, longitude, GeoMath.NormalizeDegrees(InboundCourseDeg + side * ToDegrees(turned)));
    }

    /// <summary>Where on the track an aircraft is. Null when it is away from it or flies another way.</summary>
    public double? Find(double latitudeDeg, double longitudeDeg, double courseDeg)
    {
        var side = TurnsRight ? 1 : -1;
        var distance = GeoMath.DistanceNm(AnchorLatitudeDeg, AnchorLongitudeDeg, latitudeDeg, longitudeDeg);
        var angle = side * GeoMath.SignedRelativeBearingDeg(InboundCourseDeg, GeoMath.InitialBearingDeg(AnchorLatitudeDeg, AnchorLongitudeDeg, latitudeDeg, longitudeDeg)) * System.Math.PI / 180;
        var (x, y) = (distance * System.Math.Cos(angle), distance * System.Math.Sin(angle));
        double[] nearest =
        [
            TurnRadiusNm * ClampTurn(System.Math.Atan2(x, TurnRadiusNm - y)),
            TurnNm + System.Math.Clamp(-x, 0, LegNm),
            TurnNm + LegNm + TurnRadiusNm * ClampTurn(System.Math.Atan2(-(x + LegNm), y - TurnRadiusNm)),
            2 * TurnNm + LegNm + System.Math.Clamp(x + LegNm, 0, LegNm)
        ];
        // The real turn is seldom as wide as the drawn one.
        var closest = System.Math.Max(3, WidthNm / 4);
        double? found = null;
        foreach (var along in nearest)
        {
            var point = GetPoint(along);
            var away = GeoMath.DistanceNm(latitudeDeg, longitudeDeg, point.LatitudeDeg, point.LongitudeDeg);
            if (away >= closest || System.Math.Abs(GeoMath.SignedRelativeBearingDeg(point.CourseDeg, courseDeg)) > 75) continue;
            (closest, found) = (away, along % LengthNm);
        }
        return found;
    }

    /// <summary>On a leg the way to the turn, in a turn the way to the next leg.</summary>
    public (bool IsTurning, double DistanceNm) GetNextChange(double alongNm)
    {
        var half = alongNm % (LengthNm / 2);
        return half < TurnNm ? (true, TurnNm - half) : (false, LengthNm / 2 - half);
    }

    /// <summary>Points for drawing, a closed line that starts at the anchor point.</summary>
    public IReadOnlyList<(double LatitudeDeg, double LongitudeDeg)> GetOutline()
    {
        const int Steps = 12;
        var points = new List<(double, double)>(2 * (Steps + 1));
        foreach (var start in new[] { 0, LengthNm / 2 })
            for (var step = 0; step <= Steps; step++)
            {
                // The end of a turn is also the start of a leg.
                var point = GetPoint(start + TurnNm * step / Steps);
                points.Add((point.LatitudeDeg, point.LongitudeDeg));
            }
        return points;
    }

    /// <summary>600000N0250000E, 6000.0N02500.0E or 60.0000 25.0000. Spaces and degree signs are allowed.</summary>
    public static bool TryParsePosition(string? text, out double latitudeDeg, out double longitudeDeg)
    {
        (latitudeDeg, longitudeDeg) = (0, 0);
        text = text?.Trim().ToUpperInvariant() ?? string.Empty;
        if (text.Length > 60) return false;
        if (DecimalPosition().Match(text) is { Success: true } plain)
        {
            latitudeDeg = Number(plain.Groups[1].Value.Replace(',', '.'));
            longitudeDeg = Number(plain.Groups[2].Value.Replace(',', '.'));
        }
        else
        {
            var match = SexagesimalPosition().Match(Separators().Replace(text, string.Empty));
            if (!match.Success) return false;
            double Part(int group) => match.Groups[group].Success ? Number(match.Groups[group].Value) : 0;
            if (Part(2) >= 60 || Part(3) >= 60 || Part(6) >= 60 || Part(7) >= 60) return false;
            latitudeDeg = (Part(1) + Part(2) / 60 + Part(3) / 3600) * (match.Groups[4].Value == "S" ? -1 : 1);
            longitudeDeg = (Part(5) + Part(6) / 60 + Part(7) / 3600) * (match.Groups[8].Value == "W" ? -1 : 1);
        }
        return latitudeDeg is >= -85 and <= 85 && longitudeDeg is >= -180 and <= 180;
    }

    public static string FormatPosition(double latitudeDeg, double longitudeDeg)
    {
        static string Part(double degrees, string format)
        {
            var seconds = (long)System.Math.Round(System.Math.Abs(degrees) * 3600);
            return (seconds / 3600).ToString(format, CultureInfo.InvariantCulture) + (seconds / 60 % 60).ToString("00", CultureInfo.InvariantCulture) + (seconds % 60).ToString("00", CultureInfo.InvariantCulture);
        }
        return $"{Part(latitudeDeg, "00")}{(latitudeDeg < 0 ? "S" : "N")}{Part(longitudeDeg, "000")}{(longitudeDeg < 0 ? "W" : "E")}";
    }

    private static double Number(string text) => double.Parse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
    private static double ToDegrees(double radians) => radians * 180 / System.Math.PI;
    private static double ClampTurn(double angle) => angle < -System.Math.PI / 2 ? System.Math.PI : System.Math.Max(0, angle);

    [GeneratedRegex(@"^(-?[0-9]{1,2}[.,][0-9]+)[ ,;]+(-?[0-9]{1,3}[.,][0-9]+)$")]
    private static partial Regex DecimalPosition();
    [GeneratedRegex(@"^([0-9]{2})([0-9]{2}(?:\.[0-9]+)?)([0-9]{2}(?:\.[0-9]+)?)?([NS])([0-9]{3})([0-9]{2}(?:\.[0-9]+)?)([0-9]{2}(?:\.[0-9]+)?)?([EW])$")]
    private static partial Regex SexagesimalPosition();
    [GeneratedRegex(@"[\s°'""′″:]")]
    private static partial Regex Separators();
}
