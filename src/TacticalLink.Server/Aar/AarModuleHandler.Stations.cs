using System.Text.Json;
using TacticalLink.Server.Modules;

namespace TacticalLink.Server.Aar;

/// <summary>
/// Several receivers for one tanker: two on the wing hoses, or one on the boom or the center hose, and a queue behind them.
/// Only a tanker whose app asks for it when it joins gets this; every other tanker has one active and one next receiver.
/// </summary>
public sealed partial class AarModuleHandler
{
    private bool HasSeveralReceivers(string tankerId) => _participants.GetValueOrDefault(tankerId)?.SeveralReceivers == true;

    private IEnumerable<AarOperation> ActiveOperations(string tankerId) =>
        _operations.Values.Where(operation => operation.TankerId == tankerId && operation.Slot == "Active" && !IsTerminal(operation.State));

    private IEnumerable<string> OccupiedStations(string tankerId, AarOperation? except = null) =>
        ActiveOperations(tankerId).Where(operation => operation != except).Select(operation => operation.Station ?? AarStations.Center);

    /// <summary>The requested place, or the best free one. Says why when the receiver cannot go there now.</summary>
    private string ChooseStation(string tankerId, AarAircraftProfile tanker, AarAircraftProfile receiver, string? requested, AarOperation? except = null)
    {
        var fitting = AarStations.For(tanker, receiver);
        if (fitting.Count == 0) throw new InvalidOperationException("This tanker has no boom or hose that fits the receiver.");
        if (requested is not null && requested is not (AarStations.Left or AarStations.Right or AarStations.Center or AarStations.Boom))
            throw new ArgumentException("station must be Left, Right, Center, or Boom.");
        if (requested is not null && !fitting.Contains(requested))
            throw new InvalidOperationException($"This receiver cannot use this station. It can use: {string.Join(", ", fitting)}.");
        var occupied = OccupiedStations(tankerId, except).ToArray();
        return (requested is null ? fitting : [requested]).FirstOrDefault(station => AarStations.CanUse(station, occupied))
            ?? throw new InvalidOperationException($"The receiver has to wait. In use now: {string.Join(", ", occupied)}.");
    }

    private void EnsureStationFits(string tankerId, string? tankerType, string? receiverType)
    {
        if (!HasSeveralReceivers(tankerId) || registry.Current is not { } snapshot) return;
        if (ResolveProfile(snapshot, tankerType) is { } tanker && ResolveProfile(snapshot, receiverType) is { } receiver && AarStations.For(tanker, receiver).Count == 0)
            throw new InvalidOperationException("This tanker has no boom or hose that fits the receiver.");
    }

    private CommandResponse SetStation(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        RequireTanker(peer);
        var operationId = context.OperationId ?? String(context.Payload, "operationId");
        if (!_operations.TryGetValue(operationId, out var operation) || operation.TankerId != peer.ParticipantId || operation.Station is null ||
            operation.State is not ("Accepted" or "Astern"))
            throw new InvalidOperationException("The station can only be changed before the receiver is cleared for contact.");
        operation.Station = ChooseStation(peer.ParticipantId, operation.TankerProfile, operation.ReceiverProfile, String(context.Payload, "station"), operation);
        operation.EffectiveFlowKgPerSecond = ResolveV016AarFlow(AarStations.WithOnly(operation.TankerProfile, operation.Station), operation.ReceiverProfile);
        operation.Revision++;
        Notify(context, operation.TankerId, "STATION_UPDATED", operation.Id, operation.Revision, OperationView(operation));
        Notify(context, operation.ReceiverId, "OPERATION_STATE", operation.Id, operation.Revision, ReceiverOperationView(operation));
        Notify(context, operation.TankerId, "QUEUE_UPDATED", null, null, QueueView(operation.TankerId));
        return Result("STATION_UPDATED", operation.Id, operation.Revision, OperationView(operation));
    }

    /// <summary>Ends the refueling of everyone who is behind the tanker. A receiver that has not been cleared astern yet, and the queue, stay.</summary>
    private CommandResponse BreakAwayAll(ModuleCommandContext context, AarPeerSnapshot peer)
    {
        RequireTanker(peer);
        var behind = ActiveOperations(peer.ParticipantId)
            .Where(operation => operation.State != "Accepted" && !(operation.State == "Suspended" && operation.SuspendedFromState == "Accepted")).ToArray();
        if (behind.Length == 0) throw new InvalidOperationException("No receiver is behind the tanker.");
        foreach (var operation in behind) EndOperation(context, operation, "Breakaway", "BREAKAWAY", promoteCommittedNext: true);
        return Result("BREAKAWAY", null, null, new { operations = behind.Select(OperationView).ToArray() });
    }

    /// <summary>The contact area of each place. They do not overlap, so a receiver behind the wrong hose gets no contact.</summary>
    private AarContactConfiguration GetStationArea(string station, AarAircraftProfile tanker) => station switch
    {
        AarStations.Left or AarStations.Right => _contactConfiguration with
        {
            LateralSide = station == AarStations.Left ? -1 : 1,
            MinimumCaptureLateralMeters = 10,
            MaximumCaptureLateralMeters = 28,
            ReleaseMinimumLateralMeters = 4,
            ReleaseMaximumLateralMeters = 36
        },
        _ when tanker.TankerSystems.Any(system => system.Method == "WingDrogue") =>
            _contactConfiguration with { MaximumCaptureLateralMeters = 9, ReleaseMaximumLateralMeters = 14 },
        _ => _contactConfiguration
    };

