using TacticalDisplay.App.Data;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class MsfsAarFuelAdapterTests
{
    [Fact]
    public async Task ApplyUsesMandatoryReadbackAsAppliedAmountEvenWhenBridgeReportsFailure()
    {
        var transport = new FakeTransport();
        var adapter = new MsfsAarFuelAdapter(transport);
        await adapter.ConnectAsync(CancellationToken.None);
        transport.SimulateFuelBurn(5);

        var result = await adapter.ApplyFuelDeltaKgAsync(50, CancellationToken.None);

        Assert.Equal(AarBridgeRuntimeState.ConnectedWritable, adapter.RuntimeState);
        Assert.Equal(3, result.AppliedKg, 2);
        Assert.Equal(AarFuelApplyStatus.Partial, result.Status);
        Assert.Equal(98, adapter.ReadFuel()!.CurrentFuelKg);
    }

    [Theory]
    [InlineData(20, 1)]
    [InlineData(-20, 1)]
    [InlineData(-45, 2)]
    public async Task EngineFuelBurnIsNotCountedAsTransferredFuel(double deltaKg, double burnKgPerSecond)
    {
        var adapter = new MsfsAarFuelAdapter(new BurningTransport(burnKgPerSecond));
        await adapter.ConnectAsync(CancellationToken.None);
        await adapter.ApplyFuelDeltaKgAsync(deltaKg, CancellationToken.None);

        var result = await adapter.ApplyFuelDeltaKgAsync(deltaKg, CancellationToken.None);

        Assert.Equal(AarFuelApplyStatus.Success, result.Status);
        Assert.Equal(deltaKg, result.AppliedKg, 2);
    }

    [Fact]
    public async Task CancellingDuringVerificationStillReportsTheAppliedFuel()
    {
        var transport = new BurningTransport(0);
        var adapter = new MsfsAarFuelAdapter(transport);
        await adapter.ConnectAsync(CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        transport.Applied += cancellation.Cancel;

        var result = await adapter.ApplyFuelDeltaKgAsync(20, cancellation.Token);

        Assert.Equal(20, result.AppliedKg, 2);
    }

    [Fact]
    public async Task ProtocolMismatchFailsClosed()
    {
        var transport = new FakeTransport(protocolVersion: 1);
        var adapter = new MsfsAarFuelAdapter(transport);

        await adapter.ConnectAsync(CancellationToken.None);

        Assert.Equal(AarBridgeRuntimeState.ProtocolMismatch, adapter.RuntimeState);
        Assert.False(adapter.CanReadFuel);
        Assert.False(adapter.CanWriteFuel);
    }

    [Theory]
    [InlineData("1.2.1")]
    [InlineData("1.1.10")]
    [InlineData(null)]
    public async Task ABridgeThatCanRemoveFuelIsAskedForNothingButItsVersion(string? version)
    {
        var transport = new FakeTransport(bridgeVersion: version);
        var adapter = new MsfsAarFuelAdapter(transport);

        await adapter.ConnectAsync(CancellationToken.None);
        await adapter.RefreshFuelStateAsync(CancellationToken.None);
        var steps = await adapter.CheckAsync(CancellationToken.None);

        Assert.All(transport.Actions, action => Assert.Equal("HELLO", action));
        Assert.False(adapter.CanReadFuel);
        Assert.Contains("remove fuel", adapter.Diagnostic);
        Assert.Contains(steps, step => step.IsOk == false && step.Text.Contains("remove fuel", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadOnlyBridgeKeepsFuelReadableButDisablesWrites()
    {
        var adapter = new MsfsAarFuelAdapter(new FakeTransport(writable: false));

        await adapter.ConnectAsync(CancellationToken.None);

        Assert.Equal(AarBridgeRuntimeState.ConnectedReadOnly, adapter.RuntimeState);
        Assert.True(adapter.CanReadFuel);
        Assert.False(adapter.CanWriteFuel);
    }

    [Fact]
    public async Task BridgeTimeoutFailsClosed()
    {
        var adapter = new MsfsAarFuelAdapter(new FakeTransport(timeoutHello: true));

        await adapter.ConnectAsync(CancellationToken.None);

        Assert.Equal(AarBridgeRuntimeState.Error, adapter.RuntimeState);
        Assert.False(adapter.CanReadFuel);
        Assert.False(adapter.CanWriteFuel);
    }

    [Fact]
    public async Task InvalidReplyCorrelationFailsClosed()
    {
        var adapter = new MsfsAarFuelAdapter(new FakeTransport(invalidReply: true));

        await adapter.ConnectAsync(CancellationToken.None);

        Assert.Equal(AarBridgeRuntimeState.Error, adapter.RuntimeState);
        Assert.False(adapter.CanReadFuel);
        Assert.False(adapter.CanWriteFuel);
    }

    [Fact]
    public async Task BridgeReadbackConfirmsFullReceiverAdditionAndTankerRemoval()
    {
        var receiver = new MsfsAarFuelAdapter(new FakeTransport(
            initialFuelKg: 100, capacityKg: 500, applyStatus: "Success", applyDelta: requested => requested));
        var tanker = new MsfsAarFuelAdapter(new FakeTransport(
            initialFuelKg: 400, capacityKg: 500, applyStatus: "Success", applyDelta: requested => requested));
        await receiver.ConnectAsync(CancellationToken.None);
        await tanker.ConnectAsync(CancellationToken.None);

        var receiverResult = await receiver.ApplyFuelDeltaKgAsync(100, CancellationToken.None);
        var tankerResult = await tanker.ApplyFuelDeltaKgAsync(-100, CancellationToken.None);

        Assert.Equal(AarFuelApplyStatus.Success, receiverResult.Status);
        Assert.Equal(100, receiverResult.AppliedKg);
        Assert.Equal(200, receiver.ReadFuel()!.CurrentFuelKg);
        Assert.Equal(AarFuelApplyStatus.Success, tankerResult.Status);
        Assert.Equal(-100, tankerResult.AppliedKg);
        Assert.Equal(300, tanker.ReadFuel()!.CurrentFuelKg);
    }

    [Fact]
    public async Task BridgePartialReadbackReportsOnlyActualFuelChange()
    {
        var adapter = new MsfsAarFuelAdapter(new FakeTransport(
            initialFuelKg: 100, capacityKg: 500, applyStatus: "Success", applyDelta: requested => requested * 0.4));
        await adapter.ConnectAsync(CancellationToken.None);

        var result = await adapter.ApplyFuelDeltaKgAsync(100, CancellationToken.None);

        Assert.Equal(AarFuelApplyStatus.Partial, result.Status);
        Assert.Equal(40, result.AppliedKg);
        Assert.Equal(140, adapter.ReadFuel()!.CurrentFuelKg);
    }

    /// <summary>An aircraft whose engines keep using fuel while the adapter writes and verifies.</summary>
    [Fact]
    public async Task FuelThatCouldNotBeReadAtFirstIsReadLater()
    {
        var transport = new FakeTransport { IsReadable = false };
        var adapter = new MsfsAarFuelAdapter(transport);
        await adapter.ConnectAsync(CancellationToken.None);
        Assert.False(adapter.CanReadFuel);
        Assert.True(adapter.HasNoFuelRead);
        await adapter.RetryFuelReadAsync(CancellationToken.None);
        Assert.True(adapter.HasNoFuelRead);

        transport.IsReadable = true;
        await adapter.RetryFuelReadAsync(CancellationToken.None);

        Assert.False(adapter.HasNoFuelRead);
        Assert.True(adapter.CanReadFuel);
        Assert.True(adapter.CanWriteFuel);
    }

    private sealed class BurningTransport(double burnKgPerSecond) : IAarBridgeTransport
    {
        private readonly System.Diagnostics.Stopwatch _elapsed = System.Diagnostics.Stopwatch.StartNew();
        private double _addedKg;
        public event Action? Applied;
        public bool IsConnected => true;

        public Task<AarBridgeResponse> SendAsync(AarBridgeRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Action == "APPLY_FUEL_DELTA")
            {
                _addedKg += request.DeltaKg!.Value;
                Applied?.Invoke();
            }

            var mainKg = 10_000 + _addedKg - burnKgPerSecond * _elapsed.Elapsed.TotalSeconds;
            return Task.FromResult(new AarBridgeResponse
            {
                RequestId = request.RequestId,
                Action = request.Action,
                ProtocolVersion = 2,
                BridgeVersion = "1.2.2",
                Status = "Success",
                Operation = new() { OperationId = request.OperationId, State = "Completed" },
                Capabilities = ["fuel.read", "fuel.write"],
                Diagnostics = new() { WriteMethods = ["modern"] },
                FuelState = new()
                {
                    SampledAtUtc = DateTimeOffset.UtcNow,
                    CurrentFuelKg = mainKg,
                    CapacityKg = 50_000,
                    FuelWeightPerGallonLb = 6.7,
                    Tanks = [new() { TankId = "main", CurrentKg = mainKg, CapacityKg = 50_000 }]
                }
            });
        }
    }

    private sealed class FakeTransport(
        int protocolVersion = 2,
        bool writable = true,
        bool timeoutHello = false,
        bool invalidReply = false,
        double initialFuelKg = 100,
        double capacityKg = 500,
        string applyStatus = "Failed",
        Func<double, double>? applyDelta = null,
        string? bridgeVersion = "1.2.2") : IAarBridgeTransport
    {
        private double _fuelKg = initialFuelKg;
        public bool IsReadable { get; set; } = true;
        public List<string> Actions { get; } = [];
        public bool IsConnected => true;
        public void SimulateFuelBurn(int amountKg) => _fuelKg -= amountKg;

        public Task<AarBridgeResponse> SendAsync(AarBridgeRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Actions.Add(request.Action);
            if (request.Action == "HELLO" && timeoutHello)
                return Task.FromException<AarBridgeResponse>(new TimeoutException("Bridge response timeout."));
            var responseRequestId = request.Action == "HELLO" && invalidReply ? "wrong-request-id" : request.RequestId;
            var response = request.Action switch
            {
                "HELLO" => new AarBridgeResponse { RequestId = responseRequestId, Action = request.Action, ProtocolVersion = protocolVersion, BridgeVersion = bridgeVersion, Status = "Success" },
                "GET_CAPABILITIES" => new AarBridgeResponse { RequestId = request.RequestId, Action = request.Action, ProtocolVersion = 2, Capabilities = !IsReadable ? [] : writable ? ["fuel.read", "fuel.write"] : ["fuel.read"], Diagnostics = new() { WriteMethods = writable ? ["modern"] : [] }, Status = "Success" },
                "GET_FUEL_STATE" => new AarBridgeResponse { RequestId = request.RequestId, Action = request.Action, ProtocolVersion = 2, FuelState = State(_fuelKg), Status = "Success" },
                "APPLY_FUEL_DELTA" => Apply(request),
                _ => throw new InvalidOperationException("Unexpected bridge action: " + request.Action)
            };
            return Task.FromResult(response);
        }

        private AarBridgeResponse Apply(AarBridgeRequest request)
        {
            var requestedKg = request.DeltaKg ?? 0;
            var appliedKg = applyDelta?.Invoke(requestedKg) ?? 3;
            _fuelKg += appliedKg;
            return new AarBridgeResponse
            {
                RequestId = request.RequestId,
                Action = request.Action,
                ProtocolVersion = 2,
                Status = applyStatus,
                Error = applyStatus == "Failed" ? "Simulator only applied part of the requested update." : null,
                Operation = new() { OperationId = request.OperationId, State = "Completed" }
            };
        }

        private AarBridgeFuelState State(double fuelKg) => new()
        {
            SampledAtUtc = DateTimeOffset.UtcNow,
            CurrentFuelKg = fuelKg,
            CapacityKg = capacityKg,
            FuelWeightPerGallonLb = 6.7,
            Tanks = [new AarBridgeFuelTank { TankId = "main", CurrentKg = fuelKg, CapacityKg = capacityKg }]
        };
    }
}
