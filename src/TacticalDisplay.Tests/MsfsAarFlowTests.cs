using System.Text;
using TacticalDisplay.App.Data;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class MsfsAarFlowTests
{
    [Fact]
    public async Task FuelFlowsOverTimeWithABridgeThatSupportsIt()
    {
        var bridge = new FlowBridge();
        var adapter = await ConnectAsync(bridge);

        var result = await adapter.ApplyFuelDeltaKgAsync(20, CancellationToken.None);

        Assert.Equal(AarFuelApplyStatus.Success, result.Status);
        Assert.Equal(20, result.AppliedKg, 2);
        var apply = Assert.Single(bridge.Requests, request => request.Action == "APPLY_FUEL_DELTA");
        Assert.Equal((2, 1000), (apply.ProtocolVersion, apply.DurationMs));
        Assert.Equal(1, bridge.Requests.First(request => request.Action == "HELLO").ProtocolVersion);
    }

    [Fact]
    public async Task OlderBridgeIsStillWrittenAtOnce()
    {
        var bridge = new FlowBridge { MaxProtocolVersion = null };
        var adapter = await ConnectAsync(bridge);

        Assert.Equal(AarFuelApplyStatus.Success, (await adapter.ApplyFuelDeltaKgAsync(20, CancellationToken.None)).Status);

        Assert.All(bridge.Requests, request => Assert.Equal(1, request.ProtocolVersion));
        Assert.DoesNotContain(bridge.Requests, request => request.Action == "GET_OPERATION" || request.OperationId is not null);
    }

    [Fact]
    public async Task LostStartAnswerRepeatsTheSameOperationAndWritesOnce()
    {
        var bridge = new FlowBridge { LostAnswers = { ["APPLY_FUEL_DELTA"] = 1 } };
        var adapter = await ConnectAsync(bridge);

        var result = await adapter.ApplyFuelDeltaKgAsync(20, CancellationToken.None);

        Assert.Equal((AarFuelApplyStatus.Success, 120d), (result.Status, bridge.FuelKg));
        var applies = bridge.Requests.Where(request => request.Action == "APPLY_FUEL_DELTA").ToArray();
        Assert.Equal(2, applies.Length);
        Assert.Equal(applies[0].OperationId, applies[1].OperationId);
    }

    [Fact]
    public async Task RestartedBridgeIsMeasuredInsteadOfWrittenAgain()
    {
        var bridge = new FlowBridge { ForgetsOperations = true };
        var adapter = await ConnectAsync(bridge);

        var result = await adapter.ApplyFuelDeltaKgAsync(20, CancellationToken.None);

        Assert.Equal(20, result.AppliedKg, 2);
        Assert.Equal(120, bridge.FuelKg, 2);
    }

    [Theory]
    [InlineData(true, 20)]
    [InlineData(false, 0)]
    public async Task LostAnswerOfAnOlderBridgeIsMeasuredAndNeverTriesAnotherMethod(bool written, double expectedKg)
    {
        var bridge = new FlowBridge { MaxProtocolVersion = null, IgnoresWrites = !written, LostAnswers = { ["APPLY_FUEL_DELTA"] = 1 } };
        var adapter = await ConnectAsync(bridge);
        bridge.LostAnswers["GET_FUEL_STATE"] = -2; // The two readings before the write are answered.

        var result = await adapter.ApplyFuelDeltaKgAsync(20, CancellationToken.None);

        Assert.Equal(expectedKg, result.AppliedKg, 2);
        Assert.Equal(written ? AarFuelApplyStatus.Success : AarFuelApplyStatus.Failed, result.Status);
        Assert.Single(bridge.Requests, request => request.Action == "APPLY_FUEL_DELTA");
    }

    [Fact]
    public async Task SimulatorThatClosesDuringAWriteGivesAnUnknownResultThatIsNotAcknowledged()
    {
        var bridge = new FlowBridge { ClosesOnWrite = true };
        var adapter = await ConnectAsync(bridge);

        var processor = new AarFuelProposalProcessor();
        var result = await processor.ApplyAsync("proposal", "operation", "Receiver", 20, 20, 0, adapter, CancellationToken.None);

        Assert.Null(result);
        Assert.Equal(0, processor.GetWatermark("operation"));
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(1.0, 1)]
    [InlineData(2.0, 1.7)]
    [InlineData(5.0, 3)]
    [InlineData(60.0, 1)]
    public void FlowFillsMostOfTheTimeUntilTheNextPortion(double? intervalSeconds, double expectedSeconds) =>
        Assert.Equal(expectedSeconds, MsfsAarFuelAdapter.FlowTime(intervalSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null).TotalSeconds, 3);

    [Fact]
    public void BridgeMessageIsJoinedEvenWhenACharacterIsSplit()
    {
        var bytes = Encoding.UTF8.GetBytes("säiliö\0");
        var assembler = new CommBusMessageAssembler();
        Assert.Null(assembler.Add(0, 2, bytes.AsSpan(0, 2)));
        Assert.Equal("säiliö", assembler.Add(1, 2, bytes.AsSpan(2)));
    }

    [Theory]
    [InlineData(new uint[] { 0, 2 })]
    [InlineData(new uint[] { 0, 1, 1, 2 })]
    [InlineData(new uint[] { 1, 2 })]
    public void BridgeMessageWithAMissingOrRepeatedPartIsDropped(uint[] parts)
    {
        var assembler = new CommBusMessageAssembler();
        Assert.All(parts, part => Assert.Null(assembler.Add(part, 3, "x"u8)));
        Assert.Null(assembler.Add(0, 3, "a"u8));
        Assert.Null(assembler.Add(1, 3, "b"u8));
        Assert.Equal("abc", assembler.Add(2, 3, "c"u8));
    }

    private static async Task<MsfsAarFuelAdapter> ConnectAsync(FlowBridge bridge)
    {
        var adapter = new MsfsAarFuelAdapter(bridge);
        await adapter.ConnectAsync(CancellationToken.None);
        Assert.True(adapter.CanWriteFuel);
        return adapter;
    }

    private sealed class FlowBridge : IAarBridgeTransport
    {
        private readonly Dictionary<string, double> _operations = [];
        public bool IsConnected { get; private set; } = true;
        public int? MaxProtocolVersion { get; init; } = 2;
        public bool ForgetsOperations { get; init; }
        public bool IgnoresWrites { get; init; }
        public bool ClosesOnWrite { get; init; }
        public double FuelKg { get; private set; } = 100;
        public List<AarBridgeRequest> Requests { get; } = [];
        /// <summary>Loses this many answers per action. A negative number first answers that many requests and then loses one.</summary>
        public Dictionary<string, int> LostAnswers { get; } = [];

        public Task<AarBridgeResponse> SendAsync(AarBridgeRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            AarBridgeOperation? operation = null;
            if (request.Action == "APPLY_FUEL_DELTA")
            {
                if (ClosesOnWrite)
                {
                    IsConnected = false;
                    return Task.FromException<AarBridgeResponse>(new IOException("closed"));
                }
                if (request.OperationId is null || _operations.TryAdd(request.OperationId, request.DeltaKg!.Value))
                    FuelKg += IgnoresWrites ? 0 : request.DeltaKg!.Value;
                if (request.OperationId is not null) operation = new AarBridgeOperation { OperationId = request.OperationId, State = "Running" };
            }
            else if (request.Action == "GET_OPERATION")
                operation = new AarBridgeOperation { OperationId = request.OperationId, State = !ForgetsOperations && _operations.ContainsKey(request.OperationId!) ? "Completed" : "Unknown" };

            if (LostAnswers.TryGetValue(request.Action, out var lost) && lost != 0)
            {
                LostAnswers[request.Action] = lost == -1 ? 1 : lost < 0 ? lost + 1 : lost - 1;
                if (lost > 0) return Task.FromException<AarBridgeResponse>(new TimeoutException());
            }
            return Task.FromResult(new AarBridgeResponse
            {
                RequestId = request.RequestId,
                Action = request.Action,
                ProtocolVersion = request.ProtocolVersion,
                MaxProtocolVersion = request.Action == "HELLO" ? MaxProtocolVersion : null,
                BridgeVersion = "1.2.0",
                Status = "Success",
                Operation = operation,
                Capabilities = ["fuel.read", "fuel.write"],
                Diagnostics = new AarBridgeDiagnostics { WriteMethods = ["aliases", "modern"] },
                FuelState = new AarBridgeFuelState
                {
                    SampledAtUtc = DateTimeOffset.UtcNow,
                    CurrentFuelKg = FuelKg,
                    CapacityKg = 1000,
                    FuelWeightPerGallonLb = 6.7,
                    Tanks = [new AarBridgeFuelTank { TankId = "tank-1", CurrentKg = FuelKg, CapacityKg = 1000, Writable = true }]
                }
            });
        }
    }
}
