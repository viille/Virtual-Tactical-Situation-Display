using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using TacticalDisplay.App.Commands;
using TacticalDisplay.App.Data;
using TacticalDisplay.App.Services;
using TacticalDisplay.App.TacticalLink;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.ViewModels;

public sealed record AarPendingRequestDisplay(string RequestId, string Callsign, string StatusText,
    string Source, string RequestMode, string? AmountText) : INotifyPropertyChanged
{
    private string _rangeText = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Distance and arrival time. It changes all the time, so it is not part of the identity.</summary>
    public string RangeText
    {
        get => _rangeText;
        set
        {
            if (_rangeText == value) return;
            _rangeText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RangeText)));
        }
    }

    public bool Equals(AarPendingRequestDisplay? other) => other is not null && RequestId == other.RequestId && Callsign == other.Callsign && StatusText == other.StatusText
        && Source == other.Source && RequestMode == other.RequestMode && AmountText == other.AmountText;
    public override int GetHashCode() => HashCode.Combine(RequestId, Callsign, StatusText, Source, RequestMode, AmountText);

    internal const string DryHookup = "DRY-HOOKUP";
    public string DisplayText => $"{Callsign} · {(RequestMode == DryHookup ? DryHookup : AmountText ?? RequestMode)}" + (Source.Length == 0 ? string.Empty : $" · {Source}");
}

/// <summary>A selectable peer. It stays the same while the peer moves, so a selection stays valid.</summary>
public sealed record AarPeerOption(string ParticipantId, string Callsign, string AircraftType) : INotifyPropertyChanged
{
    private string _rangeText = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string RangeText
    {
        get => _rangeText;
        set
        {
            if (_rangeText == value) return;
            _rangeText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RangeText)));
        }
    }

    // The range is not part of the identity.
    public bool Equals(AarPeerOption? other) => other is not null && ParticipantId == other.ParticipantId && Callsign == other.Callsign && AircraftType == other.AircraftType;
    public override int GetHashCode() => HashCode.Combine(ParticipantId, Callsign, AircraftType);
}

/// <summary>Owns AAR module presentation state and its module commands.</summary>
public sealed partial class AarViewModel : ViewModelBase
{
    private readonly AarClient _client;
    private readonly AarFuelTransferCoordinator _fuelCoordinator;
    private readonly TacticalLinkClient _link;
    private readonly TacticalDisplaySettings _settings;
    private readonly Func<IAarFuelAdapter?> _fuelAdapter;
    private readonly Func<IReadOnlyList<TacticalLinkPeerDisplay>> _peers;
    private readonly Func<bool> _isTankerCapable;
    private readonly Func<bool> _isReceiverCapable;
    private readonly Func<bool> _isConnected;
    private readonly Action _stateChanged;
    private readonly CancellationToken _token;
    private readonly HashSet<string> _activeOperations = new(StringComparer.Ordinal);
    private readonly ObservableCollection<AarPendingRequestDisplay> _pendingRequests = [];
    private string _reserveText = "0";
    private string _requestedText = "1000";
    private string _plannedText = string.Empty;
    private string _statusText = string.Empty;
    private IReadOnlyList<AarPeerOption> _availableTankers = [];
    private IReadOnlyList<AarPeerOption> _availableReceivers = [];
    private string _unit;
    private AarPeerOption? _selectedTanker;
    private AarPeerOption? _selectedReceiver;
    private AarPendingRequestDisplay? _selectedRequest;
    private string? _activeOperationId;
    private string? _ownPendingRequestId;
    private string? _committedNextOperationId;
    private double _protectedReserveKg;
    private readonly Func<OwnshipState?> _ownship;

