namespace TacticalLink.Server.Aar;

public sealed record AarPose(
    DateTimeOffset TimestampUtc,
    double LatitudeDeg,
    double LongitudeDeg,
    double AltitudeMeters,
    double HeadingDeg,
    double VelocityNorthMps,
    double VelocityEastMps,
    double VelocityDownMps);

public sealed record AarContactConfiguration(
    double MinimumBehindMeters = 12,
    double MaximumBehindMeters = 160,
    double MaximumCaptureLateralMeters = 18,
    double MinimumBelowMeters = 2,
    double MaximumBelowMeters = 32,
    double MaximumCaptureRelativeSpeedMps = 4,
    double ReleaseMaximumBehindMeters = 210,
    double ReleaseMaximumLateralMeters = 28,
    double ReleaseMaximumBelowMeters = 48,
    double ReleaseMaximumRelativeSpeedMps = 7,
    TimeSpan? CaptureDebounce = null,
    TimeSpan? ReleaseDebounce = null,
    TimeSpan? MaximumPoseAge = null,
    TimeSpan? MaximumAlignmentGap = null,
    double MinimumCaptureLateralMeters = 0,
    double ReleaseMinimumLateralMeters = 0,
    int LateralSide = 0,
    double ReleaseMinimumBelowMeters = 0)
{
    /// <summary>The distance to the side: to the left (-1) or to the right (1) of the tanker, or to either side (0).</summary>
    public double ToSide(double lateralMeters) => LateralSide == 0 ? Math.Abs(lateralMeters) : LateralSide * lateralMeters;
    public TimeSpan EffectiveCaptureDebounce => CaptureDebounce ?? TimeSpan.FromSeconds(1);
    public TimeSpan EffectiveReleaseDebounce => ReleaseDebounce ?? TimeSpan.FromMilliseconds(250);
    public TimeSpan EffectiveMaximumPoseAge => MaximumPoseAge ?? TimeSpan.FromMilliseconds(750);
    public TimeSpan EffectiveMaximumAlignmentGap => MaximumAlignmentGap ?? TimeSpan.FromMilliseconds(200);
}

/// <summary>
/// The contact area of each place behind the tanker. The areas are around the hoses and the boom of the A330 MRTT and KC-135R add-ons
/// for MSFS. In the A330 model, a wing drogue is 35 m behind, 19.7 m to the side, and 4 m below the reference point, and the tip of the
/// boom is 38 m behind and 9 m below. The length stays generous, because a receiver flies by the picture of the tanker in its own
/// simulator, and that picture can be late.
/// </summary>
internal static class AarContactAreas
{
    /// <summary>How much longer, wider, and deeper the boom area is than the general one.</summary>
    private const double BoomScale = 1.25;
    /// <summary>Just inside the wing hoses, which are 19.7 m to the side.</summary>
    private const double InsideWingHosesMeters = 18;

    /// <summary>A hose is outside the area of every other place, so a receiver behind the wrong hose gets no contact.</summary>
    public static AarContactConfiguration ForStation(AarContactConfiguration general, string station, bool tankerHasWingHoses) => station switch
    {
        AarStations.Left or AarStations.Right => ForWingHose(general) with
        {
            LateralSide = station == AarStations.Left ? -1 : 1,
            MinimumCaptureLateralMeters = 10,
            MaximumCaptureLateralMeters = 28,
            ReleaseMinimumLateralMeters = 4,
            ReleaseMaximumLateralMeters = 36
        },
        AarStations.Boom => ForBoom(tankerHasWingHoses ? BetweenWingHoses(general) : general, tankerHasWingHoses),
        _ when tankerHasWingHoses => BetweenWingHoses(general),
        _ => general
    };

