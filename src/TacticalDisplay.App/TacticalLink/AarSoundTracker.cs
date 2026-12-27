using System.Text.Json;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App.TacticalLink;

/// <summary>Finds the sound for each change of a refueling. The phases are compared, since the server tells the same change more than once.
/// The tanker leads the refueling and hears every step. The receiver hears a breakaway, the fuel flow, and when the refueling stops or continues.
/// With several receivers, the tanker hears the boom or hose first.</summary>
internal sealed class AarSoundTracker
{
    private const int MaxOperations = 256;

    private readonly Dictionary<string, AarOperationPhase> _phases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _asTanker = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _stations = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private string? _lastRequestId;

    /// <summary>The own connection is lost, so the server cannot tell that the refueling has stopped.</summary>
    public AlertSound? NoteConnectionLost()
    {
        lock (_lock)
        {
            var running = _phases.Where(pair => !AarState.IsTerminal(pair.Value) && pair.Value != AarOperationPhase.Suspended).Select(pair => pair.Key).ToArray();
            foreach (var id in running) _phases[id] = AarOperationPhase.Suspended;
            return running.Length > 0 ? AlertSound.RefuelingStopped : null;
        }
    }

    /// <param name="state">The state after the event.</param>
    /// <returns>The sound to play, or null.</returns>
    public AlertCall? Update(AarState state, TacticalLinkModuleEvent message, string? localParticipantId)
    {
        lock (_lock) return Find(state, message, localParticipantId);
    }

    private AlertCall? Find(AarState state, TacticalLinkModuleEvent message, string? localParticipantId)
    {
        AlertCall? sound = null;
        // A breakaway is for everyone at the tanker, and must not wait for a word.
        AlertCall? Call(AlertSound? call, string operationId) => call is not { } found ? null
            : new(found, found != AlertSound.Breakaway && state.SeveralReceivers && _asTanker.Contains(operationId) ? _stations.GetValueOrDefault(operationId) : null);
        foreach (var operation in state.Operations.Values)
        {
            // Only what the server sends to the tanker names the crews.
            if (localParticipantId is not null && operation.TankerParticipantId == localParticipantId) _asTanker.Add(operation.OperationId);
            if (operation.Station is { } station) _stations[operation.OperationId] = station;
            // Some events have no phase.
            if (operation.Phase == AarOperationPhase.Unknown) continue;
            // The aircraft are still in contact during a gap in the fuel data.
            if (operation.PausedFrom is not null) continue;
            var isKnown = _phases.TryGetValue(operation.OperationId, out var previous);
            _phases[operation.OperationId] = operation.Phase;
            if (isKnown && previous != operation.Phase) sound = Call(ForChange(previous, operation.Phase, _asTanker.Contains(operation.OperationId)), operation.OperationId) ?? sound;
            else if (!isKnown && message.Kind == "BREAKAWAY" && message.OperationId == operation.OperationId) sound = AlertSound.Breakaway;
        }

        // Ended operations stay a while, because their last events can still arrive.
        if (_phases.Count > MaxOperations)
            foreach (var id in _phases.Keys.Where(id => !state.Operations.ContainsKey(id)).ToArray()) { _phases.Remove(id); _asTanker.Remove(id); _stations.Remove(id); }

        // A stop that the tanker ordered has no reason.
        if (message.Kind == "TRANSFER_STOPPED" && message.OperationId is { } stopped && Text(message.Payload, "reason") is { } reason)
            return reason != "RECEIVER_FULL" ? Call(AlertSound.RefuelingStopped, stopped) : _asTanker.Contains(stopped) ? Call(AlertSound.RefuelingComplete, stopped) : sound;
        if (message.Kind == "PLANNED_AMOUNT_REACHED" && message.OperationId is { } completed && _asTanker.Contains(completed)) return Call(AlertSound.RefuelingComplete, completed);
        // The receiver gets the same event as the answer to its own request.
        if (message.Kind == "REQUEST_QUEUED" && localParticipantId is not null && Text(message.Payload, "tankerParticipantId") == localParticipantId &&
            Text(message.Payload, "requestId") is { } requestId && requestId != _lastRequestId)
        {
            _lastRequestId = requestId;
            return sound ?? AlertSound.RefuelingRequest;
        }

        return sound;
    }

    private static AlertSound? ForChange(AarOperationPhase from, AarOperationPhase to, bool isTanker) =>
        to == AarOperationPhase.Breakaway ? AlertSound.Breakaway
        // Also when the contact is lost with the connection.
        : to is AarOperationPhase.Suspended or AarOperationPhase.Failed ? AlertSound.RefuelingStopped
        : from == AarOperationPhase.Suspended && to == AarOperationPhase.Accepted ? AlertSound.RefuelingContinues
        : from == AarOperationPhase.Contact && to == AarOperationPhase.Refueling ? AlertSound.FuelFlow
        : !isTanker || IsInContact(to) == IsInContact(from) ? null
        : IsInContact(to) ? AlertSound.Contact
        : AlertSound.Disconnect;

    private static bool IsInContact(AarOperationPhase phase) => phase is AarOperationPhase.Contact or AarOperationPhase.Refueling;

    private static string? Text(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
