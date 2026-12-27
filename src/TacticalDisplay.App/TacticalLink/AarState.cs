namespace TacticalDisplay.App.TacticalLink;

internal enum AarOperationPhase
{
    Unknown,
    Accepted,
    Astern,
    ClearedContact,
    Contact,
    Refueling,
    Suspended,
    Disconnecting,
    Complete,
    Failed,
    Breakaway,
    Cancelled
}

internal enum AarTransferMode
{
    Fuel,
    DryHookup
}

internal sealed record AarOperationState(
    string OperationId,
    string? RequestId,
    string RequestMode,
    string Source,
    double? RequestedKg,
    string? TankerParticipantId,
    string? ReceiverParticipantId,
    string Slot,
    AarOperationPhase Phase,
    long Revision,
    double PlannedKg,
    double TransferredKg,
    double RemainingKg,
    double? EffectiveFlowKgPerSecond,
    AarTransferMode TransferMode,
    bool FuelOnAuthorized)
{
    /// <summary>The phase before a gap in the fuel data. The server continues from it by itself, so the crews stay where they are.</summary>
    public AarOperationPhase? PausedFrom { get; init; }
    /// <summary>Left, Right, Center, or Boom. Null when the tanker takes one receiver at a time.</summary>
    public string? Station { get; init; }
}

/// <summary>A boom or hose of the tanker: InUse, Free, or Blocked by one that cannot be used at the same time.</summary>
internal sealed record AarStationState(string Station, string State);

/// <summary>A receiver that is at the tanker while another one waits.</summary>
internal sealed record AarStationUser(string Station, string? ReceiverParticipantId, string Status);

/// <summary>The place of this aircraft in the queue, counted from one.</summary>
internal sealed record AarQueuePositionState(int Position, int Count, IReadOnlyList<AarStationUser> Stations);

internal sealed record AarQueueEntryState(
    string RequestId,
    string? ReceiverParticipantId,
    string? TankerParticipantId,
    string Source,
    string RequestMode,
    double? RequestedKg,
    int QueueOrder,
    string Status,
    string? OperationId,
    AarTransferMode TransferMode = AarTransferMode.Fuel);

internal sealed record AarFuelSummaryState(
    double? CurrentFuelKg,
    double? ProtectedReserveKg,
    double? CommittedFuelKg,
    double? AvailableToPromiseKg);

internal sealed record AarState(
    bool TankerJoined,
    string TankerAvailability,
    AarFuelSummaryState? FuelSummary,
    IReadOnlyList<AarQueueEntryState> PendingQueue,
    AarOperationState? CommittedNext,
    IReadOnlyDictionary<string, AarOperationState> Operations,
    string? OwnPendingRequestId,
    AarTransferMode TransferMode,
    string? LastEventKind,
    string? LastError,
    double? MaxAllowedKg,
    string? LastReason = null,
    string? OwnTankerParticipantId = null,
    string? SharedTrack = null)
{
    private static readonly Dictionary<string, IReadOnlyList<string>> NoProposals = new(StringComparer.Ordinal);

    /// <summary>The server lets this tanker serve several receivers at the same time.</summary>
    public bool SeveralReceivers { get; init; }
    public IReadOnlyList<AarStationState> Stations { get; init; } = [];
    /// <summary>Where each waiting receiver could go now, by request.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Proposals { get; init; } = NoProposals;
    public AarQueuePositionState? OwnQueuePosition { get; init; }

    public static AarState Empty { get; } = new(false, "Off", null, [], null,
        new Dictionary<string, AarOperationState>(StringComparer.Ordinal), null, AarTransferMode.Fuel, null, null, null);

    public AarOperationState? ActiveOperation => Operations.Values.FirstOrDefault(operation => operation.Slot == "Active" && !IsTerminal(operation.Phase));

    public static AarOperationPhase ParsePhase(string? value) => value switch
    {
        "Accepted" => AarOperationPhase.Accepted,
        "Astern" => AarOperationPhase.Astern,
        "ClearedContact" => AarOperationPhase.ClearedContact,
        "Contact" => AarOperationPhase.Contact,
        "Refueling" => AarOperationPhase.Refueling,
        "Suspended" => AarOperationPhase.Suspended,
        "Disconnecting" => AarOperationPhase.Disconnecting,
        "Complete" => AarOperationPhase.Complete,
        "Failed" => AarOperationPhase.Failed,
        "Breakaway" => AarOperationPhase.Breakaway,
        "Cancelled" => AarOperationPhase.Cancelled,
        _ => AarOperationPhase.Unknown
    };

    public static bool IsTerminal(AarOperationPhase phase) => phase is AarOperationPhase.Complete or AarOperationPhase.Failed or AarOperationPhase.Breakaway or AarOperationPhase.Cancelled;
}
