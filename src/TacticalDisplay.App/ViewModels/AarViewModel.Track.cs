using System.Globalization;
using TacticalDisplay.App.Commands;
using TacticalDisplay.App.TacticalLink;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.ViewModels;

/// <summary>A tanker track for the map. The first point is the anchor point.</summary>
public sealed record AarTrackLine(IReadOnlyList<AarMapPoint> Points, AarMapPoint LabelAt, AarMapPoint ArrowFrom, AarMapPoint ArrowTo, string Title, string Detail, bool IsOwn);

/// <summary>The racetrack of the tanker: entered by its crew, seen by everyone nearby.</summary>
public sealed partial class AarViewModel
{
    private readonly HoldingDetector _holding = new();
    private TankerTrack? _track;
    private TankerTrack? _flownTrack;
    private string? _sharedForm;
    private bool _trackTurnsRight;
    private string? _trackCourseReference;
    private string _trackAnchor = string.Empty;
    private string _trackCourse = string.Empty;
    private string _trackLeg = string.Empty;
    private string _trackWidth = string.Empty;
    private string _trackLevel = string.Empty;
    private string _trackSpeed = string.Empty;

    public RelayCommand FillTrackCommand { get; private set; } = null!;
    public RelayCommand ShareTrackCommand { get; private set; } = null!;
    public RelayCommand RemoveTrackCommand { get; private set; } = null!;
    public RelayCommand ToggleTrackSideCommand { get; private set; } = null!;

    public string TrackAnchorText { get => _trackAnchor; set => SetField(ref _trackAnchor, value); }
    /// <summary>In the same reference as the scope.</summary>
    public string TrackCourseText { get => _trackCourse; set => SetField(ref _trackCourse, value); }
    public string TrackLegText { get => _trackLeg; set => SetField(ref _trackLeg, value); }
    public string TrackWidthText { get => _trackWidth; set => SetField(ref _trackWidth, value); }
    public string TrackLevelText { get => _trackLevel; set => SetField(ref _trackLevel, value); }
    public string TrackSpeedText { get => _trackSpeed; set => SetField(ref _trackSpeed, value); }
    public string TrackCourseLabel => $"Inbound course ({_trackCourseReference ?? "T"})";
    public string TrackSideText => _trackTurnsRight ? "TURNS RIGHT" : "TURNS LEFT";
    public bool HasOwnTrack => ShowTankerSide && _track is not null;
    /// <summary>One line in the panel: the own track for the tanker, the track of the chosen tanker for the receiver.</summary>
    public string TrackText { get; private set; } = string.Empty;
    public IReadOnlyList<AarTrackLine> Tracks { get; private set; } = [];

    private string TrackForm => string.Join('|', TrackAnchorText, TrackCourseText, TrackLegText, TrackWidthText, TrackLevelText, TrackSpeedText, TrackSideText);

    /// <summary>Keeps the shared track the same as the holding that the tanker flies.</summary>
    public void OnOwnship(OwnshipState? own)
    {
        if (own is null) { _holding.Reset(); _flownTrack = null; return; }
        if (_holding.Add(own, _track?.InboundCourseDeg) is not { } flown) return;
        _flownTrack = flown;
        if (!HasOwnTrack || flown.IsCloseTo(_track!)) return;
        // Not over something that the crew is typing.
        if (TrackForm == _sharedForm) { ShowTrackInForm(flown, own); _sharedForm = TrackForm; }
        UseTrack(flown, "Track updated from your holding");
        if (_isConnected()) ObservePublish(_client.SetTrackAsync(flown.ToString(), _token), "track");
    }

    private void UseTrack(TankerTrack track, string status)
    {
        _track = track;
        _settings.AarTrack = track.ToString();
        AarStatusText = status;
        UpdatePanel();
        _stateChanged();
    }

    private void CreateTrackCommands()
    {
        FillTrackCommand = Command(() => { FillTrack(); return Task.CompletedTask; });
        ShareTrackCommand = Command(ShareTrackAsync);
        RemoveTrackCommand = Command(RemoveTrackAsync);
        ToggleTrackSideCommand = Command(() => { _trackTurnsRight = !_trackTurnsRight; Raise(nameof(TrackSideText)); return Task.CompletedTask; });
    }