    internal AarViewModel(AarClient client, AarFuelTransferCoordinator fuelCoordinator, TacticalLinkClient link,
        TacticalDisplaySettings settings, Func<IAarFuelAdapter?> fuelAdapter,
        Func<IReadOnlyList<TacticalLinkPeerDisplay>> peers, Func<OwnshipState?> ownship, Func<bool> isTankerCapable,
        Func<bool> isReceiverCapable, Func<bool> isConnected,
        Action stateChanged, CancellationToken token)
    {
        _client = client;
        _fuelCoordinator = fuelCoordinator;
        _link = link;
        _settings = settings;
        _fuelAdapter = fuelAdapter;
        _peers = peers;
        _ownship = ownship;
        _isTankerCapable = isTankerCapable;
        _isReceiverCapable = isReceiverCapable;
        _isConnected = isConnected;
        _stateChanged = stateChanged;
        _token = token;
        _unit = string.Equals(settings.AarFuelUnit, "LB", StringComparison.OrdinalIgnoreCase) ? "LB" : "KG";
        _client.StateChanged += OnClientStateChanged;

        SetAarProtectedReserveCommand = Command(() => SetReserveAsync());
        RequestFullAarCommand = Command(() => RequestFullAsync());
        AcceptAarRequestCommand = Command(() => RespondAsync(true));
        RejectAarRequestCommand = Command(() => RespondAsync(false));
        ReturnAarCommittedToPendingCommand = Command(() => ReturnCommittedAsync());
        CancelOwnAarRequestCommand = Command(() => CancelRequestAsync());
        RequestAarCommand = Command(() => RequestAsync());
        AddAarReceiverCommand = Command(() => AddReceiverAsync());
        RemoveAarQueueEntryCommand = Command(() => RemoveQueueEntryAsync());
        MoveAarQueueEntryUpCommand = Command(() => MoveQueueEntryAsync(-1));
        MoveAarQueueEntryDownCommand = Command(() => MoveQueueEntryAsync(1));
        MoveAarQueueEntryTopCommand = Command(() => MoveQueueEntryToAsync(0));
        MoveAarQueueEntryBottomCommand = Command(() => MoveQueueEntryToAsync(_pendingRequests.Count - 1));
        SetAarPlannedOnloadCommand = Command(() => SetPlanAsync());
        ToggleAarTransferModeCommand = Command(() => ToggleModeAsync());
        ClearAarAsternCommand = Command(() => SendOperationCommandAsync("CLEAR_ASTERN"), () => CanRunOperationCommand("CLEAR_ASTERN"));
        HoldAarOperationCommand = Command(() => SendOperationCommandAsync("HOLD"), () => CanRunOperationCommand("HOLD"));
        StartAarTransferCommand = Command(() => SendOperationCommandAsync("START_TRANSFER"), () => CanRunOperationCommand("START_TRANSFER"));
        StopAarTransferCommand = Command(() => SendOperationCommandAsync("STOP_TRANSFER"), () => CanRunOperationCommand("STOP_TRANSFER"));
        ClearAarContactCommand = Command(() => SendOperationCommandAsync("CLEAR_CONTACT"), () => CanRunOperationCommand("CLEAR_CONTACT"));
        DisconnectAarOperationCommand = Command(() => SendOperationCommandAsync("DISCONNECT"), () => CanRunOperationCommand("DISCONNECT"));
        BreakawayAarOperationCommand = Command(BreakAwayAsync, CanBreakAway);
        ReconcileAarOperationCommand = Command(() => SendOperationCommandAsync("RECONCILE"), () => CanRunOperationCommand("RECONCILE"));
        ToggleAarAvailabilityCommand = Command(() => ToggleAvailabilityAsync());
        ToggleTankerAvailabilityCommand = Command(() => ToggleTankerModeAsync());
        CreatePanelCommands();
        CreateTrackCommands();
        CreateStationCommands();
        CreateFuelLinkCommand();
        ApplyClientState(_client.State);
    }

