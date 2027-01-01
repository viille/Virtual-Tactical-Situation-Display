using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TacticalDisplay.Core.Formatting;
using TacticalDisplay.Core.Services;
using TacticalLink.Server.Modules;

namespace TacticalLink.Server.Aar;

public sealed record AarServerEvent(string ParticipantId, string Kind, string? OperationId, long? OperationRevision, object Payload);

public sealed partial class AarModuleHandler(IAarRegistryProvider registry, TimeProvider? timeProvider = null, AarContactConfiguration? contactConfiguration = null, BackgroundLoopMonitor? loopMonitor = null) : IModuleMessageHandler, IModuleOperationalStateChangeSource, IHostedService
{
    private static readonly TimeSpan CompletedResultTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan TransferAckReplayTtl = TimeSpan.FromMinutes(3);
    private const int MaxResultsPerParticipant = 256;
    private const int MaxResultsGlobal = 32_768;
    private const int MaxTransferAckHistoryPerParticipant = MaxOperationsGlobal * 2;
    private const int MaxTransferAckHistoryGlobal = MaxOperationsGlobal * 4;
    private const int MaxSafetyResultsPerParticipant = 64;
    private const int MaxSafetyResultsGlobal = 2_048;
    private const int MaxReportedOperations = 16;
    private const int MaxRequestsGlobal = 10_000;
    private const int MaxOperationsGlobal = 2_048;
    private readonly object _gate = new();
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly AarContactConfiguration _contactConfiguration = contactConfiguration ?? new AarContactConfiguration();
    private readonly Dictionary<string, ParticipantState> _participants = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AarRequest> _requests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AarOperation> _operations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, CachedResult>> _results = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, TransferAckHistory>> _transferAckHistory = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, CachedResult>> _safetyResults = new(StringComparer.Ordinal);
    private long _nextQueueOrder;
    private CancellationTokenSource? _lifecycleCts;
    private Task? _lifecycleTask;

    public string Module => "aar";
    public int ProtocolVersion => 1;
    public event Action<AarServerEvent>? EventReady;
    public event Action<ModuleOperationalStateChange>? OperationalStateChangeRequested;
    /// <summary>Gets one line of JSON for each step of a refueling, without callsigns and participant ids.</summary>
    internal Action<string> Log { get; init; } = Console.WriteLine;
    internal int RequestCountForTests { get { lock (_gate) return _requests.Count; } }
    internal (string State, bool FuelOnAuthorized, double TransferredKg)? OperationForTests(string operationId)
    {
        lock (_gate)
            return _operations.TryGetValue(operationId, out var operation)
                ? (operation.State, operation.FuelOnAuthorized, operation.TransferredKg)
                : null;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _lifecycleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _lifecycleTask = LifecycleLoopAsync(_lifecycleCts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _lifecycleCts?.Cancel();
        if (_lifecycleTask is not null)
        {
            try { await _lifecycleTask.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) when (_lifecycleCts?.IsCancellationRequested == true) { }
        }
        _lifecycleCts?.Dispose();
        _lifecycleCts = null;
    }

    public string? OnParticipantConnected(AarPeerSnapshot peer)
    {
        lock (_gate)
        {
            var state = GetParticipant(peer.ParticipantId);
            if (state.ClientInstanceId is { } previousInstance && previousInstance != peer.ClientInstanceId)
            {
                FailOperations(peer.ParticipantId, "PROCESS_RESTART");
                state.TankerJoined = false;
                state.Track = null;
                // The app takes every other value as joined.
                state.Availability = "Off";
                foreach (var request in _requests.Values.Where(item => item.Status == "Pending" && (item.TankerId == peer.ParticipantId || item.ReceiverId == peer.ParticipantId)).ToArray())
                {
                    request.Status = "Cancelled";
                    request.TerminalAt = _clock.GetUtcNow();
                    // The program that was restarted knows nothing of the request, but the other crew does.
                    Publish(request.TankerId == peer.ParticipantId ? request.ReceiverId : request.TankerId, "REQUEST_CANCELLED", null, null, RequestView(request));
                    if (request.TankerId != peer.ParticipantId) Publish(request.TankerId, "QUEUE_UPDATED", null, null, QueueView(request.TankerId));
                }
            }
            if (state.LastIdentity is { } previous && !SameIdentity(previous, peer)) FailOperations(peer.ParticipantId, "IDENTITY_CHANGED");
            state.ClientInstanceId = peer.ClientInstanceId;
            state.LastIdentity = peer;
            state.IsConnected = true;
            state.DisconnectedAt = null;
            state.ReconnectDeadline = null;
            state.Poses.Clear();
            return state.Availability;
        }
    }

    public string? OnParticipantCapabilitiesChanged(AarPeerSnapshot peer)
    {
        lock (_gate)
        {
            UpdateParticipant(peer);
            var state = GetParticipant(peer.ParticipantId);
            if (!peer.Capabilities.Contains("aar.tanker")) (state.Availability, state.Track) = ("Off", null);
            return state.Availability;
        }
    }

    public void OnParticipantDisconnected(string userId, string participantId, bool explicitDisconnect)
    {
        lock (_gate)
        {
            if (!_participants.TryGetValue(participantId, out var participant)) return;
            participant.IsConnected = false;
            if (participant.TankerJoined && participant.Availability is "Busy" or "Available")
                SetAvailabilityState(null, participant, "Unavailable");
            participant.DisconnectedAt = _clock.GetUtcNow();
            participant.ReconnectDeadline = _clock.GetUtcNow() + (explicitDisconnect ? TimeSpan.Zero : ReconnectTime);
            foreach (var operation in _operations.Values.Where(operation => !IsTerminal(operation.State) && (operation.TankerId == participantId || operation.ReceiverId == participantId)))
            {
                if (operation.TankerId == participantId) operation.TankerReconnectRequired = true;
                if (operation.ReceiverId == participantId) operation.ReceiverReconnectRequired = true;
                Suspend(operation, "NETWORK_LOSS", explicitDisconnect ? TimeSpan.Zero : ReconnectTime);
                // One that was already suspended had no time limit while both crews were there.
                if (operation is { State: "Suspended", ReconnectDeadline: null }) LimitSuspension(operation, explicitDisconnect ? TimeSpan.Zero : ReconnectTime);
            }
            _ = userId;
        }
    }

    public Task HandleAsync(ModuleCommandContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var peer = context.CurrentPeer;
        if (peer is null || peer.ParticipantId != context.ParticipantId)
        {
            context.Reply("MODULE_ERROR", context.OperationId, null, new { messageId = context.MessageId, code = "PARTICIPANT_UNAVAILABLE", message = "Participant state is unavailable." });
            return Task.CompletedTask;
        }

        lock (_gate)
        {
            ExpireResults();
            UpdateParticipant(peer);
            var key = context.MessageId;
            var requestHash = RequestHash(context);
            if (context.Kind == "TRANSFER_ACK" && !HasProposalBoundAckId(context, key))
            {
                context.Reply("MODULE_ERROR", context.OperationId, null, new { messageId = key, code = "INVALID_TRANSFER_ACK_ID", message = "TRANSFER_ACK messageId must be transfer-ack-{proposalId}." });
                return Task.CompletedTask;
            }

            if (TryGetCached(context.ParticipantId, key, out var cached))
            {
                if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(cached.RequestHash), Convert.FromHexString(requestHash)))
                {
                    context.Reply("MODULE_ERROR", context.OperationId, null, new { messageId = key, code = "IDEMPOTENCY_CONFLICT", message = "The message ID was already used for a different command." });
                    return Task.CompletedTask;
                }
                context.Reply(cached.Kind, cached.OperationId, cached.OperationRevision, cached.Payload);
                SendCurrentSnapshot(context, cached.RequestId, cached.OperationId);
                return Task.CompletedTask;
            }

            if (TryGetTransferAckHistory(context.ParticipantId, key, out var ackHistory))
            {
                if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(ackHistory.RequestHash), Convert.FromHexString(requestHash)))
                {
                    context.Reply("MODULE_ERROR", context.OperationId, null, new { messageId = key, code = "IDEMPOTENCY_CONFLICT", message = "The message ID was already used for a different command." });
                    return Task.CompletedTask;
                }

                if (ackHistory.Response.Kind == "MODULE_ERROR")
                {
                    context.Reply(ackHistory.Response.Kind, ackHistory.Response.OperationId, ackHistory.Response.OperationRevision, ackHistory.Response.Payload);
                    return Task.CompletedTask;
                }