    /// <summary>The holding that the aircraft is in. Without one, the anchor point here, and the inbound leg behind the aircraft.</summary>
    private void FillTrack()
    {
        if (_ownship() is not { } own) { AarStatusText = "No position from the simulator"; return; }
        if (_flownTrack?.Find(own.LatitudeDeg, own.LongitudeDeg, own.GroundTrackDeg ?? own.HeadingDeg) is not null)
        {
            ShowTrackInForm(_flownTrack, own);
            AarStatusText = "This is your holding. Press SHARE TRACK";
            return;
        }
        var speed = Math.Round((own.SpeedKt ?? 0) / 10) * 10;
        ShowTrackInForm(new TankerTrack(own.LatitudeDeg, own.LongitudeDeg, GeoMath.NormalizeDegrees(own.GroundTrackDeg ?? own.HeadingDeg),
            TryNumber(TrackLegText, out var leg) ? leg : 50, TankerTrack.GetWidthNm(speed), _trackTurnsRight, Math.Round((own.PressureAltitudeFt ?? own.AltitudeFt) / 1000) * 1000, speed), own);
        AarStatusText = "Check the track, then press SHARE TRACK";
    }

    private void ShowTrackInForm(TankerTrack track, OwnshipState own)
    {
        TrackAnchorText = TankerTrack.FormatPosition(track.AnchorLatitudeDeg, track.AnchorLongitudeDeg);
        TrackCourseText = FormatCourse(track.InboundCourseDeg - Variation(own));
        TrackLegText = track.LegNm.ToString("0.#", CultureInfo.InvariantCulture);
        TrackWidthText = track.WidthNm.ToString("0.#", CultureInfo.InvariantCulture);
        TrackLevelText = (track.AltitudeFt / 100).ToString("000", CultureInfo.InvariantCulture);
        TrackSpeedText = track.SpeedKt.ToString("0", CultureInfo.InvariantCulture);
        _trackTurnsRight = track.TurnsRight;
        Raise(nameof(TrackSideText));
    }

    private async Task ShareTrackAsync()
    {
        if (!ShowTankerSide || !_isConnected()) { AarStatusText = "Join as tanker first"; return; }
        if (!TankerTrack.TryParsePosition(TrackAnchorText, out var latitude, out var longitude)) { AarStatusText = "Enter the anchor point like 600000N0250000E"; return; }
        if (!TryNumber(TrackCourseText, out var course) || course is < 0 or > 360) { AarStatusText = "Enter the inbound course, 0 to 360"; return; }
        if (!TryNumber(TrackLegText, out var leg) || leg is < 5 or > 100) { AarStatusText = "Enter the leg length, 5 to 100 NM"; return; }
        if (!TryNumber(TrackWidthText, out var width) || width is < 2 or > 30) { AarStatusText = "Enter the distance between the legs, 2 to 30 NM"; return; }
        if (!TryNumber(TrackLevelText, out var level) || level is < 10 or > 600) { AarStatusText = "Enter the flight level, 10 to 600"; return; }
        if (!TryNumber(TrackSpeedText, out var speed) || speed is < 60 or > 700) { AarStatusText = "Enter the ground speed, 60 to 700 KT"; return; }
        if (_ownship() is { } own) course = GeoMath.NormalizeDegrees(course + Variation(own));
        // Through the text, so that this side has exactly what the others get.
        if (!TankerTrack.TryParse(new TankerTrack(latitude, longitude, course, leg, width, _trackTurnsRight, level * 100, speed).ToString(), out var track)) { AarStatusText = "Check the track"; return; }
        _sharedForm = TrackForm;
        UseTrack(track, "Sending the track");
        await _client.SetTrackAsync(track.ToString(), _token);
    }

    private async Task RemoveTrackAsync()
    {
        if (_track is null) return;
        _track = null;
        AarStatusText = "Track removed";
        UpdatePanel();
        _stateChanged();
        if (ShowTankerSide && _isConnected()) await _client.SetTrackAsync(null, _token);
    }

    /// <summary>The tanker of the request or the refueling. Without one, the tanker that the receiver has selected.</summary>
    private string? FindOwnTankerId(AarOperationState? operation) =>
        operation?.TankerParticipantId
        ?? (operation is not null || HasOwnAarPendingRequest ? _client.State.OwnTankerParticipantId : null)
        ?? SelectedAarTanker?.ParticipantId;

