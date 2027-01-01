using System.Text.Json;
using TacticalLink.Server.Aar;
using TacticalLink.Server.Modules;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class AarModuleHandlerTests
{
    [Fact]
    public async Task RequestRetryAfterNewConnectionGenerationReturnsSameRequest()
    {
        var rig = new Rig();
        await rig.Send("tanker", "FUEL_STATUS", new { currentFuelKg = 1000, capacityKg = 2000, adapterReady = true });
        await rig.Send("receiver", "FUEL_STATUS", new { currentFuelKg = 100, capacityKg = 500, adapterReady = true });
        await rig.Send("tanker", "JOIN_AS_TANKER", new { });
        await rig.Send("tanker", "SET_PROTECTED_RESERVE", new { protectedReserveKg = 200 });
        await rig.Send("tanker", "SET_TANKER_AVAILABILITY", new { availability = "Available" });

        var first = await rig.Send("receiver", "REQUEST_REFUEL", new { tankerParticipantId = "tanker", full = false, requestedKg = 100 }, "request-once", 1);
        var replay = await rig.Send("receiver", "REQUEST_REFUEL", new { tankerParticipantId = "tanker", full = false, requestedKg = 100 }, "request-once", 4);

        Assert.Equal("REQUEST_QUEUED", first.LastKind);
        Assert.Contains(replay.Events, item => item.Kind == "REQUEST_QUEUED");
        Assert.Equal(1, rig.RequestCount);
        Assert.Equal(rig.RequestIdFrom(first), rig.RequestIdFrom(replay));
        Assert.Contains(replay.Events, item => item.Kind == "REQUEST_SNAPSHOT");
    }

    [Theory]
    [InlineData("tanker", "receiver", false, "cannot change its fuel")]
    [InlineData("receiver", "tanker", false, "cannot change its fuel")]
    [InlineData("tanker", "receiver", null, "has not read its fuel")]
    [InlineData("receiver", "tanker", null, "has not read its fuel")]
    public async Task RefusedFuelRequestNamesTheAircraftThatIsNotReady(string broken, string working, bool? reportsReady, string reason)
    {
        var rig = new Rig();
        await rig.Send(working, "FUEL_STATUS", new { currentFuelKg = 100, capacityKg = 500, adapterReady = true });
        if (reportsReady is { } ready)
            await rig.Send(broken, "FUEL_STATUS", new { currentFuelKg = 100, capacityKg = 500, adapterReady = ready });
        await rig.Send("tanker", "JOIN_AS_TANKER", new { });

        var refused = await rig.Send("receiver", "REQUEST_REFUEL", new { tankerParticipantId = "tanker", full = false, requestedKg = 100 });

        Assert.Equal("MODULE_ERROR", refused.LastKind);
        var message = JsonSerializer.Serialize(refused.LastPayload);
        Assert.Contains($"The fuel link of the {broken} is not ready", message);
        Assert.Contains(reason, message);
    }

    [Fact]
    public async Task ReusingMessageIdWithDifferentPayloadIsRejected()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        await rig.Send("receiver", "REQUEST_REFUEL", new { tankerParticipantId = "tanker", full = false, requestedKg = 100 }, "request-conflict");

        var conflict = await rig.Send("receiver", "REQUEST_REFUEL", new { tankerParticipantId = "tanker", full = false, requestedKg = 120 }, "request-conflict", 3);

        Assert.Equal("MODULE_ERROR", conflict.LastKind);
        Assert.Contains("IDEMPOTENCY_CONFLICT", JsonSerializer.Serialize(conflict.LastPayload));
        Assert.Equal(1, rig.RequestCount);
    }

    [Fact]
    public async Task ParticipantSafetyCacheEvictionPreservesOtherParticipantsEntries()
    {
        var rig = new Rig();
        await rig.Send("receiver", "HOLD", new { attempt = 1 }, "receiver-safety-oldest");

        for (var index = 0; index < 65; index++)
            await rig.Send("tanker", "HOLD", new { attempt = 1 }, $"tanker-safety-{index}");

        var replay = await rig.Send("receiver", "HOLD", new { attempt = 2 }, "receiver-safety-oldest");

        Assert.Equal("MODULE_ERROR", replay.LastKind);
        Assert.Contains("IDEMPOTENCY_CONFLICT", JsonSerializer.Serialize(replay.LastPayload));
    }

    [Fact]
    public async Task TransferAckConflictIsRejectedWhileProposalReplayRecordIsRetained()
    {
        var fixture = await CreatePendingTransferAsync();
        var messageId = "transfer-ack-" + fixture.ProposalId;
        var payload = new
        {
            proposalId = fixture.ProposalId,
            operationRevision = fixture.Proposal.OperationRevision,
            targetCumulativeKg = fixture.TargetKg,
            appliedCumulativeKg = fixture.TargetKg,
            appliedKg = fixture.DeltaKg
        };

        var accepted = await fixture.Rig.Send("tanker", "TRANSFER_ACK", payload, messageId, operationId: fixture.OperationId);
        Assert.Equal("TRANSFER_ACK_ACCEPTED", accepted.LastKind);
        await fixture.Rig.Send("receiver", "TRANSFER_ACK", payload, operationId: fixture.OperationId);
        var appliedTransferredKg = fixture.Rig.OperationForTests(fixture.OperationId)!.Value.TransferredKg;
        Assert.Equal(fixture.TargetKg, appliedTransferredKg, 3);

        fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        var exactReplay = await fixture.Rig.Send("tanker", "TRANSFER_ACK", payload, messageId, operationId: fixture.OperationId);
        Assert.Single(exactReplay.Events);
        Assert.Equal("OPERATION_SNAPSHOT", exactReplay.LastKind);

        var conflict = await fixture.Rig.Send("tanker", "TRANSFER_ACK", payload with { appliedKg = fixture.DeltaKg + 1 }, messageId,
            operationId: fixture.OperationId);

        Assert.Equal("MODULE_ERROR", conflict.LastKind);
        Assert.Contains("IDEMPOTENCY_CONFLICT", JsonSerializer.Serialize(conflict.LastPayload));
        Assert.Equal(appliedTransferredKg, fixture.Rig.OperationForTests(fixture.OperationId)!.Value.TransferredKg, 3);
    }

    [Fact]
    public async Task TransferAckMessageIdCannotBeReusedForAnotherCommandKind()
    {
        var fixture = await CreatePendingTransferAsync();
        var messageId = "transfer-ack-" + fixture.ProposalId;
        var payload = new
        {
            proposalId = fixture.ProposalId,
            operationRevision = fixture.Proposal.OperationRevision,
            targetCumulativeKg = fixture.TargetKg,
            appliedCumulativeKg = fixture.TargetKg,
            appliedKg = fixture.DeltaKg
        };

        var accepted = await fixture.Rig.Send("tanker", "TRANSFER_ACK", payload, messageId, operationId: fixture.OperationId);
        Assert.Equal("TRANSFER_ACK_ACCEPTED", accepted.LastKind);

        var conflict = await fixture.Rig.Send("tanker", "BREAKAWAY", new { }, messageId, operationId: fixture.OperationId);

        Assert.Equal("MODULE_ERROR", conflict.LastKind);
        Assert.Contains("IDEMPOTENCY_CONFLICT", JsonSerializer.Serialize(conflict.LastPayload));
        Assert.Equal("Refueling", fixture.Rig.OperationForTests(fixture.OperationId)!.Value.State);
    }

    [Fact]
    public async Task RejectedTransferAckMessageIdCannotBeReusedWithCorrectedPayload()
    {
        var fixture = await CreatePendingTransferAsync();
        var messageId = "transfer-ack-" + fixture.ProposalId;
        var payload = new
        {
            proposalId = fixture.ProposalId,
            operationRevision = fixture.Proposal.OperationRevision,
            targetCumulativeKg = fixture.TargetKg,
            appliedCumulativeKg = fixture.TargetKg,
            appliedKg = fixture.DeltaKg
        };
        var rejected = await fixture.Rig.Send("tanker", "TRANSFER_ACK", payload with
        {
            targetCumulativeKg = fixture.TargetKg + 1,
            appliedCumulativeKg = fixture.TargetKg + 1,
            appliedKg = fixture.DeltaKg + 1
        }, messageId, operationId: fixture.OperationId);
        Assert.Equal("MODULE_ERROR", rejected.LastKind);

        var exactReplay = await fixture.Rig.Send("tanker", "TRANSFER_ACK", payload with
        {
            targetCumulativeKg = fixture.TargetKg + 1,
            appliedCumulativeKg = fixture.TargetKg + 1,
            appliedKg = fixture.DeltaKg + 1
        }, messageId, operationId: fixture.OperationId);
        Assert.Equal("MODULE_ERROR", exactReplay.LastKind);
        Assert.Contains("AAR_NOT_ALLOWED", JsonSerializer.Serialize(exactReplay.LastPayload));

        var corrected = await fixture.Rig.Send("tanker", "TRANSFER_ACK", payload, messageId, operationId: fixture.OperationId);

        Assert.Equal("MODULE_ERROR", corrected.LastKind);
        Assert.Contains("IDEMPOTENCY_CONFLICT", JsonSerializer.Serialize(corrected.LastPayload));
        Assert.Equal(0, fixture.Rig.OperationForTests(fixture.OperationId)!.Value.TransferredKg, 3);
    }

    [Fact]
    public async Task TransferAckRequiresProposalBoundMessageId()
    {
        var fixture = await CreatePendingTransferAsync();
        var payload = new
        {
            proposalId = fixture.ProposalId,
            operationRevision = fixture.Proposal.OperationRevision,
            targetCumulativeKg = fixture.TargetKg,
            appliedCumulativeKg = fixture.TargetKg,
            appliedKg = fixture.DeltaKg
        };
        var invalid = await fixture.Rig.Send("tanker", "TRANSFER_ACK", payload, "transfer-ack-another-proposal", operationId: fixture.OperationId);
        Assert.Equal("MODULE_ERROR", invalid.LastKind);
        Assert.Contains("INVALID_TRANSFER_ACK_ID", JsonSerializer.Serialize(invalid.LastPayload));
    }

    [Fact]
    public async Task LongRunningTransferCompletesMoreThanThreeHundredSequentialProposals()
    {
        var fixture = await CreateLongRunningTransferAsync();
        var proposalIds = await AcknowledgeSequentialProposalsAsync(fixture, 301);

        Assert.True(proposalIds.Count > 300);
        Assert.True(proposalIds.Distinct(StringComparer.Ordinal).SequenceEqual(proposalIds));
        Assert.Equal("Refueling", fixture.Rig.OperationForTests(fixture.OperationId)!.Value.State);
        Assert.True(fixture.Rig.OperationForTests(fixture.OperationId)!.Value.TransferredKg > 3000);
        Assert.DoesNotContain(fixture.Rig.HandlerEvents, item => item.Kind == "OPERATION_SUSPENDED" && item.OperationId == fixture.OperationId);
    }

    [Theory]
    [InlineData("STOP_TRANSFER", "TRANSFER_STOPPED")]
    [InlineData("BREAKAWAY", "BREAKAWAY")]
    public async Task SafetyCommandsRemainUsableAfterHeavyAckTrafficAndOrdinaryCachePressure(string command, string expectedKind)
    {
        var fixture = await CreateLongRunningTransferAsync();
        await AcknowledgeSequentialProposalsAsync(fixture, 301);
        await FillOrdinaryCommandCacheAsync(fixture);

        var result = await fixture.Rig.Send("tanker", command, new { }, operationId: fixture.OperationId);

        Assert.Equal(expectedKind, result.LastKind);
        Assert.DoesNotContain("IDEMPOTENCY_CAPACITY", JsonSerializer.Serialize(result.LastPayload));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ProposalCoversTheTimeThatThePreviousWriteTook(int writeSeconds)
    {
        var fixture = await CreateLongRunningTransferAsync();
        for (var second = 0; second < writeSeconds; second++)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            await fixture.Rig.RefreshLongRunningTransferInputsAsync(20_000, 100);
            fixture.Rig.Handler.ProcessLifecycleTick();
        }

        await AcknowledgeSequentialProposalsAsync(fixture, 1);
        var firstKg = fixture.Rig.OperationForTests(fixture.OperationId)!.Value.TransferredKg;
        // The server waits a second after the confirmation before it proposes more.
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await fixture.Rig.RefreshLongRunningTransferInputsAsync(20_000 - firstKg, 100 + firstKg);
        fixture.Rig.Handler.ProcessLifecycleTick();

        var proposal = fixture.Rig.HandlerEvents.Last(item => item.Kind == "TRANSFER_PROPOSAL" && item.ParticipantId == "tanker");
        var payload = JsonSerializer.SerializeToElement(proposal.Payload);
        Assert.Equal(firstKg * (writeSeconds + 1), payload.GetProperty("deltaKg").GetDouble(), 3);
        Assert.Equal(firstKg * (writeSeconds + 2), payload.GetProperty("targetCumulativeKg").GetDouble(), 3);
    }

    [Fact]
    public async Task PartialWriteIsMadeUpByTheNextProposalAndOnlyForTheAircraftThatMissedIt()
    {
        var fixture = await CreatePendingTransferAsync(SlowPoses);
        var tankerKg = fixture.TargetKg;
        var receiverKg = fixture.TargetKg * 0.4;
        await AcknowledgeAsync(fixture, fixture.Proposal, "tanker", tankerKg, tankerKg);
        Assert.Equal("TRANSFER_ACK_ACCEPTED", (await AcknowledgeAsync(fixture, fixture.Proposal, "receiver", receiverKg, receiverKg)).LastKind);

        Assert.Equal("Refueling", fixture.Rig.OperationState(fixture.OperationId));
        Assert.Equal(receiverKg, fixture.Rig.OperationForTests(fixture.OperationId)!.Value.TransferredKg, 3);

        await AdvanceAsync(fixture, TimeSpan.FromSeconds(1.1));
        var next = fixture.Rig.HandlerEvents.Where(item => item.Kind == "TRANSFER_PROPOSAL").TakeLast(2)
            .ToDictionary(item => item.ParticipantId, item => JsonSerializer.SerializeToElement(item.Payload));
        var target = next["receiver"].GetProperty("targetCumulativeKg").GetDouble();
        Assert.Equal(target - tankerKg, next["tanker"].GetProperty("deltaKg").GetDouble(), 3);
        Assert.Equal(target - receiverKg, next["receiver"].GetProperty("deltaKg").GetDouble(), 3);
    }

    [Fact]
    public async Task AircraftThatNeverTakesFuelEndsTheFlowInsteadOfRepeatingIt()
    {
        var fixture = await CreatePendingTransferAsync(SlowPoses);
        for (var attempt = 0; attempt < 5 && fixture.Rig.OperationState(fixture.OperationId) == "Refueling"; attempt++)
        {
            var proposals = fixture.Rig.HandlerEvents.Where(item => item.Kind == "TRANSFER_PROPOSAL").ToArray();
            var proposal = proposals.Last(item => item.ParticipantId == "receiver");
            if (proposals.Any(item => item.ParticipantId == "tanker" && ProposalId(item) == ProposalId(proposal)))
                await AcknowledgeAsync(fixture, proposal, "tanker", fixture.TargetKg, fixture.TargetKg);
            await AcknowledgeAsync(fixture, proposal, "receiver", 0, 0);
            await AdvanceAsync(fixture, TimeSpan.FromSeconds(1.1));
        }

        Assert.Equal("Contact", fixture.Rig.OperationState(fixture.OperationId));
        Assert.Contains(fixture.Rig.HandlerEvents, item => item.Kind == "TRANSFER_STOPPED" &&
            JsonSerializer.SerializeToElement(item.Payload).GetProperty("reason").GetString() == "NO_FUEL_PROGRESS");
    }

    [Theory]
    [InlineData(null, "Refueling", true)]
    [InlineData("STOP_TRANSFER", "Contact", false)]
    [InlineData("HOLD", "Astern", false)]
    public async Task TransferContinuesOnceTheFuelReadingsAreStableAgainUnlessTheTankerStoppedIt(string? command, string expectedState, bool fuelOn)
    {
        var fixture = await CreatePendingTransferAsync();
        await AcknowledgeAsync(fixture, fixture.Proposal, "tanker", fixture.TargetKg, fixture.TargetKg);
        await fixture.Rig.Send("receiver", "FUEL_STATUS", new { currentFuelKg = 100, capacityKg = 500, adapterReady = false });
        Assert.Equal("Suspended", fixture.Rig.OperationState(fixture.OperationId));
        if (command is not null)
            Assert.NotEqual("MODULE_ERROR", (await fixture.Rig.Send("tanker", command, new { }, operationId: fixture.OperationId)).LastKind);

        for (var second = 0; second < 4; second++) await AdvanceAsync(fixture, TimeSpan.FromSeconds(1));
        // The receiver has not said yet how much of the last portion it received.
        Assert.Equal("Suspended", fixture.Rig.OperationState(fixture.OperationId));

        Assert.Equal("TRANSFER_SETTLEMENT_ACCEPTED", (await AcknowledgeAsync(fixture, fixture.Proposal, "receiver", fixture.TargetKg, fixture.DeltaKg)).LastKind);
        fixture.Rig.Handler.ProcessLifecycleTick();

        Assert.Equal(expectedState, fixture.Rig.OperationState(fixture.OperationId));
        Assert.Equal(fuelOn, fixture.Rig.OperationForTests(fixture.OperationId)!.Value.FuelOnAuthorized);
        Assert.Equal(fixture.TargetKg, fixture.Rig.OperationForTests(fixture.OperationId)!.Value.TransferredKg, 3);
    }

    [Fact]
    public async Task InterruptedTransferFailsWhenTheFuelNeverReturns()
    {
        var fixture = await CreatePendingTransferAsync();
        await fixture.Rig.Send("receiver", "FUEL_STATUS", new { currentFuelKg = 100, capacityKg = 500, adapterReady = false });
        fixture.Clock.Advance(TimeSpan.FromSeconds(29));
        fixture.Rig.Handler.ProcessLifecycleTick();
        Assert.Equal("Suspended", fixture.Rig.OperationState(fixture.OperationId));
        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        fixture.Rig.Handler.ProcessLifecycleTick();
        Assert.NotEqual("Refueling", fixture.Rig.OperationState(fixture.OperationId));
        Assert.False(fixture.Rig.OperationForTests(fixture.OperationId)!.Value.FuelOnAuthorized);
    }

    [Fact]
    public async Task AcknowledgementGivenBeforeAStopStillCountsInTheSettlement()
    {
        var fixture = await CreatePendingTransferAsync();
        await AcknowledgeAsync(fixture, fixture.Proposal, "tanker", fixture.TargetKg, fixture.DeltaKg);
        await fixture.Rig.Send("tanker", "STOP_TRANSFER", new { }, operationId: fixture.OperationId);

        Assert.Equal("TRANSFER_SETTLEMENT_ACCEPTED", (await AcknowledgeAsync(fixture, fixture.Proposal, "receiver", fixture.TargetKg, fixture.DeltaKg)).LastKind);
        Assert.Equal("Contact", fixture.Rig.OperationState(fixture.OperationId));
        Assert.Equal(fixture.TargetKg, fixture.Rig.OperationForTests(fixture.OperationId)!.Value.TransferredKg, 3);
    }

    [Theory]
    [InlineData("SET_TRANSFER_MODE")]
    [InlineData("SET_PLANNED_ONLOAD")]
    public async Task FuelThatIsStillBeingWrittenAfterAHoldIsNotLost(string command)
    {
        var fixture = await CreatePendingTransferAsync();
        object change = command == "SET_TRANSFER_MODE" ? new { transferMode = "DryHookup" } : new { plannedKg = 1 };
        await fixture.Rig.Send("tanker", "HOLD", new { }, operationId: fixture.OperationId);
        Assert.Equal("MODULE_ERROR", (await fixture.Rig.Send("tanker", command, change, operationId: fixture.OperationId)).LastKind);
        await AcknowledgeCancelledTransferAsync(fixture, "tanker");
        Assert.Equal("MODULE_ERROR", (await fixture.Rig.Send("tanker", command, change, operationId: fixture.OperationId)).LastKind);

        var settled = await AcknowledgeCancelledTransferAsync(fixture, "receiver");
        Assert.Equal(fixture.TargetKg, fixture.Rig.OperationForTests(fixture.OperationId)!.Value.TransferredKg, 3);
        Assert.Equal("TRANSFER_SETTLEMENT_ACCEPTED", settled.LastKind);
        // Less than what has been moved, and a dry hookup, stay impossible.
        Assert.Equal("MODULE_ERROR", (await fixture.Rig.Send("tanker", command, change, operationId: fixture.OperationId)).LastKind);
        Assert.Equal("PLANNED_ONLOAD_UPDATED", (await fixture.Rig.Send("tanker", "SET_PLANNED_ONLOAD", new { plannedKg = 80 }, operationId: fixture.OperationId)).LastKind);
    }

    [Theory]
    [InlineData("SET_TRANSFER_MODE")]
    [InlineData("SET_PLANNED_ONLOAD")]
    public async Task FuelThatOnlyTheTankerMovedAlsoCounts(string command)
    {
        var fixture = await CreatePendingTransferAsync();
        await fixture.Rig.Send("tanker", "HOLD", new { }, operationId: fixture.OperationId);
        await AcknowledgeCancelledTransferAsync(fixture, "tanker");
        Assert.Equal("TRANSFER_SETTLEMENT_ACCEPTED", (await AcknowledgeAsync(fixture, fixture.Proposal, "receiver", 0, 0)).LastKind);
        Assert.Equal(0, fixture.Rig.OperationForTests(fixture.OperationId)!.Value.TransferredKg);
        object change = command == "SET_TRANSFER_MODE" ? new { transferMode = "DryHookup" } : new { plannedKg = fixture.TargetKg / 2 };
        Assert.Equal("MODULE_ERROR", (await fixture.Rig.Send("tanker", command, change, operationId: fixture.OperationId)).LastKind);
    }

    private static readonly AarContactConfiguration SlowPoses = new(CaptureDebounce: TimeSpan.Zero, ReleaseDebounce: TimeSpan.Zero,
        MaximumPoseAge: TimeSpan.FromSeconds(2), MaximumAlignmentGap: TimeSpan.FromSeconds(2));

    private static string ProposalId(AarServerEvent proposal) => JsonSerializer.SerializeToElement(proposal.Payload).GetProperty("proposalId").GetString()!;

    private static Task<SendResult> AcknowledgeAsync(PendingTransferFixture fixture, AarServerEvent proposal, string participant, double cumulativeKg, double appliedKg) =>
        fixture.Rig.Send(participant, "TRANSFER_ACK", new
        {
            proposalId = ProposalId(proposal),
            operationRevision = proposal.OperationRevision,
            targetCumulativeKg = JsonSerializer.SerializeToElement(proposal.Payload).GetProperty("targetCumulativeKg").GetDouble(),
            appliedCumulativeKg = cumulativeKg,
            appliedKg
        }, operationId: fixture.OperationId);

    private static async Task AdvanceAsync(PendingTransferFixture fixture, TimeSpan time)
    {
        fixture.Clock.Advance(time);
        await fixture.Rig.RefreshLongRunningTransferInputsAsync(20_000, 100);
        fixture.Rig.Handler.ProcessLifecycleTick();
    }

    [Fact]
    public async Task ExpiredOldProposalAckCannotAffectCurrentPendingProposal()
    {
        var fixture = await CreateLongRunningTransferAsync();
        var proposalIds = await AcknowledgeSequentialProposalsAsync(fixture, 1);
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await fixture.Rig.RefreshLongRunningTransferInputsAsync(20_000, 100);
        fixture.Rig.Handler.ProcessLifecycleTick();
        var current = fixture.Rig.HandlerEvents.Last(item => item.Kind == "TRANSFER_PROPOSAL" && item.ParticipantId == "tanker");
        var currentPayload = JsonSerializer.SerializeToElement(current.Payload);
        var priorTarget = fixture.Rig.OperationForTests(fixture.OperationId)!.Value.TransferredKg;
        fixture.Clock.Advance(TimeSpan.FromMinutes(4));

        var stale = await fixture.Rig.Send("tanker", "TRANSFER_ACK", new
        {
            proposalId = proposalIds[0],
            operationRevision = current.OperationRevision!.Value - 1,
            targetCumulativeKg = priorTarget + 10,
            appliedCumulativeKg = priorTarget + 10,
            appliedKg = 10
        }, "transfer-ack-" + proposalIds[0], operationId: fixture.OperationId);

        Assert.Equal("OPERATION_SNAPSHOT", stale.LastKind);
        Assert.Equal(priorTarget, fixture.Rig.OperationForTests(fixture.OperationId)!.Value.TransferredKg, 3);
        Assert.Equal("Refueling", fixture.Rig.OperationForTests(fixture.OperationId)!.Value.State);
        Assert.NotEqual(proposalIds[0], currentPayload.GetProperty("proposalId").GetString());
    }

    [Fact]
    public async Task TransferAckHistoryExpiresAfterSettledProposalReplayWindow()
    {
        var fixture = await CreatePendingTransferAsync();
        var firstAck = await AcknowledgeCancelledTransferAsync(fixture, "tanker");
        Assert.Equal("TRANSFER_ACK_ACCEPTED", firstAck.LastKind);
        await AcknowledgeCancelledTransferAsync(fixture, "receiver");
        fixture.Clock.Advance(TimeSpan.FromMinutes(4));

        var stale = await AcknowledgeCancelledTransferAsync(fixture, "tanker");

        Assert.Equal("OPERATION_SNAPSHOT", stale.LastKind);
        Assert.Equal(fixture.TargetKg, fixture.Rig.OperationForTests(fixture.OperationId)!.Value.TransferredKg, 3);
    }

    [Fact]
    public async Task QueueKeepsOnlyOneActiveAndOneCommittedNextAndPendingDoesNotReserveFuel()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        var firstRequest = await rig.Request("receiver", "tanker", 100);
        var firstId = rig.RequestIdFrom(firstRequest);
        var firstOperation = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = firstId });
        Assert.Equal("Accepted", rig.OperationViewFrom(firstOperation).GetProperty("state").GetString());
        Assert.Equal(100, rig.FuelSummary("tanker").GetProperty("committedFuelKg").GetDouble());

        rig.AddReceiver("receiver-2");
        await rig.Send("receiver-2", "FUEL_STATUS", new { currentFuelKg = 100, capacityKg = 500, adapterReady = true });
        var nextRequest = await rig.Request("receiver-2", "tanker", 150);
        var nextId = rig.RequestIdFrom(nextRequest);
        var nextOperation = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = nextId });
        Assert.Equal("CommittedNext", rig.OperationViewFrom(nextOperation).GetProperty("slot").GetString());
        Assert.Equal(250, rig.FuelSummary("tanker").GetProperty("committedFuelKg").GetDouble());

        rig.AddReceiver("receiver-3");
        await rig.Send("receiver-3", "FUEL_STATUS", new { currentFuelKg = 100, capacityKg = 500, adapterReady = true });
        var pending = await rig.Request("receiver-3", "tanker", 50);
        var thirdAcceptance = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(pending) });
        Assert.Equal("MODULE_ERROR", thirdAcceptance.LastKind);
        Assert.Equal(250, rig.FuelSummary("tanker").GetProperty("committedFuelKg").GetDouble());
        Assert.Equal("Pending", rig.RequestStatusFrom(pending));
        Assert.Equal(550, rig.FuelSummary("tanker").GetProperty("availableToPromiseKg").GetDouble());
    }

    [Fact]
    public async Task RejectAndReceiverCancelPublishFreshTankerQueueSnapshots()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();

        var rejectedRequest = await rig.Request("receiver", "tanker", 100);
        var rejected = await rig.Send("tanker", "REJECT_REQUEST", new { requestId = rig.RequestIdFrom(rejectedRequest) });
        var rejectedQueue = Assert.Single(rejected.Events, item => item.Kind == "QUEUE_UPDATED");
        Assert.Empty(rejectedQueue.Payload.GetProperty("pending").EnumerateArray());

        var cancelledRequest = await rig.Request("receiver", "tanker", 100);
        var cancelled = await rig.Send("receiver", "CANCEL_REQUEST", new { requestId = rig.RequestIdFrom(cancelledRequest) });
        var cancelledQueue = Assert.Single(cancelled.Events, item => item.Kind == "QUEUE_UPDATED");
        Assert.Empty(cancelledQueue.Payload.GetProperty("pending").EnumerateArray());
    }

    [Fact]
    public async Task PromotedCommittedReceiverMustFollowAsternThenTankerClearsContact()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        rig.AddReceiver("receiver-2");
        await rig.Send("receiver-2", "FUEL_STATUS", new { currentFuelKg = 100, capacityKg = 500, adapterReady = true });

        var firstRequest = await rig.Request("receiver", "tanker", 100);
        var first = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(firstRequest) });
        var nextRequest = await rig.Request("receiver-2", "tanker", 100);
        var next = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(nextRequest) });
        var firstId = first.LastPayload.GetProperty("operationId").GetString()!;
        var nextId = next.LastPayload.GetProperty("operationId").GetString()!;

        await rig.Send("tanker", "DISCONNECT", new { }, operationId: firstId);
        Assert.Equal("Accepted", rig.OperationState(nextId));

        await rig.Send("tanker", "CLEAR_ASTERN", new { }, operationId: nextId);
        var clearContact = await rig.Send("tanker", "CLEAR_CONTACT", new { }, operationId: nextId);

        Assert.Equal("ClearedContact", clearContact.LastPayload.GetProperty("state").GetString());
    }

    [Fact]
    public async Task ReceiverCannotJoinMultiplePendingQueues()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        var first = await rig.Request("receiver", "tanker", 100);
        rig.AddTanker("tanker-2");
        await rig.Send("tanker-2", "FUEL_STATUS", new { currentFuelKg = 1000, capacityKg = 2000, adapterReady = true });
        await rig.Send("tanker-2", "JOIN_AS_TANKER", new { });
        await rig.Send("tanker-2", "SET_PROTECTED_RESERVE", new { protectedReserveKg = 200 });
        await rig.Send("tanker-2", "SET_TANKER_AVAILABILITY", new { availability = "Available" });

        var duplicate = await rig.Send("receiver", "REQUEST_REFUEL", new { tankerParticipantId = "tanker-2", full = false, requestedKg = 100 });

        Assert.Equal("REQUEST_QUEUED", first.LastKind);
        Assert.Equal("MODULE_ERROR", duplicate.LastKind);
        Assert.Equal(1, rig.RequestCount);
    }

    [Fact]
    public async Task PendingReceiverRequestIsNotifiedAndRestoredByGetState()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();

        var request = await rig.Request("receiver", "tanker", 100);
        var pendingEvent = Assert.Single(request.Events, item => item.Recipient == "receiver" && item.Kind == "REQUEST_PENDING");
        var restored = await rig.Send("receiver", "GET_STATE", new { });

        Assert.Equal(rig.RequestIdFrom(request), pendingEvent.Payload.GetProperty("requestId").GetString());
        Assert.Equal(rig.RequestIdFrom(request), restored.LastPayload.GetProperty("ownPendingRequestId").GetString());
    }

    [Fact]
    public async Task TankerSelectedPlannedKgIsTheInitialCommitmentAndSafeMaximumIsReturned()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        var request = await rig.Request("receiver", "tanker", 100);
        var requestId = rig.RequestIdFrom(request);

        var overMaximum = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId, plannedKg = 101 });
        Assert.Equal("MODULE_ERROR", overMaximum.LastKind);
        Assert.Equal("PLANNED_AMOUNT_EXCEEDS_SAFE_MAXIMUM", overMaximum.LastPayload.GetProperty("code").GetString());
        Assert.Equal(100, overMaximum.LastPayload.GetProperty("maxAllowedKg").GetDouble());
        Assert.Equal("Pending", rig.RequestStatusFrom(request));

        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId, plannedKg = 60 });
        Assert.Equal(100, accepted.LastPayload.GetProperty("requestedKg").GetDouble());
        Assert.Equal(60, accepted.LastPayload.GetProperty("plannedKg").GetDouble());
        Assert.Equal(60, rig.FuelSummary("tanker").GetProperty("committedFuelKg").GetDouble());
    }

    [Fact]
    public async Task TankerAddedQueueEntryHasNoReceiverRequestIntent()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();

        var added = await rig.Send("tanker", "ADD_RECEIVER_TO_QUEUE", new { receiverParticipantId = "receiver" });

        Assert.Equal("TankerAdded", added.LastPayload.GetProperty("source").GetString());
        Assert.Equal("None", added.LastPayload.GetProperty("requestMode").GetString());
        Assert.False(added.LastPayload.GetProperty("full").GetBoolean());
        Assert.True(added.LastPayload.GetProperty("requestedKg").ValueKind == JsonValueKind.Null);
        var receiverNotice = Assert.Single(added.Events, item => item.Recipient == "receiver" && item.Kind == "TANKER_ADDED_RECEIVER");
        Assert.Equal("None", receiverNotice.Payload.GetProperty("requestMode").GetString());
        Assert.Equal("TankerAdded", receiverNotice.Payload.GetProperty("source").GetString());
        Assert.Equal("receiver", receiverNotice.Payload.GetProperty("receiverParticipantId").GetString());
    }

    [Fact]
    public async Task FullRequestIsClampedToReceiverCapacityAtAcceptance()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        var request = await rig.Send("receiver", "REQUEST_REFUEL", new { tankerParticipantId = "tanker", full = true });
        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(request) });

        Assert.Equal(400, accepted.LastPayload.GetProperty("plannedKg").GetDouble());
    }

    [Fact]
    public async Task UnreadyTankerCanBecomeAvailableForDryHookup()
    {
        var rig = new Rig();
        await rig.Send("tanker", "FUEL_STATUS", new { currentFuelKg = 1000, capacityKg = 2000, adapterReady = false });
        await rig.Send("tanker", "JOIN_AS_TANKER", new { });
        await rig.Send("tanker", "SET_PROTECTED_RESERVE", new { protectedReserveKg = 200 });

        var result = await rig.Send("tanker", "SET_TANKER_AVAILABILITY", new { availability = "Available" });

        Assert.Equal("TANKER_AVAILABILITY_UPDATED", result.LastKind);
    }

    [Fact]
    public async Task TankerCanAddCompatibleNearbyReceiverWithoutReceiverRequest()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();

        var added = await rig.Send("tanker", "ADD_RECEIVER_TO_QUEUE", new { receiverParticipantId = "receiver" });
        var state = await rig.Send("tanker", "GET_STATE", new { });
        var pending = state.LastPayload.GetProperty("queue").GetProperty("pending")[0];

        Assert.Equal("RECEIVER_ADDED_TO_QUEUE", added.LastKind);
        Assert.Equal("TankerAdded", pending.GetProperty("source").GetString());
        Assert.False(pending.GetProperty("full").GetBoolean());
        Assert.Equal("None", pending.GetProperty("requestMode").GetString());
        Assert.Contains(added.Events, item => item.Recipient == "receiver" && item.Kind == "TANKER_ADDED_RECEIVER");
    }

    [Fact]
    public async Task TankerMayChangePlanWithoutChangingOriginalReceiverRequest()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        var request = await rig.Request("receiver", "tanker", 150);
        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(request) });
        var operationId = accepted.LastPayload.GetProperty("operationId").GetString()!;

        var changed = await rig.Send("tanker", "SET_PLANNED_ONLOAD", new { plannedKg = 250 }, operationId: operationId);

        Assert.Equal(250, changed.LastPayload.GetProperty("plannedKg").GetDouble());
        Assert.Equal(150, changed.LastPayload.GetProperty("requestedKg").GetDouble());
    }

    [Fact]
    public async Task TankerMayChoosePlanAsPartOfAcceptanceBeforeCommitment()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        var request = await rig.Request("receiver", "tanker", 150);

        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(request), plannedKg = 75 });

        Assert.Equal(75, accepted.LastPayload.GetProperty("plannedKg").GetDouble());
        Assert.Equal(75, rig.FuelSummary("tanker").GetProperty("committedFuelKg").GetDouble());
    }

    [Fact]
    public async Task TankerCanDisconnectAnAsternReceiverNormally()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        var request = await rig.Request("receiver", "tanker", 100);
        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(request) });
        var operationId = accepted.LastPayload.GetProperty("operationId").GetString()!;
        await rig.Send("tanker", "CLEAR_ASTERN", new { }, operationId: operationId);

        var disconnected = await rig.Send("tanker", "DISCONNECT", new { }, operationId: operationId);

        Assert.Equal("OPERATION_COMPLETE", disconnected.LastKind);
        Assert.Equal("Complete", rig.OperationState(operationId));
    }

    [Theory]
    [InlineData("STOP_TRANSFER", "Contact", "TRANSFER_STOPPED")]
    [InlineData("HOLD", "Astern", "HOLD")]
    [InlineData("BREAKAWAY", "Breakaway", "BREAKAWAY")]
    public async Task SafetyCommandDominatesPendingProposalAndSettlesOnlyExactLateAcknowledgement(string safetyCommand, string expectedState, string expectedKind)
    {
        var now = DateTimeOffset.UtcNow;
        var rig = new Rig(new ManualTimeProvider(now));
        await rig.PrepareTankerAndReceiver();
        var request = await rig.Request("receiver", "tanker", 100);
        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(request) });
        var operationId = accepted.LastPayload.GetProperty("operationId").GetString()!;
        await rig.Send("tanker", "CLEAR_ASTERN", new { }, operationId: operationId);
        await rig.Send("tanker", "CLEAR_CONTACT", new { }, operationId: operationId);

        var tankerPose = new { timestampUtc = now, latitudeDeg = 60d, longitudeDeg = 25d, altitudeMeters = 10000d, headingDeg = 0d, velocityNorthMps = 100d, velocityEastMps = 0d, velocityDownMps = 0d };
        var receiverPose = new { timestampUtc = now.AddMilliseconds(5), latitudeDeg = 60d - (30d / 111000d), longitudeDeg = 25d, altitudeMeters = 9990d, headingDeg = 0d, velocityNorthMps = 100d, velocityEastMps = 0d, velocityDownMps = 0d };
        await rig.Send("tanker", "POSE_UPDATE", tankerPose);
        await rig.Send("receiver", "POSE_UPDATE", receiverPose);
        await rig.Send("tanker", "POSE_UPDATE", tankerPose with { timestampUtc = now.AddMilliseconds(10) });
        await rig.Send("tanker", "START_TRANSFER", new { }, operationId: operationId);

        var proposal = new TaskCompletionSource<AarServerEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var proposalCount = 0;
        rig.Handler.EventReady += message =>
        {
            if (message.Kind == "TRANSFER_PROPOSAL" && message.ParticipantId == "tanker")
            {
                Interlocked.Increment(ref proposalCount);
                proposal.TrySetResult(message);
            }
        };
        await rig.Handler.StartAsync(CancellationToken.None);
        try
        {
            var pending = await proposal.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var proposalPayload = JsonSerializer.SerializeToElement(pending.Payload);
            var proposalId = proposalPayload.GetProperty("proposalId").GetString()!;
            var targetKg = proposalPayload.GetProperty("targetCumulativeKg").GetDouble();
            var deltaKg = proposalPayload.GetProperty("deltaKg").GetDouble();
            SendResult safety;
            safety = await rig.Send("tanker", safetyCommand, new { }, operationId: operationId);
            Assert.Equal(expectedKind, safety.LastKind);
            Assert.Equal(expectedState, rig.OperationState(operationId));
            var operation = rig.OperationForTests(operationId);
            Assert.False(operation!.Value.FuelOnAuthorized);
            var unrelatedAck = await rig.Send("tanker", "TRANSFER_ACK", new
            {
                proposalId = "unknown-proposal",
                operationRevision = pending.OperationRevision,
                targetCumulativeKg = targetKg,
                appliedCumulativeKg = targetKg,
                appliedKg = deltaKg
            }, operationId: operationId);
            Assert.Equal("OPERATION_SNAPSHOT", unrelatedAck.LastKind);

            var tankerAck = await rig.Send("tanker", "TRANSFER_ACK", new
            {
                proposalId,
                operationRevision = pending.OperationRevision,
                targetCumulativeKg = targetKg,
                appliedCumulativeKg = targetKg,
                appliedKg = deltaKg
            }, operationId: operationId);
            Assert.Equal("TRANSFER_SETTLEMENT_RECORDED", tankerAck.LastKind);
            var receiverAck = await rig.Send("receiver", "TRANSFER_ACK", new
            {
                proposalId,
                operationRevision = pending.OperationRevision,
                targetCumulativeKg = targetKg,
                appliedCumulativeKg = targetKg,
                appliedKg = deltaKg
            }, operationId: operationId);
            Assert.Equal("TRANSFER_SETTLEMENT_ACCEPTED", receiverAck.LastKind);
            Assert.Equal(expectedState, rig.OperationState(operationId));
            var settledOperation = rig.OperationForTests(operationId);
            Assert.Equal(targetKg, settledOperation!.Value.TransferredKg, 3);
            await Task.Delay(350);
            Assert.Equal(1, Volatile.Read(ref proposalCount));
        }
        finally
        {
            await rig.Handler.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TankerControlsAsternAndContactClearanceAndReceiverCannotIssueClearance()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        var request = await rig.Request("receiver", "tanker", 100);
        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(request) });
        var operationId = accepted.LastPayload.GetProperty("operationId").GetString()!;

        var receiverClear = await rig.Send("receiver", "CLEAR_ASTERN", new { }, operationId: operationId);
        var bypass = await rig.Send("tanker", "CLEAR_CONTACT", new { }, operationId: operationId);
        var clearedAstern = await rig.Send("tanker", "CLEAR_ASTERN", new { }, operationId: operationId);
        var clearedContact = await rig.Send("tanker", "CLEAR_CONTACT", new { }, operationId: operationId);
        var receiverStart = await rig.Send("receiver", "START_TRANSFER", new { }, operationId: operationId);

        Assert.Equal("MODULE_ERROR", receiverClear.LastKind);
        Assert.Equal("CLEARED_ASTERN", clearedAstern.LastKind);
        Assert.Equal("MODULE_ERROR", bypass.LastKind);
        Assert.Equal("CLEARED_CONTACT", clearedContact.LastKind);
        Assert.Equal("ClearedContact", clearedContact.LastPayload.GetProperty("state").GetString());
        Assert.Equal("MODULE_ERROR", receiverStart.LastKind);
        Assert.Equal(0, clearedContact.LastPayload.GetProperty("transferredKg").GetDouble());
    }

    [Fact]
    public async Task DryHookupRejectsFuelStartAndLeavesReceiverViewPrivate()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        var request = await rig.Request("receiver", "tanker", 100);
        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(request) });
        var operationId = accepted.LastPayload.GetProperty("operationId").GetString()!;

        var mode = await rig.Send("tanker", "SET_TRANSFER_MODE", new { transferMode = "DryHookup" }, operationId: operationId);
        var astern = await rig.Send("tanker", "CLEAR_ASTERN", new { }, operationId: operationId);
        var clearance = await rig.Send("tanker", "CLEAR_CONTACT", new { }, operationId: operationId);
        var start = await rig.Send("tanker", "START_TRANSFER", new { }, operationId: operationId);
        var receiverState = await rig.Send("receiver", "GET_STATE", new { });
        var serialized = JsonSerializer.Serialize(receiverState.LastPayload);

        Assert.Equal("DryHookup", mode.LastPayload.GetProperty("transferMode").GetString());
        Assert.Equal("CLEARED_ASTERN", astern.LastKind);
        Assert.Equal("CLEARED_CONTACT", clearance.LastKind);
        Assert.Equal("MODULE_ERROR", start.LastKind);
        Assert.DoesNotContain("plannedKg", serialized);
        Assert.DoesNotContain("transferredKg", serialized);
    }

    [Theory]
    [InlineData("accept", 75, 75)]
    [InlineData("later", 75, 75)]
    [InlineData("dry", 75, 75)] // typed for an acceptance as a dry hookup
    [InlineData("dry", 900, 150)] // never more than the receiver asked for
    [InlineData(null, 0, 150)] // the tanker chose no amount
    public async Task TheAmountOfTheTankerOutlivesADryHookup(string? chosen, double kg, double expectedKg)
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        var requestId = rig.RequestIdFrom(await rig.Request("receiver", "tanker", 150));
        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", chosen switch
        {
            "accept" => new { requestId, plannedKg = kg },
            "dry" => new { requestId, plannedKg = kg, transferMode = "DryHookup" },
            _ => new { requestId }
        });
        var operationId = accepted.LastPayload.GetProperty("operationId").GetString()!;
        if (chosen == "later") await rig.Send("tanker", "SET_PLANNED_ONLOAD", new { plannedKg = kg }, operationId: operationId);

        for (var time = 0; time < 2; time++)
        {
            var dry = await rig.Send("tanker", "SET_TRANSFER_MODE", new { transferMode = "DryHookup" }, operationId: operationId);
            Assert.Equal(0, dry.LastPayload.GetProperty("plannedKg").GetDouble());
            var fuel = await rig.Send("tanker", "SET_TRANSFER_MODE", new { transferMode = "Fuel" }, operationId: operationId);
            Assert.Equal(expectedKg, fuel.LastPayload.GetProperty("plannedKg").GetDouble());
        }
    }

    [Fact]
    public async Task TheAmountOfTheTankerIsCheckedAgainAfterADryHookup()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        var requestId = rig.RequestIdFrom(await rig.Request("receiver", "tanker", 300));
        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId, plannedKg = 200 });
        var operationId = accepted.LastPayload.GetProperty("operationId").GetString()!;
        await rig.Send("tanker", "SET_TRANSFER_MODE", new { transferMode = "DryHookup" }, operationId: operationId);
        // 120 kg above the reserve is all that is left.
        await rig.Send("tanker", "FUEL_STATUS", new { currentFuelKg = 320, capacityKg = 2000, adapterReady = true });
        var fuel = await rig.Send("tanker", "SET_TRANSFER_MODE", new { transferMode = "Fuel" }, operationId: operationId);
        Assert.Equal(120, fuel.LastPayload.GetProperty("plannedKg").GetDouble());
    }

    [Fact]
    public async Task DryHookupCanBeAcceptedWithoutFuelAdaptersOrFuelCommitment()
    {
        var rig = new Rig();
        await rig.Send("tanker", "JOIN_AS_TANKER", new { });
        await rig.Send("tanker", "SET_TANKER_AVAILABILITY", new { availability = "Available" });
        var request = await rig.Send("receiver", "REQUEST_REFUEL", new { tankerParticipantId = "tanker", full = true, transferMode = "DryHookup" });
        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(request) });
        var operationId = accepted.LastPayload.GetProperty("operationId").GetString()!;

        Assert.Equal("DryHookup", accepted.LastPayload.GetProperty("transferMode").GetString());
        Assert.Equal(0, accepted.LastPayload.GetProperty("plannedKg").GetDouble());
        Assert.Equal(0, rig.FuelSummary("tanker").GetProperty("committedFuelKg").GetDouble());
        await rig.Send("tanker", "FUEL_STATUS", new { currentFuelKg = 1000, capacityKg = 2000, adapterReady = false });
        await rig.Send("receiver", "FUEL_STATUS", new { currentFuelKg = 100, capacityKg = 500, adapterReady = false });
        Assert.Equal("Accepted", rig.OperationState(operationId));
        await rig.Send("tanker", "CLEAR_ASTERN", new { }, operationId: operationId);
        await rig.Send("tanker", "CLEAR_CONTACT", new { }, operationId: operationId);
        var start = await rig.Send("tanker", "START_TRANSFER", new { }, operationId: operationId);
        Assert.Equal("MODULE_ERROR", start.LastKind);
        Assert.Equal("ClearedContact", rig.OperationState(operationId));
    }

    [Fact]
    public async Task ContactDoesNotAuthorizeFuelUntilTankerStartsTransfer()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        var request = await rig.Request("receiver", "tanker", 100);
        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(request) });
        var operationId = accepted.LastPayload.GetProperty("operationId").GetString()!;
        await rig.Send("tanker", "CLEAR_ASTERN", new { }, operationId: operationId);
        await rig.Send("tanker", "CLEAR_CONTACT", new { }, operationId: operationId);

        var now = DateTimeOffset.UtcNow;
        var tankerPose = new { timestampUtc = now, latitudeDeg = 60d, longitudeDeg = 25d, altitudeMeters = 10000d, headingDeg = 0d, velocityNorthMps = 100d, velocityEastMps = 0d, velocityDownMps = 0d };
        var receiverPose = new { timestampUtc = now.AddMilliseconds(5), latitudeDeg = 60d - (30d / 111000d), longitudeDeg = 25d, altitudeMeters = 9990d, headingDeg = 0d, velocityNorthMps = 100d, velocityEastMps = 0d, velocityDownMps = 0d };
        await rig.Send("tanker", "POSE_UPDATE", tankerPose);
        var contact = await rig.Send("receiver", "POSE_UPDATE", receiverPose);
        await rig.Send("tanker", "POSE_UPDATE", tankerPose with { timestampUtc = now.AddMilliseconds(10) });

        Assert.Equal("Contact", rig.OperationState(operationId));
        Assert.DoesNotContain(contact.Events, item => item.Kind == "TRANSFER_PROPOSAL");
        var beforeFuelOn = await rig.Send("tanker", "GET_STATE", new { });
        Assert.Equal(0, beforeFuelOn.LastPayload.GetProperty("operations")[0].GetProperty("transferredKg").GetDouble());

        var started = await rig.Send("tanker", "START_TRANSFER", new { }, operationId: operationId);

        Assert.Equal("REFUELING_STARTED", started.LastKind);
        Assert.Equal("Refueling", rig.OperationState(operationId));
    }

    [Fact]
    public async Task ContactLossStopsTransferAndKeepsTheClearance()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        var request = await rig.Request("receiver", "tanker", 100);
        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(request) });
        var operationId = accepted.LastPayload.GetProperty("operationId").GetString()!;
        await rig.Send("tanker", "CLEAR_ASTERN", new { }, operationId: operationId);
        await rig.Send("tanker", "CLEAR_CONTACT", new { }, operationId: operationId);

        var now = DateTimeOffset.UtcNow;
        var tankerPose = new { timestampUtc = now, latitudeDeg = 60d, longitudeDeg = 25d, altitudeMeters = 10000d, headingDeg = 0d, velocityNorthMps = 100d, velocityEastMps = 0d, velocityDownMps = 0d };
        var receiverPose = new { timestampUtc = now.AddMilliseconds(5), latitudeDeg = 60d - (30d / 111000d), longitudeDeg = 25d, altitudeMeters = 9990d, headingDeg = 0d, velocityNorthMps = 100d, velocityEastMps = 0d, velocityDownMps = 0d };
        await rig.Send("tanker", "POSE_UPDATE", tankerPose);
        await rig.Send("receiver", "POSE_UPDATE", receiverPose);
        await rig.Send("tanker", "POSE_UPDATE", tankerPose with { timestampUtc = now.AddMilliseconds(10) });
        await rig.Send("tanker", "START_TRANSFER", new { }, operationId: operationId);

        var lost = new { timestampUtc = now.AddSeconds(1), latitudeDeg = 60d - (500d / 111000d), longitudeDeg = 25d, altitudeMeters = 9990d, headingDeg = 0d, velocityNorthMps = 100d, velocityEastMps = 0d, velocityDownMps = 0d };
        await rig.Send("tanker", "POSE_UPDATE", tankerPose with { timestampUtc = now.AddSeconds(1) });
        await rig.Send("receiver", "POSE_UPDATE", lost);
        await rig.Send("tanker", "POSE_UPDATE", tankerPose with { timestampUtc = now.AddSeconds(2) });
        await rig.Send("receiver", "POSE_UPDATE", lost with { timestampUtc = now.AddSeconds(2) });

        Assert.Equal("ClearedContact", rig.OperationState(operationId));
        var state = await rig.Send("tanker", "GET_STATE", new { });
        var operation = state.LastPayload.GetProperty("operations").EnumerateArray().Single(item => item.GetProperty("operationId").GetString() == operationId);
        Assert.False(operation.GetProperty("fuelOnAuthorized").GetBoolean());
        Assert.Equal("Active", operation.GetProperty("slot").GetString());
    }

    [Fact]
    public async Task ContactReturnsByItselfAfterALossButFuelThatNeverFlowedDoesNotStart()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        var request = await rig.Request("receiver", "tanker", 100);
        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(request) });
        var operationId = accepted.LastPayload.GetProperty("operationId").GetString()!;
        await rig.Send("tanker", "CLEAR_ASTERN", new { }, operationId: operationId);
        await rig.Send("tanker", "CLEAR_CONTACT", new { }, operationId: operationId);

        var start = DateTimeOffset.UtcNow.AddMilliseconds(-500);
        var tankerPose = new { timestampUtc = start, latitudeDeg = 60d, longitudeDeg = 25d, altitudeMeters = 10000d, headingDeg = 0d, velocityNorthMps = 100d, velocityEastMps = 0d, velocityDownMps = 0d };
        var receiverPose = new { timestampUtc = start.AddMilliseconds(5), latitudeDeg = 60d - (30d / 111000d), longitudeDeg = 25d, altitudeMeters = 9990d, headingDeg = 0d, velocityNorthMps = 100d, velocityEastMps = 0d, velocityDownMps = 0d };
        await rig.Send("tanker", "POSE_UPDATE", tankerPose);
        await rig.Send("receiver", "POSE_UPDATE", receiverPose);
        await rig.Send("tanker", "POSE_UPDATE", tankerPose with { timestampUtc = start.AddMilliseconds(10) });
        Assert.Equal("Contact", rig.OperationState(operationId));

        var lost = receiverPose with { latitudeDeg = 60d - (500d / 111000d) };
        await rig.Send("tanker", "POSE_UPDATE", tankerPose with { timestampUtc = start.AddMilliseconds(305) });
        await rig.Send("receiver", "POSE_UPDATE", lost with { timestampUtc = start.AddMilliseconds(305) });
        await rig.Send("tanker", "POSE_UPDATE", tankerPose with { timestampUtc = start.AddMilliseconds(605) });
        await rig.Send("receiver", "POSE_UPDATE", lost with { timestampUtc = start.AddMilliseconds(605) });

        Assert.Equal("ClearedContact", rig.OperationState(operationId));
        var startTransfer = await rig.Send("tanker", "START_TRANSFER", new { }, operationId: operationId);
        Assert.Equal("MODULE_ERROR", startTransfer.LastKind);

        await rig.Send("tanker", "POSE_UPDATE", tankerPose with { timestampUtc = start.AddMilliseconds(705) });
        await rig.Send("receiver", "POSE_UPDATE", receiverPose with { timestampUtc = start.AddMilliseconds(705) });
        rig.Handler.ProcessLifecycleTick();
        Assert.Equal("Contact", rig.OperationState(operationId));
        Assert.False(rig.OperationForTests(operationId)!.Value.FuelOnAuthorized);
        Assert.Equal("REFUELING_STARTED", (await rig.Send("tanker", "START_TRANSFER", new { }, operationId: operationId)).LastKind);
    }

    [Fact]
    public async Task ReceiverStateContainsNoFuelAmountsRatesOrProgress()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        var request = await rig.Request("receiver", "tanker", 100);
        await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(request) });
        var state = await rig.Send("receiver", "GET_STATE", new { });
        var serialized = JsonSerializer.Serialize(state.LastPayload);

        Assert.DoesNotContain("plannedKg", serialized);
        Assert.DoesNotContain("transferredKg", serialized);
        Assert.DoesNotContain("remainingKg", serialized);
        Assert.DoesNotContain("effectiveFlow", serialized);
        Assert.DoesNotContain("currentFuelKg", serialized);
    }

    [Fact]
    public async Task NetworkReconnectSuspendsAndRequiresFreshClearAstern()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        var request = await rig.Request("receiver", "tanker", 100);
        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(request) });
        var operationId = accepted.LastPayload.GetProperty("operationId").GetString()!;
        await rig.Send("tanker", "CLEAR_ASTERN", new { }, operationId: operationId);

        rig.Handler.OnParticipantDisconnected("user-r", "receiver", explicitDisconnect: false);
        Assert.Equal("Suspended", rig.OperationState(operationId));

        rig.Reconnect("receiver", 2, "instance-r");
        await rig.Send("tanker", "FUEL_STATUS", new { currentFuelKg = 1000, capacityKg = 2000, adapterReady = true, appliedOperationId = operationId, lastAppliedTransferredKg = 0 });
        await rig.Send("receiver", "FUEL_STATUS", new { currentFuelKg = 100, capacityKg = 500, adapterReady = true, appliedOperationId = operationId, lastAppliedTransferredKg = 0 });
        var reconciled = await rig.Send("receiver", "RECONCILE", new { operationId }, operationId: operationId);

        Assert.Equal("Accepted", reconciled.LastPayload.GetProperty("state").GetString());
        Assert.False(reconciled.LastPayload.TryGetProperty("clearanceValid", out _));
        Assert.False(reconciled.LastPayload.TryGetProperty("plannedKg", out _));
        Assert.False(reconciled.LastPayload.TryGetProperty("transferredKg", out _));
        Assert.Equal(4, reconciled.LastPayload.GetProperty("operationRevision").GetInt64());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReceiverThatNeverComesBackDoesNotHoldTheReturnedTanker(bool hasNext)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var rig = new Rig(clock);
        await rig.PrepareTankerAndReceiver();
        rig.AddReceiver("receiver-2");
        await rig.Send("receiver-2", "FUEL_STATUS", new { currentFuelKg = 100, capacityKg = 500, adapterReady = true });
        var first = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(await rig.Request("receiver", "tanker", 100)) });
        var firstId = first.LastPayload.GetProperty("operationId").GetString()!;
        var nextId = hasNext
            ? (await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(await rig.Request("receiver-2", "tanker", 100)) })).LastPayload.GetProperty("operationId").GetString()!
            : null;

        foreach (var id in new[] { "tanker", "receiver", "receiver-2" }) rig.Handler.OnParticipantDisconnected("user-" + id, id, explicitDisconnect: false);
        for (var second = 0; second < 180; second++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            foreach (var (id, instance) in new[] { ("tanker", "instance-t"), ("receiver-2", "instance-receiver-2") })
            {
                rig.Reconnect(id, 2, instance);
                await rig.Send(id, "FUEL_STATUS", new { currentFuelKg = id == "tanker" ? 1000 : 100, capacityKg = 2000, adapterReady = true }, generation: 2);
            }
            rig.Handler.ProcessLifecycleTick();
        }

        Assert.Equal("Failed", rig.OperationState(firstId));
        if (nextId is not null) Assert.Equal("CLEARED_ASTERN", (await rig.Send("tanker", "CLEAR_ASTERN", new { }, generation: 2, operationId: nextId)).LastKind);
        else Assert.DoesNotContain((await rig.Request("receiver-2", "tanker", 50)).Events, item => item.Kind == "MODULE_ERROR");
    }

    [Fact]
    public async Task DesktopProcessRestartFailsActiveOperation()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        var request = await rig.Request("receiver", "tanker", 100);
        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(request) });
        var operationId = accepted.LastPayload.GetProperty("operationId").GetString()!;

        rig.Reconnect("receiver", 2, "new-process-instance");

        Assert.Equal("Failed", rig.OperationState(operationId));
    }

    [Theory]
    [InlineData(60d, null, 10d)]
    [InlineData(null, 15d, 10d)]
    [InlineData(null, null, 10d)]
    [InlineData(20d, 15d, 15d)]
    [InlineData(8d, 25d, 8d)]
    public void ResolveV016AarFlowUsesIndependentFallbacksAndMinimum(double? tankerLimit, double? receiverLimit, double expected)
    {
        var tanker = new AarAircraftProfile("tanker", "Tanker", ["TSTK"], true, true, false,
            [new("WingDrogue", tankerLimit, tankerLimit.HasValue ? "confirmed_aircraft_specific_value" : "unknown", [])], [], [], null, "");
        var receiver = new AarAircraftProfile("receiver", "Receiver", ["TSTR"], true, false, true,
            [], [new("Probe", receiverLimit, receiverLimit.HasValue ? "confirmed_aircraft_specific_value" : "unknown", [])], [], null, "");

        Assert.Equal(expected, AarModuleHandler.ResolveV016AarFlow(tanker, receiver));
    }

    [Fact]
    public void ResolveV016AarFlowUsesConservativeLimitAcrossMultipleSystems()
    {
        var tanker = Rig.TankerProfile with
        {
            TankerSystems = [new("Boom", 30, "confirmed_aircraft_specific_value", []), new("WingDrogue", 20, "confirmed_aircraft_specific_value", [])]
        };
        var receiver = Rig.ReceiverProfile with
        {
            ReceiverSystems = [new("BoomReceptacle", 40, "confirmed_aircraft_specific_value", []), new("Probe", 25, "confirmed_aircraft_specific_value", [])]
        };

        Assert.Equal(20, AarModuleHandler.ResolveV016AarFlow(tanker, receiver));
    }

    [Theory]
    [InlineData("Probe", 10d)]
    [InlineData("BoomReceptacle", 60d)]
    public void OnlyABoomReceiverGetsTheRateOfTheBoom(string receiverMethod, double expected)
    {
        var tanker = Rig.TankerProfile with
        {
            TankerSystems = [new("Boom", 60, "confirmed_aircraft_specific_value", []), new("WingDrogue", null, "unknown", [])]
        };
        var receiver = Rig.ReceiverProfile with { ReceiverSystems = [new(receiverMethod, 900, "confirmed_aircraft_specific_value", [])] };

        Assert.Equal(expected, AarModuleHandler.ResolveV016AarFlow(tanker, receiver));
    }

    [Theory]
    [InlineData("WingDrogue", "Probe", 20, "Contact")]
    [InlineData("WingDrogue", "Probe", -20, "Contact")]
    [InlineData("WingDrogue", "Probe", 32, "ClearedContact")]
    [InlineData("WingDrogue", "BoomReceptacle", 20, "ClearedContact")]
    [InlineData("CenterlineDrogue", "Probe", 20, "ClearedContact")]
    public async Task OnlyAProbeReceiverCanMakeContactUnderTheWing(string tankerMethod, string receiverMethod, double rightMeters, string expected)
    {
        var rig = new Rig(Rig.TankerProfile with { TankerSystems = [new("Boom", null, "unknown", []), new(tankerMethod, null, "unknown", [])] },
            Rig.ReceiverProfile with { ReceiverSystems = [new(receiverMethod, null, "unknown", [])] });
        await rig.PrepareTankerAndReceiver();
        var request = await rig.Request("receiver", "tanker", 100);
        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(request) });
        var operationId = accepted.LastPayload.GetProperty("operationId").GetString()!;
        await rig.Send("tanker", "CLEAR_ASTERN", new { }, operationId: operationId);
        await rig.Send("tanker", "CLEAR_CONTACT", new { }, operationId: operationId);

        var now = DateTimeOffset.UtcNow;
        var tankerPose = new { timestampUtc = now, latitudeDeg = 60d, longitudeDeg = 25d, altitudeMeters = 10000d, headingDeg = 0d, velocityNorthMps = 100d, velocityEastMps = 0d, velocityDownMps = 0d };
        await rig.Send("tanker", "POSE_UPDATE", tankerPose);
        await rig.Send("receiver", "POSE_UPDATE", tankerPose with
        {
            timestampUtc = now.AddMilliseconds(5),
            latitudeDeg = 60d - (30d / 111000d),
            longitudeDeg = 25d + (rightMeters / 55800d),
            altitudeMeters = 9990d
        });
        await rig.Send("tanker", "POSE_UPDATE", tankerPose with { timestampUtc = now.AddMilliseconds(10) });

        Assert.Equal(expected, rig.OperationState(operationId));
    }

    [Theory]
    [InlineData("Boom", "BoomReceptacle")]
    [InlineData("Boom", "Probe")]
    [InlineData("CenterlineDrogue", "BoomReceptacle")]
    [InlineData("WingDrogue", "Probe")]
    public async Task RequestRefuelDoesNotRequireMatchingPhysicalMethods(string tankerMethod, string receiverMethod)
    {
        var tanker = Rig.TankerProfile with { TankerSystems = [new(tankerMethod, null, "unknown", [])] };
        var receiver = Rig.ReceiverProfile with { ReceiverSystems = [new(receiverMethod, null, "unknown", [])] };
        var rig = new Rig(tanker, receiver);
        await rig.PrepareTankerAndReceiver();

        var result = await rig.Request("receiver", "tanker", 100);
        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(result) });

        Assert.Equal("REQUEST_QUEUED", result.LastKind);
        Assert.Equal("REQUEST_ACCEPTED", accepted.LastKind);
    }

    [Fact]
    public async Task F18ProbeReceiverCanBeAcceptedByBoomTankerInV016()
    {
        var tanker = Rig.TankerProfile with { TankerSystems = [new("Boom", null, "unknown", [])] };
        var receiver = Rig.ReceiverProfile with { ProfileKey = "f18", DisplayName = "F-18", IcaoDesignators = ["F18"], ReceiverSystems = [new("Probe", null, "unknown", [])] };
        var rig = new Rig(tanker, receiver, receiverType: "F18");
        await rig.PrepareTankerAndReceiver();

        var request = await rig.Request("receiver", "tanker", 100);
        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(request) });

        Assert.Equal("REQUEST_QUEUED", request.LastKind);
        Assert.Equal("REQUEST_ACCEPTED", accepted.LastKind);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("missing-tanker")]
    [InlineData("disabled")]
    [InlineData("disabled-tanker")]
    [InlineData("receiver-role")]
    [InlineData("tanker-role")]
    public async Task RequestRefuelRequiresEnabledProfilesAndRoleCapabilities(string invalidProfile)
    {
        var tanker = Rig.TankerProfile;
        var receiver = Rig.ReceiverProfile;
        var receiverType = "F16";
        var tankerType = "K35R";
        if (invalidProfile == "missing") receiverType = "XXXX";
        if (invalidProfile == "missing-tanker") tankerType = "XXXX";
        if (invalidProfile == "disabled") receiver = receiver with { Enabled = false };
        if (invalidProfile == "disabled-tanker") tanker = tanker with { Enabled = false };
        if (invalidProfile == "receiver-role") receiver = receiver with { CanReceive = false };
        if (invalidProfile == "tanker-role") tanker = tanker with { CanTanker = false };
        var rig = new Rig(tanker, receiver, receiverType, tankerType);
        await rig.PrepareTankerAndReceiver();

        var result = await rig.Request("receiver", "tanker", 100);

        Assert.Equal("MODULE_ERROR", result.LastKind);
    }

    [Theory]
    [InlineData(false, "Refueling")]
    [InlineData(true, "Astern")]
    public async Task FuelContinuesByItselfAfterALostContactUnlessTheTankerHolds(bool holds, string expectedState)
    {
        var fixture = await CreatePendingTransferAsync();
        async Task FlyAsync(double behind)
        {
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(100));
            var pose = new { timestampUtc = fixture.Clock.GetUtcNow(), latitudeDeg = 60d, longitudeDeg = 25d, altitudeMeters = 10000d, headingDeg = 0d, velocityNorthMps = 100d, velocityEastMps = 0d, velocityDownMps = 0d };
            await fixture.Rig.Send("tanker", "POSE_UPDATE", pose);
            await fixture.Rig.Send("receiver", "POSE_UPDATE", pose with { latitudeDeg = 60d - behind / 111000d, altitudeMeters = 9990d });
        }

        await FlyAsync(500);
        Assert.Equal("ClearedContact", fixture.Rig.OperationState(fixture.OperationId));
        if (holds) await fixture.Rig.Send("tanker", "HOLD", new { }, operationId: fixture.OperationId);
        await FlyAsync(30);
        fixture.Rig.Handler.ProcessLifecycleTick();
        // The last portion is not counted yet.
        Assert.Equal(holds ? "Astern" : "Contact", fixture.Rig.OperationState(fixture.OperationId));

        await AcknowledgeCancelledTransferAsync(fixture, "tanker");
        await AcknowledgeCancelledTransferAsync(fixture, "receiver");
        fixture.Rig.Handler.ProcessLifecycleTick();

        Assert.Equal(expectedState, fixture.Rig.OperationState(fixture.OperationId));
        Assert.Equal(!holds, fixture.Rig.OperationForTests(fixture.OperationId)!.Value.FuelOnAuthorized);
    }

    [Theory]
    [InlineData("STOP_TRANSFER", "Contact")]
    [InlineData("HOLD", "Astern")]
    [InlineData("CONTACT_LOSS", "ClearedContact")]
    public async Task IncompleteCancelledSettlementTimesOutToSuspendedAndRequiresReconcile(string safetyCommand, string safeState)
    {
        var fixture = await CreatePendingTransferAsync();
        if (safetyCommand == "CONTACT_LOSS")
        {
            var now = fixture.Clock.GetUtcNow().AddMilliseconds(30);
            var loss = await fixture.Rig.Send("receiver", "POSE_UPDATE", new
            {
                timestampUtc = now,
                latitudeDeg = 60d - 30d / 111000d,
                longitudeDeg = 25d + 200d / (111000d * Math.Cos(60d * Math.PI / 180)),
                altitudeMeters = 9990d,
                headingDeg = 0d,
                velocityNorthMps = 100d,
                velocityEastMps = 0d,
                velocityDownMps = 0d
            });
            Assert.Null(loss.LastKind);
            Assert.Equal("ClearedContact", fixture.Rig.OperationState(fixture.OperationId));
        }
        else
        {
            var stopped = await fixture.Rig.Send("tanker", safetyCommand, new { }, operationId: fixture.OperationId);
            Assert.NotEqual("MODULE_ERROR", stopped.LastKind);
        }
        Assert.Equal(safeState, fixture.Rig.OperationState(fixture.OperationId));

        var tankerAck = await AcknowledgeCancelledTransferAsync(fixture, "tanker");
        Assert.Equal("TRANSFER_SETTLEMENT_RECORDED", tankerAck.LastKind);
        if (safeState != "Contact")
        {
            // The slowest aircraft may need 15 seconds for a portion.
            fixture.Clock.Advance(TimeSpan.FromSeconds(16));
            fixture.Rig.Handler.ProcessLifecycleTick();
            Assert.Equal(safeState, fixture.Rig.OperationState(fixture.OperationId));
        }
        fixture.Clock.Advance(TimeSpan.FromSeconds(21));
        fixture.Rig.Handler.ProcessLifecycleTick();

        Assert.Equal("Suspended", fixture.Rig.OperationState(fixture.OperationId));
        Assert.False(fixture.Rig.OperationForTests(fixture.OperationId)!.Value.FuelOnAuthorized);
        var suspended = fixture.Rig.HandlerEvents.First(item => item.Kind == "OPERATION_SUSPENDED" && item.OperationId == fixture.OperationId &&
            JsonSerializer.SerializeToElement(item.Payload).GetProperty("reason").GetString() == "TRANSFER_SETTLEMENT_TIMEOUT");
        Assert.Equal("TRANSFER_SETTLEMENT_TIMEOUT", JsonSerializer.SerializeToElement(suspended.Payload).GetProperty("reason").GetString());
        Assert.Equal("MODULE_ERROR", (await fixture.Rig.Send("tanker", "START_TRANSFER", new { }, operationId: fixture.OperationId)).LastKind);

        fixture.Rig.RefreshPeerTelemetries();
        await fixture.Rig.Send("tanker", "FUEL_STATUS", new { currentFuelKg = 1000, capacityKg = 2000, adapterReady = true, appliedOperationId = fixture.OperationId, lastAppliedTransferredKg = fixture.TargetKg });
        await fixture.Rig.Send("receiver", "FUEL_STATUS", new { currentFuelKg = 100, capacityKg = 500, adapterReady = true, appliedOperationId = fixture.OperationId, lastAppliedTransferredKg = fixture.TargetKg });
        var reconciled = await fixture.Rig.Send("receiver", "RECONCILE", new { operationId = fixture.OperationId }, operationId: fixture.OperationId);
        Assert.Equal("OPERATION_RECONCILED", reconciled.LastKind);
        Assert.Equal("Accepted", fixture.Rig.OperationState(fixture.OperationId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrewThatLeavesAStoppedRefuelingDoesNotHoldTheOtherForever(bool isExplicit)
    {
        var fixture = await CreatePendingTransferAsync();
        await fixture.Rig.Send("tanker", "STOP_TRANSFER", new { }, operationId: fixture.OperationId);
        fixture.Clock.Advance(TimeSpan.FromSeconds(37));
        fixture.Rig.Handler.ProcessLifecycleTick();
        Assert.Equal("Suspended", fixture.Rig.OperationState(fixture.OperationId));

        fixture.Rig.Handler.OnParticipantDisconnected("user-r", "receiver", isExplicit);
        fixture.Clock.Advance(isExplicit ? TimeSpan.FromSeconds(1) : TimeSpan.FromMinutes(5));
        fixture.Rig.Handler.ProcessLifecycleTick();

        Assert.Equal("Failed", fixture.Rig.OperationState(fixture.OperationId));
    }

    [Fact]
    public async Task ReceiverThatGoesBackToTheQueueLosesItsOldInstruction()
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        rig.AddReceiver("receiver-2");
        await rig.Send("receiver-2", "FUEL_STATUS", new { currentFuelKg = 100, capacityKg = 500, adapterReady = true });
        await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(await rig.Request("receiver", "tanker", 100)) });
        var requestId = rig.RequestIdFrom(await rig.Request("receiver-2", "tanker", 100));
        var next = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId });
        var operationId = rig.OperationViewFrom(next).GetProperty("operationId").GetString()!;

        var returned = await rig.Send("tanker", "RETURN_TO_PENDING", new { }, operationId: operationId);

        var events = returned.Events.Where(item => item.Recipient == "receiver-2").ToArray();
        Assert.Equal(["OPERATION_CANCELLED", "REQUEST_PENDING"], events.Select(item => item.Kind));
        Assert.Equal(operationId, events[0].Payload.GetProperty("operationId").GetString());
        Assert.Equal("Cancelled", events[0].Payload.GetProperty("state").GetString());
        Assert.Equal(requestId, events[1].Payload.GetProperty("requestId").GetString());
        Assert.Equal("receiver-2", events[1].Payload.GetProperty("receiverParticipantId").GetString());
        Assert.Equal("tanker", events[1].Payload.GetProperty("tankerParticipantId").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestartedTankerProgramIsNotInTankerMode(bool wasJoined)
    {
        var rig = new Rig();
        if (wasJoined) await rig.PrepareTankerAndReceiver();
        else await rig.Send("tanker", "GET_STATE", new { });

        Assert.Equal("Off", rig.Handler.OnParticipantConnected(rig.GetPeer("tanker") with { ClientInstanceId = "new-process-instance", ConnectionGeneration = 2 }));
    }

    [Fact]
    public async Task ChangedCallsignEndsTankerModeAndRemovesTheTrack()
    {
        const string track = "60;25;90;50;10;L;22000;400";
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        await rig.Send("tanker", "SET_TANKER_TRACK", new { track });
        Assert.Equal("Available", rig.Handler.OnParticipantCapabilitiesChanged(rig.GetPeer("tanker")));
        Assert.Equal(track, rig.Handler.GetTrack("tanker"));

        Assert.Equal("Off", rig.Handler.OnParticipantCapabilitiesChanged(rig.GetPeer("tanker") with { Callsign = "TANKER2" }));
        Assert.Null(rig.Handler.GetTrack("tanker"));
    }

    [Theory]
    [InlineData("receiver", "tanker")]
    [InlineData("tanker", "receiver")]
    public async Task RestartOfOneProgramTellsTheOtherCrewThatTheRequestIsGone(string restarted, string other)
    {
        var rig = new Rig();
        await rig.PrepareTankerAndReceiver();
        var requestId = rig.RequestIdFrom(await rig.Request("receiver", "tanker", 100));

        rig.Reconnect(restarted, 2, "new-process-instance");

        var cancelled = Assert.Single(rig.HandlerEvents, item => item.Kind == "REQUEST_CANCELLED");
        Assert.Equal(other, cancelled.ParticipantId);
        Assert.Equal(requestId, JsonSerializer.SerializeToElement(cancelled.Payload).GetProperty("requestId").GetString());
        if (other != "tanker") return;
        var queue = JsonSerializer.SerializeToElement(rig.HandlerEvents.Last(item => item.Kind == "QUEUE_UPDATED" && item.ParticipantId == "tanker").Payload);
        Assert.Equal(0, queue.GetProperty("pending").GetArrayLength());
    }

    [Fact]
    public async Task ExactCancelledTransferSettlementBeforeDeadlineIsNotSuspendedLater()
    {
        var fixture = await CreatePendingTransferAsync();
        await fixture.Rig.Send("tanker", "STOP_TRANSFER", new { }, operationId: fixture.OperationId);
        Assert.Equal("TRANSFER_SETTLEMENT_RECORDED", (await AcknowledgeCancelledTransferAsync(fixture, "tanker")).LastKind);
        Assert.Equal("TRANSFER_SETTLEMENT_ACCEPTED", (await AcknowledgeCancelledTransferAsync(fixture, "receiver")).LastKind);
        Assert.Equal(fixture.TargetKg, fixture.Rig.OperationForTests(fixture.OperationId)!.Value.TransferredKg, 3);

        fixture.Clock.Advance(TimeSpan.FromSeconds(21));
        fixture.Rig.RefreshPeerTelemetriesAndClearPoses();
        await fixture.Rig.Send("tanker", "FUEL_STATUS", new { currentFuelKg = 1000, capacityKg = 2000, adapterReady = true });
        await fixture.Rig.Send("receiver", "FUEL_STATUS", new { currentFuelKg = 100, capacityKg = 500, adapterReady = true });
        var refreshedNow = fixture.Clock.GetUtcNow();
        var freshTankerPose = new { timestampUtc = refreshedNow, latitudeDeg = 60d, longitudeDeg = 25d, altitudeMeters = 10000d, headingDeg = 0d, velocityNorthMps = 100d, velocityEastMps = 0d, velocityDownMps = 0d };
        var freshReceiverPose = new { timestampUtc = refreshedNow, latitudeDeg = 60d - 30d / 111000d, longitudeDeg = 25d, altitudeMeters = 9990d, headingDeg = 0d, velocityNorthMps = 100d, velocityEastMps = 0d, velocityDownMps = 0d };
        await fixture.Rig.Send("tanker", "POSE_UPDATE", freshTankerPose);
        await fixture.Rig.Send("receiver", "POSE_UPDATE", freshReceiverPose);
        fixture.Rig.Handler.ProcessLifecycleTick();

        Assert.Equal("Contact", fixture.Rig.OperationState(fixture.OperationId));
        Assert.DoesNotContain(fixture.Rig.HandlerEvents, item => item.Kind == "OPERATION_SUSPENDED" &&
            JsonSerializer.SerializeToElement(item.Payload).TryGetProperty("reason", out var reason) && reason.GetString() == "TRANSFER_SETTLEMENT_TIMEOUT");
    }

    [Theory]
    [InlineData("tanker")]
    [InlineData("receiver")]
    public async Task DisconnectDuringTransferCompletesWhenBothAircraftHaveCountedTheLastFuel(string commandedBy)
    {
        var fixture = await CreatePendingTransferAsync();
        var disconnect = await fixture.Rig.Send(commandedBy, "DISCONNECT", new { }, operationId: fixture.OperationId);

        Assert.Equal("Disconnecting", fixture.Rig.OperationState(fixture.OperationId));
        // A newer revision would make the clients abandon the write that is still running, and they refuse different content with the same one.
        Assert.All(disconnect.Events, item => Assert.Null(item.Revision));
        Assert.Equal(["receiver", "tanker"], disconnect.Events.Where(item => item.Kind == "OPERATION_STATE").Select(item => item.Recipient).Distinct().Order());
        Assert.Equal("TRANSFER_ACK_ACCEPTED", (await AcknowledgeCancelledTransferAsync(fixture, "tanker")).LastKind);
        Assert.Equal("Disconnecting", fixture.Rig.OperationState(fixture.OperationId));
        var last = await AcknowledgeCancelledTransferAsync(fixture, "receiver");

        Assert.Equal("Complete", fixture.Rig.OperationState(fixture.OperationId));
        Assert.Equal(fixture.TargetKg, fixture.Rig.OperationForTests(fixture.OperationId)!.Value.TransferredKg, 3);
        Assert.Equal(2, last.Events.Count(item => item.Kind == "OPERATION_COMPLETE"));
        Assert.Contains(last.Events, item => item.Kind == "GO_ECHELON_RIGHT" && item.Recipient == "receiver");
        Assert.DoesNotContain(fixture.Rig.HandlerEvents, item => item.Kind is "OPERATION_SUSPENDED" or "OPERATION_FAILED");
    }

    [Fact]
    public async Task DisconnectDuringTransferCompletesEvenWhenOneAircraftNeverAnswers()
    {
        var fixture = await CreatePendingTransferAsync();
        await fixture.Rig.Send("tanker", "DISCONNECT", new { }, operationId: fixture.OperationId);
        fixture.Clock.Advance(TimeSpan.FromSeconds(6));
        fixture.Rig.Handler.ProcessLifecycleTick();
        Assert.Equal("Complete", fixture.Rig.OperationState(fixture.OperationId));

        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("TRANSFER_SETTLEMENT_RECORDED", (await AcknowledgeCancelledTransferAsync(fixture, "tanker")).LastKind);
        Assert.Equal("TRANSFER_SETTLEMENT_ACCEPTED", (await AcknowledgeCancelledTransferAsync(fixture, "receiver")).LastKind);
        Assert.Equal("Complete", fixture.Rig.OperationState(fixture.OperationId));
        Assert.Equal(fixture.TargetKg, fixture.Rig.OperationForTests(fixture.OperationId)!.Value.TransferredKg, 3);
    }

    [Fact]
    public async Task ConnectionLossAfterDisconnectStillCompletesTheRefueling()
    {
        var fixture = await CreatePendingTransferAsync();
        await fixture.Rig.Send("tanker", "DISCONNECT", new { }, operationId: fixture.OperationId);
        fixture.Rig.Handler.OnParticipantDisconnected("user-receiver", "receiver", false);
        fixture.Clock.Advance(TimeSpan.FromSeconds(13));
        fixture.Rig.Handler.ProcessLifecycleTick();

        Assert.Equal("Complete", fixture.Rig.OperationState(fixture.OperationId));
    }

    [Fact]
    public async Task BreakawayWorksWhileADisconnectIsFinishing()
    {
        var fixture = await CreatePendingTransferAsync();
        await fixture.Rig.Send("tanker", "DISCONNECT", new { }, operationId: fixture.OperationId);
        Assert.Equal("BREAKAWAY", (await fixture.Rig.Send("receiver", "BREAKAWAY", new { }, operationId: fixture.OperationId)).LastKind);
        Assert.Equal("Breakaway", fixture.Rig.OperationState(fixture.OperationId));
    }

    [Theory]
    [InlineData(205, 100, "TANKER_RESERVE_REACHED")]
    [InlineData(210.005, 100, "TANKER_RESERVE_REACHED")]
    [InlineData(20_000, 9_995, "RECEIVER_FULL")]
    public async Task ReachingAFuelLimitEndsTheFlowButKeepsTheContact(double tankerFuelKg, double receiverFuelKg, string reason)
    {
        var fixture = await CreateLongRunningTransferAsync();
        await AcknowledgeSequentialProposalsAsync(fixture, 1);
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await fixture.Rig.RefreshLongRunningTransferInputsAsync(tankerFuelKg, receiverFuelKg);
        fixture.Rig.Handler.ProcessLifecycleTick();

        Assert.Equal("Contact", fixture.Rig.OperationState(fixture.OperationId));
        Assert.False(fixture.Rig.OperationForTests(fixture.OperationId)!.Value.FuelOnAuthorized);
        foreach (var participant in new[] { "tanker", "receiver" })
        {
            var stopped = fixture.Rig.HandlerEvents.Last(item => item.Kind == "TRANSFER_STOPPED" && item.ParticipantId == participant);
            Assert.Equal(reason, JsonSerializer.SerializeToElement(stopped.Payload).GetProperty("reason").GetString());
        }
        Assert.DoesNotContain(fixture.Rig.HandlerEvents, item => item.Kind is "OPERATION_SUSPENDED" or "OPERATION_FAILED");
        Assert.Equal("OPERATION_COMPLETE", (await fixture.Rig.Send("tanker", "DISCONNECT", new { }, operationId: fixture.OperationId)).LastKind);
    }

    [Theory]
    [InlineData(20_000, null, "RECEIVER_FULL")]
    [InlineData(20_000, 600d, "PLANNED_AMOUNT_REACHED")]
    [InlineData(1_300, null, "TANKER_RESERVE_REACHED")]
    public async Task FullRequestFillsTheTanksAlthoughTheReceiverUsesFuel(double tankerKg, double? plannedKg, string end)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var rig = new Rig(clock, new AarContactConfiguration(CaptureDebounce: TimeSpan.Zero, ReleaseDebounce: TimeSpan.Zero,
            MaximumPoseAge: TimeSpan.FromSeconds(2), MaximumAlignmentGap: TimeSpan.FromSeconds(2)));
        await rig.PrepareTankerAndReceiver(tankerKg, 20_000, 9_000, 10_000);
        var request = await rig.Send("receiver", "REQUEST_REFUEL", new { tankerParticipantId = "tanker", full = true });
        var requestId = rig.RequestIdFrom(request);
        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", plannedKg is null ? new { requestId } : new { requestId, plannedKg });
        var operationId = accepted.LastPayload.GetProperty("operationId").GetString()!;
        await rig.Send("tanker", "CLEAR_ASTERN", new { }, operationId: operationId);
        await rig.Send("tanker", "CLEAR_CONTACT", new { }, operationId: operationId);
        // 300 kg are used on the way to contact, and 2 kg each second after that.
        var receiverKg = 8_700d;
        await rig.RefreshLongRunningTransferInputsAsync(tankerKg, receiverKg);
        await rig.Send("tanker", "START_TRANSFER", new { }, operationId: operationId);
        var givenKg = 0d;
        for (var second = 0; second < 2_000 && rig.OperationState(operationId) == "Refueling"; second++)
        {
            rig.Handler.ProcessLifecycleTick();
            var proposal = rig.HandlerEvents.LastOrDefault(item => item.Kind == "TRANSFER_PROPOSAL" && item.ParticipantId == "tanker");
            var payload = proposal is null ? default : JsonSerializer.SerializeToElement(proposal.Payload);
            if (proposal is not null && payload.GetProperty("targetCumulativeKg").GetDouble() is var target && target > givenKg + 0.001)
            {
                var ack = new
                {
                    proposalId = payload.GetProperty("proposalId").GetString(),
                    operationRevision = payload.GetProperty("operationRevision").GetInt64(),
                    targetCumulativeKg = target,
                    appliedCumulativeKg = target,
                    appliedKg = target - givenKg
                };
                await rig.Send("tanker", "TRANSFER_ACK", ack, operationId: operationId);
                await rig.Send("receiver", "TRANSFER_ACK", ack, operationId: operationId);
                receiverKg += target - givenKg;
                givenKg = target;
            }
            receiverKg -= 2;
            Assert.True(receiverKg <= 10_000, $"{receiverKg}");
            clock.Advance(TimeSpan.FromSeconds(1));
            await rig.RefreshLongRunningTransferInputsAsync(tankerKg - givenKg, receiverKg);
        }

        Assert.Equal("Contact", rig.OperationState(operationId));
        var last = rig.HandlerEvents.Last(item => item.Kind is "TRANSFER_STOPPED" or "PLANNED_AMOUNT_REACHED");
        Assert.Equal(end, last.Kind == "TRANSFER_STOPPED" ? JsonSerializer.SerializeToElement(last.Payload).GetProperty("reason").GetString() : last.Kind);
        if (end == "RECEIVER_FULL") Assert.InRange(receiverKg, 9_980, 10_000);
        if (end == "PLANNED_AMOUNT_REACHED") Assert.Equal(600, givenKg, 0.05);
        if (end == "TANKER_RESERVE_REACHED") Assert.InRange(tankerKg - givenKg, 200, 215);
    }

    [Fact]
    public async Task TransferNeverTakesFuelBelowTheTankerReserve()
    {
        var fixture = await CreateLongRunningTransferAsync();
        await AcknowledgeSequentialProposalsAsync(fixture, 1);
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await fixture.Rig.RefreshLongRunningTransferInputsAsync(230, 100);
        fixture.Rig.Handler.ProcessLifecycleTick();

        var proposal = fixture.Rig.HandlerEvents.Last(item => item.Kind == "TRANSFER_PROPOSAL");
        Assert.True(JsonSerializer.SerializeToElement(proposal.Payload).GetProperty("deltaKg").GetDouble() <= 20.001);
    }

    [Fact]
    public async Task ExpiredBreakawaySettlementNeverResurrectsTerminalOperation()
    {
        var fixture = await CreatePendingTransferAsync();
        Assert.Equal("BREAKAWAY", (await fixture.Rig.Send("tanker", "BREAKAWAY", new { }, operationId: fixture.OperationId)).LastKind);
        fixture.Clock.Advance(TimeSpan.FromSeconds(21));
        fixture.Rig.Handler.ProcessLifecycleTick();

        Assert.Equal("Breakaway", fixture.Rig.OperationState(fixture.OperationId));
        Assert.False(fixture.Rig.OperationForTests(fixture.OperationId)!.Value.FuelOnAuthorized);
        Assert.DoesNotContain(fixture.Rig.HandlerEvents, item => item.Kind == "OPERATION_SUSPENDED" && item.OperationId == fixture.OperationId);
    }

    private static async Task<PendingTransferFixture> CreatePendingTransferAsync(AarContactConfiguration? contact = null)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var rig = contact is null ? new Rig(clock) : new Rig(clock, contact);
        await rig.PrepareTankerAndReceiver();
        var request = await rig.Request("receiver", "tanker", 100);
        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(request) });
        var operationId = accepted.LastPayload.GetProperty("operationId").GetString()!;
        await rig.Send("tanker", "CLEAR_ASTERN", new { }, operationId: operationId);
        await rig.Send("tanker", "CLEAR_CONTACT", new { }, operationId: operationId);

        var now = clock.GetUtcNow();
        var tankerPose = new { timestampUtc = now, latitudeDeg = 60d, longitudeDeg = 25d, altitudeMeters = 10000d, headingDeg = 0d, velocityNorthMps = 100d, velocityEastMps = 0d, velocityDownMps = 0d };
        var receiverPose = new { timestampUtc = now.AddMilliseconds(5), latitudeDeg = 60d - 30d / 111000d, longitudeDeg = 25d, altitudeMeters = 9990d, headingDeg = 0d, velocityNorthMps = 100d, velocityEastMps = 0d, velocityDownMps = 0d };
        await rig.Send("tanker", "POSE_UPDATE", tankerPose);
        await rig.Send("receiver", "POSE_UPDATE", receiverPose);
        await rig.Send("tanker", "POSE_UPDATE", tankerPose with { timestampUtc = now.AddMilliseconds(10) });
        Assert.Equal("CONTACT_CAPTURED", rig.HandlerEvents.Last(item => item.Kind == "CONTACT_CAPTURED").Kind);
        Assert.Equal("REFUELING_STARTED", (await rig.Send("tanker", "START_TRANSFER", new { }, operationId: operationId)).LastKind);

        rig.Handler.ProcessLifecycleTick();
        var proposal = rig.HandlerEvents.Last(item => item.Kind == "TRANSFER_PROPOSAL" && item.ParticipantId == "tanker");
        var payload = JsonSerializer.SerializeToElement(proposal.Payload);
        return new PendingTransferFixture(rig, clock, operationId, proposal, payload.GetProperty("proposalId").GetString()!,
            payload.GetProperty("targetCumulativeKg").GetDouble(), payload.GetProperty("deltaKg").GetDouble());
    }

    private static async Task<LongRunningTransferFixture> CreateLongRunningTransferAsync()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var rig = new Rig(clock, new AarContactConfiguration(CaptureDebounce: TimeSpan.Zero, ReleaseDebounce: TimeSpan.Zero,
            MaximumPoseAge: TimeSpan.FromSeconds(2), MaximumAlignmentGap: TimeSpan.FromSeconds(2)));
        await rig.PrepareTankerAndReceiver(20_000, 20_000, 100, 10_000);
        var request = await rig.Request("receiver", "tanker", 3500);
        var accepted = await rig.Send("tanker", "ACCEPT_REQUEST", new { requestId = rig.RequestIdFrom(request) });
        var operationId = accepted.LastPayload.GetProperty("operationId").GetString()!;
        await rig.Send("tanker", "CLEAR_ASTERN", new { }, operationId: operationId);
        await rig.Send("tanker", "CLEAR_CONTACT", new { }, operationId: operationId);
        await rig.RefreshLongRunningTransferInputsAsync(20_000, 100);
        await rig.Send("tanker", "START_TRANSFER", new { }, operationId: operationId);
        rig.Handler.ProcessLifecycleTick();
        return new LongRunningTransferFixture(rig, clock, operationId);
    }

    private static async Task<List<string>> AcknowledgeSequentialProposalsAsync(LongRunningTransferFixture fixture, int count)
    {
        var proposalIds = new List<string>(count);
        for (var index = 0; index < count; index++)
        {
            var proposalEvent = fixture.Rig.HandlerEvents.Last(item => item.Kind == "TRANSFER_PROPOSAL" && item.ParticipantId == "tanker" && item.OperationId == fixture.OperationId);
            var proposal = JsonSerializer.SerializeToElement(proposalEvent.Payload);
            var proposalId = proposal.GetProperty("proposalId").GetString()!;
            var targetKg = proposal.GetProperty("targetCumulativeKg").GetDouble();
            var deltaKg = proposal.GetProperty("deltaKg").GetDouble();
            var payload = new
            {
                proposalId,
                operationRevision = proposal.GetProperty("operationRevision").GetInt64(),
                targetCumulativeKg = targetKg,
                appliedCumulativeKg = targetKg,
                appliedKg = deltaKg
            };
            var tankerAck = await fixture.Rig.Send("tanker", "TRANSFER_ACK", payload, operationId: fixture.OperationId);
            Assert.True(tankerAck.LastKind == "TRANSFER_ACK_ACCEPTED", JsonSerializer.Serialize(new { proposalId, payload, result = tankerAck.LastPayload }));
            var receiverAck = await fixture.Rig.Send("receiver", "TRANSFER_ACK", payload, operationId: fixture.OperationId);
            Assert.Equal("TRANSFER_ACK_ACCEPTED", receiverAck.LastKind);
            proposalIds.Add(proposalId);

            if (index + 1 < count)
            {
                fixture.Clock.Advance(TimeSpan.FromSeconds(1));
                await fixture.Rig.RefreshLongRunningTransferInputsAsync(20_000 - targetKg, 100 + targetKg);
                fixture.Rig.Handler.ProcessLifecycleTick();
            }
        }
        return proposalIds;
    }

    private static async Task FillOrdinaryCommandCacheAsync(LongRunningTransferFixture fixture)
    {
        for (var index = 0; index < 300; index++)
        {
            var result = await fixture.Rig.Send("tanker", "SET_PLANNED_ONLOAD", new { operationId = fixture.OperationId, plannedKg = 3500 },
                $"cache-pressure-{index}", operationId: fixture.OperationId);
            Assert.DoesNotContain("IDEMPOTENCY_CAPACITY", JsonSerializer.Serialize(result.LastPayload));
        }
    }

    private static Task<SendResult> AcknowledgeCancelledTransferAsync(PendingTransferFixture fixture, string participant) =>
        fixture.Rig.Send(participant, "TRANSFER_ACK", new
        {
            proposalId = fixture.ProposalId,
            operationRevision = fixture.Proposal.OperationRevision,
            targetCumulativeKg = fixture.TargetKg,
            appliedCumulativeKg = fixture.TargetKg,
            appliedKg = fixture.DeltaKg
        }, operationId: fixture.OperationId);

    private sealed class Rig
    {
        public static AarAircraftProfile TankerProfile { get; } = new("kc135r", "KC-135R/T", ["K35R"], true, true, false,
            [new("Boom", 45, "confirmed_aircraft_specific_value", ["source-1"])], [], [], null, "");
        public static AarAircraftProfile ReceiverProfile { get; } = new("f16", "F-16", ["F16"], true, false, true,
            [], [new("BoomReceptacle", null, "unknown", [])], [], null, "");
        private readonly AarModuleHandler _handler;
        private readonly ModuleRouter _router;
        private readonly TimeProvider _clock;
        private readonly Dictionary<string, AarPeerSnapshot> _peers;
        private int _nextId;

        public Rig(AarAircraftProfile? tankerProfile = null, AarAircraftProfile? receiverProfile = null, string receiverType = "F16", string tankerType = "K35R")
            : this(null, tankerProfile, receiverProfile, receiverType, tankerType) { }

        public Rig(TimeProvider? clock)
            : this(clock, null, null, "F16", "K35R") { }

        public Rig(TimeProvider? clock, AarContactConfiguration contactConfiguration)
            : this(clock, null, null, "F16", "K35R", contactConfiguration) { }

        private Rig(TimeProvider? clock, AarAircraftProfile? tankerProfile, AarAircraftProfile? receiverProfile, string receiverType, string tankerType)
            : this(clock, tankerProfile, receiverProfile, receiverType, tankerType, null) { }

        private Rig(TimeProvider? clock, AarAircraftProfile? tankerProfile, AarAircraftProfile? receiverProfile, string receiverType, string tankerType,
            AarContactConfiguration? contactConfiguration)
        {
            _clock = clock ?? TimeProvider.System;
            _peers = new Dictionary<string, AarPeerSnapshot>(StringComparer.Ordinal)
            {
                ["tanker"] = new("tanker", "user-t", "1001", "TANKER", tankerType, true, "instance-t", 1, new HashSet<string>(["aar.tanker"]), new Dictionary<string, string>(), FreshTelemetry()),
                ["receiver"] = new("receiver", "user-r", "1002", "VIPER11", receiverType, true, "instance-r", 1, new HashSet<string>(["aar.receiver"]), new Dictionary<string, string>(), FreshTelemetry())
            };
            _handler = new AarModuleHandler(new Registry(tankerProfile ?? TankerProfile, receiverProfile ?? ReceiverProfile), timeProvider: _clock,
                contactConfiguration: contactConfiguration ?? new AarContactConfiguration(CaptureDebounce: TimeSpan.Zero, ReleaseDebounce: TimeSpan.Zero));
            _handler.EventReady += _events.Add;
            _router = new ModuleRouter([_handler]);
        }

        public AarPeerSnapshot GetPeer(string participantId) => _peers[participantId];
        public int RequestCount => _handler.RequestCountForTests;
        public AarModuleHandler Handler => _handler;
        public IReadOnlyList<AarServerEvent> HandlerEvents => _events;
        private readonly List<AarServerEvent> _events = [];

        public async Task<SendResult> PrepareTankerAndReceiver(double tankerFuelKg = 1000, double tankerCapacityKg = 2000,
            double receiverFuelKg = 100, double receiverCapacityKg = 500)
        {
            await Send("tanker", "FUEL_STATUS", new { currentFuelKg = tankerFuelKg, capacityKg = tankerCapacityKg, adapterReady = true });
            await Send("receiver", "FUEL_STATUS", new { currentFuelKg = receiverFuelKg, capacityKg = receiverCapacityKg, adapterReady = true });
            await Send("tanker", "JOIN_AS_TANKER", new { });
            await Send("tanker", "SET_PROTECTED_RESERVE", new { protectedReserveKg = 200 });
            return await Send("tanker", "SET_TANKER_AVAILABILITY", new { availability = "Available" });
        }

        public Task<SendResult> Request(string receiver, string tanker, double kg) =>
            Send(receiver, "REQUEST_REFUEL", new { tankerParticipantId = tanker, full = false, requestedKg = kg });

        public void AddReceiver(string participantId)
        {
            _peers.Add(participantId, new AarPeerSnapshot(participantId, "user-" + participantId, "1003", participantId.ToUpperInvariant(), "F16", true,
                "instance-" + participantId, 1, new HashSet<string>(["aar.receiver"]), new Dictionary<string, string>(), FreshTelemetry()));
        }

        public void AddTanker(string participantId)
        {
            _peers.Add(participantId, new AarPeerSnapshot(participantId, "user-" + participantId, "2003", participantId.ToUpperInvariant(), "K35R", true,
                "instance-" + participantId, 1, new HashSet<string>(["aar.tanker"]), new Dictionary<string, string>(), FreshTelemetry()));
        }

        public async Task<SendResult> Send(string participant, string kind, object payload, string? messageId = null, long generation = 1, string? operationId = null)
        {
            var serializedPayload = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            using var payloadDoc = JsonDocument.Parse(serializedPayload);
            var id = messageId ?? (kind == "TRANSFER_ACK" && payloadDoc.RootElement.TryGetProperty("proposalId", out var proposalId)
                ? "transfer-ack-" + proposalId.GetString()
                : "msg-" + Interlocked.Increment(ref _nextId));
            using var envelope = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                type = "MODULE_MESSAGE",
                module = "aar",
                moduleProtocolVersion = 1,
                messageId = id,
                kind,
                operationId,
                payload = payloadDoc.RootElement
            }));
            var current = _peers[participant];
            var sent = new List<SentEvent>();
            var connection = new ModuleConnectionContext(participant, generation, () => true,
                (recipient, _, _, eventKind, operationId, revision, correlation, eventPayload) =>
                {
                    sent.Add(new SentEvent(recipient, eventKind, operationId, revision, correlation, JsonSerializer.SerializeToElement(eventPayload)));
                    return true;
                },
                (_, _) => { },
                current,
                () => _peers.Values.ToArray());
            await _router.RouteAsync(envelope.RootElement, connection, CancellationToken.None);
            return new SendResult(sent, sent.LastOrDefault()?.Kind, sent.LastOrDefault()?.Payload ?? JsonSerializer.SerializeToElement(new { }));
        }

        public JsonElement FuelSummary(string participant)
        {
            var result = Send(participant, "GET_STATE", new { }).GetAwaiter().GetResult();
            return result.LastPayload.GetProperty("fuel");
        }

        public string RequestIdFrom(SendResult result)
        {
            var eventPayload = result.Events.FirstOrDefault(item => item.Kind == "REQUEST_QUEUED")?.Payload ?? result.LastPayload;
            return eventPayload.GetProperty("requestId").GetString()!;
        }

        public string RequestStatusFrom(SendResult result)
        {
            var response = Send("tanker", "GET_STATE", new { }).GetAwaiter().GetResult();
            return response.LastPayload.GetProperty("queue").GetProperty("pending")[0].GetProperty("status").GetString()!;
        }

        public JsonElement OperationViewFrom(SendResult result) => result.LastPayload;

        public void Reconnect(string participantId, long generation, string clientInstanceId)
        {
            var peer = _peers[participantId] with
            {
                IsConnected = true,
                ClientInstanceId = clientInstanceId,
                ConnectionGeneration = generation,
                Telemetry = new TacticalDisplay.Core.Models.TacticalTelemetry(1, _clock.GetUtcNow(), 60, 25, 10_000, 90, 90, 250)
            };
            _peers[participantId] = peer;
            _handler.OnParticipantConnected(peer);
        }

        public string OperationState(string operationId)
        {
            if (OperationForTests(operationId) is { } snapshot) return snapshot.State;
            var result = Send("tanker", "GET_STATE", new { }).GetAwaiter().GetResult();
            return result.LastPayload.GetProperty("operations").EnumerateArray()
                .Single(operation => operation.GetProperty("operationId").GetString() == operationId)
                .GetProperty("state").GetString()!;
        }

        public (string State, bool FuelOnAuthorized, double TransferredKg)? OperationForTests(string operationId) =>
            _handler.OperationForTests(operationId);

        public void RefreshPeerTelemetries()
        {
            foreach (var participant in _peers.Keys.ToArray())
                _peers[participant] = _peers[participant] with { Telemetry = FreshTelemetry() };
        }

        public void RefreshPeerTelemetriesAndClearPoses()
        {
            RefreshPeerTelemetries();
            foreach (var peer in _peers.Values) _handler.OnParticipantConnected(peer);
        }

        public async Task RefreshLongRunningTransferInputsAsync(double tankerFuelKg, double receiverFuelKg)
        {
            await Send("tanker", "FUEL_STATUS", new { currentFuelKg = tankerFuelKg, capacityKg = 20_000, adapterReady = true });
            await Send("receiver", "FUEL_STATUS", new { currentFuelKg = receiverFuelKg, capacityKg = 10_000, adapterReady = true });
            var now = _clock.GetUtcNow();
            var tankerPose = new { timestampUtc = now, latitudeDeg = 60d, longitudeDeg = 25d, altitudeMeters = 10000d, headingDeg = 0d, velocityNorthMps = 100d, velocityEastMps = 0d, velocityDownMps = 0d };
            var receiverPose = new { timestampUtc = now.AddMilliseconds(5), latitudeDeg = 60d - 30d / 111000d, longitudeDeg = 25d, altitudeMeters = 9990d, headingDeg = 0d, velocityNorthMps = 100d, velocityEastMps = 0d, velocityDownMps = 0d };
            await Send("tanker", "POSE_UPDATE", tankerPose);
            await Send("receiver", "POSE_UPDATE", receiverPose);
            await Send("tanker", "POSE_UPDATE", tankerPose with { timestampUtc = now.AddMilliseconds(10) });
        }

        private TacticalDisplay.Core.Models.TacticalTelemetry FreshTelemetry() =>
            new(1, _clock.GetUtcNow(), 60, 25, 10_000, 90, 90, 250);

        private sealed class Registry(AarAircraftProfile tankerProfile, AarAircraftProfile receiverProfile) : IAarRegistryProvider
        {
            public AarRegistrySnapshot? Current { get; } = new(1, 1, DateTimeOffset.UtcNow, [tankerProfile, receiverProfile]);
            public bool IsAvailable => true;
            public string? Status => null;
            public event EventHandler? Changed { add { } remove { } }
        }
    }

    private sealed record SentEvent(string Recipient, string Kind, string? OperationId, long? Revision, string? CorrelationId, JsonElement Payload);
    private sealed record SendResult(IReadOnlyList<SentEvent> Events, string? LastKind, JsonElement LastPayload);
    private sealed record PendingTransferFixture(Rig Rig, ManualTimeProvider Clock, string OperationId, AarServerEvent Proposal,
        string ProposalId, double TargetKg, double DeltaKg);
    private sealed record LongRunningTransferFixture(Rig Rig, ManualTimeProvider Clock, string OperationId);

    private sealed class ManualTimeProvider(DateTimeOffset initialTime) : TimeProvider
    {
        private DateTimeOffset _now = initialTime;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan amount) => _now += amount;
    }
}
