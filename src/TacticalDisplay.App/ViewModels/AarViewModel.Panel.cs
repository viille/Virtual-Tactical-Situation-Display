using System.Diagnostics;
using TacticalDisplay.App.Commands;
using TacticalDisplay.App.TacticalLink;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App.ViewModels;

/// <summary>What the refueling panel beside the radar shows.</summary>
public sealed partial class AarViewModel
{
    private static readonly TimeSpan EndNotice = TimeSpan.FromSeconds(15);

    private readonly Dictionary<string, AarRateMeter> _rateMeters = new(StringComparer.Ordinal);
    private AarOperationState? _shownOperation;
    private AarOperationState? _ended;
    private DateTimeOffset _endShownUntil;
    private bool _endedAsTanker;
    private string _endedReceiver = string.Empty;
    private bool _useDryHookup;

    public RelayCommand PanelStepCommand { get; private set; } = null!;

    /// <summary>The role that decides which panel is shown. A joined tanker leads, also when its aircraft could receive.</summary>
    public bool ShowTankerSide => _client.IsTankerJoined;
    public bool ShowReceiverSide => !ShowTankerSide;
    public bool HasShownOperation => _shownOperation is not null;
    public bool ShowRequestForm => ShowReceiverSide && _shownOperation is null;
    public bool ShowFuelFigures => _shownOperation is { TransferMode: global::TacticalDisplay.App.TacticalLink.AarTransferMode.Fuel };
    public bool ShowTankerFuelPlan => ShowTankerSide && ShowFuelFigures;
    /// <summary>The server allows the change only before contact.</summary>
    public bool CanChangeOperationMode => ShowTankerSide && _shownOperation?.Phase is AarOperationPhase.Accepted or AarOperationPhase.Astern;
    public bool ShowPanelStep => ShowTankerSide || _shownOperation is { Slot: "Active" } || HasOwnAarPendingRequest;

    /// <summary>For new requests. A refueling that has started has its own mode.</summary>
    public bool UseDryHookup
    {
        get => _useDryHookup;
        set
        {
            if (_useDryHookup == value) return;
            _useDryHookup = value;
            Raise();
            Raise(nameof(UseFuel));
            Raise(nameof(RequestButtonText));
        }
    }

    public bool UseFuel { get => !UseDryHookup; set => UseDryHookup = !value; }
    public string RequestButtonText => UseDryHookup ? "REQUEST DRY-HOOKUP" : "REQUEST REFUEL";
    private string RequestMode => UseDryHookup ? "DryHookup" : "Fuel";
    public string OperationModeButtonText => ShowFuelFigures ? "CHANGE TO DRY-HOOKUP" : "CHANGE TO FUEL";
    public bool IsDryOperation => HasShownOperation && !ShowFuelFigures;

    public string PartnerTitle { get; private set; } = string.Empty;
    public string PartnerDetail { get; private set; } = string.Empty;
    public string GiveLeftText { get; private set; } = string.Empty;
    public string SignalTitle { get; private set; } = string.Empty;
    public string SignalDetail { get; private set; } = string.Empty;
    /// <summary>What to say on the radio now.</summary>
    public string CallText { get; private set; } = string.Empty;
    public AarLight SignalLight { get; private set; }
    public bool IsSignalFlashing { get; private set; }
    public string FuelMovedText { get; private set; } = "0";
    public string FuelMovedLabel => ShowTankerSide ? "OFFLOADED" : "RECEIVED";
    public string FuelRateText { get; private set; } = "0";
    public string FuelThirdText { get; private set; } = "---";
    public string FuelThirdLabel => ShowTankerSide ? "PLANNED" : "SPACE LEFT";
    public double FuelProgress { get; private set; }
    public string PanelStepText { get; private set; } = string.Empty;
    /// <summary>The refueling or the request that the large button is for.</summary>
    internal string? PanelStepId => _shownOperation?.OperationId ?? (ShowReceiverSide ? _ownPendingRequestId : SelectedAarRequest?.RequestId);
    private string? _panelStep;
    private long _panelStepChangedAt;
    /// <summary>The large button takes the refueling further. Stopping the fuel, disconnecting, and cancelling need the button itself.</summary>
    public bool IsPanelStepForward => _panelStep is "ACCEPT" or "CLEAR_ASTERN" or "CLEAR_CONTACT" or "START_TRANSFER" or "RECONCILE" or "SET_AVAILABLE";

    private AarOperationState? FindShownOperation(AarState state) => HasSeveralReceivers ? FindSelectedOperation() : state.ActiveOperation ??
        (_client.IsTankerJoined ? null : state.Operations.Values.FirstOrDefault(operation => operation.Slot == "CommittedNext" && !AarState.IsTerminal(operation.Phase)));

    private void CreatePanelCommands() => PanelStepCommand = Command(RunPanelStepAsync, () => _panelStep is not null && _isConnected());