    private void UpdateTracks(AarOperationState? operation, DateTimeOffset now)
    {
        var own = _ownship();
        UpdateTrackForm(own);
        TrackText = string.Empty;
        var lines = new List<AarTrackLine>();
        if (HasOwnTrack)
        {
            var status = DescribeTrack(_track!, own is null ? null : AarMover.From(own), now);
            TrackText = $"{FormatLevel(_track!)} · {status}" + (_client.State.SharedTrack == _track!.ToString() ? string.Empty : "\nONLY YOU SEE THE TRACK");
            lines.Add(CreateLine(_track!, _link.LocalCallsign ?? "TANKER", status, true));
        }
        var chosen = ShowTankerSide ? null : FindOwnTankerId(operation);
        foreach (var peer in _link.NearbyPeers)
        {
            if (GetTrack(peer) is not { } track) continue;
            var status = DescribeTrack(track, peer.LatestTelemetry is { } telemetry ? AarMover.From(telemetry) : null, now);
            if (peer.ParticipantId == chosen) TrackText = $"{FormatLevel(track)} · {status}";
            if (_settings.TankerTracks) lines.Add(CreateLine(track, peer.Callsign, status, false));
        }
        if (lines.Count > 0 || Tracks.Count > 0) Tracks = lines;
    }

    private void UpdateTrackForm(OwnshipState? own)
    {
        if (own is null) return;
        var reference = IsMagnetic(own) ? "M" : "T";
        if (_trackCourseReference == reference) return;
        var isShared = TrackForm == _sharedForm;
        // The course keeps its meaning when the scope changes between true and magnetic.
        if (_trackCourseReference is not null && own.MagneticVariationDeg is { } variation && TryNumber(TrackCourseText, out var course))
            TrackCourseText = FormatCourse(course + (reference == "M" ? -variation : variation));
        else if (_trackCourseReference is null && TrackAnchorText.Length == 0 && TankerTrack.TryParse(_settings.AarTrack, out var last)) ShowTrackInForm(last, own);
        _trackCourseReference = reference;
        if (isShared) _sharedForm = TrackForm;
    }

    private static TankerTrack? GetTrack(TacticalPeer? peer) => peer is not null &&
        peer.OperationalStates.TryGetValue("tankerTrack", out var text) && TankerTrack.TryParse(text, out var track) ? track : null;

    private TankerTrack? FindTrack(string participantId) => GetTrack(_link.NearbyPeers.FirstOrDefault(peer => peer.ParticipantId == participantId));

    private static AarTrackLine CreateLine(TankerTrack track, string callsign, string status, bool isOwn)
    {
        static AarMapPoint Point((double Latitude, double Longitude, double) at) => new(at.Latitude, at.Longitude);
        var (first, second) = (track.GetPoint(-track.LegNm / 2), track.GetPoint(track.LengthNm / 2 - track.LegNm / 2));
        return new([.. track.GetOutline().Select(point => new AarMapPoint(point.LatitudeDeg, point.LongitudeDeg))],
            new((first.LatitudeDeg + second.LatitudeDeg) / 2, first.LongitudeDeg + GeoMath.SignedRelativeBearingDeg(first.LongitudeDeg, second.LongitudeDeg) / 2),
            // Away from the label in the middle.
            Point(track.GetPoint(-track.LegNm / 5 - 1)), Point(track.GetPoint(-track.LegNm / 5)), $"{callsign} {FormatLevel(track)}", status, isOwn);
    }

    internal static string DescribeTrack(TankerTrack track, AarMover? tanker, DateTimeOffset now)
    {
        if (tanker?.MoveTo(now) is not { } at) return "NO POSITION";
        if (at.SpeedKt < 60 || track.Find(at.Latitude, at.Longitude, at.TrackDeg) is not { } along) return "NOT ON TRACK";
        var next = track.GetNextChange(along);
        return $"{(next.IsTurning ? "TURNING" : "TURN IN")} {FormatTime(next.DistanceNm / at.SpeedKt * 3600)}";
    }

    private static string FormatLevel(TankerTrack track) => string.Create(CultureInfo.InvariantCulture, $"FL{track.AltitudeFt / 100:000} GS {track.SpeedKt:0}");
    private static string FormatCourse(double degrees) => ((int)Math.Round(GeoMath.NormalizeDegrees(degrees)) % 360).ToString("000", CultureInfo.InvariantCulture);
    private static bool TryNumber(string text, out double value) =>
        double.TryParse(text.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
}