    /// <summary>
    /// The tanker's fuel above its reserve that is not promised to anyone yet. Portions that are given but not in the
    /// last fuel report count, also those of a refueling that has just ended.
    /// </summary>
    private double UncommittedFuelKg(string tankerId, AarOperation? except = null)
    {
        var state = GetParticipant(tankerId);
        var promised = _operations.Values.Where(operation => operation.TankerId == tankerId && operation != except).Sum(operation =>
            !IsTerminal(operation.State) ? Math.Max(0, operation.PlannedKg - TankerCountedKg(operation))
            : operation.CancelledTransfer is { TimedOut: false, TankerAppliedKg: null } unsettled ? unsettled.Proposal.TankerDeltaKg : 0);
        return (state.CurrentFuelKg ?? 0) - state.UnreportedKg - state.ProtectedReserveKg - promised;
    }

    /// <summary>What has left the tanker for this receiver, including a portion that the receiver has not confirmed yet.</summary>
    private static double TankerCountedKg(AarOperation operation) => Math.Max(operation.TransferredKg,
        operation.PendingTransfer?.TankerAppliedKg ?? operation.CancelledTransfer?.TankerAppliedKg ?? operation.TankerAppliedKg);

    /// <summary>A simulator writes one portion at a time, so the next receiver gets its portion when the tanker has answered.</summary>
    private bool IsTankerWritingForAnother(AarOperation operation) => _operations.Values.Any(other => other != operation && other.TankerId == operation.TankerId &&
        (other.PendingTransfer is { TankerAppliedKg: null } || other.CancelledTransfer is { TimedOut: false, TankerAppliedKg: null }));

    private object SeveralReceiversQueueView(string tankerId)
    {
        var active = ActiveOperations(tankerId).OrderBy(operation => operation.AcceptedAt).ToArray();
        var pending = PendingRequests(tankerId);
        var snapshot = registry.Current;
        var tanker = active.FirstOrDefault()?.TankerProfile ?? (snapshot is null ? null : ResolveProfile(snapshot, GetParticipant(tankerId).LastIdentity?.AircraftType));
        var occupied = OccupiedStations(tankerId).ToArray();
        return new
        {
            severalReceivers = true,
            active = active.Select(OperationView).FirstOrDefault(),
            committedNext = (object?)null,
            operations = active.Select(OperationView).ToArray(),
            stations = tanker is null ? [] : AarStations.Of(tanker).Select(station => new
            {
                station,
                state = occupied.Contains(station) ? "InUse" : AarStations.CanUse(station, occupied) ? "Free" : "Blocked",
                operationId = active.FirstOrDefault(operation => operation.Station == station)?.Id
            }).ToArray(),
            pending = pending.Select(RequestView).ToArray(),
            // Where each waiting receiver could go now, so that the panel offers only what is allowed.
            proposals = pending.Select(request => new
            {
                requestId = request.Id,
                stations = snapshot is null || tanker is null || ResolveProfile(snapshot, GetParticipant(request.ReceiverId).LastIdentity?.AircraftType) is not { } receiver
                    ? []
                    : AarStations.For(tanker, receiver).Where(station => AarStations.CanUse(station, occupied)).ToArray()
            }).ToArray()
        };
    }

    private AarRequest[] PendingRequests(string tankerId) =>
        _requests.Values.Where(request => request.TankerId == tankerId && request.Status == "Pending").OrderBy(request => request.QueueOrder).ToArray();

    /// <summary>What a waiting receiver sees: its place in the queue and who is at the tanker now.</summary>
    private object QueuePositionView(AarRequest request, int index, int count) => new
    {
        requestId = request.Id,
        tankerParticipantId = request.TankerId,
        position = index + 1,
        count,
        stations = ActiveOperations(request.TankerId).OrderBy(operation => operation.AcceptedAt)
            .Select(operation => new { station = operation.Station, receiverParticipantId = operation.ReceiverId, status = ReceiverStatus(operation.State) }).ToArray()
    };

    private object? OwnQueuePosition(string receiverId)
    {
        if (_requests.Values.FirstOrDefault(request => request.ReceiverId == receiverId && request.Status == "Pending") is not { } own || !HasSeveralReceivers(own.TankerId)) return null;
        var pending = PendingRequests(own.TankerId);
        return QueuePositionView(own, Array.IndexOf(pending, own), pending.Length);
    }

    /// <summary>Tells each waiting receiver when its place in the queue or the receivers at the tanker have changed.</summary>
    private void PublishQueuePositions()
    {
        foreach (var tankerId in _participants.Where(pair => pair.Value is { SeveralReceivers: true, TankerJoined: true }).Select(pair => pair.Key).ToArray())
        {
            var pending = PendingRequests(tankerId);
            for (var index = 0; index < pending.Length; index++)
            {
                var view = QueuePositionView(pending[index], index, pending.Length);
                var text = JsonSerializer.Serialize(view);
                if (pending[index].LastPosition == text) continue;
                pending[index].LastPosition = text;
                Publish(pending[index].ReceiverId, "QUEUE_POSITION", null, null, view);
            }
        }
    }
}