    /// <summary>A boom reaches the receiver, so the receiver does not have to hold as exact a position as behind a hose.</summary>
    public static AarContactConfiguration ForBoom(AarContactConfiguration area, bool tankerHasWingHoses) => area with
    {
        MaximumBehindMeters = area.MaximumBehindMeters * BoomScale,
        ReleaseMaximumBehindMeters = area.ReleaseMaximumBehindMeters * BoomScale,
        MaximumCaptureLateralMeters = Math.Min(area.MaximumCaptureLateralMeters * BoomScale, tankerHasWingHoses ? InsideWingHosesMeters : double.MaxValue),
        ReleaseMaximumLateralMeters = area.ReleaseMaximumLateralMeters * BoomScale,
        MinimumBelowMeters = Math.Min(area.MinimumBelowMeters, 0),
        ReleaseMinimumBelowMeters = Math.Min(area.ReleaseMinimumBelowMeters, -4),
        MaximumBelowMeters = area.MaximumBelowMeters * BoomScale,
        ReleaseMaximumBelowMeters = area.ReleaseMaximumBelowMeters * BoomScale
    };

    private static AarContactConfiguration BetweenWingHoses(AarContactConfiguration general) =>
        general with { MaximumCaptureLateralMeters = 9, ReleaseMaximumLateralMeters = 14 };

    /// <summary>
    /// For a tanker app that does not tell which hose is in use. A wing hose is far from the middle of the tanker and hangs only a
    /// little below it, so its receiver can be almost level with the tanker.
    /// </summary>
    public static AarContactConfiguration ForWingHose(AarContactConfiguration general) => general with
    {
        MinimumBelowMeters = Math.Min(general.MinimumBelowMeters, -2),
        ReleaseMinimumBelowMeters = Math.Min(general.ReleaseMinimumBelowMeters, -6),
        MaximumCaptureLateralMeters = Math.Max(general.MaximumCaptureLateralMeters, 28),
        ReleaseMaximumLateralMeters = Math.Max(general.ReleaseMaximumLateralMeters, 36)
    };
}

public readonly record struct AarRelativePosition(double BehindMeters, double LateralMeters, double BelowMeters, double RelativeSpeedMps);

public static class AarContactGeometry
{
    private const double Wgs84SemiMajorMeters = 6_378_137.0;
    private const double Wgs84EccentricitySquared = 6.69437999014e-3;

    public static bool TryMeasure(AarPose tanker, AarPose receiver, AarContactConfiguration configuration, DateTimeOffset evaluationTime, out AarRelativePosition relative)
    {
        relative = default;
        if (!IsValid(tanker) || !IsValid(receiver) ||
            evaluationTime - tanker.TimestampUtc > configuration.EffectiveMaximumPoseAge ||
            evaluationTime - receiver.TimestampUtc > configuration.EffectiveMaximumPoseAge ||
            Math.Abs((tanker.TimestampUtc - receiver.TimestampUtc).TotalMilliseconds) > configuration.EffectiveMaximumAlignmentGap.TotalMilliseconds)
            return false;

        var t = ToEcef(tanker);
        var r = ToEcef(receiver);
        var dx = r.X - t.X;
        var dy = r.Y - t.Y;
        var dz = r.Z - t.Z;
        var lat = DegreesToRadians(tanker.LatitudeDeg);
        var lon = DegreesToRadians(tanker.LongitudeDeg);
        var east = -Math.Sin(lon) * dx + Math.Cos(lon) * dy;
        var north = -Math.Sin(lat) * Math.Cos(lon) * dx - Math.Sin(lat) * Math.Sin(lon) * dy + Math.Cos(lat) * dz;
        var up = Math.Cos(lat) * Math.Cos(lon) * dx + Math.Cos(lat) * Math.Sin(lon) * dy + Math.Sin(lat) * dz;
        var heading = DegreesToRadians(tanker.HeadingDeg);
        var forward = north * Math.Cos(heading) + east * Math.Sin(heading);
        var right = east * Math.Cos(heading) - north * Math.Sin(heading);
        var relativeNorth = receiver.VelocityNorthMps - tanker.VelocityNorthMps;
        var relativeEast = receiver.VelocityEastMps - tanker.VelocityEastMps;
        var relativeDown = receiver.VelocityDownMps - tanker.VelocityDownMps;
        relative = new AarRelativePosition(-forward, right, -up,
            Math.Sqrt(relativeNorth * relativeNorth + relativeEast * relativeEast + relativeDown * relativeDown));
        return true;
    }

