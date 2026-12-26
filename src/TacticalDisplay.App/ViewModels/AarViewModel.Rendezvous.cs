using System.Globalization;
using TacticalDisplay.App.TacticalLink;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App.ViewModels;

/// <summary>A place on the map.</summary>
public sealed record AarMapPoint(double LatitudeDeg, double LongitudeDeg);

/// <summary>The way to the tanker, before the receiver is cleared astern.</summary>
public sealed partial class AarViewModel
{
    /// <summary>The receiver's air-to-air TACAN. There is no guidance beside it, only the altitude difference.</summary>
    public bool ShowTacan { get; private set; }
    /// <summary>The channel this aircraft would use. It is for the radio: the simulator's own TACAN does not receive it.</summary>
    public string TacanChannel { get; private set; } = string.Empty;
    /// <summary>Four digits for the drums of the indicator, the last one is tenths.</summary>
    public string TacanMiles { get; private set; } = string.Empty;
    /// <summary>The nose of the aircraft on the compass card.</summary>
    public double TacanCardDeg { get; private set; }
    /// <summary>The tanker from the nose, clockwise. Null without a signal.</summary>
    public double? TacanNeedleDeg { get; private set; }
    /// <summary>The track of the tanker, as on the compass card. The course arrow follows it, so nobody sets it.</summary>
    public int TacanCourse { get; private set; } = 360;
    /// <summary>How far the track of the tanker is to the right, seen along the track, in degrees. Null without a signal.</summary>
    public double? TacanDeviationDeg { get; private set; }
    /// <summary>True behind the tanker, false in front of it. Null without a signal.</summary>
    public bool? IsTacanCourseTo { get; private set; }
    private static int ToCourse(double degrees) => (int)Math.Round(GeoMath.NormalizeDegrees(degrees)) % 360 is var course and not 0 ? course : 360;

    /// <summary>The own altitude from the tanker. Empty without its position.</summary>
    public string TankerAltitude { get; private set; } = string.Empty;
    /// <summary>Less than 1000 ft below a tanker that is near.</summary>
    public bool IsTankerAltitudeWrong { get; private set; }
    /// <summary>For the tanker: when the receiver of this refueling arrives.</summary>
    public string ArrivalText { get; private set; } = string.Empty;

    private void UpdateRendezvous(AarOperationState? operation, DateTimeOffset now)
    {
        var own = _ownship();
        ShowTacan = false;
        TacanChannel = TankerAltitude = ArrivalText = string.Empty;
        TacanNeedleDeg = TacanDeviationDeg = null;
        IsTacanCourseTo = null;
        IsTankerAltitudeWrong = false;
        // After that, the crews fly by eye.
        var isJoining = operation is null || operation.Slot == "CommittedNext" || operation.Phase == AarOperationPhase.Accepted;
        if (ShowTankerSide)
        {
            TacanChannel = _link.LocalParticipantId is { } self ? $"{AarRendezvous.GetChannels(self).Tanker}Y" : string.Empty;
            if (isJoining && operation?.ReceiverParticipantId is { } receiver) ArrivalText = DescribeArrival(receiver, now);
            foreach (var request in _pendingRequests)
                request.RangeText = _client.State.PendingQueue.FirstOrDefault(entry => entry.RequestId == request.RequestId)?.ReceiverParticipantId is { } id ? GetApproachText(id, now) : string.Empty;
            foreach (var option in _availableReceivers) option.RangeText = GetApproachText(option.ParticipantId, now);
            return;
        }

        var tankerId = FindOwnTankerId(operation);
        if (!_settings.TankerGuidance || !isJoining || tankerId is null || !_isReceiverCapable() || own is null) return;
        ShowTacan = true;
        TacanChannel = $"{AarRendezvous.GetChannels(tankerId).Receiver}Y";
        TacanCardDeg = GeoMath.NormalizeDegrees(own.HeadingDeg - Variation(own));
        var tanker = FindTelemetry(tankerId);
        if (tanker is null || AarRendezvous.Calculate(AarMover.From(own), AarMover.From(tanker), now, FindTrack(tankerId)) is not { } way)
        {
            TacanMiles = string.Empty;
            return;
        }

        // The signal comes from the tanker itself and is measured straight through the air.
        TacanMiles = Math.Min(9999, Math.Round(Math.Sqrt(way.DistanceNm * way.DistanceNm + Math.Pow(way.HeightAboveTankerFt / 6076.12, 2)) * 10)).ToString("0000", CultureInfo.InvariantCulture);
        TacanNeedleDeg = GeoMath.NormalizeDegrees(way.BearingToTankerDeg - own.HeadingDeg);
        // The bar is the tanker's line of flight: in the center, this aircraft is right behind it. The own heading does not move it.
        var course = tanker.GroundTrackDeg ?? tanker.HeadingDeg ?? way.BearingToTankerDeg;
        TacanCourse = ToCourse(course - Variation(own));
        var fromCourse = GeoMath.SignedRelativeBearingDeg(course, way.BearingToTankerDeg);
        IsTacanCourseTo = Math.Abs(fromCourse) < 90;
        TacanDeviationDeg = IsTacanCourseTo.Value ? fromCourse : Math.Sign(fromCourse) * (180 - Math.Abs(fromCourse));
        var height = Math.Round(way.HeightAboveTankerFt / 100) * 100;
        TankerAltitude = height == 0 ? "SAME ALTITUDE AS TANKER" : FormattableString.Invariant($"{Math.Abs(height):0} FT {(height < 0 ? "BELOW" : "ABOVE")} TANKER");
        IsTankerAltitudeWrong = way.State != AarRendezvousState.InPosition && way.DistanceNm < 10 && height > -(AarRendezvous.JoinDepthFt - 100);
    }

