using TacticalDisplay.App.Data;
using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Formatting;
using TacticalDisplay.Core.Models;
using System.Text.Json;

namespace TacticalDisplay.App.TacticalLink;

/// <summary>Owns the desktop client's AAR command and event protocol boundary.</summary>
internal sealed class AarClient : ITacticalLinkClientModule, IDisposable
{
    public const int CurrentProtocolVersion = 1;
    private readonly TacticalLinkClient _transport;
    private readonly CancellationToken _applicationToken;
    private readonly object _poseLock = new();
    private readonly object _stateLock = new();
    private readonly Dictionary<string, long> _operationRevisions = new(StringComparer.Ordinal);
    private const int MaxOperationRevisions = 512;
    private AarState _state = AarState.Empty;
    private OwnshipState? _previousOwnship;
    private bool _disposed;

    /// <summary>Repairs the picture if an event was lost.</summary>
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);
    private long? _refreshedAt;

    public AarClient(TacticalLinkClient transport, CancellationToken applicationToken)
    {
        _transport = transport;
        _applicationToken = applicationToken;
        _transport.StateChanged += OnTransportStateChanged;
        _transport.RegisterModule(this);
        if (_transport.ConnectionState == TacticalLinkConnectionState.Connected)
            _ = RefreshStateAsync(_applicationToken);
    }

    public string Module => "aar";
    public int ProtocolVersion => CurrentProtocolVersion;
    public bool IsTankerJoined => _transport.LocalOperationalStates.TryGetValue("tankerAvailability", out var state) && state != "Off";
    public bool IsTankerAvailable => _transport.LocalOperationalStates.TryGetValue("tankerAvailability", out var state) && state == "Available";
    public AarState State { get { lock (_stateLock) return _state; } }
    public event EventHandler<TacticalLinkModuleEvent>? EventReceived;
    public event Action<AarState>? StateChanged;

    public Task<string> SetTankerAvailabilityAsync(bool available, CancellationToken token) =>
        SendAsync("SET_TANKER_AVAILABILITY", null, new { availability = available ? "Available" : "Unavailable" }, token);

    /// <param name="severalReceivers">An older server ignores this and serves one receiver at a time.</param>
    public Task<string> JoinTankerAsync(bool severalReceivers, CancellationToken token) =>
        severalReceivers ? SendAsync("JOIN_AS_TANKER", null, new { severalReceivers }, token) : SendAsync("JOIN_AS_TANKER", null, new { }, token);
    public Task<string> LeaveTankerAsync(CancellationToken token) => SendAsync("LEAVE_TANKER_MODE", null, new { }, token);
    /// <summary>Null takes the track away.</summary>
    public Task<string> SetTrackAsync(string? track, CancellationToken token) => SendAsync("SET_TANKER_TRACK", null, new { track }, token);
    public Task<string> SetProtectedReserveAsync(double reserveKg, CancellationToken token) =>
        SendAsync("SET_PROTECTED_RESERVE", null, new { protectedReserveKg = reserveKg }, token);

    public Task<string> RequestRefuelAsync(string tankerParticipantId, double? requestedKg, bool full, string transferMode, CancellationToken token) =>
        SendAsync("REQUEST_REFUEL", null, new { tankerParticipantId, full, requestedKg, transferMode }, token);

    public Task<string> RequestFullRefuelAsync(string tankerParticipantId, string transferMode, CancellationToken token) =>
        RequestRefuelAsync(tankerParticipantId, null, full: true, transferMode, token);

    public Task<string> AddReceiverAsync(string receiverParticipantId, string transferMode, CancellationToken token) =>
        SendAsync("ADD_RECEIVER_TO_QUEUE", null, new { receiverParticipantId, transferMode }, token);

    public Task<string> RemoveQueueEntryAsync(string requestId, CancellationToken token) =>
        SendAsync("REMOVE_QUEUE_ENTRY", null, new { requestId }, token);

    public Task<string> MoveQueueEntryAsync(string requestId, int position, CancellationToken token) =>
        SendAsync("MOVE_QUEUE_ENTRY", null, new { requestId, position }, token);

    public Task<string> RespondToRequestAsync(string requestId, bool accept, string? transferMode, double? plannedKg, CancellationToken token, string? station = null)
    {
        var payload = new Dictionary<string, object?> { ["requestId"] = requestId, ["transferMode"] = transferMode };
        if (plannedKg.HasValue) payload["plannedKg"] = plannedKg.Value;
        if (station is not null) payload["station"] = station;
        return SendAsync(accept ? "ACCEPT_REQUEST" : "REJECT_REQUEST", null, payload, token);
    }

    /// <param name="transferMode">Null accepts the request in the mode that it was made in.</param>
    public Task<string> AcceptRequestAsync(string requestId, string? transferMode, double? plannedKg, CancellationToken token, string? station = null) =>
        RespondToRequestAsync(requestId, accept: true, transferMode, plannedKg, token, station);

    public Task<string> SetStationAsync(string operationId, string station, CancellationToken token) =>
        SendAsync("SET_STATION", operationId, new { station }, token);

    /// <summary>Everyone who is behind this tanker.</summary>
    public Task<string> BreakawayAllAsync(CancellationToken token) => SendAsync("BREAKAWAY", null, new { all = true }, token);

    public Task<string> RejectRequestAsync(string requestId, CancellationToken token) =>
        RespondToRequestAsync(requestId, accept: false, null, null, token);

    public Task<string> CancelRequestAsync(string requestId, CancellationToken token) =>
        SendAsync("CANCEL_REQUEST", null, new { requestId }, token);

    public Task<string> SetPlannedOnloadAsync(string operationId, double plannedKg, CancellationToken token) =>
        SendAsync("SET_PLANNED_ONLOAD", operationId, new { plannedKg }, token);

    public Task<string> SetTransferModeAsync(string operationId, string transferMode, CancellationToken token) =>
        SendAsync("SET_TRANSFER_MODE", operationId, new { transferMode }, token);

    public Task<string> ReturnCommittedToPendingAsync(string operationId, CancellationToken token) =>
        SendAsync("RETURN_TO_PENDING", operationId, new { operationId }, token);

    public Task<string> ClearAsternAsync(string operationId, CancellationToken token) => SendOperationCommandAsync("CLEAR_ASTERN", operationId, token);
    public Task<string> HoldAsync(string operationId, CancellationToken token) => SendOperationCommandAsync("HOLD", operationId, token);
    public Task<string> ClearContactAsync(string operationId, CancellationToken token) => SendOperationCommandAsync("CLEAR_CONTACT", operationId, token);
    public Task<string> StartTransferAsync(string operationId, CancellationToken token) => SendOperationCommandAsync("START_TRANSFER", operationId, token);
    public Task<string> StopTransferAsync(string operationId, CancellationToken token) => SendOperationCommandAsync("STOP_TRANSFER", operationId, token);
    public Task<string> DisconnectAsync(string operationId, CancellationToken token) => SendOperationCommandAsync("DISCONNECT", operationId, token);
    public Task<string> BreakawayAsync(string operationId, CancellationToken token) => SendOperationCommandAsync("BREAKAWAY", operationId, token);
    public Task<string> ReconcileAsync(string operationId, CancellationToken token) => SendOperationCommandAsync("RECONCILE", operationId, token);

    public Task<string> PublishPoseAsync(OwnshipState ownship, CancellationToken token)
    {
        if (!double.IsFinite(ownship.LatitudeDeg) || !double.IsFinite(ownship.LongitudeDeg) ||
            !double.IsFinite(ownship.AltitudeFt) || !double.IsFinite(ownship.HeadingDeg) ||
            ownship.SpeedKt is not { } speedKt || !double.IsFinite(speedKt) || speedKt < 0)
            return Task.FromException<string>(new InvalidOperationException("AAR pose requires fresh, finite position, heading, and ground speed."));

        OwnshipState? previous;
        lock (_poseLock)
        {
            previous = _previousOwnship;
            _previousOwnship = ownship;
        }
        var pose = AarPoseConverter.Convert(ownship, previous);
        return SendAsync("POSE_UPDATE", null, pose with { TimestampUtc = pose.TimestampUtc + _transport.ServerClockOffset }, token);
    }

    public Task<string> PublishFuelStatusAsync(double currentFuelKg, double capacityKg, bool adapterReady, string? appliedOperationId, double lastAppliedTransferredKg, CancellationToken token,
        IReadOnlyList<KeyValuePair<string, double>>? appliedOperations = null) =>
        SendAsync("FUEL_STATUS", null, new
        {
            currentFuelKg,
            capacityKg,
            adapterReady,
            appliedOperationId,
            lastAppliedTransferredKg,
            // A tanker with several receivers reports what it has given to each of them.
            appliedOperations = appliedOperations?.Select(item => new { operationId = item.Key, transferredKg = item.Value }).ToArray()
        }, token);

    public Task RefreshStateAsync(CancellationToken token) => SendAsync("GET_STATE", null, new { }, token);

    public Task<string> AcknowledgeTransferAsync(string operationId, string proposalId, double targetCumulativeKg, AarFuelProposalResult application, long operationRevision, CancellationToken token) =>
        SendAsync("TRANSFER_ACK", operationId,
            new
            {
                operationId,
                proposalId,
                targetCumulativeKg,
                appliedCumulativeKg = application.AppliedCumulativeKg,
                operationRevision,
                appliedKg = application.AppliedKg,
                status = application.Status.ToString()
            }, token, "transfer-ack-" + proposalId);

    public void HandleEvent(TacticalLinkModuleEvent message)
    {
        if (message.Module != Module || message.ModuleProtocolVersion != ProtocolVersion) return;
        AarState? updated;
        AarState before;
        lock (_stateLock)
        {
            if (message.OperationId is { } operationId && message.OperationRevision is { } revision)
            {
                var previous = _operationRevisions.GetValueOrDefault(operationId);
                if (revision < previous) return;
                _operationRevisions[operationId] = revision;
                PruneOperationRevisions();
            }
            if (message.Kind is "TANKER_MODE_JOINED" or "TANKER_MODE_LEFT" or "TANKER_AVAILABILITY_UPDATED" && StringValue(message.Payload, "availability", out var reported))
                _transport.SetLocalOperationalState("tankerAvailability", reported!);
            before = _state;
            _state = Reduce(_state, message);
            updated = _state;
        }
        LogChanges(before, updated, message);
        StateChanged?.Invoke(updated);
        EventReceived?.Invoke(this, message);
    }

    /// <summary>Always in the log, because a lost contact or a refused command cannot be found out afterwards without it.</summary>
    private static void LogChanges(AarState before, AarState after, TacticalLinkModuleEvent message)
    {
        if (message.Kind == "MODULE_ERROR")
            DataSourceDebugLog.Warn("AAR", $"Command refused | refueling={RefuelingNumber.From(message.OperationId)} message={after.LastError ?? "none"}");
        foreach (var operation in after.Operations.Values)
        {
            var previous = before.Operations.GetValueOrDefault(operation.OperationId);
            if (previous?.Phase == operation.Phase && previous.TransferMode == operation.TransferMode) continue;
            DataSourceDebugLog.Important("AAR", $"Refueling state | refueling={RefuelingNumber.From(operation.OperationId)} operationId={operation.OperationId} from={previous?.Phase.ToString() ?? "none"} to={operation.Phase} " +
                $"mode={operation.TransferMode} station={operation.Station ?? "none"} transferredKg={operation.TransferredKg:0.0} event={message.Kind} reason={after.LastReason ?? "none"}");
        }
    }

    private AarState Reduce(AarState state, TacticalLinkModuleEvent message)
    {
        var payload = message.Payload;
        var operations = new Dictionary<string, AarOperationState>(state.Operations, StringComparer.Ordinal);
        var pending = state.PendingQueue;
        var committedNext = state.CommittedNext;
        var ownPending = state.OwnPendingRequestId;
        var ownTanker = state.OwnTankerParticipantId;
        var fuel = state.FuelSummary;
        var several = state.SeveralReceivers;
        var stations = state.Stations;
        var proposals = state.Proposals;
        var ownPosition = state.OwnQueuePosition;
        var transferMode = state.TransferMode;
        var lastError = message.Kind == "MODULE_ERROR" && StringValue(payload, "message", out var errorText) ? errorText : null;
        // The only command that a server before 0.17 does not know.
        if (message.Kind == "MODULE_ERROR" && StringValue(payload, "code", out var errorCode) && errorCode == "UNKNOWN_AAR_COMMAND")
            lastError = "The TacticalLink server cannot share tracks yet";
        double? maxAllowedKg = message.Kind == "MODULE_ERROR" && NumberValue(payload, "maxAllowedKg", out var maximum) ? maximum : null;

        if (message.Kind == "AAR_STATE")
        {
            operations.Clear();
            if (TryArray(payload, "operations", out var items))
                foreach (var item in items.EnumerateArray())
                    if (TryReadOperation(item) is { } operation)
                    {
                        operations[operation.OperationId] = operation;
                        _operationRevisions[operation.OperationId] = Math.Max(
                            _operationRevisions.GetValueOrDefault(operation.OperationId), operation.Revision);
                    }
            if (TryObject(payload, "queue", out var queue))
            {
                ReadQueue(queue, out pending, out committedNext);
                (several, stations, proposals) = ReadStations(queue);
            }
            else
            {
                pending = [];
                committedNext = null;
                (several, stations, proposals) = (false, [], AarState.Empty.Proposals);
            }
            fuel = TryObject(payload, "fuel", out var fuelNode) ? ReadFuelSummary(fuelNode) : null;
            ownPending = StringValue(payload, "ownPendingRequestId", out var pendingId) ? pendingId : null;
            ownPosition = TryObject(payload, "ownQueuePosition", out var place) ? ReadQueuePosition(place) : null;
        }
        else if (message.Kind == "QUEUE_UPDATED")
        {
            var queueUpdate = TryObject(payload, "queue", out var nestedQueue) ? nestedQueue : payload;
            ReadQueue(queueUpdate, out pending, out committedNext);
            (several, stations, proposals) = ReadStations(queueUpdate);
        }
        else if (message.Kind == "QUEUE_POSITION")
        {
            ownPosition = ReadQueuePosition(payload);
        }
        else if (message.Kind is "TANKER_MODE_JOINED" or "TANKER_MODE_LEFT")
        {
            (several, stations, proposals) = (BooleanValue(payload, "severalReceivers"), [], AarState.Empty.Proposals);
        }

        if (message.Kind is "REQUEST_ACCEPTED" or "OPERATION_STATE" or "OPERATION_SNAPSHOT" or "OPERATION_RECONCILED" or
            "OPERATION_SUSPENDED" or "OPERATION_COMPLETE" or "OPERATION_FAILED" or "OPERATION_CANCELLED" or
            "OPERATION_DISCONNECTING" or "CLEARED_ASTERN" or "CLEARED_CONTACT" or "CONTACT_CAPTURED" or "CONTACT_RELEASED" or
            "REFUELING_STARTED" or "TRANSFER_CONFIRMED" or "TRANSFER_ACCOUNTING_SETTLED" or "TRANSFER_STOPPED" or "PLANNED_AMOUNT_REACHED" or "BREAKAWAY" or "HOLD" or "STATION_UPDATED")
        {
            var operationNode = TryObject(payload, "operation", out var nested) ? nested : payload;
            if (TryReadOperation(operationNode, message) is { } operation)
                // Some events do not repeat the station.
                operations[operation.OperationId] = operation.Station is null ? operation with { Station = state.Operations.GetValueOrDefault(operation.OperationId)?.Station } : operation;
        }

        foreach (var operation in operations.Values.Where(item => item.Phase == AarOperationPhase.Suspended).ToArray())
            if (state.Operations.GetValueOrDefault(operation.OperationId) is { } before)
                operations[operation.OperationId] = operation with
                {
                    PausedFrom = before.Phase == AarOperationPhase.Suspended ? before.PausedFrom
                        : message.Kind == "OPERATION_SUSPENDED" && StringValue(payload, "reason", out var cause) && FuelPauses.Contains(cause!) ? before.Phase
                        : null
                };

        // A server before 0.17 sends no new queue to the tanker with a request.
        if (message.Kind == "REQUEST_QUEUED" && TryReadQueueEntry(payload) is { } asked && asked.TankerParticipantId is { } asTanker && asTanker == _transport.LocalParticipantId &&
            pending.All(entry => entry.RequestId != asked.RequestId))
            pending = [.. pending.Append(asked).OrderBy(entry => entry.QueueOrder)];
        if (message.Kind == "REQUEST_QUEUED" && TryReadQueueEntry(payload) is { } queued && queued.ReceiverParticipantId == _transport.LocalParticipantId)
            (ownPending, ownTanker) = (queued.RequestId, queued.TankerParticipantId);
        if (message.Kind is "TANKER_ADDED_RECEIVER" or "REQUEST_PENDING" && TryReadQueueEntry(payload) is { } added && added.ReceiverParticipantId == _transport.LocalParticipantId)
            (ownPending, ownTanker) = (added.RequestId, added.TankerParticipantId);
        if (message.Kind is "REQUEST_ACCEPTED" or "REQUEST_CANCELLED" or "REQUEST_REJECTED" &&
            payload.TryGetProperty("requestId", out var endedRequest) && endedRequest.ValueKind == JsonValueKind.String && endedRequest.GetString() == ownPending)
            ownPending = null;
        if (ownPending is null) ownPosition = null;

        var fuelNodePresent = TryObject(payload, "fuel", out var nestedFuel);
        if (fuelNodePresent) fuel = ReadFuelSummary(nestedFuel);
        else if (message.Kind == "RESERVE_UPDATED") fuel = ReadFuelSummary(payload);

        if (payload.TryGetProperty("transferMode", out var modeNode) && modeNode.ValueKind == JsonValueKind.String)
            transferMode = ParseTransferMode(modeNode.GetString());
        else if (message.Kind == "AAR_STATE" &&
            operations.Values.FirstOrDefault(operation => operation.Slot == "Active") is { } activeOperation)
            transferMode = activeOperation.TransferMode;
        if (message.Kind == "TANKER_MODE_JOINED") state = state with { TankerJoined = true };
        if (message.Kind == "TANKER_MODE_LEFT") state = state with { TankerJoined = false, TankerAvailability = "Off" };
        if (message.Kind == "TANKER_MODE_JOINED" && payload.TryGetProperty("availability", out var joinedAvailability) && joinedAvailability.ValueKind == JsonValueKind.String)
            state = state with { TankerAvailability = joinedAvailability.GetString() ?? "Unavailable" };
        if (message.Kind == "TANKER_AVAILABILITY_UPDATED" && payload.TryGetProperty("availability", out var availability) && availability.ValueKind == JsonValueKind.String)
            state = state with { TankerAvailability = availability.GetString() ?? "Off" };

        while (operations.Count > 64)
        {
            var oldestTerminal = operations.FirstOrDefault(pair => AarState.IsTerminal(pair.Value.Phase));
            if (oldestTerminal.Key is null) break;
            operations.Remove(oldestTerminal.Key);
        }

        return state with
        {
            TankerJoined = message.Kind is "AAR_STATE" ? IsTankerJoined : state.TankerJoined,
            TankerAvailability = message.Kind is "AAR_STATE" ? CurrentAvailability : state.TankerAvailability,
            FuelSummary = fuel,
            PendingQueue = pending,
            CommittedNext = committedNext,
            Operations = operations,
            OwnPendingRequestId = ownPending,
            TransferMode = transferMode,
            LastEventKind = message.Kind,
            LastError = lastError,
            MaxAllowedKg = maxAllowedKg,
            OwnTankerParticipantId = ownTanker,
            SeveralReceivers = several,
            Stations = stations,
            Proposals = proposals,
            OwnQueuePosition = ownPosition,
            SharedTrack = message.Kind switch
            {
                "TANKER_TRACK_UPDATED" => StringValue(payload, "track", out var track) ? track : null,
                "TANKER_MODE_JOINED" or "TANKER_MODE_LEFT" => null,
                "AAR_STATE" => _transport.LocalOperationalStates.GetValueOrDefault("tankerTrack"),
                _ => state.SharedTrack
            },
            LastReason = StringValue(payload, "reason", out var reason) ? reason : null
        };
    }

    /// <summary>The server continues by itself after these; see FuelRecoveryTime there.</summary>
    private static readonly HashSet<string> FuelPauses = new(StringComparer.Ordinal)
        { "FUEL_ADAPTER_UNAVAILABLE", "TRANSFER_ACK_TIMEOUT", "FUEL_STATE_UNAVAILABLE", "FUEL_STATUS_TIMEOUT" };

    private string CurrentAvailability => _transport.LocalOperationalStates.TryGetValue("tankerAvailability", out var value) ? value : "Off";

    private void PruneOperationRevisions()
    {
        if (_operationRevisions.Count <= MaxOperationRevisions) return;
        var live = _state.Operations.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var operationId in _operationRevisions.Keys.Where(id => !live.Contains(id)).Take(_operationRevisions.Count - MaxOperationRevisions).ToArray())
            _operationRevisions.Remove(operationId);
    }

    private static void ReadQueue(JsonElement queue, out IReadOnlyList<AarQueueEntryState> pending, out AarOperationState? committedNext)
    {
        var result = new List<AarQueueEntryState>();
        if (TryArray(queue, "pending", out var items))
            foreach (var item in items.EnumerateArray())
                if (TryReadQueueEntry(item) is { } request) result.Add(request);
        pending = result.OrderBy(item => item.QueueOrder).ToArray();
        committedNext = TryObject(queue, "committedNext", out var committed) ? TryReadOperation(committed) : null;
    }

    private static (bool Several, IReadOnlyList<AarStationState> Stations, IReadOnlyDictionary<string, IReadOnlyList<string>> Proposals) ReadStations(JsonElement queue)
    {
        if (!BooleanValue(queue, "severalReceivers")) return (false, [], AarState.Empty.Proposals);
        var stations = new List<AarStationState>();
        if (TryArray(queue, "stations", out var items))
            foreach (var item in items.EnumerateArray())
                if (StringValue(item, "station", out var station) && StringValue(item, "state", out var state)) stations.Add(new(station!, state!));
        var proposals = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (TryArray(queue, "proposals", out var offers))
            foreach (var offer in offers.EnumerateArray())
                if (StringValue(offer, "requestId", out var requestId) && TryArray(offer, "stations", out var free))
                    proposals[requestId!] = [.. free.EnumerateArray().Where(node => node.ValueKind == JsonValueKind.String).Select(node => node.GetString()!)];
        return (true, stations, proposals);
    }

    private static AarQueuePositionState? ReadQueuePosition(JsonElement node)
    {
        if (!NumberValue(node, "position", out var position) || !NumberValue(node, "count", out var count)) return null;
        var users = new List<AarStationUser>();
        if (TryArray(node, "stations", out var items))
            foreach (var item in items.EnumerateArray())
                if (StringValue(item, "station", out var station))
                    users.Add(new(station!, StringValue(item, "receiverParticipantId", out var receiver) ? receiver : null, StringValue(item, "status", out var status) ? status! : string.Empty));
        return new((int)position, (int)count, users);
    }

    private static AarOperationState? TryReadOperation(JsonElement node, TacticalLinkModuleEvent? message = null)
    {
        if (!StringValue(node, "operationId", out var id)) id = message?.OperationId;
        if (id is null) return null;
        var phaseText = StringValue(node, "state", out var stateText) ? stateText : message?.Kind;
        var revision = NumberValue(node, "operationRevision", out var ownRevision) ? (long)ownRevision : message?.OperationRevision ?? 0;
        return new AarOperationState(id,
            StringValue(node, "requestId", out var requestId) ? requestId : null,
            StringValue(node, "requestMode", out var requestMode) ? requestMode ?? "Unknown" : "Unknown",
            StringValue(node, "source", out var source) ? source ?? "Unknown" : "Unknown",
            NumberValue(node, "requestedKg", out var requestedKg) ? requestedKg : null,
            StringValue(node, "tankerParticipantId", out var tankerId) ? tankerId : null,
            StringValue(node, "receiverParticipantId", out var receiverId) ? receiverId : null,
            StringValue(node, "slot", out var slot) ? slot ?? "Active" : "Active",
            AarState.ParsePhase(phaseText), revision,
            NumberValue(node, "plannedKg", out var planned) ? planned : 0,
            NumberValue(node, "transferredKg", out var transferred) ? transferred : 0,
            NumberValue(node, "remainingKg", out var remaining) ? remaining : 0,
            NumberValue(node, "effectiveFlowKgPerSecond", out var flow) ? flow : null,
            StringValue(node, "transferMode", out var mode) ? ParseTransferMode(mode) : AarTransferMode.Fuel,
            BooleanValue(node, "fuelOnAuthorized"))
        {
            Station = StringValue(node, "station", out var station) ? station : null
        };
    }

    private static AarQueueEntryState? TryReadQueueEntry(JsonElement node)
    {
        if (!StringValue(node, "requestId", out var id) || id is null) return null;
        return new AarQueueEntryState(id,
            StringValue(node, "receiverParticipantId", out var receiver) ? receiver : null,
            StringValue(node, "tankerParticipantId", out var tanker) ? tanker : null,
            StringValue(node, "source", out var source) ? source ?? "ReceiverRequest" : "ReceiverRequest",
            StringValue(node, "requestMode", out var requestMode) ? requestMode ?? "Unknown" : "Unknown",
            NumberValue(node, "requestedKg", out var requested) ? requested : null,
            NumberValue(node, "queueOrder", out var order) ? (int)order : 0,
            StringValue(node, "status", out var status) ? status ?? "Pending" : "Pending",
            StringValue(node, "operationId", out var operationId) ? operationId : null,
            StringValue(node, "transferMode", out var mode) ? ParseTransferMode(mode) : AarTransferMode.Fuel);
    }

    private static AarFuelSummaryState ReadFuelSummary(JsonElement node) => new(
        NumberValue(node, "currentFuelKg", out var current) ? current : null,
        NumberValue(node, "protectedReserveKg", out var reserve) ? reserve : null,
        NumberValue(node, "committedFuelKg", out var committed) ? committed : null,
        NumberValue(node, "availableToPromiseKg", out var available) ? available : null);

    private static AarTransferMode ParseTransferMode(string? value) => value == "DryHookup" ? AarTransferMode.DryHookup : AarTransferMode.Fuel;
    private static bool TryObject(JsonElement node, string name, out JsonElement value)
    {
        value = default;
        return node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object;
    }
    private static bool TryArray(JsonElement node, string name, out JsonElement value)
    {
        value = default;
        return node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Array;
    }
    private static bool StringValue(JsonElement node, string name, out string? value)
    {
        value = node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
        return value is not null;
    }
    private static bool NumberValue(JsonElement node, string name, out double value)
    {
        value = node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out var number) && double.IsFinite(number) ? number : double.NaN;
        return double.IsFinite(value);
    }
    private static bool BooleanValue(JsonElement node, string name) => node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.True;

    private Task<string> SendOperationCommandAsync(string kind, string operationId, CancellationToken token) =>
        SendAsync(kind, operationId, new { operationId }, token);

    private Task<string> SendAsync(string kind, string? operationId, object payload, CancellationToken token, string? messageId = null) =>
        _transport.SendModuleMessageAsync(Module, ProtocolVersion, kind, operationId, payload, token, messageId);

    private void OnTransportStateChanged(object? sender, EventArgs args)
    {
        // This event also comes with every message and once a second. An answer must not lead to the next question.
        var now = Environment.TickCount64;
        lock (_stateLock)
        {
            if (_transport.ConnectionState != TacticalLinkConnectionState.Connected)
            {
                _refreshedAt = null;
                return;
            }
            if (_refreshedAt is { } last && now - last < RefreshInterval.TotalMilliseconds) return;
            _refreshedAt = now;
        }
        _ = RefreshStateSafelyAsync();
    }

    private async Task RefreshStateSafelyAsync()
    {
        try { await RefreshStateAsync(_applicationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_applicationToken.IsCancellationRequested) { }
        catch (InvalidOperationException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _transport.StateChanged -= OnTransportStateChanged;
        _transport.UnregisterModule(this);
        EventReceived = null;
    }
}