    public static bool IsInsideCapture(AarRelativePosition relative, AarContactConfiguration configuration) =>
        relative.BehindMeters >= configuration.MinimumBehindMeters && relative.BehindMeters <= configuration.MaximumBehindMeters &&
        configuration.ToSide(relative.LateralMeters) >= configuration.MinimumCaptureLateralMeters && configuration.ToSide(relative.LateralMeters) <= configuration.MaximumCaptureLateralMeters &&
        relative.BelowMeters >= configuration.MinimumBelowMeters && relative.BelowMeters <= configuration.MaximumBelowMeters &&
        relative.RelativeSpeedMps <= configuration.MaximumCaptureRelativeSpeedMps;

    public static bool IsInsideRelease(AarRelativePosition relative, AarContactConfiguration configuration) =>
        relative.BehindMeters >= configuration.MinimumBehindMeters * 0.5 && relative.BehindMeters <= configuration.ReleaseMaximumBehindMeters &&
        configuration.ToSide(relative.LateralMeters) >= configuration.ReleaseMinimumLateralMeters && configuration.ToSide(relative.LateralMeters) <= configuration.ReleaseMaximumLateralMeters &&
        relative.BelowMeters >= configuration.ReleaseMinimumBelowMeters && relative.BelowMeters <= configuration.ReleaseMaximumBelowMeters &&
        relative.RelativeSpeedMps <= configuration.ReleaseMaximumRelativeSpeedMps;

    public static AarPose InterpolatePose(AarPose first, AarPose second, DateTimeOffset timestamp)
    {
        if (second.TimestampUtc <= first.TimestampUtc || timestamp < first.TimestampUtc || timestamp > second.TimestampUtc)
            throw new ArgumentOutOfRangeException(nameof(timestamp));
        var amount = (timestamp - first.TimestampUtc).TotalSeconds / (second.TimestampUtc - first.TimestampUtc).TotalSeconds;
        static double Lerp(double a, double b, double t) => a + ((b - a) * t);
        var headingDelta = ((second.HeadingDeg - first.HeadingDeg + 540) % 360) - 180;
        return new AarPose(timestamp,
            Lerp(first.LatitudeDeg, second.LatitudeDeg, amount),
            Lerp(first.LongitudeDeg, second.LongitudeDeg, amount),
            Lerp(first.AltitudeMeters, second.AltitudeMeters, amount),
            (first.HeadingDeg + headingDelta * amount + 360) % 360,
            Lerp(first.VelocityNorthMps, second.VelocityNorthMps, amount),
            Lerp(first.VelocityEastMps, second.VelocityEastMps, amount),
            Lerp(first.VelocityDownMps, second.VelocityDownMps, amount));
    }

    private static bool IsValid(AarPose pose) =>
        double.IsFinite(pose.LatitudeDeg) && pose.LatitudeDeg is >= -90 and <= 90 &&
        double.IsFinite(pose.LongitudeDeg) && pose.LongitudeDeg is >= -180 and <= 180 &&
        double.IsFinite(pose.AltitudeMeters) && pose.AltitudeMeters is >= -1000 and <= 100000 &&
        double.IsFinite(pose.HeadingDeg) && pose.HeadingDeg is >= 0 and < 360 &&
        double.IsFinite(pose.VelocityNorthMps) && double.IsFinite(pose.VelocityEastMps) && double.IsFinite(pose.VelocityDownMps);

    private static (double X, double Y, double Z) ToEcef(AarPose pose)
    {
        var lat = DegreesToRadians(pose.LatitudeDeg);
        var lon = DegreesToRadians(pose.LongitudeDeg);
        var sinLat = Math.Sin(lat);
        var cosLat = Math.Cos(lat);
        var radius = Wgs84SemiMajorMeters / Math.Sqrt(1 - Wgs84EccentricitySquared * sinLat * sinLat);
        return (
            (radius + pose.AltitudeMeters) * cosLat * Math.Cos(lon),
            (radius + pose.AltitudeMeters) * cosLat * Math.Sin(lon),
            (radius * (1 - Wgs84EccentricitySquared) + pose.AltitudeMeters) * sinLat);
    }

    private static double DegreesToRadians(double degrees) => degrees * (Math.PI / 180.0);
}