    /// <summary>Fuel moves between this aircraft and another one.</summary>
    public bool IsFuelMoving => OpenOperations.Any(operation => operation.Slot == "Active" && operation.Phase is AarOperationPhase.Contact or AarOperationPhase.Refueling or AarOperationPhase.Suspended or AarOperationPhase.Disconnecting);

    /// <summary>
    /// The way to a tanker for bingo fuel. It is longer than the distance when the tanker flies away. The way is null when the tanker cannot be caught;
    /// the whole result is null without its position.
    /// </summary>
    internal (double DistanceNm, double CourseDeg, double? WayNm)? FindWayToTanker(string participantId, DateTimeOffset now)
    {
        if (_ownship() is not { } own || FindTelemetry(participantId) is not { } tanker ||
            AarRendezvous.Calculate(AarMover.From(own), AarMover.From(tanker), now, FindTrack(participantId)) is not { } way) return null;
        return way.State switch
        {
            AarRendezvousState.Joining => (way.DistanceNm, way.CourseDeg!.Value, way.TimeSeconds!.Value / 3600 * own.SpeedKt!.Value),
            AarRendezvousState.NoSolution when own.SpeedKt >= 60 => (way.DistanceNm, way.BearingToTankerDeg, null),
            _ => (way.DistanceNm, way.BearingToTankerDeg, way.DistanceNm)
        };
    }

    private TacticalTelemetry? FindTelemetry(string participantId) => _link.NearbyPeers.FirstOrDefault(peer => peer.ParticipantId == participantId)?.LatestTelemetry;

    private AarRendezvous? FindApproach(string receiverId, DateTimeOffset now) =>
        _ownship() is { } own && FindTelemetry(receiverId) is { } receiver ? AarRendezvous.Calculate(AarMover.From(receiver), AarMover.From(own), now, HasOwnTrack ? _track : null) : null;

    private string DescribeArrival(string receiverId, DateTimeOffset now) => FindApproach(receiverId, now) switch
    {
        { State: AarRendezvousState.Joining, IsReceiverInbound: true, TimeSeconds: { } time } => $"ARRIVES IN {FormatTime(time)}",
        { State: AarRendezvousState.InPosition } => "BEHIND YOU",
        { State: AarRendezvousState.Overrun } => "OVERRUN - KEEP YOUR HEADING",
        { } => "NOT INBOUND",
        null => string.Empty
    };

    /// <summary>Distance and, when the receiver is on its way, the time.</summary>
    private string GetApproachText(string receiverId, DateTimeOffset now)
    {
        var approach = FindApproach(receiverId, now);
        var distance = AarPanelText.FormatDistance(approach?.DistanceNm);
        return approach is { State: AarRendezvousState.Joining, IsReceiverInbound: true, TimeSeconds: { } time } ? $"{distance} · {FormatTime(time)}" : distance;
    }

    private bool IsMagnetic(OwnshipState own) => _settings.DirectionReferenceMode == DirectionReferenceMode.Magnetic && own.MagneticVariationDeg.HasValue;
    private double Variation(OwnshipState own) => IsMagnetic(own) ? own.MagneticVariationDeg!.Value : 0;
    private static string FormatTime(double seconds) => string.Create(CultureInfo.InvariantCulture, $"{(int)seconds / 60}:{(int)seconds % 60:00}");
}
