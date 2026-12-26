using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.TacticalLink;

public enum AarRendezvousState { NoSolution, Joining, InPosition, Overrun }

/// <summary>The way to the join point, seen from the receiver. All directions are true.</summary>
/// <param name="HeightAboveTankerFt">Negative below the tanker.</param>
/// <param name="IsReceiverInbound">The receiver already flies towards the meeting point.</param>
internal sealed record AarRendezvous(
    AarRendezvousState State,
    double DistanceNm,
    double BearingToTankerDeg,
    double? CourseDeg,
    double? TimeSeconds,
    double HeightAboveTankerFt,
    bool IsReceiverInbound,
    double? MeetLatitudeDeg,
    double? MeetLongitudeDeg)
{
    /// <summary>The manual of vFiAF: 1 NM behind the tanker and 1000 ft below it.</summary>
    private const double JoinDistanceNm = 1;
    public const double JoinDepthFt = 1000;
    private const double FlyingKt = 60;
    private const double LongestTimeSeconds = 2 * 3600;

    /// <summary>
    /// A tanker on its shared racetrack is expected to follow it. Any other tanker is expected to fly straight, so a turn changes the result.
    /// </summary>
    public static AarRendezvous? Calculate(AarMover receiver, AarMover tanker, DateTimeOffset now, TankerTrack? track = null)
    {
        if (receiver.MoveTo(now) is not { } from || tanker.MoveTo(now) is not { } to) return null;
        var distance = GeoMath.DistanceNm(from.Latitude, from.Longitude, to.Latitude, to.Longitude);
        var bearing = GeoMath.InitialBearingDeg(from.Latitude, from.Longitude, to.Latitude, to.Longitude);
        var result = new AarRendezvous(AarRendezvousState.NoSolution, distance, bearing, null, null, receiver.AltitudeFt - tanker.AltitudeFt, false, null, null);
        if (receiver.SpeedKt < FlyingKt || tanker.SpeedKt < FlyingKt) return result;

        var isSameWay = Math.Abs(GeoMath.SignedRelativeBearingDeg(tanker.TrackDeg, receiver.TrackDeg)) < 60;
        // How far the receiver is in front of the tanker. A formation position beside the wing is not an overrun.
        var ahead = distance * Math.Cos(GeoMath.SignedRelativeBearingDeg(tanker.TrackDeg, bearing + 180) * Math.PI / 180);
        if (isSameWay && distance < 3 && ahead > 0.3) return result with { State = AarRendezvousState.Overrun };
        if (isSameWay && distance <= JoinDistanceNm + 0.3) return result with { State = AarRendezvousState.InPosition };

        if (track?.Find(to.Latitude, to.Longitude, tanker.TrackDeg) is { } along)
        {
            if (FindMeeting(from, tanker.SpeedKt, track, along) is not { } time) return result;
            var meet = track.GetPoint(along + tanker.SpeedKt * time / 3600 - JoinDistanceNm);
            var course = GeoMath.InitialBearingDeg(from.Latitude, from.Longitude, meet.LatitudeDeg, meet.LongitudeDeg);
            return result with
            {
                State = AarRendezvousState.Joining,
                CourseDeg = course,
                TimeSeconds = time,
                IsReceiverInbound = Math.Abs(GeoMath.SignedRelativeBearingDeg(receiver.TrackDeg, course)) < 45,
                MeetLatitudeDeg = meet.LatitudeDeg,
                MeetLongitudeDeg = meet.LongitudeDeg
            };
        }

        var join = GeoMath.DestinationPoint(to.Latitude, to.Longitude, tanker.TrackDeg + 180, JoinDistanceNm);
        var solution = TacticalInterceptCalculator.Calculate(from.Latitude, from.Longitude, receiver.SpeedKt,
            GeoMath.DistanceNm(from.Latitude, from.Longitude, join.latitudeDeg, join.longitudeDeg),
            GeoMath.InitialBearingDeg(from.Latitude, from.Longitude, join.latitudeDeg, join.longitudeDeg), tanker.TrackDeg, tanker.SpeedKt);
        if (!solution.HasSolution || solution.TimeSeconds > LongestTimeSeconds) return result;
        return result with
        {
            State = AarRendezvousState.Joining,
            CourseDeg = solution.HeadingDeg,
            TimeSeconds = solution.TimeSeconds,
            IsReceiverInbound = Math.Abs(GeoMath.SignedRelativeBearingDeg(receiver.TrackDeg, solution.HeadingDeg)) < 45,
            MeetLatitudeDeg = solution.LatitudeDeg,
            MeetLongitudeDeg = solution.LongitudeDeg
        };
    }

    /// <summary>The first moment when the receiver can be at the join point behind a tanker that follows its track.</summary>
    private static double? FindMeeting(AarMover receiver, double tankerKt, TankerTrack track, double along)
    {
        const double Step = 10;
        bool CanReach(double seconds)
        {
            var join = track.GetPoint(along + tankerKt * seconds / 3600 - JoinDistanceNm);
            return GeoMath.DistanceNm(receiver.Latitude, receiver.Longitude, join.LatitudeDeg, join.LongitudeDeg) <= receiver.SpeedKt * seconds / 3600;
        }
        for (var late = Step; late <= LongestTimeSeconds; late += Step)
        {
            if (!CanReach(late)) continue;
            var early = late - Step;
            for (var i = 0; i < 6; i++)
            {
                var middle = (early + late) / 2;
                if (CanReach(middle)) late = middle;
                else early = middle;
            }
            return late;
        }
        return null;
    }

    /// <summary>
    /// An air-to-air pair: the two channels are 63 apart. Both crews work it out from the tanker's identity, so they get the same one.
    /// </summary>
    public static (int Tanker, int Receiver) GetChannels(string tankerParticipantId)
    {
        var hash = 2166136261u;
        foreach (var character in tankerParticipantId) hash = unchecked((hash ^ character) * 16777619u);
        var channel = 29 + (int)(hash % 35);
        return (channel, channel + 63);
    }
}

/// <summary>A position with its movement, so that samples from different moments can be compared.</summary>
internal readonly record struct AarMover(double Latitude, double Longitude, double AltitudeFt, double TrackDeg, double SpeedKt, DateTimeOffset At)
{
    public static AarMover From(OwnshipState own) => new(own.LatitudeDeg, own.LongitudeDeg, own.AltitudeFt, own.GroundTrackDeg ?? own.HeadingDeg, own.SpeedKt ?? 0, own.Timestamp);
    public static AarMover From(TacticalTelemetry other) => new(other.LatitudeDeg, other.LongitudeDeg, other.AltitudeFt, other.GroundTrackDeg ?? other.HeadingDeg ?? 0, other.SpeedKt ?? 0, other.SampleTimestampUtc);

    /// <summary>Null when the sample is too old to use.</summary>
    public AarMover? MoveTo(DateTimeOffset now)
    {
        if (now - At > TimeSpan.FromSeconds(5)) return null;
        var (latitude, longitude) = GeoMath.DestinationPoint(Latitude, Longitude, TrackDeg, SpeedKt * (now - At).TotalHours);
        return this with { Latitude = latitude, Longitude = longitude, At = now };
    }
}
