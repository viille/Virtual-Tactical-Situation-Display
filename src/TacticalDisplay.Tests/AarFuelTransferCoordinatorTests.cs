using TacticalDisplay.App.Data;
using TacticalDisplay.App.Services;
using TacticalDisplay.App.TacticalLink;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class AarFuelTransferCoordinatorTests
{
    [Fact]
    public async Task BreakawayRevisionCancelsInFlightProposalAndRejectsLaterStaleProposal()
    {
        var transport = new TacticalLinkClient(null!);
        using var client = new AarClient(transport, CancellationToken.None);
        var adapter = new BlockingFuelAdapter();
        using var coordinator = new AarFuelTransferCoordinator(client, () => adapter, () => 0, CancellationToken.None);

        transport.HandleMessage(Event(1, "TRANSFER_PROPOSAL", 20,
            "\"proposalId\":\"p20\",\"participantRole\":\"Receiver\",\"deltaKg\":10,\"targetCumulativeKg\":10"));
        await adapter.ApplyStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        transport.HandleMessage(Event(2, "BREAKAWAY", 21, ""));
        await adapter.ApplyCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));

        transport.HandleMessage(Event(3, "TRANSFER_PROPOSAL", 20,
            "\"proposalId\":\"stale\",\"participantRole\":\"Receiver\",\"deltaKg\":10,\"targetCumulativeKg\":20"));
        await Task.Delay(50);

        Assert.Equal(1, adapter.ApplyCalls);
        Assert.Equal(100, adapter.CurrentFuelKg);
        Assert.Equal(0, coordinator.GetWatermark("op"));
    }

    [Fact]
    public async Task VerifiedSimulatorWriteSurvivesSafetyRevisionCancellationForSettlement()
    {
        var transport = new TacticalLinkClient(null!);
        using var client = new AarClient(transport, CancellationToken.None);
        var adapter = new AppliedThenBlockedFuelAdapter();
        using var coordinator = new AarFuelTransferCoordinator(client, () => adapter, () => 0, CancellationToken.None);

        transport.HandleMessage(Event(1, "TRANSFER_PROPOSAL", 20,
            "\"proposalId\":\"p20\",\"participantRole\":\"Receiver\",\"deltaKg\":10,\"targetCumulativeKg\":10"));
        await adapter.WriteApplied.Task.WaitAsync(TimeSpan.FromSeconds(2));
        transport.HandleMessage(Event(2, "BREAKAWAY", 21, ""));
        adapter.AllowReadback.TrySetResult();
        await adapter.ReadbackCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        for (var attempt = 0; attempt < 20 && coordinator.GetWatermark("op") == 0; attempt++)
            await Task.Delay(10);

        Assert.Equal(1, adapter.ApplyCalls);
        Assert.Equal(110, adapter.CurrentFuelKg);
        Assert.Equal(10, coordinator.GetWatermark("op"));
    }

    [Fact]
    public void EachRefuelingStateIsLoggedOnceWhileDebugLoggingIsOff()
    {
        var id = "op-" + Guid.NewGuid().ToString("N");
        var transport = new TacticalLinkClient(null!);
        using var client = new AarClient(transport, CancellationToken.None);
        var wasEnabled = DataSourceDebugLog.IsEnabled;
        try
        {
            DataSourceDebugLog.SetEnabled(false);
            var sequence = 0;
            foreach (var state in new[] { "ClearedContact", "Contact", "Contact", "Astern" })
            {
                sequence++;
                transport.HandleMessage(Event(sequence, "OPERATION_STATE", sequence, $"\"operationId\":\"{id}\",\"state\":\"{state}\"").Replace("\"operationId\":\"op\"", $"\"operationId\":\"{id}\""));
            }
            DataSourceDebugLog.Flush();
        }
        finally
        {
            DataSourceDebugLog.SetEnabled(wasEnabled);
        }

        using var stream = new FileStream(DataSourceDebugLog.CurrentLogFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var lines = reader.ReadToEnd().Split(Environment.NewLine).Where(line => line.Contains(id, StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, lines.Length);
        Assert.Contains("from=Contact to=Astern", lines[2]);
    }

    private static string Event(long sequence, string kind, long revision, string payloadFields) =>
        $"{{\"protocolVersion\":1,\"type\":\"MODULE_EVENT\",\"module\":\"aar\",\"moduleProtocolVersion\":1,\"transportSequence\":{sequence},\"kind\":\"{kind}\",\"operationId\":\"op\",\"operationRevision\":{revision},\"payload\":{{{payloadFields}}}}}";

    private sealed class BlockingFuelAdapter : IAarFuelAdapter
    {
        public event EventHandler<AarFuelReading>? FuelSampled { add { } remove { } }
        public bool IsAvailable => true;
        public bool CanReadFuel => true;
        public bool CanWriteFuel => true;
        public double CurrentFuelKg { get; private set; } = 100;
        public int ApplyCalls { get; private set; }
        public TaskCompletionSource ApplyStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ApplyCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AarFuelReading? ReadFuel() => new(CurrentFuelKg, 1000, DateTimeOffset.UtcNow);

        public async Task<AarFuelApplyResult> ApplyFuelDeltaKgAsync(double deltaKg, CancellationToken cancellationToken)
        {
            ApplyCalls++;
            ApplyStarted.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            catch (OperationCanceledException)
            {
                ApplyCancelled.TrySetResult();
                throw;
            }
            CurrentFuelKg += deltaKg;
            return new AarFuelApplyResult(deltaKg, deltaKg, AarFuelApplyStatus.Success);
        }
    }

    private sealed class AppliedThenBlockedFuelAdapter : IAarFuelAdapter
    {
        public event EventHandler<AarFuelReading>? FuelSampled { add { } remove { } }
        public bool IsAvailable => true;
        public bool CanReadFuel => true;
        public bool CanWriteFuel => true;
        public double CurrentFuelKg { get; private set; } = 100;
        public int ApplyCalls { get; private set; }
        public TaskCompletionSource WriteApplied { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowReadback { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReadbackCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AarFuelReading? ReadFuel() => new(CurrentFuelKg, 1000, DateTimeOffset.UtcNow);

        public async Task<AarFuelApplyResult> ApplyFuelDeltaKgAsync(double deltaKg, CancellationToken cancellationToken)
        {
            ApplyCalls++;
            CurrentFuelKg += deltaKg;
            WriteApplied.TrySetResult();
            await AllowReadback.Task;
            ReadbackCompleted.TrySetResult();
            return new AarFuelApplyResult(deltaKg, deltaKg, AarFuelApplyStatus.Success);
        }
    }
}