    private RelayCommand Command(Func<Task> action, Func<bool>? canExecute = null) => new(() => _ = RunAsync(action), canExecute);

    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DataSourceDebugLog.Warn("AAR", $"AAR command failed | error={ex.Message}");
            AarStatusText = $"Command was not sent: {ex.Message}";
        }
    }

    public RelayCommand SetAarProtectedReserveCommand { get; }
    public RelayCommand RequestFullAarCommand { get; }
    public RelayCommand AcceptAarRequestCommand { get; }
    public RelayCommand RejectAarRequestCommand { get; }
    public RelayCommand ReturnAarCommittedToPendingCommand { get; }
    public RelayCommand CancelOwnAarRequestCommand { get; }
    public RelayCommand RequestAarCommand { get; }
    public RelayCommand AddAarReceiverCommand { get; }
    public RelayCommand RemoveAarQueueEntryCommand { get; }
    public RelayCommand MoveAarQueueEntryUpCommand { get; }
    public RelayCommand MoveAarQueueEntryDownCommand { get; }
    public RelayCommand MoveAarQueueEntryTopCommand { get; }
    public RelayCommand MoveAarQueueEntryBottomCommand { get; }
    public RelayCommand SetAarPlannedOnloadCommand { get; }
    public RelayCommand ToggleAarTransferModeCommand { get; }
    public RelayCommand ClearAarAsternCommand { get; }
    public RelayCommand HoldAarOperationCommand { get; }
    public RelayCommand StartAarTransferCommand { get; }
    public RelayCommand StopAarTransferCommand { get; }
    public RelayCommand ClearAarContactCommand { get; }
    public RelayCommand DisconnectAarOperationCommand { get; }
    public RelayCommand BreakawayAarOperationCommand { get; }
    public RelayCommand ReconcileAarOperationCommand { get; }
    public RelayCommand ToggleAarAvailabilityCommand { get; }
    public RelayCommand ToggleTankerAvailabilityCommand { get; }

    public IReadOnlyList<AarPeerOption> AvailableAarTankers => _availableTankers;
    public IReadOnlyList<AarPeerOption> AvailableAarReceivers => _availableReceivers;
    public ObservableCollection<AarPendingRequestDisplay> AarPendingRequests => _pendingRequests;
    public AarPeerOption? SelectedAarTanker { get => _selectedTanker; set { if (_selectedTanker == value) return; SetField(ref _selectedTanker, value); UpdatePanel(); } }
    public AarPeerOption? SelectedAarReceiver { get => _selectedReceiver; set => SetField(ref _selectedReceiver, value); }
    public AarPendingRequestDisplay? SelectedAarRequest { get => _selectedRequest; set { if (_selectedRequest == value) return; SetField(ref _selectedRequest, value); UpdatePanel(); } }
    public string AarProtectedReserveKgText { get => _reserveText; set => SetField(ref _reserveText, value); }
    public string AarRequestedAmountText { get => _requestedText; set => SetField(ref _requestedText, value); }
    public string AarPlannedAmountText { get => _plannedText; set => SetField(ref _plannedText, value); }
    public string AarFuelUnitLabel => _unit;
    public double ProtectedReserveKg => _protectedReserveKg;
    public string AarStatusText { get => _statusText; private set => SetField(ref _statusText, value); }
    public string TankerButtonText => _client.IsTankerJoined ? "LEAVE TANKER MODE" : "JOIN AS TANKER";
    public string AarAvailabilityButtonText => _client.IsTankerAvailable ? "SET UNAVAILABLE" : "SET AVAILABLE";
    /// <summary>The refueling that the commands of the panel are sent to.</summary>
    internal string? ActiveOperationId => _activeOperationId;
    internal string? CommittedNextOperationId => _committedNextOperationId;
    public bool HasAarOperation => _activeOperationId is not null;
    public bool HasActiveOperations => _activeOperations.Count > 0;
    public bool HasAarCommittedNext => _committedNextOperationId is not null;
    public bool HasOwnAarPendingRequest => _ownPendingRequestId is not null;
    public bool IsAarReceiverCapable => _isReceiverCapable() && _isConnected();
    public bool IsLocalTankerJoined => _client.IsTankerJoined;
    public bool IsTankerCapable => _isTankerCapable();
    public bool CanToggleTankerMode => CanOfferTanker;
    public string TankerJoinStatusText => !_isConnected()
        ? "Connect to TacticalLink to join as tanker."
        : !_isTankerCapable()
            ? "Tanker role is not enabled for the active aircraft in the AAR registry."
            : _client.IsTankerJoined
                ? "Joined as tanker. Set availability to accept requests."
                : "Tanker role available for this aircraft.";
    public bool CanUseAar => _isConnected() && (_isTankerCapable() || _isReceiverCapable());
    public bool CanOfferTanker => _isConnected() && _isTankerCapable();
    public string AarFuelUnit
    {
        get => _unit;
        set
        {
            if (value is null) return; // A list without a selection.
            var normalized = string.Equals(value, "LB", StringComparison.OrdinalIgnoreCase) ? "LB" : "KG";
            if (_unit == normalized) return;
            var previous = _unit;
            AarProtectedReserveKgText = ConvertUnit(AarProtectedReserveKgText, previous, normalized);
            AarRequestedAmountText = ConvertUnit(AarRequestedAmountText, previous, normalized);
            AarPlannedAmountText = ConvertUnit(AarPlannedAmountText, previous, normalized);
            _unit = normalized;
            _settings.AarFuelUnit = normalized;
            Raise(); Raise(nameof(AarFuelUnitLabel));
            UpdatePendingRequests(_client.State);
            UpdatePanel();
        }
    }

    public void OnPose(OwnshipState sample) => ObservePublish(_client.PublishPoseAsync(sample, _token), "pose");

    public void OnFuel(AarFuelReading reading)
    {
        if (!_isConnected() || (!_isTankerCapable() && !_isReceiverCapable())) return;
        var adapter = _fuelAdapter();
        var ready = adapter is { IsAvailable: true, CanReadFuel: true, CanWriteFuel: true };
        var watermark = _activeOperationId is { } id ? _fuelCoordinator.GetWatermark(id) : 0;
        var each = HasSeveralReceivers ? OpenOperations.Select(operation => KeyValuePair.Create(operation.OperationId, _fuelCoordinator.GetWatermark(operation.OperationId))).ToArray() : null;
        ObservePublish(_client.PublishFuelStatusAsync(reading.CurrentFuelKg, reading.CapacityKg, ready, _activeOperationId, watermark, _token, each), "fuel-status");
    }

    private static void ObservePublish(Task task, string kind) => _ = task.ContinueWith(completed =>
    {
        if (completed.Exception is { } error)
            DataSourceDebugLog.ThrottledDebug("AAR", $"{kind}-send", TimeSpan.FromSeconds(10), () => $"AAR {kind} send failed: {error.GetBaseException().Message}");
    }, TaskContinuationOptions.OnlyOnFaulted);

    public void SetConnectedOperationSampling(bool connected, IAarPoseSource? poseSource)
    {
        if (poseSource is not null) poseSource.AarSamplingEnabled = connected && _activeOperations.Count > 0;
    }

    public void NotifyContextChanged()
    {
        UpdatePeerOptions(); Raise(nameof(CanUseAar));
        Raise(nameof(CanOfferTanker)); Raise(nameof(CanToggleTankerMode)); Raise(nameof(TankerJoinStatusText));
        Raise(nameof(IsAarReceiverCapable)); Raise(nameof(IsTankerCapable));
        Raise(nameof(IsLocalTankerJoined)); Raise(nameof(TankerButtonText)); Raise(nameof(AarAvailabilityButtonText));
        RaiseOperationCommandStates();
        UpdatePanel();
    }

    public void Dispose() => _client.StateChanged -= OnClientStateChanged;

    private string FormatAmount(double kg) => (_unit == "LB" ? kg * 2.2046226218 : kg).ToString("0", CultureInfo.InvariantCulture);
    private static string ConvertUnit(string text, string from, string to)
    {
        if (!FuelAmount.TryParse(text, out var value)) return text;
        var kg = from == "LB" ? value / 2.2046226218 : value;
        return (to == "LB" ? kg * 2.2046226218 : kg).ToString("0.##", CultureInfo.InvariantCulture);
    }
    private bool TryParseAmount(string text, out double kg)
    {
        kg = 0;
        if (!FuelAmount.TryParse(text, out var value)) return false;
        kg = _unit == "LB" ? value / 2.2046226218 : value;
        return double.IsFinite(kg);
    }

    private async Task SetReserveAsync()
    {
        if (!_isTankerCapable() || !_isConnected() || !_client.IsTankerJoined) return;
        if (!TryParseAmount(AarProtectedReserveKgText, out var kg) || kg < 0) { AarStatusText = $"Enter reserve fuel in {_unit}"; return; }
        await _client.SetProtectedReserveAsync(kg, _token);
        _protectedReserveKg = kg;
        AarStatusText = $"Protected reserve set: {FormatAmount(kg)} {_unit}";
    }
    private async Task ToggleTankerModeAsync()
    {
        if (!_isTankerCapable() || !_isConnected()) return;
        if (_client.IsTankerJoined) { await _client.LeaveTankerAsync(_token); AarStatusText = "Tanker mode off"; }
        else
        {
            await _client.JoinTankerAsync(_settings.SeveralReceivers, _token);
            AarStatusText = "Tanker joined; set reserve and check adapter readiness";
            if (_track is not null) await _client.SetTrackAsync(_track.ToString(), _token);
            // The boom and hoses of this tanker.
            if (_settings.SeveralReceivers) await _client.RefreshStateAsync(_token);
        }
        Raise(nameof(TankerButtonText)); Raise(nameof(IsLocalTankerJoined));
    }
    private async Task ToggleAvailabilityAsync()
    {
        if (!_isTankerCapable() || !_isConnected() || !_client.IsTankerJoined) return;
        await _client.SetTankerAvailabilityAsync(!_client.IsTankerAvailable, _token);
        Raise(nameof(AarAvailabilityButtonText));
    }
    private async Task RequestFullAsync()
    {
        if (!IsAarReceiverCapable) return;
        if (SelectedAarTanker is null) { AarStatusText = "Choose a tanker from the list first"; return; }
        await _client.RequestFullRefuelAsync(SelectedAarTanker.ParticipantId, RequestMode, _token);
        AarStatusText = "FULL request sent";
    }
    private async Task RequestAsync()
    {
        if (!IsAarReceiverCapable) return;
        if (SelectedAarTanker is null) { AarStatusText = "Choose a tanker from the list first"; return; }
        if (UseDryHookup)
        {
            await _client.RequestFullRefuelAsync(SelectedAarTanker.ParticipantId, RequestMode, _token);
            AarStatusText = "Dry-hookup request sent";
            return;
        }
        if (!TryParseAmount(AarRequestedAmountText, out var kg) || kg <= 0) { AarStatusText = $"Enter a positive request amount in {_unit}"; return; }
        await _client.RequestRefuelAsync(SelectedAarTanker.ParticipantId, kg, false, RequestMode, _token);
        AarStatusText = "Refuel request sent";
    }
    private async Task AddReceiverAsync()
    {
        if (!_client.IsTankerJoined) return;
        if (SelectedAarReceiver is null) { AarStatusText = "Choose a receiver from the list first"; return; }
        await _client.AddReceiverAsync(SelectedAarReceiver.ParticipantId, RequestMode, _token);
    }
    private async Task RemoveQueueEntryAsync()
    {
        if (SelectedAarRequest is not { } request) return;
        await _client.RemoveQueueEntryAsync(request.RequestId, _token);
        _pendingRequests.Remove(request); SelectedAarRequest = _pendingRequests.FirstOrDefault();
    }
    private async Task MoveQueueEntryAsync(int offset)
    {
        if (SelectedAarRequest is null) return;
        var current = _pendingRequests.IndexOf(SelectedAarRequest);
        var position = Math.Clamp(current + offset, 0, Math.Max(0, _pendingRequests.Count - 1));
        await _client.MoveQueueEntryAsync(SelectedAarRequest.RequestId, position, _token);
    }
    private async Task MoveQueueEntryToAsync(int position)
    {
        if (SelectedAarRequest is null || _pendingRequests.Count == 0) return;
        await _client.MoveQueueEntryAsync(SelectedAarRequest.RequestId, Math.Clamp(position, 0, _pendingRequests.Count - 1), _token);
    }
    private async Task ReturnCommittedAsync()
    {
        if (!_client.IsTankerJoined || _committedNextOperationId is not { } operationId) return;
        await _client.ReturnCommittedToPendingAsync(operationId, _token);
    }
    private async Task CancelRequestAsync()
    {
        if (_ownPendingRequestId is not { } requestId) return;
        await _client.CancelRequestAsync(requestId, _token);
        _ownPendingRequestId = null; Raise(nameof(HasOwnAarPendingRequest));
    }
    private async Task SetPlanAsync()
    {
        if (!_isConnected() || _activeOperationId is not { } id) return;
        if (!TryParseAmount(AarPlannedAmountText, out var kg) || kg <= 0) { AarStatusText = $"Enter a positive planned amount in {_unit}"; return; }
        await _client.SetPlannedOnloadAsync(id, kg, _token);
    }
    private async Task ToggleModeAsync()
    {
        // The server may refuse; the new mode is shown when it confirms the change.
        if (_isConnected() && CurrentOperation is { } operation)
            await _client.SetTransferModeAsync(operation.OperationId, operation.TransferMode == global::TacticalDisplay.App.TacticalLink.AarTransferMode.Fuel ? "DryHookup" : "Fuel", _token);
    }
    private async Task SendOperationCommandAsync(string kind)
    {
        if (!_isConnected() || _activeOperationId is not { } id) return;
        var task = kind switch
        {
            "CLEAR_ASTERN" => _client.ClearAsternAsync(id, _token),
            "HOLD" => _client.HoldAsync(id, _token),
            "CLEAR_CONTACT" => _client.ClearContactAsync(id, _token),
            "START_TRANSFER" => _client.StartTransferAsync(id, _token),
            "STOP_TRANSFER" => _client.StopTransferAsync(id, _token),
            "DISCONNECT" => _client.DisconnectAsync(id, _token),
            "BREAKAWAY" => _client.BreakawayAsync(id, _token),
            "RECONCILE" => _client.ReconcileAsync(id, _token),
            _ => Task.FromException<string>(new ArgumentOutOfRangeException(nameof(kind)))
        };
        await task;
    }

    private bool CanRunOperationCommand(string kind)
    {
        if (!_isConnected() || CurrentOperation is not { } operation)
            return false;
        var tanker = operation.TankerParticipantId == _link.LocalParticipantId;
        var phase = operation.Phase;
        return kind switch
        {
            "CLEAR_ASTERN" => tanker && phase == AarOperationPhase.Accepted,
            "CLEAR_CONTACT" => tanker && phase == AarOperationPhase.Astern,
            "HOLD" => tanker && phase is AarOperationPhase.Suspended or AarOperationPhase.Astern or AarOperationPhase.ClearedContact or AarOperationPhase.Contact or AarOperationPhase.Refueling,
            "START_TRANSFER" => tanker && phase == AarOperationPhase.Contact && operation.TransferMode == global::TacticalDisplay.App.TacticalLink.AarTransferMode.Fuel &&
                _fuelAdapter() is { IsAvailable: true, CanReadFuel: true, CanWriteFuel: true },
            "STOP_TRANSFER" => tanker && phase is AarOperationPhase.Refueling or AarOperationPhase.Suspended,
            "DISCONNECT" => phase is AarOperationPhase.Accepted or AarOperationPhase.Astern or AarOperationPhase.ClearedContact or
                AarOperationPhase.Contact or AarOperationPhase.Refueling or AarOperationPhase.Suspended,
            "BREAKAWAY" => !AarState.IsTerminal(phase) && phase != AarOperationPhase.Unknown,
            "RECONCILE" => phase == AarOperationPhase.Suspended,
            _ => false
        };
    }

    private void RaiseOperationCommandStates()
    {
        ClearAarAsternCommand.RaiseCanExecuteChanged();
        HoldAarOperationCommand.RaiseCanExecuteChanged();
        StartAarTransferCommand.RaiseCanExecuteChanged();
        StopAarTransferCommand.RaiseCanExecuteChanged();
        ClearAarContactCommand.RaiseCanExecuteChanged();
        DisconnectAarOperationCommand.RaiseCanExecuteChanged();
        BreakawayAarOperationCommand.RaiseCanExecuteChanged();
        BreakawayOneCommand.RaiseCanExecuteChanged();
        ReconcileAarOperationCommand.RaiseCanExecuteChanged();
    }
    private async Task RespondAsync(bool accept, string? station = null, bool usePlan = true)
    {
        if (!_isTankerCapable() || !_isConnected() || !_client.IsTankerJoined || SelectedAarRequest is not { } request) return;
        double? plan = null;
        if (accept && usePlan && !string.IsNullOrWhiteSpace(AarPlannedAmountText))
        {
            if (!TryParseAmount(AarPlannedAmountText, out var kg) || kg <= 0) { AarStatusText = $"Enter a positive planned amount in {_unit}, or leave it blank to use the safe maximum"; return; }
            plan = kg;
        }
        // The receiver may have asked for a dry hookup, so its own mode applies unless the tanker chooses a dry one.
        if (accept)
        {
            await _client.AcceptRequestAsync(request.RequestId, UseDryHookup ? RequestMode : null, plan, _token, station ?? (HasSeveralReceivers ? FindStationFor(request.RequestId) : null));
        }
        else await _client.RejectRequestAsync(request.RequestId, _token);
        AarStatusText = accept ? "Request accepted" : "Request rejected";
        // The amount was meant for this receiver only.
        if (accept) AarPlannedAmountText = string.Empty;
        else
        {
            _pendingRequests.Remove(request);
            SelectedAarRequest = _pendingRequests.FirstOrDefault();
        }
    }

    private void UpdatePeerOptions()
    {
        AarPeerOption[] Options(Func<TacticalPeer, bool> include) => _peers()
            .Where(peer => _link.NearbyPeers.FirstOrDefault(candidate => candidate.ParticipantId == peer.ParticipantId) is { } actual && include(actual))
            .Select(peer => new AarPeerOption(peer.ParticipantId, peer.Callsign, peer.AircraftType)).ToArray();
        var tankers = Options(peer => peer.Capabilities.Contains("aar.tanker") &&
            peer.OperationalStates.TryGetValue("tankerAvailability", out var state) && (state is "Available" or "Busy")); // a busy one has a queue
        var receivers = Options(peer => peer.Capabilities.Contains("aar.receiver"));
        // A list control may clear its selection when it gets new items, so the selection is put back by identity.
        if (!tankers.SequenceEqual(_availableTankers))
        {
            var selectedId = SelectedAarTanker?.ParticipantId;
            _availableTankers = tankers;
            Raise(nameof(AvailableAarTankers));
            SelectedAarTanker = tankers.FirstOrDefault(option => option.ParticipantId == selectedId) ?? (tankers.Length == 1 ? tankers[0] : null);
        }

        if (!receivers.SequenceEqual(_availableReceivers))
        {
            var selectedId = SelectedAarReceiver?.ParticipantId;
            _availableReceivers = receivers;
            Raise(nameof(AvailableAarReceivers));
            SelectedAarReceiver = receivers.FirstOrDefault(option => option.ParticipantId == selectedId);
        }
    }

    private void UpdatePendingRequests(AarState state)
    {
        var requests = state.PendingQueue.Select(request => new AarPendingRequestDisplay(request.RequestId,
            _link.NearbyPeers.FirstOrDefault(peer => peer.ParticipantId == request.ReceiverParticipantId)?.Callsign ?? "Receiver",
            request.Status, request.Source == "TankerAdded" ? "added by you" : string.Empty,
            request.TransferMode == global::TacticalDisplay.App.TacticalLink.AarTransferMode.DryHookup ? AarPendingRequestDisplay.DryHookup : request.RequestMode == "Full" ? "FULL TANKS" : "no amount",
            request.RequestedKg is { } amount ? $"{FormatAmount(amount)} {_unit}" : null)).ToArray();
        if (requests.SequenceEqual(_pendingRequests)) return;
        var selectedId = SelectedAarRequest?.RequestId;
        _pendingRequests.Clear();
        foreach (var request in requests) _pendingRequests.Add(request);
        // The first one waits the longest, so it is ready to accept.
        SelectedAarRequest = requests.FirstOrDefault(request => request.RequestId == selectedId) ?? requests.FirstOrDefault();
    }

    private void OnClientStateChanged(AarState state)
    {
        if (!Application.Current.Dispatcher.CheckAccess())
        {
            Application.Current.Dispatcher.BeginInvoke(() => ApplyClientState(state));
            return;
        }
        ApplyClientState(state);
    }

    private void ApplyClientState(AarState state)
    {
        var before = _activeOperations.ToArray();
        _activeOperations.Clear();
        foreach (var operation in state.Operations.Values.Where(operation => !AarState.IsTerminal(operation.Phase)))
            _activeOperations.Add(operation.OperationId);
        RememberEnd(state, DateTimeOffset.UtcNow);
        UpdateSelection(state);
        var active = CurrentOperation;
        _protectedReserveKg = state.FuelSummary?.ProtectedReserveKg ?? _protectedReserveKg;
        _ownPendingRequestId = state.OwnPendingRequestId;
        UpdatePendingRequests(state);

        AarStatusText = state.LastEventKind switch
        {
            "TANKER_MODE_JOINED" when _settings.SeveralReceivers && !state.SeveralReceivers => "This server allows one receiver at a time",
            "TANKER_MODE_JOINED" => "Tanker joined; set reserve and check adapter readiness",
            "TANKER_MODE_LEFT" => "Tanker mode off",
            "TANKER_TRACK_UPDATED" => state.SharedTrack is null ? "Track removed" : "Track shared",
            "RESERVE_UPDATED" => "Protected reserve updated",
            "TANKER_AVAILABILITY_UPDATED" => state.TankerAvailability == "Available" ? "Tanker available for requests" : "Tanker unavailable",
            "MODULE_ERROR" => state.MaxAllowedKg is { } maximum
                ? $"Plan exceeds the safe maximum of {FormatAmount(maximum)} {_unit}."
                : state.LastError ?? "AAR command failed",
            "OPERATION_SUSPENDED" => "AAR interrupted; it continues once both aircraft report stable fuel",
            "OPERATION_FAILED" => "AAR operation failed",
            "TRANSFER_STOPPED" when state.LastReason == "TANKER_RESERVE_REACHED" => "Transfer ended: the tanker has no more fuel to give above its reserve",
            "TRANSFER_STOPPED" when state.LastReason == "RECEIVER_FULL" => "Transfer ended: the receiver is full",
            "TRANSFER_STOPPED" when state.LastReason == "NO_FUEL_PROGRESS" => "Transfer ended: one aircraft did not take or give fuel",
            "OPERATION_STATE" when active?.Phase == AarOperationPhase.Disconnecting => "Disconnecting: the last fuel is being counted",
            "OPERATION_COMPLETE" => "Refueling complete",
            // The panel itself shows the phase.
            { } => string.Empty,
            _ => AarStatusText
        };
        // The panel shows another receiver, so the name is needed.
        if (HasSeveralReceivers && before.Where(id => id != _shownOperation?.OperationId).Select(id => state.Operations.GetValueOrDefault(id))
                .FirstOrDefault(operation => operation?.Phase is AarOperationPhase.Breakaway or AarOperationPhase.Failed) is { } lost)
            AarStatusText = $"{CallsignOf(lost.ReceiverParticipantId)}: {(lost.Phase == AarOperationPhase.Breakaway ? "BREAK AWAY" : "REFUELING FAILED")}";
        UpdatePeerOptions(); Raise(nameof(HasOwnAarPendingRequest));
        Raise(nameof(HasAarCommittedNext)); Raise(nameof(HasAarOperation));
        Raise(nameof(IsLocalTankerJoined)); Raise(nameof(AarAvailabilityButtonText)); Raise(nameof(TankerButtonText));
        Raise(nameof(TankerJoinStatusText));
        Raise(nameof(HasActiveOperations));
        RaiseOperationCommandStates();
        UpdatePanel();
        _stateChanged();
    }
}
