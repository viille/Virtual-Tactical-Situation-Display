using System.Globalization;
using TacticalDisplay.App.Commands;
using TacticalDisplay.App.TacticalLink;

namespace TacticalDisplay.App.ViewModels;

/// <summary>A tanker with more than one receiver: two on the wing hoses, or one on the boom.</summary>
public sealed partial class AarViewModel
{
    private string? _selectedOperationId;
    private string? _chosenStation;

    public RelayCommand BreakawayOneCommand { get; private set; } = null!;
    public RelayCommand MoveStationCommand { get; private set; } = null!;

    /// <summary>The server has agreed to several receivers. An older server answers with one at a time.</summary>
    private bool HasSeveralReceivers => ShowTankerSide && _client.State.SeveralReceivers;
    public IReadOnlyList<AarStationTile> Stations { get; private set; } = [];
    public bool ShowStations => HasSeveralReceivers && Stations.Count > 0;
    /// <summary>The boom or hose of the refueling that is shown, for both crews.</summary>
    public string StationText { get; private set; } = string.Empty;
    public string QueueTitle { get; private set; } = "QUEUE";
    public string AcceptText { get; private set; } = "ACCEPT";
    public bool CanAcceptRequest { get; private set; } = true;
    public string BackToQueueText => HasSeveralReceivers ? "BACK TO QUEUE" : "NEXT BACK TO QUEUE";
    public string BreakawayText { get; private set; } = "BREAK AWAY";
    /// <summary>With several receivers, each button says whom it is for.</summary>
    public string HoldText => "HOLD" + ReceiverSuffix;
    public string DisconnectText => "DISCONNECT" + ReceiverSuffix;
    public string BreakawayOneText => "BREAK AWAY" + ReceiverSuffix;
    public bool ShowBreakawayOne { get; private set; }
    public string MoveStationText { get; private set; } = string.Empty;
    public bool CanMoveStation => MoveStationText.Length > 0;
    private string ReceiverSuffix => HasSeveralReceivers && _shownOperation is not null ? $" {PartnerTitle}" : string.Empty;

    private AarOperationState[] OpenOperations => [.. _client.State.Operations.Values.Where(operation => !AarState.IsTerminal(operation.Phase))];

    private void CreateStationCommands()
    {
        BreakawayOneCommand = Command(() => SendOperationCommandAsync("BREAKAWAY"), () => CanRunOperationCommand("BREAKAWAY"));
        MoveStationCommand = Command(MoveStationAsync);
    }

    private string CallsignOf(string? participantId, string unknown = "RECEIVER") =>
        _link.NearbyPeers.FirstOrDefault(peer => peer.ParticipantId == participantId)?.Callsign ?? unknown;

    /// <summary>The receiver in the panel changes only when the tanker chooses another one, or some time after it has left.</summary>
    private AarOperationState? FindSelectedOperation()
    {
        var open = OpenOperations;
        if (open.FirstOrDefault(operation => operation.OperationId == _selectedOperationId) is { } selected) return selected;
        if (_ended is not null && _ended.OperationId == _selectedOperationId && DateTimeOffset.UtcNow < _endShownUntil) return null;
        _selectedOperationId = open.FirstOrDefault()?.OperationId;
        return open.FirstOrDefault();
    }

    private void UpdateSelection(AarState state)
    {
        _activeOperationId = HasSeveralReceivers ? FindSelectedOperation()?.OperationId : state.ActiveOperation?.OperationId;
        _committedNextOperationId = HasSeveralReceivers
            ? CurrentOperation is { Phase: AarOperationPhase.Accepted, TransferredKg: 0 } waiting ? waiting.OperationId : null
            : state.CommittedNext?.OperationId;
    }

    private AarOperationState? CurrentOperation => _activeOperationId is { } id ? _client.State.Operations.GetValueOrDefault(id) : null;

    internal void SelectStation(string station)
    {
        if (OpenOperations.FirstOrDefault(operation => operation.Station == station) is { } operation)
        {
            _selectedOperationId = operation.OperationId;
            UpdateSelection(_client.State);
            Raise(nameof(HasAarOperation));
            Raise(nameof(HasAarCommittedNext));
            RaiseOperationCommandStates();
        }
        else if (SelectedAarRequest is { } request)
        {
            if (GetFreeStations(request.RequestId).Contains(station)) _chosenStation = station;
            else AarStatusText = $"{request.Callsign} cannot use {AarPanelText.GetStation(station)} now";
        }
        UpdatePanel();
    }

    private IReadOnlyList<string> GetFreeStations(string requestId) => _client.State.Proposals.GetValueOrDefault(requestId) ?? [];

    /// <summary>The place that the tanker has chosen, or the first one that the server offers.</summary>
    private string? FindStationFor(string requestId)
    {
        var free = GetFreeStations(requestId);
        return _chosenStation is { } chosen && free.Contains(chosen) ? chosen : free.FirstOrDefault();
    }

    private bool IsBreakawayForAll => HasSeveralReceivers && OpenOperations.Length > 1;