    /// <summary>The refueling is over at once, but both crews must still see a breakaway and where the receiver goes.</summary>
    private void RememberEnd(AarState state, DateTimeOffset now)
    {
        if (_shownOperation is not { } previous || !state.Operations.TryGetValue(previous.OperationId, out var current) || current.Phase is not (AarOperationPhase.Breakaway or AarOperationPhase.Complete)) return;
        _ended = current;
        _endedReceiver = _client.IsTankerJoined ? PartnerTitle : _link.LocalCallsign ?? string.Empty;
        _endedAsTanker = _client.IsTankerJoined;
        _endShownUntil = now + EndNotice;
    }

    private void UpdatePanel()
    {
        var now = DateTimeOffset.UtcNow;
        var operation = _shownOperation = FindShownOperation(_client.State);
        if (HasSeveralReceivers && _activeOperationId != operation?.OperationId)
        {
            UpdateSelection(_client.State);
            RaiseOperationCommandStates();
        }
        var isTanker = ShowTankerSide;
        var partnerId = operation is null && !HasOwnAarPendingRequest ? null
            : isTanker ? operation?.ReceiverParticipantId
            : _client.State.OwnTankerParticipantId;
        var partner = partnerId is null ? null : _link.NearbyPeers.FirstOrDefault(peer => peer.ParticipantId == partnerId);
        var position = partner?.LatestTelemetry is { } telemetry && _ownship() is { } own ? AarPanelText.Measure(own, telemetry, now) : null;
        PartnerTitle = operation is null && partner is null ? string.Empty : partner?.Callsign ?? (isTanker ? "RECEIVER" : "TANKER");
        PartnerDetail = PartnerTitle.Length == 0 ? string.Empty : string.Join(" · ", new[]
        {
            partner?.AircraftType, AarPanelText.FormatDistance(position?.DistanceNm), AarPanelText.FormatClosure(position?.ClosureKt)
        }.Where(text => !string.IsNullOrEmpty(text)));

        GiveLeftText = _client.State.FuelSummary is { CurrentFuelKg: { } current, ProtectedReserveKg: { } reserve }
            ? $"{FormatAmount(Math.Max(0, current - reserve))} {_unit}"
            : "---";

        var moved = operation is null ? 0 : isTanker ? operation.TransferredKg : _fuelCoordinator.GetWatermark(operation.OperationId);
        var signal = !_isConnected() && operation is not null ? new AarSignal(AarLight.Red, true, "NO CONNECTION", "Move clear. Commands do not reach the other crew.")
            : operation is not null ? AarPanelText.GetSignal(operation, isTanker, moved > 0, isTanker ? PartnerTitle : _link.LocalCallsign ?? "RECEIVER")
            : _ended is { } last && now < _endShownUntil ? AarPanelText.GetSignal(last, _endedAsTanker, false, _endedReceiver)
            : HasOwnAarPendingRequest && _client.State.OwnQueuePosition is { } place ? GetQueueSignal(place)
            : HasOwnAarPendingRequest ? new AarSignal(AarLight.None, false, "REQUEST SENT", "Waiting for the tanker's answer")
            : isTanker ? new AarSignal(AarLight.None, false, _client.IsTankerAvailable ? "AVAILABLE" : "NOT AVAILABLE", _client.IsTankerAvailable ? "Receivers can send requests" : "Receivers cannot send requests")
            : new AarSignal(AarLight.None, false, "NO REFUELING", "Choose a tanker below");
        (SignalLight, IsSignalFlashing, SignalTitle, SignalDetail, var call) = signal;
        // The one that leaves is sent to the right side before the next one is called in.
        if (isTanker && operation?.Phase == AarOperationPhase.Accepted && _ended?.Phase == AarOperationPhase.Complete && now < _endShownUntil)
            call = AarPanelText.GetSignal(_ended, true, false, _endedReceiver).Call;
        CallText = call ?? string.Empty;

        FuelMovedText = FormatAmount(moved);
        FuelRateText = FormatAmount(MeasureRate(operation, isTanker, now) * 60);
        double? third = isTanker ? operation?.PlannedKg : _fuelAdapter()?.ReadFuel() is { } reading ? Math.Max(0, reading.CapacityKg - reading.CurrentFuelKg) : null;
        FuelThirdText = third is { } kg ? FormatAmount(kg) : "---";
        FuelProgress = isTanker && operation is { PlannedKg: > 0 } ? Math.Clamp(moved / operation.PlannedKg, 0, 1) : 0;

        UpdateStations(operation, now);
        var step = GetPanelStep(operation);
        if (HasSeveralReceivers && operation is not null && step.Command is not null) step = step with { Text = $"{step.Text} {PartnerTitle}" };
        if (PanelStepText != step.Text) _panelStepChangedAt = Stopwatch.GetTimestamp();
        PanelStepText = step.Text;
        _panelStep = step.Command is { } command && (operation is null || CanRunOperationCommand(command)) ? step.Command : null;
        if (step.Command == "START_TRANSFER" && _panelStep is null && _isConnected()) SignalDetail = "Fuel link to the simulator is not ready. See AAR BRIDGE in the status bar.";
        foreach (var option in _availableTankers) option.RangeText = GetRangeText(option.ParticipantId, now);
        UpdateRendezvous(operation, now);
        UpdateTracks(operation, now);
        UpdateMarks(now);

        foreach (var name in PanelProperties) Raise(name);
        PanelStepCommand.RaiseCanExecuteChanged();
    }