                var operation = ackHistory.OperationId is { } operationId ? _operations.GetValueOrDefault(operationId) : null;
                if (operation is not null && (operation.TankerId == context.ParticipantId || operation.ReceiverId == context.ParticipantId))
                    SendCurrentSnapshot(context, null, operation.Id);
                else
                    context.Reply(ackHistory.Response.Kind, ackHistory.Response.OperationId, ackHistory.Response.OperationRevision, ackHistory.Response.Payload);
                return Task.CompletedTask;
            }

            var safetyCommand = IsSafetyCommand(context.Kind);
            if (RequiresIdempotencyCache(context.Kind) && !safetyCommand && context.Kind != "TRANSFER_ACK") MakeRoomForResult(context.ParticipantId);

            var response = Execute(context, peer);
            LogRefusal(context, response);
            if (context.Kind != "POSE_UPDATE" || response.Kind == "MODULE_ERROR")
                context.Reply(response.Kind, response.OperationId, response.OperationRevision, response.Payload);
            if (RequiresIdempotencyCache(context.Kind) && context.Kind != "TRANSFER_ACK")
                Remember(context.ParticipantId, key, requestHash, response, context.Kind);
            if (context.Kind == "TRANSFER_ACK" && TryGetString(context.Payload, "proposalId", out var proposalId))
            {
                var ackOperationId = response.OperationId ?? context.OperationId;
                if (ackOperationId is null && TryGetString(context.Payload, "operationId", out var payloadOperationId))
                    ackOperationId = payloadOperationId;
                RememberTransferAck(context.ParticipantId, key, requestHash, proposalId, ackOperationId, response);
            }
            return Task.CompletedTask;
        }
    }

    private CommandResponse Execute(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        try
        {
            return context.Kind switch
            {
                "PING" => Result("PONG", null, null, new { messageId = context.MessageId }),
                "JOIN_AS_TANKER" => JoinTanker(context, peer),
                "LEAVE_TANKER_MODE" => LeaveTanker(context, peer),
                "SET_TANKER_TRACK" => SetTrack(context, peer),
                "SET_PROTECTED_RESERVE" => SetReserve(context, peer),
                "SET_TANKER_AVAILABILITY" => SetAvailability(context, peer),
                "FUEL_STATUS" => UpdateFuelStatus(context, peer),
                "POSE_UPDATE" => UpdatePose(context, peer),
                "TRANSFER_ACK" => AcknowledgeTransfer(context, peer),
                "RECONCILE" => Reconcile(context, peer),
                "ADD_RECEIVER_TO_QUEUE" => AddReceiverToQueue(context, peer),
                "REMOVE_QUEUE_ENTRY" => RemoveQueueEntry(context, peer),
                "MOVE_QUEUE_ENTRY" => MoveQueueEntry(context, peer),
                "SET_PLANNED_ONLOAD" => SetPlannedOnload(context, peer),
                "SET_TRANSFER_MODE" => SetTransferMode(context, peer),
                "SET_STATION" => SetStation(context, peer),
                "RETURN_TO_PENDING" => ReturnCommittedToPending(context, peer),
                "CLEAR_ASTERN" => ClearAstern(context, peer),
                "HOLD" => Hold(context, peer),
                "START_TRANSFER" => StartTransfer(context, peer),
                "STOP_TRANSFER" => StopTransfer(context, peer),
                "REQUEST_REFUEL" => RequestRefuel(context, peer),
                "ACCEPT_REQUEST" => AcceptRequest(context, peer),
                "REJECT_REQUEST" => RejectRequest(context, peer),
                "CANCEL_REQUEST" => CancelRequest(context, peer),
                "CANCEL_COMMITMENT" => CancelCommitment(context, peer),
                "CLEAR_CONTACT" => ClearContact(context, peer),
                "DISCONNECT" => ChangeActiveState(context, peer, "Complete", "OPERATION_COMPLETE"),
                "BREAKAWAY" when context.Payload.ValueKind == JsonValueKind.Object && context.Payload.TryGetProperty("all", out var all) && all.ValueKind == JsonValueKind.True => BreakAwayAll(context, peer),
                "BREAKAWAY" => ChangeActiveState(context, peer, "Breakaway", "BREAKAWAY"),
                "GET_STATE" => GetState(context, peer),
                _ => Result("MODULE_ERROR", context.OperationId, null, new { messageId = context.MessageId, code = "UNKNOWN_AAR_COMMAND", message = "Unsupported AAR command." })
            };
        }
        catch (ArgumentException ex)
        {
            return Result("MODULE_ERROR", context.OperationId, null, new { messageId = context.MessageId, code = "INVALID_AAR_COMMAND", message = ex.Message });
        }
        catch (AarLimitExceededException ex)
        {
            return Result("MODULE_ERROR", context.OperationId, null,
                new { messageId = context.MessageId, code = "PLANNED_AMOUNT_EXCEEDS_SAFE_MAXIMUM", message = ex.Message, maxAllowedKg = ex.MaximumKg });
        }
        catch (InvalidOperationException ex)
        {
            return Result("MODULE_ERROR", context.OperationId, null, new { messageId = context.MessageId, code = "AAR_NOT_ALLOWED", message = ex.Message });
        }
    }

    private CommandResponse JoinTanker(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        RequireCapability(peer, "aar.tanker");
        var state = GetParticipant(peer.ParticipantId);
        if (state.Availability == "Busy") throw new InvalidOperationException("A tanker with an active operation cannot leave or rejoin tanker mode.");
        if (!HasNonTerminalOperation(peer.ParticipantId))
            state.SeveralReceivers = context.Payload.ValueKind == JsonValueKind.Object && context.Payload.TryGetProperty("severalReceivers", out var several) && several.ValueKind == JsonValueKind.True;
        state.TankerJoined = true;
        state.Availability = "Unavailable";
        context.SetOperationalState("tankerAvailability", state.Availability);
        return Result("TANKER_MODE_JOINED", null, null, new { availability = state.Availability, requiresReserve = !state.ReserveSet, severalReceivers = state.SeveralReceivers });
    }

    private CommandResponse LeaveTanker(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        RequireCapability(peer, "aar.tanker");
        var state = GetParticipant(peer.ParticipantId);
        if (HasNonTerminalOperation(peer.ParticipantId)) throw new InvalidOperationException("Tanker mode cannot be left while an accepted operation exists.");
        foreach (var request in _requests.Values.Where(item => item.TankerId == peer.ParticipantId && item.Status == "Pending").ToArray())
        {
            request.Status = "Cancelled";
            request.TerminalAt = _clock.GetUtcNow();
            Notify(context, request.ReceiverId, "REQUEST_CANCELLED", null, null, RequestViewFor(request, request.ReceiverId));
        }
        Notify(context, peer.ParticipantId, "QUEUE_UPDATED", null, null, QueueView(peer.ParticipantId));
        state.TankerJoined = false;
        state.SeveralReceivers = false;
        state.Track = null;
        state.Availability = "Off";
        context.SetOperationalState("tankerAvailability", "Off");
        return Result("TANKER_MODE_LEFT", null, null, new { availability = "Off" });
    }

    /// <summary>The racetrack of the tanker, for everyone nearby. No track takes it away.</summary>
    private CommandResponse SetTrack(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        RequireTanker(peer);
        TankerTrack? track = null;
        if (OptionalString(context.Payload, "track") is { Length: > 0 } text && !TankerTrack.TryParse(text, out track)) throw new ArgumentException("The track is not valid.");
        var state = GetParticipant(peer.ParticipantId);
        state.Track = track?.ToString();
        context.SetOperationalState("tankerTrack", state.Track ?? string.Empty);
        return Result("TANKER_TRACK_UPDATED", null, null, new { track = state.Track });
    }

    public string? GetTrack(string participantId)
    {
        lock (_gate) return _participants.GetValueOrDefault(participantId)?.Track;
    }

    private CommandResponse SetReserve(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        RequireTanker(peer);
        var reserve = Number(context.Payload, "protectedReserveKg", 0, 1_000_000);
        var state = GetParticipant(peer.ParticipantId);
        if (state.FuelCapacityKg is { } capacity && reserve > capacity) throw new ArgumentException("Protected reserve cannot exceed current tanker capacity.");
        state.ProtectedReserveKg = reserve;
        state.ReserveSet = true;
        if (state.Availability == "Available" && AvailableToPromise(peer.ParticipantId) <= 0) SetAvailabilityState(context, state, "Unavailable");
        return Result("RESERVE_UPDATED", null, null, FuelSummary(peer.ParticipantId));
    }

    private CommandResponse SetAvailability(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        RequireTanker(peer);
        var requested = String(context.Payload, "availability");
        if (requested is not ("Available" or "Unavailable")) throw new ArgumentException("Availability must be Available or Unavailable.");
        var state = GetParticipant(peer.ParticipantId);
        if (requested == "Available" && state.AdapterReady && (!state.ReserveSet || state.CurrentFuelKg is null || state.FuelCapacityKg is null))
            throw new InvalidOperationException("A protected reserve and current fuel state are required when live fuel transfer is available.");
        if (requested == "Available" && state.AdapterReady && AvailableToPromise(peer.ParticipantId) <= 0)
            throw new InvalidOperationException("No tanker fuel is available above the protected reserve and accepted commitments.");
        SetAvailabilityState(context, state, requested);
        return Result("TANKER_AVAILABILITY_UPDATED", null, null, new { availability = requested, fuel = FuelSummary(peer.ParticipantId) });
    }

    private CommandResponse UpdateFuelStatus(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        var state = GetParticipant(peer.ParticipantId);
        var current = Number(context.Payload, "currentFuelKg", 0, 2_000_000);
        var capacity = Number(context.Payload, "capacityKg", 0.001, 2_000_000);
        if (current > capacity) throw new ArgumentException("Current fuel cannot exceed capacity.");
        if (!context.Payload.TryGetProperty("adapterReady", out var readyNode) || readyNode.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ArgumentException("adapterReady is required.");
        var ready = readyNode.GetBoolean();
        state.CurrentFuelKg = current;
        state.FuelCapacityKg = capacity;
        var now = _clock.GetUtcNow();
        if (!ready) state.FuelReadySince = null;
        else if (state.FuelReadySince is null || now - state.FuelUpdatedAt > FuelStatusLifetime) state.FuelReadySince = now;
        state.AdapterReady = ready;
        state.FuelUpdatedAt = now;
        state.UnreportedKg = 0;
        state.AppliedKg.Clear();
        if (OptionalString(context.Payload, "appliedOperationId") is { } appliedOperationId && TryReadAppliedKg(context.Payload, "lastAppliedTransferredKg", out var applied))
            state.AppliedKg[appliedOperationId] = applied;
        // A tanker with several receivers reports what it has given to each of them.
        if (context.Payload.TryGetProperty("appliedOperations", out var appliedOperations) && appliedOperations.ValueKind == JsonValueKind.Array)
            foreach (var item in appliedOperations.EnumerateArray().Take(MaxReportedOperations))
                if (item.ValueKind == JsonValueKind.Object && OptionalString(item, "operationId") is { } reportedId && TryReadAppliedKg(item, "transferredKg", out var reportedKg))
                    state.AppliedKg[reportedId] = reportedKg;
        if (!ready && state.Availability == "Available") SetAvailabilityState(context, state, "Unavailable");
        if (!ready)
            foreach (var operation in _operations.Values.Where(item => item.TransferMode == "Fuel" && !IsTerminal(item.State) && (item.TankerId == peer.ParticipantId || item.ReceiverId == peer.ParticipantId)))
                Suspend(operation, "FUEL_ADAPTER_UNAVAILABLE", FuelRecoveryTime);
        return Result("FUEL_STATUS_ACCEPTED", null, null, new { adapterReady = ready });
    }

    private static bool TryReadAppliedKg(JsonElement payload, string name, out double kg)
    {
        kg = 0;
        return payload.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.Number && node.TryGetDouble(out kg) && double.IsFinite(kg) && kg >= 0;
    }

    private CommandResponse UpdatePose(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        var timestamp = context.Payload.TryGetProperty("timestampUtc", out var timeNode) && timeNode.TryGetDateTimeOffset(out var parsedTime)
            ? parsedTime
            : throw new ArgumentException("timestampUtc is required.");
        if (timestamp > _clock.GetUtcNow().AddSeconds(2) || timestamp < _clock.GetUtcNow().AddSeconds(-3))
            throw new ArgumentException("The pose timestamp is outside the accepted freshness window.");
        var pose = new AarPose(timestamp,
            Number(context.Payload, "latitudeDeg", -90, 90),
            Number(context.Payload, "longitudeDeg", -180, 180),
            Number(context.Payload, "altitudeMeters", -1000, 100000),
            Number(context.Payload, "headingDeg", 0, 359.999999),
            Number(context.Payload, "velocityNorthMps", -1000, 1000),
            Number(context.Payload, "velocityEastMps", -1000, 1000),
            Number(context.Payload, "velocityDownMps", -1000, 1000));
        var state = GetParticipant(peer.ParticipantId);
        if (state.Poses.LastOrDefault() is { } previous && pose.TimestampUtc <= previous.TimestampUtc)
            return Result("POSE_IGNORED", null, null, new { reason = "STALE_OR_DUPLICATE_POSE" });
        state.Poses.Enqueue(pose);
        while (state.Poses.Count > 40) state.Poses.Dequeue();
        EvaluateContact(peer.ParticipantId, pose.TimestampUtc);
        return Result("POSE_ACCEPTED", null, null, new { timestampUtc = pose.TimestampUtc });
    }

    private void EvaluateContact(string participantId, DateTimeOffset sampleTime)
    {
        foreach (var operation in _operations.Values.Where(item => item.Slot == "Active" && !IsTerminal(item.State) &&
                     (item.TankerId == participantId || item.ReceiverId == participantId)).ToArray())
        {
            var contactArea = GetContactArea(operation);
            var tankerHistory = GetParticipant(operation.TankerId).Poses;
            var receiverHistory = GetParticipant(operation.ReceiverId).Poses;
            if (tankerHistory.Count == 0 || receiverHistory.Count == 0) continue;
            var commonTime = tankerHistory.Last().TimestampUtc < receiverHistory.Last().TimestampUtc
                ? tankerHistory.Last().TimestampUtc
                : receiverHistory.Last().TimestampUtc;
            var tankerPose = At(tankerHistory, commonTime);
            var receiverPose = At(receiverHistory, commonTime);
            if (tankerPose is null || receiverPose is null ||
                !AarContactGeometry.TryMeasure(tankerPose, receiverPose, contactArea, _clock.GetUtcNow(), out var relative))
            {
                if (operation.State is "Contact" or "Refueling") LoseContact(operation);
                continue;
            }

            var capture = AarContactGeometry.IsInsideCapture(relative, contactArea);
            var release = AarContactGeometry.IsInsideRelease(relative, contactArea);
            var now = commonTime;
            if (operation.State == "ClearedContact" && operation.ClearanceValid)
            {
                operation.CaptureSince = capture ? operation.CaptureSince ?? now : null;
                if (operation.CaptureSince is { } captured && now - captured >= _contactConfiguration.EffectiveCaptureDebounce)
                {
                    operation.State = "Contact";
                    operation.Revision++;
                    operation.ContactEstablishedAt = now;
                    Publish(operation.TankerId, "CONTACT_CAPTURED", operation.Id, operation.Revision, OperationView(operation));
                    Publish(operation.ReceiverId, "CONTACT_CAPTURED", operation.Id, operation.Revision, ReceiverOperationView(operation));
                }
            }
            else if (operation.State is "Contact" or "Refueling")
            {
                operation.ReleaseSince = release ? null : operation.ReleaseSince ?? now;
                if (operation.ReleaseSince is { } released && now - released >= _contactConfiguration.EffectiveReleaseDebounce)
                {
                    LoseContact(operation);
                }
            }
        }
        _ = sampleTime;
    }

    private CommandResponse AcknowledgeTransfer(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        var operationId = context.OperationId ?? String(context.Payload, "operationId");
        if (!_operations.TryGetValue(operationId, out var operation))
            throw new InvalidOperationException("The transfer operation is no longer available.");
        if (peer.ParticipantId != operation.TankerId && peer.ParticipantId != operation.ReceiverId)
            throw new InvalidOperationException("The participant does not own this operation.");
        var proposalId = String(context.Payload, "proposalId");
        var proposalRevision = Number(context.Payload, "operationRevision", 1, long.MaxValue);
        var targetCumulative = Number(context.Payload, "targetCumulativeKg", 0, 2_000_000);
        var applied = Number(context.Payload, "appliedCumulativeKg", 0, 2_000_000);
        var appliedKg = Number(context.Payload, "appliedKg", 0, 2_000_000);
        WriteLog(new
        {
            eventName = "aar_fuel_written",
            refueling = RefuelingNumber.From(operationId),
            aircraft = peer.ParticipantId == operation.TankerId ? "tanker" : "receiver",
            status = OptionalString(context.Payload, "status") is "Success" or "Partial" or "Failed" ? OptionalString(context.Payload, "status") : "unknown",
            appliedKg,
            appliedCumulativeKg = applied,
            targetCumulativeKg = targetCumulative
        });

        if (operation.CancelledTransfer is { } cancelled)
        {
            if (proposalId != cancelled.Proposal.Id)
                return StaleTransferAck(peer, operation);
            if (proposalRevision != cancelled.Proposal.Revision || Math.Abs(targetCumulative - cancelled.Proposal.TargetCumulativeKg) > 0.01)
                throw new InvalidOperationException("The acknowledgement does not match the exact cancelled proposal settlement.");
            if (!IsTerminal(operation.State) && cancelled.Deadline <= _clock.GetUtcNow())
            {
                ExpireCancelledTransferSettlement(operation, cancelled);
                throw new InvalidOperationException("The cancelled transfer settlement expired; explicit reconciliation is required.");
            }
            return SettleCancelledTransfer(peer, operation, cancelled, applied, appliedKg);
        }

        if (operation.PendingTransfer is null)
            return StaleTransferAck(peer, operation);
        if (operation.State is not ("Refueling" or "Disconnecting"))
            throw new InvalidOperationException("There is no pending transfer proposal to acknowledge.");
        var pending = operation.PendingTransfer;
        if (proposalId != pending.Id || proposalRevision != pending.Revision)
            return StaleTransferAck(peer, operation);
        if (Math.Abs(targetCumulative - pending.TargetCumulativeKg) > 0.01 ||
            applied + 0.05 < operation.TransferredKg || applied > pending.TargetCumulativeKg + 0.05)
        {
            Suspend(operation, "TRANSFER_ACK_MISMATCH", TimeSpan.FromSeconds(5));
            throw new InvalidOperationException("Transfer acknowledgement did not match the outstanding proposal.");
        }
        RecordAppliedWatermark(peer.ParticipantId, operation.Id, applied);
        NoteUnreportedFuel(peer.ParticipantId, operation, peer.ParticipantId == operation.TankerId ? pending.TankerAppliedKg : pending.ReceiverAppliedKg, applied);
        if (peer.ParticipantId == operation.TankerId) pending.TankerAppliedKg = applied;
        else pending.ReceiverAppliedKg = applied;
        if (pending.TankerAppliedKg is { } tankerApplied && pending.ReceiverAppliedKg is { } receiverApplied)
        {
            operation.TankerAppliedKg = tankerApplied;
            operation.ReceiverAppliedKg = receiverApplied;
            if (operation.State == "Disconnecting")
            {
                operation.TransferredKg = Math.Min(operation.PlannedKg, Math.Max(operation.TransferredKg, Math.Min(tankerApplied, receiverApplied)));
                operation.PendingTransfer = null;
                CompleteDisconnect(context, operation);
                return Result("TRANSFER_ACK_ACCEPTED", operation.Id, operation.Revision,
                    peer.ParticipantId == operation.TankerId ? OperationView(operation) : ReceiverOperationView(operation));
            }
            // Only fuel that both aircraft counted is transferred. The next proposal gives each aircraft what it still misses,
            // so a partial write corrects itself instead of ending the refueling.
            var confirmedKg = Math.Min(operation.PlannedKg, Math.Max(operation.TransferredKg, Math.Min(tankerApplied, receiverApplied)));
            operation.ProposalsWithoutProgress = confirmedKg - operation.TransferredKg > 0.01 ? 0 : operation.ProposalsWithoutProgress + 1;
            operation.TransferredKg = confirmedKg;
            operation.PendingTransfer = null;
            operation.Revision++;
            Publish(operation.TankerId, "TRANSFER_CONFIRMED", operation.Id, operation.Revision, OperationView(operation));
            Publish(operation.ReceiverId, "TRANSFER_CONFIRMED", operation.Id, operation.Revision, ReceiverOperationView(operation));
            if (operation.TransferredKg >= operation.PlannedKg - 0.01 && !operation.FillsToTheEnd)
            {
                operation.FuelOnAuthorized = false;
                operation.State = "Contact";
                operation.Revision++;
                Publish(operation.TankerId, "PLANNED_AMOUNT_REACHED", operation.Id, operation.Revision, OperationView(operation));
                Publish(operation.ReceiverId, "PLANNED_AMOUNT_REACHED", operation.Id, operation.Revision, ReceiverOperationView(operation));
            }
            else if (operation.ProposalsWithoutProgress >= MaximumProposalsWithoutProgress) StopAtFuelLimit(operation, "NO_FUEL_PROGRESS");
        }
        return Result("TRANSFER_ACK_ACCEPTED", operation.Id, operation.Revision,
            peer.ParticipantId == operation.TankerId ? OperationView(operation) : ReceiverOperationView(operation));
    }

    private CommandResponse StaleTransferAck(AarPeerSnapshot peer, AarOperation operation)
    {
        var view = peer.ParticipantId == operation.TankerId ? OperationView(operation) : ReceiverOperationView(operation);
        return Result("OPERATION_SNAPSHOT", operation.Id, operation.Revision, view);
    }

    private CommandResponse SettleCancelledTransfer(AarPeerSnapshot peer, AarOperation operation,
        CancelledTransferSettlement settlement, double appliedCumulativeKg, double appliedKg)
    {
        var proposal = settlement.Proposal;
        var tanker = peer.ParticipantId == operation.TankerId;
        var baseCumulativeKg = proposal.TargetCumulativeKg - (tanker ? proposal.TankerDeltaKg : proposal.ReceiverDeltaKg);
        if (appliedCumulativeKg + 0.05 < baseCumulativeKg || appliedCumulativeKg > proposal.TargetCumulativeKg + 0.05 ||
            Math.Abs((appliedCumulativeKg - baseCumulativeKg) - appliedKg) > 0.05)
            throw new InvalidOperationException("The cancelled proposal result is outside its exact cumulative range.");

        var existing = tanker ? settlement.TankerAppliedKg : settlement.ReceiverAppliedKg;
        if (existing is { } prior && Math.Abs(prior - appliedCumulativeKg) > 0.05)
            throw new InvalidOperationException("A cancelled proposal acknowledgement conflicts with its earlier result.");
        NoteUnreportedFuel(peer.ParticipantId, operation, existing, appliedCumulativeKg);
        if (tanker) settlement.TankerAppliedKg = appliedCumulativeKg;
        else settlement.ReceiverAppliedKg = appliedCumulativeKg;
        RecordAppliedWatermark(peer.ParticipantId, operation.Id, appliedCumulativeKg);

        if (settlement.TankerAppliedKg is not { } tankerApplied || settlement.ReceiverAppliedKg is not { } receiverApplied)
            return Result("TRANSFER_SETTLEMENT_RECORDED", operation.Id, operation.Revision,
                peer.ParticipantId == operation.TankerId ? OperationView(operation) : ReceiverOperationView(operation));

        operation.CancelledTransfer = null;
        // Different results are kept for each aircraft; the next proposal evens them out.
        operation.TankerAppliedKg = tankerApplied;
        operation.ReceiverAppliedKg = receiverApplied;
        operation.TransferredKg = Math.Min(operation.PlannedKg, Math.Max(operation.TransferredKg, Math.Min(tankerApplied, receiverApplied)));
        operation.Revision++;
        Publish(operation.TankerId, "TRANSFER_ACCOUNTING_SETTLED", operation.Id, operation.Revision, OperationView(operation));
        Publish(operation.ReceiverId, "TRANSFER_ACCOUNTING_SETTLED", operation.Id, operation.Revision, ReceiverOperationView(operation));
        return Result("TRANSFER_SETTLEMENT_ACCEPTED", operation.Id, operation.Revision,
            peer.ParticipantId == operation.TankerId ? OperationView(operation) : ReceiverOperationView(operation));
    }

    private void RecordAppliedWatermark(string participantId, string operationId, double applied)
    {
        GetParticipant(participantId).AppliedKg[operationId] = applied;
    }

    /// <summary>The last fuel report of this aircraft does not include the portion that it has just confirmed.</summary>
    private void NoteUnreportedFuel(string participantId, AarOperation operation, double? alreadyConfirmedKg, double appliedKg)
    {
        if (alreadyConfirmedKg is not null) return;
        GetParticipant(participantId).UnreportedKg += Math.Max(0, appliedKg - (participantId == operation.TankerId ? operation.TankerAppliedKg : operation.ReceiverAppliedKg));
    }

    private void ProposeTransfer(AarOperation operation, DateTimeOffset now)
    {
        if (operation.CancelledTransfer is not null) return;
        if (operation.PendingTransfer is not null)
        {
            if (now - operation.PendingTransfer.CreatedAt > TransferAckTimeout)
                Suspend(operation, "TRANSFER_ACK_TIMEOUT", FuelRecoveryTime);
            return;
        }
        if (IsTankerWritingForAnother(operation)) return;
        // Counted from the previous proposal, so the flow continues as soon as both aircraft have confirmed a portion.
        if (now - (operation.PreviousProposalCreatedAt ?? DateTimeOffset.MinValue) < TimeSpan.FromSeconds(1)) return;
        var tankerPoses = GetParticipant(operation.TankerId).Poses;
        var receiverPoses = GetParticipant(operation.ReceiverId).Poses;
        if (tankerPoses.Count == 0 || receiverPoses.Count == 0)
        {
            Suspend(operation, "CONTACT_POSE_UNAVAILABLE");
            return;
        }
        var poseTime = tankerPoses.Last().TimestampUtc < receiverPoses.Last().TimestampUtc ? tankerPoses.Last().TimestampUtc : receiverPoses.Last().TimestampUtc;
        var tankerPose = At(tankerPoses, poseTime);
        var receiverPose = At(receiverPoses, poseTime);
        if (tankerPose is null || receiverPose is null ||
            !AarContactGeometry.TryMeasure(tankerPose, receiverPose, _contactConfiguration, now, out var relative))
        {
            Suspend(operation, "CONTACT_GEOMETRY_UNCERTAIN");
            return;
        }
        if (!AarContactGeometry.IsInsideRelease(relative, GetContactArea(operation)))
        {
            LoseContact(operation);
            return;
        }
        var tanker = GetParticipant(operation.TankerId);
        var receiver = GetParticipant(operation.ReceiverId);
        if (tanker.CurrentFuelKg is null || receiver.CurrentFuelKg is null || receiver.FuelCapacityKg is null)
        {
            Suspend(operation, "FUEL_STATE_UNAVAILABLE", FuelRecoveryTime);
            return;
        }
        var tankerHeadroom = UncommittedFuelKg(operation.TankerId, operation);
        var receiverHeadroom = receiver.FuelCapacityKg.Value - receiver.CurrentFuelKg.Value - receiver.UnreportedKg;
        if (operation.FillsToTheEnd)
        {
            // The receiver has used fuel since the tanker accepted, and uses more during the transfer.
            operation.PlannedKg = Math.Max(operation.PlannedKg, operation.TransferredKg + Math.Min(receiverHeadroom, tankerHeadroom - FuelLimitMarginKg));
            // The last kilograms are never reached, because the engines keep running.
            if (receiverHeadroom <= FuelLimitMarginKg)
            {
                StopAtFuelLimit(operation, "RECEIVER_FULL");
                return;
            }
        }
        var remaining = operation.PlannedKg - operation.TransferredKg;
        if (remaining <= 0.01 && !(operation.FillsToTheEnd && tankerHeadroom <= FuelLimitMarginKg + 0.01))
        {
            StopAtPlannedAmount(operation);
            return;
        }
        // A portion that is too small to count would never be confirmed.
        if (tankerHeadroom <= FuelLimitMarginKg + 0.01)
        {
            StopAtFuelLimit(operation, "TANKER_RESERVE_REACHED");
            return;
        }
        if (receiverHeadroom <= 0.01 || receiverHeadroom <= FuelLimitMarginKg && receiverHeadroom < remaining - 0.01)
        {
            StopAtFuelLimit(operation, "RECEIVER_FULL");
            return;
        }
        // A verified write takes longer than a second in some simulators, so each proposal covers the time since the previous one.
        // With several receivers each of them waits for the portions of the others.
        var sharing = ActiveOperations(operation.TankerId).Count(other => other.State == "Refueling" && other.FuelOnAuthorized);
        var cycleSeconds = operation.PreviousProposalCreatedAt is { } previousProposal
            ? Math.Clamp((now - previousProposal).TotalSeconds, 1, MaximumProposalSeconds * Math.Max(1, sharing))
            : 1;
        operation.PreviousProposalCreatedAt = now;
        var amount = Math.Min(operation.EffectiveFlowKgPerSecond * cycleSeconds,
            Math.Min(remaining, Math.Min(tankerHeadroom - FuelLimitMarginKg, receiverHeadroom)));
        if (amount <= 0) return;
        var target = operation.TransferredKg + amount;
        var proposal = new AarTransferProposal(Guid.NewGuid().ToString("N"), amount, target, now, operation.Revision + 1)
        {
            TankerDeltaKg = target - operation.TankerAppliedKg,
            ReceiverDeltaKg = target - operation.ReceiverAppliedKg
        };
        // An aircraft that is already at the target has nothing to write; the other one catches up.
        if (proposal.TankerDeltaKg <= 0.01) proposal.TankerAppliedKg = operation.TankerAppliedKg;
        if (proposal.ReceiverDeltaKg <= 0.01) proposal.ReceiverAppliedKg = operation.ReceiverAppliedKg;
        operation.PendingTransfer = proposal;
        operation.Revision++;
        if (proposal.TankerAppliedKg is null)
            Publish(operation.TankerId, "TRANSFER_PROPOSAL", operation.Id, operation.Revision,
                new { proposalId = proposal.Id, participantRole = "Tanker", deltaKg = proposal.TankerDeltaKg, targetCumulativeKg = target, operationRevision = operation.Revision });
        if (proposal.ReceiverAppliedKg is null)
            Publish(operation.ReceiverId, "TRANSFER_PROPOSAL", operation.Id, operation.Revision,
                new { operationId = operation.Id, status = "TRANSFER_IN_PROGRESS", proposalId = proposal.Id, participantRole = "Receiver", deltaKg = proposal.ReceiverDeltaKg, targetCumulativeKg = target, operationRevision = operation.Revision });
    }

    private AarPose? At(Queue<AarPose> poses, DateTimeOffset timestamp)
    {
        var ordered = poses.OrderBy(pose => pose.TimestampUtc).ToArray();
        var before = ordered.LastOrDefault(pose => pose.TimestampUtc <= timestamp);
        var after = ordered.FirstOrDefault(pose => pose.TimestampUtc >= timestamp);
        if (before is not null && after is not null)
        {
            if (before.TimestampUtc == after.TimestampUtc) return before;
            var gap = after.TimestampUtc - before.TimestampUtc;
            if (gap <= _contactConfiguration.EffectiveMaximumAlignmentGap)
            {
                return AarContactGeometry.InterpolatePose(before, after, timestamp);
            }
        }

        return null;
    }

    /// <summary>Ends the flow but keeps the contact: a reached fuel limit is a normal end of a transfer.</summary>
    private void StopAtFuelLimit(AarOperation operation, string reason)
    {
        operation.FuelOnAuthorized = false;
        operation.State = "Contact";
        operation.Revision++;
        Publish(operation.TankerId, "TRANSFER_STOPPED", operation.Id, operation.Revision, new { operation = OperationView(operation), reason });
        Publish(operation.ReceiverId, "TRANSFER_STOPPED", operation.Id, operation.Revision, new { operation = ReceiverOperationView(operation), reason });
    }

    private void StopAtPlannedAmount(AarOperation operation)
    {
        operation.PendingTransfer = null;
        operation.FuelOnAuthorized = false;
        operation.State = "Contact";
        operation.Revision++;
        Publish(operation.TankerId, "PLANNED_AMOUNT_REACHED", operation.Id, operation.Revision, OperationView(operation));
        Publish(operation.ReceiverId, "PLANNED_AMOUNT_REACHED", operation.Id, operation.Revision, ReceiverOperationView(operation));
    }

    private CommandResponse RequestRefuel(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        RequireCapability(peer, "aar.receiver");
        var tankerId = String(context.Payload, "tankerParticipantId");
        var tanker = context.GetPeers().FirstOrDefault(candidate => candidate.ParticipantId == tankerId && candidate.IsConnected)
            ?? throw new InvalidOperationException("The selected tanker is no longer connected.");
        RequireCapability(tanker, "aar.tanker");
        var tankerState = GetParticipant(tankerId);
        var receiverState = GetParticipant(peer.ParticipantId);
        if (HasLiveReceiverWork(peer.ParticipantId)) throw new InvalidOperationException("This receiver already has a pending request or live AAR operation.");
        var transferMode = OptionalString(context.Payload, "transferMode") ?? "Fuel";
        if (transferMode is not ("Fuel" or "DryHookup")) throw new ArgumentException("transferMode must be Fuel or DryHookup.");
        if (transferMode == "Fuel")
        {
            EnsureFreshFuelState(receiverState, "receiver");
            EnsureFreshFuelState(tankerState, "tanker");
        }
        if (!tankerState.TankerJoined || tankerState.Availability is not ("Available" or "Busy")) throw new InvalidOperationException("The selected tanker is not Available.");
        var requestAmount = ParseRequestAmount(context.Payload);
        EnsureAarCompatible(peer.AircraftType, tanker.AircraftType);
        EnsureStationFits(tankerId, tanker.AircraftType, peer.AircraftType);
        if (_requests.Count >= MaxRequestsGlobal) throw new InvalidOperationException("The AAR request history is at capacity.");
        var id = "req_" + Guid.NewGuid().ToString("N");
        var item = new AarRequest(id, peer.ParticipantId, tankerId, requestAmount, _clock.GetUtcNow(), ++_nextQueueOrder) { TransferMode = transferMode };
        _requests.Add(id, item);
        Notify(context, tankerId, "REQUEST_QUEUED", null, null, RequestView(item));
        // An app before 0.17 shows a new request only from this one.
        Notify(context, tankerId, "QUEUE_UPDATED", null, null, QueueView(tankerId));
        Notify(context, peer.ParticipantId, "REQUEST_PENDING", null, null, RequestView(item));
        return Result("REQUEST_QUEUED", null, null, RequestView(item), id);
    }

    private CommandResponse AcceptRequest(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        RequireTanker(peer);
        var requestId = String(context.Payload, "requestId");
        if (!_requests.TryGetValue(requestId, out var request) || request.TankerId != peer.ParticipantId || request.Status != "Pending")
            throw new InvalidOperationException("The pending request was not found.");
        var tankerState = GetParticipant(peer.ParticipantId);
        var receiver = context.GetPeers().FirstOrDefault(candidate => candidate.ParticipantId == request.ReceiverId && candidate.IsConnected)
            ?? throw new InvalidOperationException("The receiver is no longer connected.");
        var receiverState = GetParticipant(receiver.ParticipantId);
        var transferMode = OptionalString(context.Payload, "transferMode") ?? request.TransferMode;
        if (transferMode is not ("Fuel" or "DryHookup")) throw new ArgumentException("transferMode must be Fuel or DryHookup.");
        if (transferMode == "Fuel")
        {
            EnsureFreshFuelState(tankerState, "tanker");
            EnsureFreshFuelState(receiverState, "receiver");
        }
        if (!tankerState.TankerJoined || tankerState.Availability is not ("Available" or "Busy")) throw new InvalidOperationException("The tanker is not available for acceptance.");
        if (transferMode == "Fuel" && (!tankerState.AdapterReady || !receiverState.AdapterReady)) throw new InvalidOperationException("Both fuel adapters must be ready for live fuel transfer; choose DryHookup without a writable bridge.");
        EnsureAarCompatible(receiver.AircraftType, peer.AircraftType);
        var tankerOps = _operations.Values.Where(operation => operation.TankerId == peer.ParticipantId && !IsTerminal(operation.State)).ToArray();
        var several = tankerState.SeveralReceivers;
        if (!several && tankerOps.Count(operation => operation.Slot == "Active") >= 1 && tankerOps.Any(operation => operation.Slot == "CommittedNext"))
            throw new InvalidOperationException("The CommittedNext slot is occupied; the request remains Pending.");
        var slot = !several && tankerOps.Any(operation => operation.Slot == "Active") ? "CommittedNext" : "Active";
        var registrySnapshot = registry.Current ?? throw new InvalidOperationException("AAR registry is unavailable.");
        var tankerProfile = ResolveProfile(registrySnapshot, peer.AircraftType)!;
        var receiverProfile = ResolveProfile(registrySnapshot, receiver.AircraftType)!;
        var station = several ? ChooseStation(peer.ParticipantId, tankerProfile, receiverProfile, OptionalString(context.Payload, "station")) : null;
        var planned = 0d;
        if (transferMode == "Fuel")
        {
            var available = Math.Max(0, UncommittedFuelKg(peer.ParticipantId));
            var receiverFree = Math.Max(0, receiverState.FuelCapacityKg!.Value - receiverState.CurrentFuelKg!.Value);
            var maxAllowed = Math.Min(request.RequestedKg ?? receiverFree, Math.Min(receiverFree, available));
            planned = TryNumber(context.Payload, "plannedKg", out var selectedPlan) ? selectedPlan : maxAllowed;
            if (planned > maxAllowed + 0.01) throw new AarLimitExceededException(maxAllowed);
            if (planned <= 0) throw new InvalidOperationException("No safe positive fuel commitment is available; request remains Pending.");
        }
        if (_operations.Count >= MaxOperationsGlobal) throw new InvalidOperationException("The AAR operation history is at capacity.");
        var flow = ResolveV016AarFlow(station is null ? tankerProfile : AarStations.WithOnly(tankerProfile, station), receiverProfile);
        var operation = new AarOperation(
            "aar_" + Guid.NewGuid().ToString("N"), request.Id, peer.ParticipantId, receiver.ParticipantId,
            peer.ClientInstanceId, receiver.ClientInstanceId, peer.ConnectionGeneration, receiver.ConnectionGeneration,
            slot, "Accepted", 1, request.RequestedKg, planned, 0, flow, registrySnapshot.Version, tankerProfile, receiverProfile, peer, receiver, _clock.GetUtcNow());
        operation.TransferMode = transferMode;
        // With a dry hookup the amount is kept for a later change to fuel. It is limited there as here.
        if (TryNumber(context.Payload, "plannedKg", out var approved)) operation.ApprovedKg = Math.Min(approved, request.RequestedKg ?? approved);
        operation.FillsToTheEnd = request.RequestedKg is null && request.Source != "TankerAdded" && operation.ApprovedKg is null;
        operation.Station = station;
        _operations.Add(operation.Id, operation);
        request.Status = "Accepted";
        request.OperationId = operation.Id;
        tankerState.Availability = "Busy";
        context.SetOperationalState("tankerAvailability", "Busy");
        var view = OperationView(operation);
        Notify(context, request.ReceiverId, "REQUEST_ACCEPTED", operation.Id, operation.Revision, ReceiverOperationView(operation));
        Notify(context, peer.ParticipantId, "REQUEST_ACCEPTED", operation.Id, operation.Revision, view);
        Notify(context, peer.ParticipantId, "QUEUE_UPDATED", null, null, QueueView(peer.ParticipantId));
        return Result("REQUEST_ACCEPTED", operation.Id, operation.Revision, view, request.Id);
    }

    private CommandResponse RejectRequest(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        RequireTanker(peer);
        var requestId = String(context.Payload, "requestId");
        if (!_requests.TryGetValue(requestId, out var request) || request.TankerId != peer.ParticipantId || request.Status != "Pending")
            throw new InvalidOperationException("The pending request was not found.");
        request.Status = "Rejected";
        request.TerminalAt = _clock.GetUtcNow();
        Notify(context, request.ReceiverId, "REQUEST_REJECTED", null, null, RequestView(request));
        Notify(context, request.TankerId, "QUEUE_UPDATED", null, null, QueueView(request.TankerId));
        return Result("REQUEST_REJECTED", null, null, RequestView(request), request.Id);
    }

    private CommandResponse CancelRequest(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        var requestId = String(context.Payload, "requestId");
        if (!_requests.TryGetValue(requestId, out var request) || request.ReceiverId != peer.ParticipantId || request.Status != "Pending")
            throw new InvalidOperationException("Only your own Pending request can be cancelled.");
        request.Status = "Cancelled";
        request.TerminalAt = _clock.GetUtcNow();
        Notify(context, request.TankerId, "REQUEST_CANCELLED", null, null, RequestView(request));
        Notify(context, request.TankerId, "QUEUE_UPDATED", null, null, QueueView(request.TankerId));
        return Result("REQUEST_CANCELLED", null, null, RequestView(request), request.Id);
    }

    private CommandResponse AddReceiverToQueue(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        RequireTanker(peer);
        var receiverId = String(context.Payload, "receiverParticipantId");
        var receiver = context.GetPeers().FirstOrDefault(candidate => candidate.ParticipantId == receiverId && candidate.IsConnected)
            ?? throw new InvalidOperationException("The receiver is not connected.");
        RequireCapability(receiver, "aar.receiver");
        if (receiverId == peer.ParticipantId) throw new InvalidOperationException("A tanker cannot add itself to its own queue.");
        if (HasLiveReceiverWork(receiverId)) throw new InvalidOperationException("This receiver already has a pending request or live AAR operation.");
        var tankerState = GetParticipant(peer.ParticipantId);
        var receiverState = GetParticipant(receiverId);
        EnsureAarCompatible(receiver.AircraftType, peer.AircraftType);
        var transferMode = OptionalString(context.Payload, "transferMode") ?? "Fuel";
        if (transferMode is not ("Fuel" or "DryHookup")) throw new ArgumentException("transferMode must be Fuel or DryHookup.");
        if (transferMode == "Fuel")
        {
            EnsureFreshFuelState(tankerState, "tanker");
            EnsureFreshFuelState(receiverState, "receiver");
            if (receiverState.FuelCapacityKg is null || receiverState.CurrentFuelKg is null || receiverState.FuelCapacityKg <= receiverState.CurrentFuelKg)
                throw new InvalidOperationException("The receiver has no verified fuel capacity available.");
        }
        EnsureStationFits(peer.ParticipantId, peer.AircraftType, receiver.AircraftType);
        if (_requests.Count >= MaxRequestsGlobal) throw new InvalidOperationException("The AAR request history is at capacity.");
        var item = new AarRequest("req_" + Guid.NewGuid().ToString("N"), receiverId, peer.ParticipantId, null, _clock.GetUtcNow(), ++_nextQueueOrder)
        { Source = "TankerAdded", TransferMode = transferMode };
        _requests.Add(item.Id, item);
        Notify(context, receiverId, "TANKER_ADDED_RECEIVER", null, null, RequestView(item));
        Notify(context, peer.ParticipantId, "QUEUE_UPDATED", null, null, QueueView(peer.ParticipantId));
        return Result("RECEIVER_ADDED_TO_QUEUE", null, null, RequestView(item), item.Id);
    }

    private CommandResponse RemoveQueueEntry(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        var requestId = String(context.Payload, "requestId");
        if (!_requests.TryGetValue(requestId, out var request) || request.Status != "Pending")
            throw new InvalidOperationException("Only a pending queue entry can be removed.");
        if (peer.ParticipantId != request.TankerId && peer.ParticipantId != request.ReceiverId)
            throw new InvalidOperationException("Only the tanker or the receiver can remove this pending entry.");
        if (peer.ParticipantId == request.TankerId) RequireTanker(peer);
        request.Status = "Cancelled";
        request.TerminalAt = _clock.GetUtcNow();
        Notify(context, request.TankerId, "QUEUE_UPDATED", null, null, QueueView(request.TankerId));
        Notify(context, request.ReceiverId, "REQUEST_CANCELLED", null, null, new { requestId = request.Id, status = request.Status });
        return Result("QUEUE_ENTRY_REMOVED", null, null, new { requestId, status = request.Status }, requestId);
    }

    private CommandResponse MoveQueueEntry(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        RequireTanker(peer);
        var requestId = String(context.Payload, "requestId");
        if (!_requests.TryGetValue(requestId, out var target) || target.TankerId != peer.ParticipantId || target.Status != "Pending")
            throw new InvalidOperationException("Only a pending entry in this tanker queue can be reordered.");
        var position = (int)Number(context.Payload, "position", 0, MaxRequestsGlobal);
        var pending = _requests.Values.Where(item => item.TankerId == peer.ParticipantId && item.Status == "Pending")
            .OrderBy(item => item.QueueOrder).ToList();
        pending.Remove(target);
        pending.Insert(Math.Min(position, pending.Count), target);
        for (var index = 0; index < pending.Count; index++) pending[index].QueueOrder = index;
        Notify(context, peer.ParticipantId, "QUEUE_UPDATED", null, null, QueueView(peer.ParticipantId));
        return Result("QUEUE_UPDATED", null, null, QueueView(peer.ParticipantId));
    }

    private CommandResponse SetPlannedOnload(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        RequireTanker(peer);
        var operationId = context.OperationId ?? String(context.Payload, "operationId");
        if (!_operations.TryGetValue(operationId, out var operation) || operation.TankerId != peer.ParticipantId || IsTerminal(operation.State))
            throw new InvalidOperationException("No live tanker operation matches this plan update.");
        if (operation.State is "Suspended" or "Disconnecting" || operation.PendingTransfer is not null)
            throw new InvalidOperationException("PlannedKg cannot change while the operation is suspended, disconnecting, or awaiting a fuel acknowledgement.");
        if (operation.CancelledTransfer is not null) throw new InvalidOperationException(LastFuelIsBeingCounted);
        if (operation.TransferMode == "DryHookup") throw new InvalidOperationException("DryHookup operations do not have a fuel plan.");
        // One aircraft may have moved more than the other has confirmed.
        var planned = Number(context.Payload, "plannedKg", Math.Max(0.001, MovedKg(operation)), 1_000_000);
        var receiver = GetParticipant(operation.ReceiverId);
        var tanker = GetParticipant(operation.TankerId);
        EnsureFreshFuelState(receiver, "receiver");
        EnsureFreshFuelState(tanker, "tanker");
        var receiverMaximum = Math.Max(0, (receiver.FuelCapacityKg ?? 0) - (receiver.CurrentFuelKg ?? 0) + operation.TransferredKg);
        var tankerMaximum = Math.Max(0, UncommittedFuelKg(operation.TankerId, operation) + TankerCountedKg(operation));
        var maxAllowed = Math.Min(receiverMaximum, tankerMaximum);
        if (planned > maxAllowed + 0.01) throw new AarLimitExceededException(maxAllowed);
        operation.PlannedKg = planned;
        operation.ApprovedKg = planned;
        operation.FillsToTheEnd = false;
        operation.Revision++;
        Notify(context, operation.TankerId, "PLANNED_ONLOAD_UPDATED", operation.Id, operation.Revision, OperationView(operation));
        Notify(context, operation.ReceiverId, "OPERATION_STATE", operation.Id, operation.Revision, ReceiverOperationView(operation));
        return Result("PLANNED_ONLOAD_UPDATED", operation.Id, operation.Revision, OperationView(operation));
    }

    private const string LastFuelIsBeingCounted = "The last fuel is still being counted. Try again when both aircraft have confirmed it.";

    /// <summary>The most that either aircraft has counted, also when the other one has not taken or given it.</summary>
    private static double MovedKg(AarOperation operation) => Math.Max(operation.TransferredKg, Math.Max(operation.TankerAppliedKg, operation.ReceiverAppliedKg));

    private CommandResponse SetTransferMode(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        RequireTanker(peer);
        var operationId = context.OperationId ?? String(context.Payload, "operationId");
        if (!_operations.TryGetValue(operationId, out var operation) || operation.TankerId != peer.ParticipantId || operation.State is not ("Accepted" or "Astern"))
            throw new InvalidOperationException("Transfer mode can only be selected before contact.");
        var mode = String(context.Payload, "transferMode");
        if (mode is not ("Fuel" or "DryHookup")) throw new ArgumentException("transferMode must be Fuel or DryHookup.");
        if (operation.CancelledTransfer is not null) throw new InvalidOperationException(LastFuelIsBeingCounted);
        if (operation.PendingTransfer is not null || MovedKg(operation) > 0)
            throw new InvalidOperationException("Transfer mode cannot change after fuel has been proposed or applied.");
        if (mode == "DryHookup")
        {
            operation.PlannedKg = 0;
            operation.FuelOnAuthorized = false;
        }
        else if (operation.TransferMode == "DryHookup")
        {
            var tanker = GetParticipant(operation.TankerId);
            var receiver = GetParticipant(operation.ReceiverId);
            EnsureFreshFuelState(tanker, "tanker");
            EnsureFreshFuelState(receiver, "receiver");
            if (!tanker.AdapterReady || !receiver.AdapterReady) throw new InvalidOperationException("Both writable fuel adapters must be ready for live fuel transfer.");
            var available = Math.Max(0, UncommittedFuelKg(operation.TankerId, operation));
            var receiverFree = Math.Max(0, receiver.FuelCapacityKg!.Value - receiver.CurrentFuelKg!.Value);
            var desired = operation.ApprovedKg ?? operation.RequestedKg ?? receiverFree;
            operation.PlannedKg = Math.Min(desired, Math.Min(available, receiverFree));
            if (operation.PlannedKg <= 0) throw new InvalidOperationException("No safe positive fuel commitment is available.");
        }
        operation.TransferMode = mode;
        operation.Revision++;
        Publish(operation.TankerId, "TRANSFER_MODE_UPDATED", operation.Id, operation.Revision, OperationView(operation));
        Publish(operation.ReceiverId, "OPERATION_STATE", operation.Id, operation.Revision, ReceiverOperationView(operation));
        return Result("TRANSFER_MODE_UPDATED", operation.Id, operation.Revision, OperationView(operation));
    }

    private CommandResponse ClearAstern(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        RequireTanker(peer);
        var operationId = context.OperationId ?? String(context.Payload, "operationId");
        if (!_operations.TryGetValue(operationId, out var operation) || operation.TankerId != peer.ParticipantId || operation.Slot != "Active" || operation.State != "Accepted" || operation.CancelledTransfer is not null)
            throw new InvalidOperationException("Only the tanker may clear an active staged receiver astern.");
        operation.State = "Astern";
        operation.Revision++;
        operation.ClearanceValid = false;
        Publish(operation.TankerId, "CLEARED_ASTERN", operation.Id, operation.Revision, OperationView(operation));
        Publish(operation.ReceiverId, "CLEARED_ASTERN", operation.Id, operation.Revision, ReceiverOperationView(operation));
        return Result("CLEARED_ASTERN", operation.Id, operation.Revision, OperationView(operation));
    }

    private CommandResponse Hold(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        RequireTanker(peer);
        var operationId = context.OperationId ?? String(context.Payload, "operationId");
        if (LimitFuelRecovery(peer, operationId, "Astern", clearanceValid: false) is { } limited) return limited;
        if (!_operations.TryGetValue(operationId, out var operation) || operation.TankerId != peer.ParticipantId || operation.Slot != "Active" || operation.State is not ("Astern" or "ClearedContact" or "Contact" or "Refueling"))
            throw new InvalidOperationException("HOLD is available only for the tanker active receiver.");
        PreserveCancelledTransfer(operation, "Astern");
        operation.ResumesFuel = false;
        operation.ClearanceValid = false;
        operation.CaptureSince = null;
        operation.ReleaseSince = null;
        operation.FuelOnAuthorized = false;
        operation.State = operation.State is "Contact" or "Refueling" or "ClearedContact" ? "Astern" : operation.State;
        operation.Revision++;
        Publish(operation.TankerId, "HOLD", operation.Id, operation.Revision, OperationView(operation));
        Publish(operation.ReceiverId, "HOLD", operation.Id, operation.Revision, ReceiverOperationView(operation));
        return Result("HOLD", operation.Id, operation.Revision, OperationView(operation));
    }

    private CommandResponse StartTransfer(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        RequireTanker(peer);
        var operationId = context.OperationId ?? String(context.Payload, "operationId");
        if (!_operations.TryGetValue(operationId, out var operation) || operation.TankerId != peer.ParticipantId || operation.State != "Contact" || !operation.ClearanceValid || operation.CancelledTransfer is not null)
            throw new InvalidOperationException("START_TRANSFER requires a live tanker-cleared Contact state.");
        if (operation.TransferMode == "DryHookup") throw new InvalidOperationException("Fuel transfer cannot start during DryHookup.");
        if (!IsInsideCurrentContactArea(operation)) throw new InvalidOperationException("Fresh contact geometry is required before fuel transfer can start.");
        var tanker = GetParticipant(operation.TankerId);
        var receiver = GetParticipant(operation.ReceiverId);
        EnsureFreshFuelState(tanker, "tanker");
        EnsureFreshFuelState(receiver, "receiver");
        if (!tanker.AdapterReady || !receiver.AdapterReady) throw new InvalidOperationException("Both current fuel adapters must be ready.");
        BeginTransfer(operation);
        return Result("REFUELING_STARTED", operation.Id, operation.Revision, OperationView(operation));
    }

    private void BeginTransfer(AarOperation operation)
    {
        operation.ResumesFuel = false;
        operation.FuelOnAuthorized = true;
        operation.PreviousProposalCreatedAt = null;
        operation.ProposalsWithoutProgress = 0;
        operation.State = "Refueling";
        operation.Revision++;
        Publish(operation.TankerId, "REFUELING_STARTED", operation.Id, operation.Revision, OperationView(operation));
        Publish(operation.ReceiverId, "REFUELING_STARTED", operation.Id, operation.Revision, ReceiverOperationView(operation));
    }

    private CommandResponse StopTransfer(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        RequireTanker(peer);
        var operationId = context.OperationId ?? String(context.Payload, "operationId");
        if (LimitFuelRecovery(peer, operationId, "Contact", clearanceValid: true) is { } limited) return limited;
        if (!_operations.TryGetValue(operationId, out var operation) || operation.TankerId != peer.ParticipantId || operation.State != "Refueling")
            throw new InvalidOperationException("There is no active transfer to stop.");
        PreserveCancelledTransfer(operation, "Contact");
        operation.FuelOnAuthorized = false;
        operation.State = "Contact";
        operation.Revision++;
        Publish(operation.TankerId, "TRANSFER_STOPPED", operation.Id, operation.Revision, OperationView(operation));
        Publish(operation.ReceiverId, "TRANSFER_STOPPED", operation.Id, operation.Revision, ReceiverOperationView(operation));
        return Result("TRANSFER_STOPPED", operation.Id, operation.Revision, OperationView(operation));
    }

    /// <summary>A stop or hold during a fuel interruption decides how the refueling continues after it.</summary>
    private CommandResponse? LimitFuelRecovery(AarPeerSnapshot peer, string operationId, string state, bool clearanceValid)
    {
        if (!_operations.TryGetValue(operationId, out var operation) || operation.TankerId != peer.ParticipantId ||
            operation is not { State: "Suspended", FuelRecovery: { State: "ClearedContact" or "Contact" or "Refueling" } recovery } ||
            recovery.State == "ClearedContact" && state != "Astern") return null;
        operation.ResumesFuel = false;
        operation.FuelRecovery = recovery with { State = state, ClearanceValid = clearanceValid && recovery.ClearanceValid, FuelOnAuthorized = false };
        return Result("OPERATION_STATE", operation.Id, operation.Revision, OperationView(operation));
    }

    /// <summary>The clearance stays, so the contact, and the fuel if it was flowing, return by themselves when the receiver is back in the area.</summary>
    private void LoseContact(AarOperation operation)
    {
        PreserveCancelledTransfer(operation, "Astern");
        operation.ResumesFuel |= operation.State == "Refueling";
        operation.State = "ClearedContact";
        operation.FuelOnAuthorized = false;
        operation.CaptureSince = null;
        operation.ReleaseSince = null;
        operation.Revision++;
        Publish(operation.TankerId, "CONTACT_RELEASED", operation.Id, operation.Revision, OperationView(operation));
        Publish(operation.ReceiverId, "CONTACT_RELEASED", operation.Id, operation.Revision, ReceiverOperationView(operation));
    }

    private CommandResponse ClearContact(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        RequireTanker(peer);
        var operationId = context.OperationId ?? String(context.Payload, "operationId");
        if (!_operations.TryGetValue(operationId, out var operation) || operation.TankerId != peer.ParticipantId ||
            operation.Slot != "Active" || operation.State != "Astern")
            throw new InvalidOperationException("Only the tanker may clear contact from Astern.");
        operation.State = "ClearedContact";
        operation.ResumesFuel = false;
        operation.ClearanceValid = true;
        operation.CaptureSince = null;
        operation.Revision++;
        Publish(operation.TankerId, "CLEARED_CONTACT", operation.Id, operation.Revision, OperationView(operation));
        Publish(operation.ReceiverId, "CLEARED_CONTACT", operation.Id, operation.Revision, ReceiverOperationView(operation));
        return Result("CLEARED_CONTACT", operation.Id, operation.Revision, OperationView(operation));
    }

    private bool IsInsideCurrentContactArea(AarOperation operation)
    {
        var tankerPoses = GetParticipant(operation.TankerId).Poses;
        var receiverPoses = GetParticipant(operation.ReceiverId).Poses;
        if (tankerPoses.Count == 0 || receiverPoses.Count == 0) return false;
        var timestamp = tankerPoses.Last().TimestampUtc < receiverPoses.Last().TimestampUtc
            ? tankerPoses.Last().TimestampUtc
            : receiverPoses.Last().TimestampUtc;
        var tankerPose = At(tankerPoses, timestamp);
        var receiverPose = At(receiverPoses, timestamp);
        return tankerPose is not null && receiverPose is not null &&
            AarContactGeometry.TryMeasure(tankerPose, receiverPose, _contactConfiguration, _clock.GetUtcNow(), out var relative) &&
            AarContactGeometry.IsInsideRelease(relative, GetContactArea(operation));
    }

    private CommandResponse CancelCommitment(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        var operationId = String(context.Payload, "operationId");
        if (!_operations.TryGetValue(operationId, out var operation) || operation.Slot != "CommittedNext" || operation.State != "Accepted")
            throw new InvalidOperationException("Only an unstarted CommittedNext operation can be cancelled as a commitment.");
        if (peer.ParticipantId != operation.TankerId && peer.ParticipantId != operation.ReceiverId)
            throw new InvalidOperationException("The participant does not own this commitment.");
        operation.State = "Cancelled";
        operation.Revision++;
        _requests[operation.RequestId].Status = "Cancelled";
        operation.TerminalAt = _clock.GetUtcNow();
        _requests[operation.RequestId].TerminalAt = operation.TerminalAt;
        Notify(context, operation.TankerId, "OPERATION_CANCELLED", operation.Id, operation.Revision, OperationView(operation));
        Notify(context, operation.ReceiverId, "OPERATION_CANCELLED", operation.Id, operation.Revision, ReceiverOperationView(operation));
        Notify(context, operation.TankerId, "QUEUE_UPDATED", null, null, QueueView(operation.TankerId));
        return Result("OPERATION_CANCELLED", operation.Id, operation.Revision,
            peer.ParticipantId == operation.TankerId ? OperationView(operation) : ReceiverOperationView(operation), operation.RequestId);
    }

    private CommandResponse ReturnCommittedToPending(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        RequireTanker(peer);
        var operationId = context.OperationId ?? String(context.Payload, "operationId");
        if (!_operations.TryGetValue(operationId, out var operation) || operation.TankerId != peer.ParticipantId || operation.State != "Accepted" ||
            operation.Slot != "CommittedNext" && (operation.Station is null || operation.TransferredKg > 0 || operation.CancelledTransfer is not null))
            throw new InvalidOperationException("Only a receiver that has not started can be returned to Pending.");
        var wasActive = operation.Slot == "Active";
        var pending = _requests.Values.Where(item => item.TankerId == operation.TankerId && item.Status == "Pending")
            .OrderBy(item => item.QueueOrder).ToList();
        var position = pending.Count;
        if (context.Payload.TryGetProperty("position", out _))
        {
            var requestedPosition = Number(context.Payload, "position", 0, pending.Count);
            if (requestedPosition != Math.Truncate(requestedPosition))
                throw new ArgumentException("position must be an integer between zero and the pending queue length.");
            position = (int)requestedPosition;
        }
        operation.State = "Cancelled";
        operation.Slot = "Terminal";
        operation.Revision++;
        operation.TerminalAt = _clock.GetUtcNow();
        var request = _requests[operation.RequestId];
        request.Status = "Pending";
        request.OperationId = null;
        request.TerminalAt = null;
        pending.Insert(position, request);
        for (var index = 0; index < pending.Count; index++) pending[index].QueueOrder = index;
        _nextQueueOrder = Math.Max(_nextQueueOrder, pending.Count);
        Notify(context, operation.TankerId, "OPERATION_CANCELLED", operation.Id, operation.Revision, OperationView(operation));
        // The receiver must drop the old instruction and know that its request waits again.
        Notify(context, operation.ReceiverId, "OPERATION_CANCELLED", operation.Id, operation.Revision, ReceiverOperationView(operation));
        Notify(context, operation.ReceiverId, "REQUEST_PENDING", null, null, RequestView(request));
        if (wasActive) PromoteCommittedNext(context, operation.TankerId);
        else Notify(context, operation.TankerId, "QUEUE_UPDATED", null, null, QueueView(operation.TankerId));
        return Result("REQUEST_RETURNED_TO_PENDING", operation.Id, operation.Revision, OperationView(operation), operation.RequestId);
    }

    private CommandResponse ChangeActiveState(ModuleCommandContext context, AarPeerSnapshot peer, string target, string eventKind)
    {
        var operationId = context.OperationId ?? String(context.Payload, "operationId");
        if (!_operations.TryGetValue(operationId, out var operation) || operation.Slot != "Active" || IsTerminal(operation.State))
            throw new InvalidOperationException("No active operation matches this command.");
        if (peer.ParticipantId != operation.TankerId && peer.ParticipantId != operation.ReceiverId)
            throw new InvalidOperationException("The participant does not own this operation.");
        if (target == "Complete")
        {
            if (operation.State is not ("Accepted" or "Astern" or "ClearedContact" or "Contact" or "Refueling" or "Suspended"))
                throw new InvalidOperationException("The active operation cannot disconnect from its current state.");
            if (operation.PendingTransfer is not null)
            {
                // No new fuel is proposed. The portion that both simulators are writing now is allowed to finish, so that
                // both aircraft count the same fuel; its acknowledgements complete the disconnect. These events carry no
                // revision because a newer one would make the clients abandon the write.
                operation.FuelOnAuthorized = false;
                operation.ClearanceValid = false;
                operation.State = "Disconnecting";
                Notify(context, operation.TankerId, "OPERATION_STATE", operation.Id, null, OperationView(operation));
                Notify(context, operation.ReceiverId, "OPERATION_STATE", operation.Id, null, ReceiverOperationView(operation));
                return Result("OPERATION_STATE", operation.Id, null,
                    peer.ParticipantId == operation.TankerId ? OperationView(operation) : ReceiverOperationView(operation), operation.RequestId);
            }
            operation.FuelOnAuthorized = false;
            operation.ClearanceValid = false;
            operation.State = "Disconnecting";
            operation.Revision++;
            Notify(context, operation.TankerId, "OPERATION_STATE", operation.Id, operation.Revision, OperationView(operation));
            Notify(context, operation.ReceiverId, "OPERATION_STATE", operation.Id, operation.Revision, ReceiverOperationView(operation));
        }
        EndOperation(context, operation, target, eventKind, promoteCommittedNext: true);
        return Result(eventKind, operation.Id, operation.Revision,
            peer.ParticipantId == operation.TankerId ? OperationView(operation) : ReceiverOperationView(operation), operation.RequestId);
    }

    private void EndOperation(ModuleCommandContext? context, AarOperation operation, string target, string eventKind, bool promoteCommittedNext)
    {
        // A late acknowledgement may still settle the fuel amount after the end.
        PreserveCancelledTransfer(operation, target);
        operation.State = target;
        operation.Revision++;
        operation.ClearanceValid = false;
        operation.FuelOnAuthorized = false;
        operation.ReconnectDeadline = null;
        operation.Slot = "Terminal";
        operation.TerminalAt = _clock.GetUtcNow();
        _requests[operation.RequestId].Status = target;
        _requests[operation.RequestId].TerminalAt = operation.TerminalAt;
        if (promoteCommittedNext) PromoteCommittedNext(context, operation.TankerId);
        Notify(context, operation.TankerId, eventKind, operation.Id, operation.Revision, OperationView(operation));
        Notify(context, operation.ReceiverId, eventKind, operation.Id, operation.Revision, ReceiverOperationView(operation));
        if (target != "Complete") return;
        operation.Revision++;
        Notify(context, operation.ReceiverId, "GO_ECHELON_RIGHT", operation.Id, operation.Revision, new { operationId = operation.Id, status = "GO_ECHELON_RIGHT" });
    }

    private void CompleteDisconnect(ModuleCommandContext? context, AarOperation operation, bool promoteCommittedNext = true) =>
        EndOperation(context, operation, "Complete", "OPERATION_COMPLETE", promoteCommittedNext);

    private CommandResponse Reconcile(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        var operationId = context.OperationId ?? String(context.Payload, "operationId");
        if (!_operations.TryGetValue(operationId, out var operation) || operation.State != "Suspended")
            throw new InvalidOperationException("Only a Suspended operation can be reconciled.");
        if (peer.ParticipantId != operation.TankerId && peer.ParticipantId != operation.ReceiverId)
            throw new InvalidOperationException("The participant does not own this operation.");
        var participants = context.GetPeers().Where(candidate => candidate.IsConnected).ToDictionary(candidate => candidate.ParticipantId, StringComparer.Ordinal);
        if (!participants.TryGetValue(operation.TankerId, out var tanker) || !participants.TryGetValue(operation.ReceiverId, out var receiver))
            throw new InvalidOperationException("Both operation participants must reconnect before reconciliation.");
        if (operation.ReconnectDeadline is { } deadline && _clock.GetUtcNow() >= deadline)
            throw new InvalidOperationException("The reconnect grace period expired.");
        var tankerState = GetParticipant(operation.TankerId);
        var receiverState = GetParticipant(operation.ReceiverId);
        if (!SameIdentity(operation.TankerIdentity, tanker) || !SameIdentity(operation.ReceiverIdentity, receiver) ||
            tanker.ClientInstanceId != operation.TankerClientInstanceId || receiver.ClientInstanceId != operation.ReceiverClientInstanceId ||
            (operation.TankerReconnectRequired && tanker.ConnectionGeneration <= operation.TankerGeneration) ||
            (operation.ReceiverReconnectRequired && receiver.ConnectionGeneration <= operation.ReceiverGeneration))
        {
            FailOperation(operation, "IDENTITY_OR_PROCESS_CHANGED", promoteCommittedNext: operation.Slot == "Active" && peer.ParticipantId != operation.TankerId);
            throw new InvalidOperationException("Participant identity or process changed; operation failed closed.");
        }
        if (!IsFreshPose(tanker.Telemetry) || !IsFreshPose(receiver.Telemetry)) throw new InvalidOperationException("Fresh pose is required before reconciliation.");
        if (operation.TransferMode == "DryHookup") operation.TransferredKg = 0;
        else
        {
            EnsureFreshFuelState(tankerState, "tanker");
            EnsureFreshFuelState(receiverState, "receiver");
            if (!IsLastPortionCounted(operation)) throw new InvalidOperationException("The last fuel is still being counted. The refueling continues by itself.");
            if (!TryReadReportedTotals(operation, out var tankerApplied, out var receiverApplied))
            {
                FailOperation(operation, "FUEL_STATE_UNRECONCILABLE", promoteCommittedNext: peer.ParticipantId != operation.TankerId);
                throw new InvalidOperationException("Fuel application watermarks are missing or outside the accepted plan.");
            }

            SetReportedTotals(operation, tankerApplied, receiverApplied);
        }
        ContinueFromTheStart(context, operation);
        return Result("OPERATION_RECONCILED", operation.Id, operation.Revision,
            peer.ParticipantId == operation.TankerId ? OperationView(operation) : ReceiverOperationView(operation), operation.RequestId);
    }

    /// <summary>
    /// Continues a refueling after a lost connection without a command, as soon as both crews are back and their aircraft have
    /// reported since then how much fuel they have moved. Until then it waits: only the end of the time limit makes it fail.
    /// </summary>
    private void ContinueWhenBothAreBack(AarOperation operation)
    {
        var tanker = GetParticipant(operation.TankerId);
        var receiver = GetParticipant(operation.ReceiverId);
        if (!IsBack(tanker, operation.TankerIdentity, operation.TankerClientInstanceId, operation.TankerReconnectRequired, operation.TankerGeneration) ||
            !IsBack(receiver, operation.ReceiverIdentity, operation.ReceiverClientInstanceId, operation.ReceiverReconnectRequired, operation.ReceiverGeneration)) return;
        if (operation.TransferMode == "DryHookup") operation.TransferredKg = 0;
        else
        {
            var now = _clock.GetUtcNow();
            bool HasReported(ParticipantState state) => state.AdapterReady && state.FuelUpdatedAt > operation.SuspendedAt && now - state.FuelUpdatedAt <= FuelStatusLifetime;
            if (!HasReported(tanker) || !HasReported(receiver) || !IsLastPortionCounted(operation) || !TryReadReportedTotals(operation, out var tankerKg, out var receiverKg)) return;
            SetReportedTotals(operation, tankerKg, receiverKg);
        }
        ContinueFromTheStart(null, operation);
    }

    private bool IsBack(ParticipantState state, AarPeerSnapshot identity, string? clientInstanceId, bool reconnectRequired, long generation) =>
        state is { IsConnected: true, LastIdentity: { } peer } && SameIdentity(identity, peer) && peer.ClientInstanceId == clientInstanceId &&
        (!reconnectRequired || peer.ConnectionGeneration > generation) && IsFreshPose(peer.Telemetry);

    /// <summary>A simulator may still be writing the portion that was open when the connection was lost, so its total could still change.</summary>
    private bool IsLastPortionCounted(AarOperation operation)
    {
        if (operation.CancelledTransfer is not { TimedOut: false } open) return true;
        bool IsCounted(string participantId, double? acknowledgedKg) => acknowledgedKg is not null ||
            GetParticipant(participantId).AppliedKg.TryGetValue(operation.Id, out var reported) && reported + 0.05 >= open.Proposal.TargetCumulativeKg;
        return IsCounted(operation.TankerId, open.TankerAppliedKg) && IsCounted(operation.ReceiverId, open.ReceiverAppliedKg);
    }

    private bool TryReadReportedTotals(AarOperation operation, out double tankerKg, out double receiverKg)
    {
        // The apps report only the refueling that is active, so one that has not moved any fuel yet may be missing.
        var hasMovedFuel = operation is not { TransferredKg: 0, TankerAppliedKg: 0, ReceiverAppliedKg: 0, CancelledTransfer: null };
        var isTankerReported = GetParticipant(operation.TankerId).AppliedKg.TryGetValue(operation.Id, out tankerKg);
        var isReceiverReported = GetParticipant(operation.ReceiverId).AppliedKg.TryGetValue(operation.Id, out receiverKg);
        return (!hasMovedFuel || isTankerReported && isReceiverReported) &&
            Math.Min(tankerKg, receiverKg) + 0.05 >= operation.TransferredKg && Math.Max(tankerKg, receiverKg) <= operation.PlannedKg + 0.05;
    }

    private static void SetReportedTotals(AarOperation operation, double tankerKg, double receiverKg)
    {
        operation.TransferredKg = Math.Max(operation.TransferredKg, Math.Min(tankerKg, receiverKg));
        operation.TankerAppliedKg = tankerKg;
        operation.ReceiverAppliedKg = receiverKg;
    }

    /// <summary>The receiver joins again, and the tanker has to give every clearance again.</summary>
    private void ContinueFromTheStart(ModuleCommandContext? context, AarOperation operation)
    {
        operation.CancelledTransfer = null;
        operation.FuelRecovery = null;
        operation.ClearanceValid = false;
        operation.ReconnectDeadline = null;
        // The lost connection made the tanker unavailable.
        var tanker = GetParticipant(operation.TankerId);
        if (operation.TankerReconnectRequired && tanker is { TankerJoined: true, Availability: "Unavailable" }) SetAvailabilityState(context, tanker, "Busy");
        operation.TankerReconnectRequired = false;
        operation.ReceiverReconnectRequired = false;
        if (operation.SuspendedFromState == "Disconnecting")
        {
            operation.State = "Complete";
            operation.Slot = "Terminal";
            operation.TerminalAt = _clock.GetUtcNow();
            _requests[operation.RequestId].Status = "Complete";
            _requests[operation.RequestId].TerminalAt = operation.TerminalAt;
        }
        else operation.State = "Accepted";
        operation.Revision++;
        Publish(operation.TankerId, "OPERATION_RECONCILED", operation.Id, operation.Revision, OperationView(operation));
        Publish(operation.ReceiverId, "OPERATION_RECONCILED", operation.Id, operation.Revision, ReceiverOperationView(operation));
        // The receiver in front may have left while this one was away.
        if (operation.State == "Complete" || operation.Slot == "CommittedNext" && !ActiveOperations(operation.TankerId).Any()) PromoteCommittedNext(context, operation.TankerId);
    }

    private CommandResponse GetState(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        var tankerMode = peer.Capabilities.Contains("aar.tanker") && GetParticipant(peer.ParticipantId).TankerJoined;
        var ops = _operations.Values.Where(operation => !IsTerminal(operation.State) && (operation.TankerId == peer.ParticipantId || operation.ReceiverId == peer.ParticipantId))
            .Select(operation => peer.ParticipantId == operation.TankerId ? OperationView(operation) : ReceiverOperationView(operation)).ToArray();
        return Result("AAR_STATE", context.OperationId, null,
            new
            {
                queue = tankerMode ? QueueView(peer.ParticipantId) : null,
                operations = ops,
                ownQueuePosition = OwnQueuePosition(peer.ParticipantId),
                fuel = tankerMode ? FuelSummary(peer.ParticipantId) : null,
                ownPendingRequestId = _requests.Values.FirstOrDefault(request => request.ReceiverId == peer.ParticipantId && request.Status == "Pending")?.Id
            });
    }

    private void PromoteCommittedNext(ModuleCommandContext? context, string tankerId)
    {
        var next = _operations.Values.Where(operation => operation.TankerId == tankerId && operation.Slot == "CommittedNext" && operation.State == "Accepted")
            .OrderBy(operation => operation.AcceptedAt).FirstOrDefault();
        if (next is null)
        {
            var state = GetParticipant(tankerId);
            // Another receiver may still be at the tanker.
            if (state.Availability == "Busy" && !ActiveOperations(tankerId).Any())
            {
                var peer = context?.GetPeers().FirstOrDefault(candidate => candidate.ParticipantId == tankerId) ?? state.LastIdentity;
                if (state.IsConnected && state.TankerJoined && peer is not null && peer.IsConnected && HasTankerMode(peer))
                {
                    var canOfferFuel = !state.AdapterReady || AvailableToPromise(tankerId) > 0;
                    SetAvailabilityState(context, state, canOfferFuel ? "Available" : "Unavailable");
                }
            }
            Notify(context, tankerId, "QUEUE_UPDATED", null, null, QueueView(tankerId));
            return;
        }
        next.Slot = "Active";
        next.State = "Accepted";
        next.Revision++;
        Notify(context, next.TankerId, "OPERATION_STATE", next.Id, next.Revision, OperationView(next));
        Notify(context, next.ReceiverId, "OPERATION_STATE", next.Id, next.Revision, ReceiverOperationView(next));
        Notify(context, tankerId, "QUEUE_UPDATED", null, null, QueueView(tankerId));
    }

    private void SendCurrentSnapshot(ModuleCommandContext context, string? requestId, string? operationId)
    {
        if (requestId is not null && _requests.TryGetValue(requestId, out var request))
            context.Reply("REQUEST_SNAPSHOT", request.OperationId, null, RequestViewFor(request, context.ParticipantId));
        if (operationId is not null && _operations.TryGetValue(operationId, out var operation) &&
            (operation.TankerId == context.ParticipantId || operation.ReceiverId == context.ParticipantId))
            context.Reply("OPERATION_SNAPSHOT", operation.Id, operation.Revision,
                context.ParticipantId == operation.TankerId ? OperationView(operation) : ReceiverOperationView(operation));
    }

    private object QueueView(string tankerId) => HasSeveralReceivers(tankerId) ? SeveralReceiversQueueView(tankerId) : new
    {
        active = _operations.Values.Where(operation => operation.TankerId == tankerId && operation.Slot == "Active" && !IsTerminal(operation.State)).Select(OperationView).FirstOrDefault(),
        committedNext = _operations.Values.Where(operation => operation.TankerId == tankerId && operation.Slot == "CommittedNext" && !IsTerminal(operation.State)).Select(OperationView).FirstOrDefault(),
        pending = _requests.Values.Where(request => request.TankerId == tankerId && request.Status == "Pending").OrderBy(request => request.QueueOrder).Select(RequestView).ToArray()
    };

    private object FuelSummary(string participantId)
    {
        var state = GetParticipant(participantId);
        var commitments = _operations.Values.Where(operation => operation.TankerId == participantId && !IsTerminal(operation.State))
            .Sum(operation => Math.Max(0, operation.PlannedKg - operation.TransferredKg));
        return new { currentFuelKg = state.CurrentFuelKg, protectedReserveKg = state.ProtectedReserveKg, committedFuelKg = commitments, availableToPromiseKg = AvailableToPromise(participantId) };
    }

    private double AvailableToPromise(string tankerId) => Math.Max(0, UncommittedFuelKg(tankerId));

    private void UpdateParticipant(AarPeerSnapshot peer)
    {
        var state = GetParticipant(peer.ParticipantId);
        if (state.ClientInstanceId is { } priorInstance && priorInstance != peer.ClientInstanceId)
            FailOperations(peer.ParticipantId, "PROCESS_RESTART");
        state.ClientInstanceId = peer.ClientInstanceId;
        state.IsConnected = peer.IsConnected;
        if (state.LastIdentity is { } last && (last.UserId != peer.UserId || last.VatsimCid != peer.VatsimCid || last.Callsign != peer.Callsign || last.AircraftType != peer.AircraftType))
        {
            FailOperations(peer.ParticipantId, "IDENTITY_CHANGED");
            state.Availability = "Off";
            state.TankerJoined = false;
            state.Track = null;
        }
        state.LastIdentity = peer;
        if (!peer.Capabilities.Contains("aar.tanker") && state.Availability != "Off")
        {
            FailOperations(peer.ParticipantId, "CAPABILITY_LOST");
            state.Availability = "Off";
            state.TankerJoined = false;
        }
    }

    private void FailOperations(string participantId, string reason)
    {
        foreach (var operation in _operations.Values.Where(operation => !IsTerminal(operation.State) && (operation.TankerId == participantId || operation.ReceiverId == participantId)))
            FailOperation(operation, reason, promoteCommittedNext: operation.Slot == "Active" && operation.TankerId != participantId);
    }

    private void FailOperation(AarOperation operation, string reason, bool promoteCommittedNext = false)
    {
        var wasActive = operation.Slot == "Active";
        operation.State = "Failed";
        operation.Slot = "Terminal";
        operation.Revision++;
        operation.FuelOnAuthorized = false;
        operation.ClearanceValid = false;
        operation.PendingTransfer = null;
        operation.CancelledTransfer = null;
        operation.CaptureSince = null;
        operation.ReleaseSince = null;
        operation.ReconnectDeadline = null;
        operation.TerminalAt = _clock.GetUtcNow();
        _requests[operation.RequestId].Status = "Failed";
        _requests[operation.RequestId].TerminalAt = operation.TerminalAt;
        Publish(operation.TankerId, "OPERATION_FAILED", operation.Id, operation.Revision, new { operation = OperationView(operation), reason });
        Publish(operation.ReceiverId, "OPERATION_FAILED", operation.Id, operation.Revision, new { operation = ReceiverOperationView(operation), reason });
        if (wasActive && promoteCommittedNext) PromoteCommittedNext(null, operation.TankerId);
    }

    private void Suspend(AarOperation operation, string reason, TimeSpan? grace = null)
    {
        if (operation.State == "Suspended" || IsTerminal(operation.State)) return;
        operation.FuelRecovery = grace == FuelRecoveryTime && operation.State != "Disconnecting"
            ? new FuelRecovery(_clock.GetUtcNow(), operation.State, operation.ClearanceValid, operation.FuelOnAuthorized)
            : null;
        PreserveCancelledTransfer(operation, "Suspended", operation.FuelRecovery is null ? null : FuelRecoveryTime);
        operation.SuspendedFromState = operation.State;
        operation.SuspendedAt = _clock.GetUtcNow();
        operation.ContinuesByItself = reason != "TRANSFER_ACK_MISMATCH";
        operation.State = "Suspended";
        operation.ClearanceValid = false;
        operation.FuelOnAuthorized = false;
        operation.CaptureSince = null;
        operation.ReleaseSince = null;
        operation.PendingTransfer = null;
        // The other receivers of the tanker still need its positions.
        if (!ActiveOperations(operation.TankerId).Any(other => other.State is "ClearedContact" or "Contact" or "Refueling")) GetParticipant(operation.TankerId).Poses.Clear();
        GetParticipant(operation.ReceiverId).Poses.Clear();
        operation.ReconnectDeadline = _clock.GetUtcNow() + (operation.SuspendedFromState == "Disconnecting" && grace > EndedReconnectTime ? EndedReconnectTime : grace ?? ReconnectTime);
        operation.Revision++;
        Publish(operation.TankerId, "OPERATION_SUSPENDED", operation.Id, operation.Revision,
            new { operation = OperationView(operation), reason, reconnectDeadline = operation.ReconnectDeadline });
        Publish(operation.ReceiverId, "OPERATION_SUSPENDED", operation.Id, operation.Revision,
            new { operation = ReceiverOperationView(operation), reason });
    }

    private void LimitSuspension(AarOperation operation, TimeSpan time)
    {
        operation.ReconnectDeadline = _clock.GetUtcNow() + time;
        operation.Revision++;
        Publish(operation.TankerId, "OPERATION_SUSPENDED", operation.Id, operation.Revision,
            new { operation = OperationView(operation), reason = "NETWORK_LOSS", reconnectDeadline = operation.ReconnectDeadline });
        Publish(operation.ReceiverId, "OPERATION_SUSPENDED", operation.Id, operation.Revision,
            new { operation = ReceiverOperationView(operation), reason = "NETWORK_LOSS" });
    }

    private void PreserveCancelledTransfer(AarOperation operation, string safeState, TimeSpan? settlementTime = null)
    {
        if (operation.PendingTransfer is not { } pending) return;
        // An aircraft that has already answered does not answer again.
        operation.CancelledTransfer ??= new CancelledTransferSettlement(pending, safeState, _clock.GetUtcNow() + (settlementTime ?? TransferAckTimeout))
        {
            TankerAppliedKg = pending.TankerAppliedKg,
            ReceiverAppliedKg = pending.ReceiverAppliedKg
        };
        operation.PendingTransfer = null;
    }

    /// <summary>
    /// Continues a refueling that stopped because a fuel reading or acknowledgement was missing. Both aircraft must have
    /// reported stable, ready fuel since then, the last portion must be counted, and the contact must still be valid.
    /// </summary>
    private void RecoverFromFuelInterruption(AarOperation operation, FuelRecovery recovery, DateTimeOffset now)
    {
        if (operation.CancelledTransfer is not null || operation.TankerReconnectRequired || operation.ReceiverReconnectRequired) return;
        var tanker = GetParticipant(operation.TankerId);
        var receiver = GetParticipant(operation.ReceiverId);
        bool IsStable(ParticipantState state) => state.IsConnected && state.AdapterReady && state.FuelUpdatedAt > recovery.SuspendedAt &&
            now - state.FuelUpdatedAt <= FuelStatusLifetime && state.FuelReadySince is { } since && now - since >= FuelStabilizationTime;
        if (!IsStable(tanker) || !IsStable(receiver)) return;
        if (recovery.State is "Contact" or "Refueling")
        {
            if (tanker.Poses.Count == 0 || receiver.Poses.Count == 0) return;
            var poseTime = tanker.Poses.Last().TimestampUtc < receiver.Poses.Last().TimestampUtc ? tanker.Poses.Last().TimestampUtc : receiver.Poses.Last().TimestampUtc;
            if (At(tanker.Poses, poseTime) is not { } tankerPose || At(receiver.Poses, poseTime) is not { } receiverPose ||
                !AarContactGeometry.TryMeasure(tankerPose, receiverPose, _contactConfiguration, now, out var relative)) return;
            // The contact was lost in the meantime.
            if (!AarContactGeometry.IsInsideRelease(relative, GetContactArea(operation)))
            {
                operation.ResumesFuel |= recovery.FuelOnAuthorized;
                recovery = recovery with { State = "ClearedContact", FuelOnAuthorized = false };
            }
        }
        operation.FuelRecovery = null;
        operation.State = recovery.State;
        operation.ClearanceValid = recovery.ClearanceValid;
        operation.FuelOnAuthorized = recovery.FuelOnAuthorized;
        operation.SuspendedFromState = null;
        operation.ReconnectDeadline = null;
        operation.PreviousProposalCreatedAt = null;
        operation.Revision++;
        Publish(operation.TankerId, "OPERATION_STATE", operation.Id, operation.Revision, OperationView(operation));
        Publish(operation.ReceiverId, "OPERATION_STATE", operation.Id, operation.Revision, ReceiverOperationView(operation));
    }

    private void ExpireCancelledTransferSettlement(AarOperation operation, CancelledTransferSettlement settlement)
    {
        if (settlement.TimedOut) return;
        settlement.TimedOut = true;
        if (IsTerminal(operation.State))
        {
            operation.FuelOnAuthorized = false;
            return;
        }
        // A lost connection has its own time limit, which must stay.
        if (operation is { State: "Suspended", FuelRecovery: null, ReconnectDeadline: not null }) return;
        operation.FuelRecovery = null;
        operation.SuspendedAt = _clock.GetUtcNow();
        operation.ContinuesByItself = true;
        operation.SuspendedFromState = settlement.SafeState;
        operation.State = "Suspended";
        operation.ClearanceValid = false;
        operation.FuelOnAuthorized = false;
        operation.PendingTransfer = null;
        operation.CaptureSince = null;
        operation.ReleaseSince = null;
        // A crew that has already left must not hold the tanker forever.
        operation.ReconnectDeadline = GetParticipant(operation.TankerId).IsConnected && GetParticipant(operation.ReceiverId).IsConnected
            ? null : _clock.GetUtcNow() + ReconnectTime;
        operation.Revision++;
        Publish(operation.TankerId, "OPERATION_SUSPENDED", operation.Id, operation.Revision,
            new { operation = OperationView(operation), reason = "TRANSFER_SETTLEMENT_TIMEOUT" });
        Publish(operation.ReceiverId, "OPERATION_SUSPENDED", operation.Id, operation.Revision,
            new { operation = ReceiverOperationView(operation), reason = "TRANSFER_SETTLEMENT_TIMEOUT" });
    }

    private void Publish(string participantId, string kind, string? operationId, long? revision, object payload)
    {
        LogStep(participantId, kind, operationId, payload);
        EventReady?.Invoke(new AarServerEvent(participantId, kind, operationId, revision, payload));
    }

    /// <summary>Each step goes to both aircraft, so the message to the tanker stands for it.</summary>
    private void LogStep(string participantId, string kind, string? operationId, object payload)
    {
        // The portions have a line for each aircraft, with what it really wrote.
        if (kind is "TRANSFER_PROPOSAL" or "TRANSFER_CONFIRMED") return;
        if (operationId is null || !_operations.TryGetValue(operationId, out var operation) || operation.TankerId != participantId) return;
        WriteLog(new
        {
            eventName = "aar_step",
            refueling = RefuelingNumber.From(operationId),
            step = kind,
            state = operation.State,
            mode = operation.TransferMode,
            station = operation.Station,
            plannedKg = Math.Round(operation.PlannedKg, 1),
            transferredKg = Math.Round(operation.TransferredKg, 1),
            reason = OptionalString(JsonSerializer.SerializeToElement(payload), "reason")
        });
    }

    private void LogRefusal(ModuleCommandContext context, CommandResponse response)
    {
        // Positions and fuel come all the time, and an unknown command can be any text.
        if (response.Kind != "MODULE_ERROR" || context.Kind is "POSE_UPDATE" or "FUEL_STATUS") return;
        var error = JsonSerializer.SerializeToElement(response.Payload);
        if (OptionalString(error, "code") is not { } code || code == "UNKNOWN_AAR_COMMAND") return;
        WriteLog(new { eventName = "aar_refused", refueling = RefuelingNumber.From(context.OperationId), command = context.Kind, code, message = OptionalString(error, "message") });
    }

    private void WriteLog(object line) => Log(JsonSerializer.Serialize(line));

    private async Task LifecycleLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await (loopMonitor ?? new BackgroundLoopMonitor()).RunAsync("aar-lifecycle", TimeSpan.FromMilliseconds(250), () =>
            {
                ProcessLifecycleTick();
                return Task.CompletedTask;
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    internal void ProcessLifecycleTick()
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            foreach (var operation in _operations.Values.Where(item => item.CancelledTransfer is { TimedOut: false } settlement && settlement.Deadline <= now).ToArray())
                ExpireCancelledTransferSettlement(operation, operation.CancelledTransfer!);
            foreach (var operation in _operations.Values.Where(item => item.State == "Disconnecting" && item.PendingTransfer is { } pending &&
                         now - pending.CreatedAt > DisconnectAckTimeout).ToArray())
                CompleteDisconnect(null, operation);
            foreach (var operation in _operations.Values.Where(item => item.State == "Suspended" && item.FuelRecovery is not null).ToArray())
                RecoverFromFuelInterruption(operation, operation.FuelRecovery!, now);
            foreach (var operation in _operations.Values.Where(item => item is { State: "Suspended", FuelRecovery: null, ContinuesByItself: true } && !(item.ReconnectDeadline <= now)).ToArray())
                ContinueWhenBothAreBack(operation);
            foreach (var operation in _operations.Values.Where(item => item.State == "Suspended" && item.ReconnectDeadline <= now).ToArray())
            {
                // The tanker may be back although this receiver is not.
                var tanker = GetParticipant(operation.TankerId);
                var promote = operation.Slot == "Active" && tanker is { IsConnected: true, TankerJoined: true };
                // The lost connection made the tanker unavailable.
                if (promote && operation.TankerReconnectRequired && tanker.Availability == "Unavailable") SetAvailabilityState(null, tanker, "Busy");
                // The crews had already ended this refueling, so losing the connection does not make it a failure.
                if (operation.SuspendedFromState == "Disconnecting") CompleteDisconnect(null, operation, promote);
                else FailOperation(operation, "RECONNECT_GRACE_EXPIRED", promoteCommittedNext: promote);
            }
            // The receiver that has waited longest for a portion gets the next one.
            foreach (var operation in _operations.Values.Where(item => item.State is "Contact" or "Refueling").OrderBy(item => item.PreviousProposalCreatedAt ?? DateTimeOffset.MinValue).ToArray())
            {
                var tanker = GetParticipant(operation.TankerId);
                var receiver = GetParticipant(operation.ReceiverId);
                var fuelStale = operation.TransferMode == "Fuel" &&
                    (now - tanker.FuelUpdatedAt > TimeSpan.FromSeconds(5) || now - receiver.FuelUpdatedAt > TimeSpan.FromSeconds(5));
                var poseStale = tanker.Poses.Count == 0 || receiver.Poses.Count == 0 ||
                    now - tanker.Poses.Last().TimestampUtc > _contactConfiguration.EffectiveMaximumPoseAge ||
                    now - receiver.Poses.Last().TimestampUtc > _contactConfiguration.EffectiveMaximumPoseAge;
                if (fuelStale) Suspend(operation, "FUEL_STATUS_TIMEOUT", FuelRecoveryTime);
                else if (poseStale) Suspend(operation, "POSE_STALE");
                else if (operation is { State: "Contact", ResumesFuel: true, CancelledTransfer: null } && tanker.AdapterReady && receiver.AdapterReady && IsInsideCurrentContactArea(operation)) BeginTransfer(operation);
                else if (operation.State == "Refueling" && operation.FuelOnAuthorized && operation.TransferMode == "Fuel") ProposeTransfer(operation, now);
            }
            foreach (var participant in _participants.Where(pair => pair.Value.ReconnectDeadline <= now).ToArray())
            {
                foreach (var request in _requests.Values.Where(item => item.Status == "Pending" && (item.TankerId == participant.Key || item.ReceiverId == participant.Key)).ToArray())
                {
                    request.Status = "Cancelled";
                    request.TerminalAt = now;
                    var payload = RequestView(request);
                    Publish(request.TankerId, "REQUEST_CANCELLED", null, null, payload);
                    Publish(request.ReceiverId, "REQUEST_CANCELLED", null, null, payload);
                }
                participant.Value.ReconnectDeadline = null;
            }
            PublishQueuePositions();
            ExpireResults();
        }
    }

    private bool SameIdentity(AarPeerSnapshot left, AarPeerSnapshot right) =>
        left.UserId == right.UserId && left.VatsimCid == right.VatsimCid && left.Callsign == right.Callsign && left.AircraftType == right.AircraftType;

    private bool IsFreshPose(TacticalDisplay.Core.Models.TacticalTelemetry? telemetry) => telemetry is not null &&
        _clock.GetUtcNow() - telemetry.SampleTimestampUtc <= TimeSpan.FromSeconds(2) &&
        telemetry.HeadingDeg.HasValue && telemetry.SpeedKt.HasValue;

    private void SetAvailabilityState(ModuleCommandContext? context, ParticipantState state, string availability)
    {
        state.Availability = availability;
        var participantId = state.LastIdentity?.ParticipantId;
        if (context is not null && context.ParticipantId == participantId)
            context.SetOperationalState("tankerAvailability", availability);
        else if (participantId is not null)
            OperationalStateChangeRequested?.Invoke(new ModuleOperationalStateChange(participantId, "tankerAvailability", availability));
    }

    private bool HasNonTerminalOperation(string participantId) => _operations.Values.Any(operation => operation.TankerId == participantId && !IsTerminal(operation.State));

    private bool HasLiveReceiverWork(string receiverId) =>
        _requests.Values.Any(request => request.ReceiverId == receiverId && request.Status == "Pending") ||
        _operations.Values.Any(operation => operation.ReceiverId == receiverId && !IsTerminal(operation.State));
    private static bool HasTankerMode(AarPeerSnapshot peer) => peer.Capabilities.Contains("aar.tanker");
    private ParticipantState GetParticipant(string participantId) => _participants.GetValueOrDefault(participantId) ?? (_participants[participantId] = new ParticipantState());
    private static void RequireCapability(AarPeerSnapshot peer, string capability)
    {
        if (!peer.Capabilities.Contains(capability)) throw new InvalidOperationException("The signed aircraft registry capability does not permit this role.");
    }
    private void RequireTanker(AarPeerSnapshot peer)
    {
        RequireCapability(peer, "aar.tanker");
        if (!GetParticipant(peer.ParticipantId).TankerJoined) throw new InvalidOperationException("Join tanker mode first.");
    }
    private void EnsureFreshFuelState(ParticipantState state, string role)
    {
        var problem = state.CurrentFuelKg is null || state.FuelCapacityKg is null ? "VTSD has not read its fuel"
            : _clock.GetUtcNow() - state.FuelUpdatedAt > TimeSpan.FromSeconds(5) ? "its last fuel report is too old"
            : !state.AdapterReady ? "VTSD cannot change its fuel" : null;
        if (problem is not null)
            throw new InvalidOperationException($"The fuel link of the {role} is not ready: {problem}. A dry hookup is possible without it.");
    }

    private void EnsureAarCompatible(string? receiverType, string? tankerType)
    {
        var snapshot = registry.Current ?? throw new InvalidOperationException("AAR registry is unavailable.");
        var receiver = ResolveProfile(snapshot, receiverType);
        var tanker = ResolveProfile(snapshot, tankerType);
        if (receiver is null || tanker is null || !receiver.CanReceive || !tanker.CanTanker)
            throw new InvalidOperationException("Both enabled aircraft profiles must permit their respective AAR roles.");
    }

    private static AarAircraftProfile? ResolveProfile(AarRegistrySnapshot snapshot, string? aircraftType)
    {
        var designator = new string((aircraftType ?? "").Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        return snapshot.Profiles.FirstOrDefault(profile => profile.Enabled && profile.IcaoDesignators.Contains(designator, StringComparer.Ordinal));
    }

    public const double DefaultAarLimitKgPerSecond = 10;
    private const double MaximumProposalSeconds = 4;
    private const int MaximumProposalsWithoutProgress = 3;
    // The slowest supported aircraft, the A32NX family, may need 15 seconds to write and verify a portion.
    private static readonly TimeSpan TransferAckTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan FuelRecoveryTime = TimeSpan.FromSeconds(30);
    /// <summary>How long a refueling and a request wait for a crew that has lost the connection. TacticalLinkHub keeps the participant as long.</summary>
    public static readonly TimeSpan ReconnectTime = TimeSpan.FromSeconds(60);
    // The crews had already ended this refueling, so the tanker does not wait long to serve the next one.
    private static readonly TimeSpan EndedReconnectTime = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan FuelStabilizationTime = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan FuelStatusLifetime = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DisconnectAckTimeout = TimeSpan.FromSeconds(5);
    // The engines burn fuel between a fuel report and the next write, so the flow ends slightly before a limit.
    private const double FuelLimitMarginKg = 10;
    public static double ResolveV016AarFlow(AarAircraftProfile tanker, AarAircraftProfile receiver)
    {
        // A probe takes fuel from a drogue, so the rate of the boom does not apply to it. A pair without a common method keeps all its systems.
        var pairs = tanker.TankerSystems.SelectMany(from => receiver.ReceiverSystems.Where(to => IsSameMethod(from.Method, to.Method)).Select(to => (from, to))).ToArray();
        var tankerSystems = pairs.Length > 0 ? pairs.Select(pair => pair.from).Distinct() : tanker.TankerSystems;
        var receiverSystems = pairs.Length > 0 ? pairs.Select(pair => pair.to).Distinct() : receiver.ReceiverSystems;
        var tankerLimit = tankerSystems
            .Where(system => system.ValueProvenance == "confirmed_aircraft_specific_value")
            .Select(system => system.MaxOffloadKgPerSecond)
            .Where(IsConfirmedPositiveLimit)
            .Select(value => value!.Value)
            .DefaultIfEmpty(DefaultAarLimitKgPerSecond)
            .Min();
        var receiverLimit = receiverSystems
            .Where(system => system.ValueProvenance == "confirmed_aircraft_specific_value")
            .Select(system => system.MaxReceiveKgPerSecond)
            .Where(IsConfirmedPositiveLimit)
            .Select(value => value!.Value)
            .DefaultIfEmpty(DefaultAarLimitKgPerSecond)
            .Min();
        return Math.Min(tankerLimit, receiverLimit);
    }

    private static bool IsSameMethod(string tankerMethod, string receiverMethod) => (tankerMethod == "Boom") == (receiverMethod == "BoomReceptacle");

    private AarContactConfiguration GetContactArea(AarOperation operation)
    {
        var hasWingHoses = operation.TankerProfile.TankerSystems.Any(system => system.Method == "WingDrogue");
        if (operation.Station is { } station) return AarContactAreas.ForStation(_contactConfiguration, station, hasWingHoses);
        if (hasWingHoses && operation.ReceiverProfile.ReceiverSystems.Any(system => system.Method == "Probe"))
            return AarContactAreas.ForWingHose(_contactConfiguration);
        return AarStations.For(operation.TankerProfile, operation.ReceiverProfile).Contains(AarStations.Boom)
            ? AarContactAreas.ForBoom(_contactConfiguration, hasWingHoses)
            : _contactConfiguration;
    }

    private static bool IsConfirmedPositiveLimit(double? value) => value is > 0 && double.IsFinite(value.Value);

    private object OperationView(AarOperation operation)
    {
        _requests.TryGetValue(operation.RequestId, out var request);
        return new
        {
            operationId = operation.Id,
            requestId = operation.RequestId,
            requestedKg = operation.RequestedKg,
            requestMode = request is null ? "Unknown" : request.Source == "TankerAdded" ? "None" : request.RequestedKg is null ? "Full" : "Fixed",
            source = request?.Source ?? "Unknown",
            tankerParticipantId = operation.TankerId,
            receiverParticipantId = operation.ReceiverId,
            slot = operation.Slot,
            station = operation.Station,
            state = operation.State,
            operationRevision = operation.Revision,
            plannedKg = operation.PlannedKg,
            transferredKg = operation.TransferredKg,
            remainingKg = Math.Max(0, operation.PlannedKg - operation.TransferredKg),
            effectiveFlowKgPerSecond = operation.EffectiveFlowKgPerSecond,
            transferMode = operation.TransferMode,
            fuelOnAuthorized = operation.FuelOnAuthorized,
            registryVersion = operation.RegistryVersion,
            clearanceValid = operation.ClearanceValid,
            acceptedAt = operation.AcceptedAt
        };
    }

    private static object RequestView(AarRequest request) => new
    {
        requestId = request.Id,
        receiverParticipantId = request.ReceiverId,
        tankerParticipantId = request.TankerId,
        requestedKg = request.RequestedKg,
        requestMode = request.Source == "TankerAdded" ? "None" : request.RequestedKg is null ? "Full" : "Fixed",
        full = request.Source == "ReceiverRequest" && request.RequestedKg is null,
        source = request.Source,
        transferMode = request.TransferMode,
        queueOrder = request.QueueOrder,
        status = request.Status,
        operationId = request.OperationId,
        requestedAt = request.RequestedAt
    };

    private static object RequestViewFor(AarRequest request, string participantId) =>
        request.ReceiverId == participantId && request.Status != "Pending"
            ? new { requestId = request.Id, status = request.Status, operationId = request.OperationId }
            : RequestView(request);

    private static object ReceiverOperationView(AarOperation operation) => new
    {
        operationId = operation.Id,
        requestId = operation.RequestId,
        state = operation.State,
        operationRevision = operation.Revision,
        status = ReceiverStatus(operation.State),
        slot = operation.Slot,
        station = operation.Station,
        transferMode = operation.TransferMode
    };

    private static string ReceiverStatus(string state) => state switch
    {
        "Accepted" => "REQUEST_ACCEPTED",
        "Astern" => "CLEARED_ASTERN",
        "ClearedContact" => "CLEARED_CONTACT",
        "Contact" => "CONTACT",
        "Refueling" => "REFUELING",
        "Disconnecting" => "DISCONNECT",
        "Breakaway" => "BREAKAWAY",
        "Suspended" => "SUSPENDED",
        "Complete" => "COMPLETE",
        "Failed" => "FAILED",
        "Cancelled" => "CANCELLED",
        _ => "HOLD"
    };

    private sealed class AarLimitExceededException(double maximumKg)
        : InvalidOperationException($"Planned amount exceeds the safe maximum of {maximumKg:0.##} kg.")
    {
        public double MaximumKg { get; } = maximumKg;
    }

    private void Notify(ModuleCommandContext? context, string participantId, string kind, string? operationId, long? revision, object payload)
    {
        if (context is null)
        {
            Publish(participantId, kind, operationId, revision, payload);
            return;
        }
        LogStep(participantId, kind, operationId, payload);
        context.SendEvent(participantId, kind, operationId, revision, payload);
    }

    private static CommandResponse Result(string kind, string? operationId, long? revision, object payload, string? requestId = null) =>
        new(kind, operationId, revision, payload, requestId);

    private static string String(JsonElement payload, string name)
    {
        if (!payload.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new ArgumentException($"{name} is required.");
        return value.GetString()!;
    }

    private static string? OptionalString(JsonElement payload, string name) =>
        payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double Number(JsonElement payload, string name, double min, double max)
    {
        if (!payload.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var result) || !double.IsFinite(result) || result < min || result > max)
            throw new ArgumentException($"{name} must be a finite number from {min} to {max}.");
        return result;
    }

    private static bool TryNumber(JsonElement payload, string name, out double result)
    {
        result = 0;
        if (!payload.TryGetProperty(name, out var value)) return false;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out result) || !double.IsFinite(result) || result <= 0 || result > 1_000_000)
            throw new ArgumentException($"{name} must be a finite positive amount no greater than 1000000.");
        return true;
    }

    private static double? ParseRequestAmount(JsonElement payload)
    {
        if (!payload.TryGetProperty("full", out var full) || full.ValueKind != JsonValueKind.True && full.ValueKind != JsonValueKind.False)
            throw new ArgumentException("full is required.");
        if (full.GetBoolean()) return null;
        return Number(payload, "requestedKg", 0.001, 1_000_000);
    }

    private static bool IsTerminal(string state) => state is "Rejected" or "Cancelled" or "Breakaway" or "Complete" or "Failed";

    private static string RequestHash(ModuleCommandContext context)
    {
        var text = $"{context.Module}\n{context.Kind}\n{context.OperationId}\n{CanonicalJson(context.Payload)}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static string CanonicalJson(JsonElement element)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) WriteCanonical(writer, element);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray()) WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            default: element.WriteTo(writer); break;
        }
    }

    private bool TryGetCached(string participantId, string messageId, out CachedResult cached)
    {
        if (_results.TryGetValue(participantId, out var entries) && entries.TryGetValue(messageId, out cached!)) return true;
        if (_safetyResults.TryGetValue(participantId, out var safetyEntries) && safetyEntries.TryGetValue(messageId, out cached!)) return true;
        cached = null!;
        return false;
    }

    private void Remember(string participantId, string messageId, string requestHash, CommandResponse response, string commandKind)
    {
        var target = IsSafetyCommand(commandKind) ? _safetyResults : _results;
        if (!target.TryGetValue(participantId, out var entries)) target[participantId] = entries = new(StringComparer.Ordinal);
        entries[messageId] = new CachedResult(requestHash, response.Kind, response.OperationId, response.OperationRevision, response.Payload,
            response.RequestId, _clock.GetUtcNow());
        if (IsSafetyCommand(commandKind)) BoundSafetyResults(participantId);
    }

    private bool TryGetTransferAckHistory(string participantId, string messageId, out TransferAckHistory history)
    {
        if (_transferAckHistory.TryGetValue(participantId, out var entries) && entries.TryGetValue(messageId, out history!)) return true;
        history = null!;
        return false;
    }

    private void RememberTransferAck(string participantId, string messageId, string requestHash, string proposalId, string? operationId, CommandResponse response)
    {
        if (!_transferAckHistory.TryGetValue(participantId, out var entries)) _transferAckHistory[participantId] = entries = new(StringComparer.Ordinal);
        if (entries.ContainsKey(messageId)) return;
        while ((entries.Count >= MaxTransferAckHistoryPerParticipant || GetTransferAckHistoryCount() >= MaxTransferAckHistoryGlobal) &&
               !EvictOldestSettledTransferAck())
        {
            // Protected records are bounded by the maximum live operation count.
            // If that invariant changes, skipping an optional replay record remains
            // safe because proposal-bound stale ACKs cannot mutate another proposal.
            if (entries.Count >= MaxTransferAckHistoryPerParticipant || GetTransferAckHistoryCount() >= MaxTransferAckHistoryGlobal) return;
        }
        entries[messageId] = new TransferAckHistory(requestHash, proposalId, operationId, response, _clock.GetUtcNow());
    }

    private void ExpireResults()
    {
        var now = _clock.GetUtcNow();
        foreach (var participant in _results.Values)
            foreach (var pair in participant.Where(pair => GetExpiry(pair.Value) <= now).ToArray()) participant.Remove(pair.Key);
        foreach (var participantId in _results.Where(pair => pair.Value.Count == 0).Select(pair => pair.Key).ToArray()) _results.Remove(participantId);

        foreach (var participant in _transferAckHistory.Values)
            foreach (var pair in participant.Where(pair => IsTransferAckHistoryExpired(pair.Value, now)).ToArray()) participant.Remove(pair.Key);
        foreach (var participantId in _transferAckHistory.Where(pair => pair.Value.Count == 0).Select(pair => pair.Key).ToArray()) _transferAckHistory.Remove(participantId);
        foreach (var participant in _safetyResults.Values)
            foreach (var pair in participant.Where(pair => GetExpiry(pair.Value) <= now).ToArray()) participant.Remove(pair.Key);
        foreach (var participantId in _safetyResults.Where(pair => pair.Value.Count == 0).Select(pair => pair.Key).ToArray()) _safetyResults.Remove(participantId);

        foreach (var operation in _operations.Values.Where(operation => IsTerminal(operation.State) &&
                     operation.TerminalAt is { } terminalAt && terminalAt + CompletedResultTtl <= now &&
                     (operation.CancelledTransfer is null || operation.CancelledTransfer.Deadline <= now)).ToArray())
        {
            _operations.Remove(operation.Id);
            foreach (var participant in _participants.Values) participant.AppliedKg.Remove(operation.Id);
        }

        foreach (var request in _requests.Values.Where(request => request.Status != "Pending" && request.TerminalAt is { } terminalAt && terminalAt + CompletedResultTtl <= now &&
                     (request.OperationId is null || !_operations.ContainsKey(request.OperationId))).ToArray())
            _requests.Remove(request.Id);

        foreach (var participant in _participants.Where(pair => !pair.Value.IsConnected &&
                     pair.Value.DisconnectedAt is { } disconnectedAt && disconnectedAt + CompletedResultTtl <= now &&
                     !_operations.Values.Any(operation => operation.TankerId == pair.Key || operation.ReceiverId == pair.Key) &&
                     !_requests.Values.Any(request => request.TankerId == pair.Key || request.ReceiverId == pair.Key)).ToArray())
            _participants.Remove(participant.Key);
    }

    /// <summary>Forgets the oldest results, first those of what is over. A long evening must never end in refused commands.</summary>
    private void MakeRoomForResult(string participantId)
    {
        while (true)
        {
            var isOwnFull = GetParticipantEntryCount(participantId) >= MaxResultsPerParticipant;
            if (!isOwnFull && GetGlobalEntryCount() < MaxResultsGlobal) return;
            var oldest = _results.Where(pair => !isOwnFull || pair.Key == participantId)
                .SelectMany(pair => pair.Value.Select(entry => (ParticipantId: pair.Key, MessageId: entry.Key, Entry: entry.Value)))
                .OrderBy(item => GetExpiry(item.Entry) == DateTimeOffset.MaxValue).ThenBy(item => item.Entry.CreatedAt).First();
            _results[oldest.ParticipantId].Remove(oldest.MessageId);
        }
    }

    private int GetParticipantEntryCount(string participantId) => _results.TryGetValue(participantId, out var entries) ? entries.Count : 0;

    private int GetGlobalEntryCount() => _results.Values.Sum(entries => entries.Count);

    private DateTimeOffset GetExpiry(CachedResult entry)
    {
        if (entry.RequestId is { } requestId && _requests.TryGetValue(requestId, out var request))
        {
            if (request.Status == "Pending") return DateTimeOffset.MaxValue;
            if (request.OperationId is { } linkedOperation && _operations.TryGetValue(linkedOperation, out var linked) && !IsTerminal(linked.State))
                return DateTimeOffset.MaxValue;
            if (request.TerminalAt is { } requestTerminal) return requestTerminal + CompletedResultTtl;
        }
        if (entry.OperationId is { } operationId && _operations.TryGetValue(operationId, out var operation))
            return IsTerminal(operation.State) ? (operation.TerminalAt ?? entry.CreatedAt) + CompletedResultTtl : DateTimeOffset.MaxValue;
        return entry.CreatedAt + CompletedResultTtl;
    }

    private bool IsTransferAckHistoryExpired(TransferAckHistory entry, DateTimeOffset now)
    {
        if (entry.OperationId is { } operationId && _operations.TryGetValue(operationId, out var operation))
            if (operation.PendingTransfer?.Id == entry.ProposalId || operation.CancelledTransfer?.Proposal.Id == entry.ProposalId) return false;
        return entry.CreatedAt + TransferAckReplayTtl <= now;
    }

    private bool IsTransferAckProtected(TransferAckHistory entry) =>
        entry.OperationId is { } operationId && _operations.TryGetValue(operationId, out var operation) &&
        (operation.PendingTransfer?.Id == entry.ProposalId || operation.CancelledTransfer?.Proposal.Id == entry.ProposalId);

    private bool EvictOldestSettledTransferAck()
    {
        var candidate = _transferAckHistory
            .SelectMany(participant => participant.Value.Select(entry => (ParticipantId: participant.Key, MessageId: entry.Key, Entry: entry.Value)))
            .Where(item => !IsTransferAckProtected(item.Entry))
            .OrderBy(item => item.Entry.CreatedAt)
            .FirstOrDefault();
        if (candidate.Entry is null) return false;
        _transferAckHistory[candidate.ParticipantId].Remove(candidate.MessageId);
        return true;
    }

    private int GetTransferAckHistoryCount() => _transferAckHistory.Values.Sum(entries => entries.Count);

    private void BoundSafetyResults(string participantId)
    {
        while (true)
        {
            var participantOverLimit = _safetyResults.TryGetValue(participantId, out var participantEntries) &&
                                       participantEntries.Count > MaxSafetyResultsPerParticipant;
            var globalOverLimit = _safetyResults.Values.Sum(items => items.Count) > MaxSafetyResultsGlobal;
            if (!participantOverLimit && !globalOverLimit) return;

            var candidates = participantOverLimit
                ? participantEntries!.Select(entry => (ParticipantId: participantId, MessageId: entry.Key, Entry: entry.Value))
                : _safetyResults.SelectMany(participant => participant.Value.Select(entry =>
                    (ParticipantId: participant.Key, MessageId: entry.Key, Entry: entry.Value)));
            var candidate = candidates.OrderBy(item => item.Entry.CreatedAt).First();
            _safetyResults[candidate.ParticipantId].Remove(candidate.MessageId);
            if (_safetyResults[candidate.ParticipantId].Count == 0) _safetyResults.Remove(candidate.ParticipantId);
        }
    }

    private static bool IsSafetyCommand(string kind) => kind is "STOP_TRANSFER" or "HOLD" or "BREAKAWAY" or "DISCONNECT";

    private static bool HasProposalBoundAckId(ModuleCommandContext context, string messageId) =>
        TryGetString(context.Payload, "proposalId", out var proposalId) && messageId == "transfer-ack-" + proposalId;

    private static bool TryGetString(JsonElement payload, string name, out string value)
    {
        if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(node.GetString()))
        {
            value = node.GetString()!;
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static bool RequiresIdempotencyCache(string kind) => kind is not ("PING" or "GET_STATE" or "FUEL_STATUS" or "POSE_UPDATE");

    private sealed class ParticipantState
    {
        public bool TankerJoined { get; set; }
        public bool SeveralReceivers { get; set; }
        public bool ReserveSet { get; set; }
        public double ProtectedReserveKg { get; set; }
        public string Availability { get; set; } = "Off";
        public string? Track { get; set; }
        public bool AdapterReady { get; set; }
        public double? CurrentFuelKg { get; set; }
        public double? FuelCapacityKg { get; set; }
        public DateTimeOffset FuelUpdatedAt { get; set; }
        /// <summary>Start of the uninterrupted series of ready fuel reports.</summary>
        public DateTimeOffset? FuelReadySince { get; set; }
        public AarPeerSnapshot? LastIdentity { get; set; }
        public string? ClientInstanceId { get; set; }
        public bool IsConnected { get; set; }
        public DateTimeOffset? DisconnectedAt { get; set; }
        public DateTimeOffset? ReconnectDeadline { get; set; }
        /// <summary>The total of each refueling that this aircraft last reported or confirmed.</summary>
        public Dictionary<string, double> AppliedKg { get; } = new(StringComparer.Ordinal);
        /// <summary>Confirmed portions that are not in the last fuel report yet.</summary>
        public double UnreportedKg { get; set; }
        public Queue<AarPose> Poses { get; } = new();
    }

    private sealed class AarRequest(string id, string receiverId, string tankerId, double? requestedKg, DateTimeOffset requestedAt, long queueOrder)
    {
        public string Id { get; } = id;
        public string ReceiverId { get; } = receiverId;
        public string TankerId { get; } = tankerId;
        public double? RequestedKg { get; } = requestedKg;
        public DateTimeOffset RequestedAt { get; } = requestedAt;
        public long QueueOrder { get; set; } = queueOrder;
        public string Source { get; set; } = "ReceiverRequest";
        public string TransferMode { get; set; } = "Fuel";
        public string Status { get; set; } = "Pending";
        public string? OperationId { get; set; }
        public DateTimeOffset? TerminalAt { get; set; }
        /// <summary>The place in the queue that the receiver was last told.</summary>
        public string? LastPosition { get; set; }
    }

    private sealed class AarOperation(string id, string requestId, string tankerId, string receiverId,
        string? tankerClientInstanceId, string? receiverClientInstanceId, long tankerGeneration, long receiverGeneration,
        string slot, string state, long revision, double? requestedKg, double plannedKg, double transferredKg, double effectiveFlowKgPerSecond, int registryVersion,
        AarAircraftProfile tankerProfile, AarAircraftProfile receiverProfile, AarPeerSnapshot tankerIdentity, AarPeerSnapshot receiverIdentity, DateTimeOffset acceptedAt)
    {
        public string Id { get; } = id;
        public string RequestId { get; } = requestId;
        public string TankerId { get; } = tankerId;
        public string ReceiverId { get; } = receiverId;
        public string? TankerClientInstanceId { get; } = tankerClientInstanceId;
        public string? ReceiverClientInstanceId { get; } = receiverClientInstanceId;
        public long TankerGeneration { get; } = tankerGeneration;
        public long ReceiverGeneration { get; } = receiverGeneration;
        public AarPeerSnapshot TankerIdentity { get; } = tankerIdentity;
        public AarPeerSnapshot ReceiverIdentity { get; } = receiverIdentity;
        public string Slot { get; set; } = slot;
        /// <summary>The boom or hose of this receiver; null for a tanker with one receiver at a time.</summary>
        public string? Station { get; set; }
        public string State { get; set; } = state;
        public long Revision { get; set; } = revision;
        public double? RequestedKg { get; } = requestedKg;
        public double PlannedKg { get; set; } = plannedKg;
        /// <summary>The amount that the tanker chose itself. It outlives a dry hookup, which has no plan.</summary>
        public double? ApprovedKg { get; set; }
        /// <summary>The receiver asked for full tanks and the tanker did not choose an amount, so the plan follows the free space.</summary>
        public bool FillsToTheEnd { get; set; }
        public double TransferredKg { get; set; } = transferredKg;
        public double EffectiveFlowKgPerSecond { get; set; } = effectiveFlowKgPerSecond;
        public int RegistryVersion { get; } = registryVersion;
        public AarAircraftProfile TankerProfile { get; } = tankerProfile;
        public AarAircraftProfile ReceiverProfile { get; } = receiverProfile;
        public DateTimeOffset AcceptedAt { get; } = acceptedAt;
        public bool ClearanceValid { get; set; }
        public bool FuelOnAuthorized { get; set; }
        /// <summary>The contact was lost while fuel was flowing, so the fuel continues with the next contact.</summary>
        public bool ResumesFuel { get; set; }
        public string TransferMode { get; set; } = "Fuel";
        public DateTimeOffset? TerminalAt { get; set; }
        public string? SuspendedFromState { get; set; }
        public DateTimeOffset SuspendedAt { get; set; }
        /// <summary>Continues without a command when both crews are back; see ContinueWhenBothAreBack.</summary>
        public bool ContinuesByItself { get; set; }
        public DateTimeOffset? ReconnectDeadline { get; set; }
        public bool TankerReconnectRequired { get; set; }
        public bool ReceiverReconnectRequired { get; set; }
        public DateTimeOffset? CaptureSince { get; set; }
        public DateTimeOffset? ContactEstablishedAt { get; set; }
        public DateTimeOffset? ReleaseSince { get; set; }
        /// <summary>When the previous proposal of the running transfer was made; null when the transfer has just started.</summary>
        public DateTimeOffset? PreviousProposalCreatedAt { get; set; }
        public AarTransferProposal? PendingTransfer { get; set; }
        public CancelledTransferSettlement? CancelledTransfer { get; set; }
        /// <summary>What each aircraft has counted. They differ after a partial write until the next proposal evens them out.</summary>
        public double TankerAppliedKg { get; set; }
        public double ReceiverAppliedKg { get; set; }
        public int ProposalsWithoutProgress { get; set; }
        public FuelRecovery? FuelRecovery { get; set; }
    }

    private sealed class AarTransferProposal(string id, double deltaKg, double targetCumulativeKg, DateTimeOffset createdAt, long revision)
    {
        public string Id { get; } = id;
        public double DeltaKg { get; } = deltaKg;
        public double TankerDeltaKg { get; init; } = deltaKg;
        public double ReceiverDeltaKg { get; init; } = deltaKg;
        public double TargetCumulativeKg { get; } = targetCumulativeKg;
        public DateTimeOffset CreatedAt { get; } = createdAt;
        public long Revision { get; } = revision;
        public double? TankerAppliedKg { get; set; }
        public double? ReceiverAppliedKg { get; set; }
    }

    private sealed class CancelledTransferSettlement(AarTransferProposal proposal, string safeState, DateTimeOffset deadline)
    {
        public AarTransferProposal Proposal { get; } = proposal;
        public string SafeState { get; } = safeState;
        public DateTimeOffset Deadline { get; } = deadline;
        public bool TimedOut { get; set; }
        public double? TankerAppliedKg { get; set; }
        public double? ReceiverAppliedKg { get; set; }
    }

    private sealed record FuelRecovery(DateTimeOffset SuspendedAt, string State, bool ClearanceValid, bool FuelOnAuthorized);
    private sealed record CommandResponse(string Kind, string? OperationId, long? OperationRevision, object Payload, string? RequestId = null);
    private sealed record CachedResult(string RequestHash, string Kind, string? OperationId, long? OperationRevision, object Payload,
        string? RequestId, DateTimeOffset CreatedAt);
    private sealed record TransferAckHistory(string RequestHash, string ProposalId, string? OperationId, CommandResponse Response, DateTimeOffset CreatedAt);
}