    private Task BreakAwayAsync() => IsBreakawayForAll ? _client.BreakawayAllAsync(_token)
        // The only receiver, also when the panel still shows the one that has left.
        : HasSeveralReceivers && OpenOperations is [{ } only] ? _client.BreakawayAsync(only.OperationId, _token)
        : SendOperationCommandAsync("BREAKAWAY");

    private bool CanBreakAway() => !HasSeveralReceivers ? CanRunOperationCommand("BREAKAWAY")
        : _isConnected() && (OpenOperations.Length == 1 || OpenOperations.Any(operation => operation.Phase is not (AarOperationPhase.Accepted or AarOperationPhase.Unknown)));

    private async Task MoveStationAsync()
    {
        if (_isConnected() && FindOtherHose() is { } other && _activeOperationId is { } id) await _client.SetStationAsync(id, other, _token);
    }

    private string? FindOtherHose()
    {
        if (!HasSeveralReceivers || CurrentOperation is not { Phase: AarOperationPhase.Accepted or AarOperationPhase.Astern, Station: "Left" or "Right" } operation) return null;
        var other = operation.Station == "Left" ? "Right" : "Left";
        return _client.State.Stations.Any(station => station is { State: "Free" } && station.Station == other) ? other : null;
    }

    private void UpdateStations(AarOperationState? operation, DateTimeOffset now)
    {
        var state = _client.State;
        StationText = operation?.Station is { } own ? AarPanelText.GetStation(own) : string.Empty;
        QueueTitle = AarPanelText.GetQueueTitle(state.PendingQueue, kg => $"{FormatAmount(kg)} {_unit}");
        BreakawayText = IsBreakawayForAll ? "BREAK AWAY - ALL" : "BREAK AWAY";
        ShowBreakawayOne = IsBreakawayForAll && operation is not null;
        MoveStationText = FindOtherHose() is { } other ? $"MOVE TO {AarPanelText.GetShortStation(other)}" : string.Empty;
        AcceptText = "ACCEPT";
        CanAcceptRequest = true;
        if (!HasSeveralReceivers)
        {
            if (Stations.Count > 0) Stations = [];
            return;
        }

        var place = SelectedAarRequest is { } request ? FindStationFor(request.RequestId) : null;
        CanAcceptRequest = place is not null;
        AcceptText = place is not null ? $"CALL TO {AarPanelText.GetShortStation(place)}" : SelectedAarRequest is null ? "CALL" : "HAS TO WAIT";

        if (!Stations.Select(tile => tile.Station).SequenceEqual(state.Stations.Select(station => station.Station)))
            Stations = [.. state.Stations.Select(station => new AarStationTile(station.Station, new RelayCommand(() => SelectStation(station.Station))))];
        var open = OpenOperations;
        foreach (var tile in Stations)
        {
            var receiver = open.FirstOrDefault(item => item.Station == tile.Station);
            if (receiver is null)
            {
                var isBlocked = state.Stations.First(station => station.Station == tile.Station).State == "Blocked" && open.Length > 0;
                tile.Callsign = isBlocked ? "---" : "FREE";
                tile.Status = isBlocked ? AarPanelText.GetBlockedText(open.Select(item => item.Station)) : _chosenStation == tile.Station && place == tile.Station ? "CALL HERE" : string.Empty;
                tile.Detail = string.Empty;
                (tile.Light, tile.IsFlashing, tile.IsSelected, tile.NeedsTanker) = (AarLight.None, false, false, false);
                continue;
            }

            var callsign = CallsignOf(receiver.ReceiverParticipantId);
            var signal = AarPanelText.GetSignal(receiver, true, receiver.TransferredKg > 0, callsign);
            tile.Callsign = callsign;
            tile.Status = signal.Title;
            tile.Detail = receiver.Phase == AarOperationPhase.Accepted && receiver.ReceiverParticipantId is { } id ? GetApproachText(id, now)
                : receiver.TransferMode == global::TacticalDisplay.App.TacticalLink.AarTransferMode.DryHookup ? "DRY" : $"{FormatAmount(receiver.TransferredKg)} {_unit}";
            tile.IsSelected = receiver.OperationId == operation?.OperationId;
            tile.NeedsTanker = !tile.IsSelected && AarPanelText.IsWaitingForTanker(receiver);
            tile.Light = signal.Light;
            tile.IsFlashing = signal.IsFlashing || tile.NeedsTanker;
        }
    }

    /// <summary>What a waiting receiver sees when the tanker takes several at the same time.</summary>
    private AarSignal GetQueueSignal(AarQueuePositionState place)
    {
        var lines = new List<string> { place.Position == 1 ? "You are next. Wait at Echelon Left." : "Wait at Echelon Left" };
        foreach (var other in place.Stations)
            lines.Add($"{AarPanelText.GetStation(other.Station)}: {CallsignOf(other.ReceiverParticipantId)}, {AarPanelText.GetReceiverStatus(other.Status)}");
        return new(AarLight.None, false, string.Create(CultureInfo.InvariantCulture, $"NUMBER {place.Position} IN THE QUEUE"), string.Join('\n', lines));
    }
}