    /// <summary>All refuelings are measured, so that the rate is right at once when the tanker looks at another receiver.</summary>
    private double MeasureRate(AarOperationState? shown, bool isTanker, DateTimeOffset now)
    {
        var rate = 0d;
        var open = OpenOperations;
        foreach (var id in _rateMeters.Keys.Where(id => open.All(operation => operation.OperationId != id)).ToArray()) _rateMeters.Remove(id);
        foreach (var operation in open.Where(operation => operation.Phase == AarOperationPhase.Refueling))
        {
            if (!_rateMeters.TryGetValue(operation.OperationId, out var meter)) _rateMeters[operation.OperationId] = meter = new();
            var measured = meter.Update(operation.OperationId, isTanker ? operation.TransferredKg : _fuelCoordinator.GetWatermark(operation.OperationId), now);
            if (operation.OperationId == shown?.OperationId) rate = measured;
        }
        return rate;
    }

    private AarStep GetPanelStep(AarOperationState? operation)
    {
        if (ShowReceiverSide) return operation is null ? new("CANCEL REQUEST", HasOwnAarPendingRequest ? "CANCEL_REQUEST" : null) : new("DISCONNECT", "DISCONNECT");
        if (operation is not null) return AarPanelText.GetTankerStep(operation);
        if (HasSeveralReceivers && SelectedAarRequest is { } next)
            return FindStationFor(next.RequestId) is { } place ? new($"CALL {next.Callsign} TO {AarPanelText.GetShortStation(place)}", "ACCEPT") : new("NO FREE PLACE", null);
        if (SelectedAarRequest is { } request) return new($"ACCEPT {request.Callsign}", "ACCEPT");
        return _client.IsTankerAvailable ? new("WAIT FOR REQUESTS", null) : new("SET AVAILABLE", "SET_AVAILABLE");
    }

    // A double click must not give the next clearance too.
    private Task RunPanelStepAsync() => Stopwatch.GetElapsedTime(_panelStepChangedAt) < TimeSpan.FromMilliseconds(700) ? Task.CompletedTask : _panelStep switch
    {
        "ACCEPT" => RespondAsync(true),
        "SET_AVAILABLE" => ToggleAvailabilityAsync(),
        "CANCEL_REQUEST" => CancelRequestAsync(),
        { } kind => SendOperationCommandAsync(kind),
        null => Task.CompletedTask
    };

    private string GetRangeText(string participantId, DateTimeOffset now) =>
        AarPanelText.FormatDistance(_link.NearbyPeers.FirstOrDefault(peer => peer.ParticipantId == participantId)?.LatestTelemetry is { } telemetry && _ownship() is { } own
            ? AarPanelText.Measure(own, telemetry, now)?.DistanceNm : null);

    private static readonly string[] PanelProperties =
    [
        nameof(ShowTankerSide),
        nameof(ShowReceiverSide),
        nameof(HasShownOperation),
        nameof(ShowRequestForm),
        nameof(ShowFuelFigures),
        nameof(ShowTankerFuelPlan),
        nameof(CanChangeOperationMode),
        nameof(ShowPanelStep),
        nameof(OperationModeButtonText),
        nameof(IsDryOperation),
        nameof(PartnerTitle),
        nameof(PartnerDetail),
        nameof(GiveLeftText),
        nameof(SignalTitle),
        nameof(SignalDetail),
        nameof(CallText),
        nameof(SignalLight),
        nameof(IsSignalFlashing),
        nameof(FuelMovedText),
        nameof(FuelMovedLabel),
        nameof(FuelRateText),
        nameof(FuelThirdText),
        nameof(FuelThirdLabel),
        nameof(FuelProgress),
        nameof(PanelStepText),
        nameof(Stations),
        nameof(ShowStations),
        nameof(StationText),
        nameof(QueueTitle),
        nameof(AcceptText),
        nameof(CanAcceptRequest),
        nameof(BackToQueueText),
        nameof(BreakawayText),
        nameof(HoldText),
        nameof(DisconnectText),
        nameof(BreakawayOneText),
        nameof(ShowBreakawayOne),
        nameof(MoveStationText),
        nameof(CanMoveStation),
        nameof(ShowTacan),
        nameof(TacanChannel),
        nameof(TacanMiles),
        nameof(TacanCardDeg),
        nameof(TacanNeedleDeg),
        nameof(TacanCourse),
        nameof(TacanDeviationDeg),
        nameof(IsTacanCourseTo),
        nameof(TankerAltitude),
        nameof(IsTankerAltitudeWrong),
        nameof(ArrivalText),
        nameof(HasOwnTrack),
        nameof(TrackText),
        nameof(TrackCourseLabel),
        nameof(Tracks),
        nameof(Marks)
    ];
}
