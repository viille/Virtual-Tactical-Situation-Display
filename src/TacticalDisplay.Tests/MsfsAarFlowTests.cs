using System.Text;
using TacticalDisplay.App.Data;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class MsfsAarFlowTests
{
    [Fact]
    public async Task FuelFlowsOverTimeAndTheRequestExpires()
    {
        var bridge = new FlowBridge();
        var adapter = await ConnectAsync(bridge);

        var result = await adapter.ApplyFuelDeltaKgAsync(20, CancellationToken.None);

        Assert.Equal(AarFuelApplyStatus.Success, result.Status);
        Assert.Equal(20, result.AppliedKg, 2);
        var apply = Assert.Single(bridge.Requests, request => request.Action == "APPLY_FUEL_DELTA");
        Assert.Equal((2, 1000), (apply.ProtocolVersion, apply.DurationMs));
        Assert.InRange(DateTimeOffset.FromUnixTimeMilliseconds(apply.ExpiresAtUnixMs!.Value) - DateTimeOffset.UtcNow, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(35));
    }

    [Fact]
    public async Task TankOrderOfTheAircraftIsSentWithThePortion()
    {
        var bridge = new FlowBridge();
        var adapter = new MsfsAarFuelAdapter(bridge, tankPriorities: fuel => fuel.Tanks.ToDictionary(tank => tank.TankId, _ => 3));
        await adapter.ConnectAsync(CancellationToken.None);

        await adapter.ApplyFuelDeltaKgAsync(20, CancellationToken.None);

        Assert.Equal(new Dictionary<string, int> { ["tank-1"] = 3 }, Assert.Single(bridge.Requests, request => request.Action == "APPLY_FUEL_DELTA").TankPriorities);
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
        Assert.Equal((applies[0].OperationId, applies[0].ExpiresAtUnixMs), (applies[1].OperationId, applies[1].ExpiresAtUnixMs));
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

    [Fact]
    public async Task OtherWriteMethodIsTriedOnlyWhenTheBridgeRejectedTheFirst()
    {
        var bridge = new FlowBridge { WriteMethods = ["a32nx-native", "modern"], RejectsMethod = "a32nx-native" };
        var adapter = await ConnectAsync(bridge);

        var result = await adapter.ApplyFuelDeltaKgAsync(20, CancellationToken.None);

        Assert.Equal((AarFuelApplyStatus.Success, 120d), (result.Status, bridge.FuelKg));
        Assert.Equal(["a32nx-native", "modern"], bridge.Requests.Where(request => request.Action == "APPLY_FUEL_DELTA").Select(request => request.WriteMethod!));
    }

    [Fact]
    public async Task ReasonOfAWithdrawnWriteMethodIsShown()
    {
        var bridge = new FlowBridge();
        var adapter = await ConnectAsync(bridge);
        bridge.ReadOnlyReason = "unlimited fuel is switched on";

        await adapter.RefreshFuelStateAsync(CancellationToken.None);

        Assert.Equal(AarBridgeRuntimeState.ConnectedReadOnly, adapter.RuntimeState);
        Assert.StartsWith("unlimited fuel is switched on", adapter.Diagnostic);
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

    [Fact]
    public async Task CheckOfTheFuelLinkOnlyReads()
    {
        var bridge = new FlowBridge();
        var steps = await new MsfsAarFuelAdapter(bridge).CheckAsync(CancellationToken.None);

        Assert.Equal(["SimConnect.dll", "AAR Bridge", "Fuel in the aircraft"], steps.Select(step => step.Name));
        Assert.Contains("100 of 1000 kg", steps[2].Text);
        Assert.True(steps[2].IsOk);
        Assert.DoesNotContain(bridge.Requests, request => request.Action == "APPLY_FUEL_DELTA");
        Assert.Equal(100, bridge.FuelKg);
    }

    /// <summary>The window sees only the outermost feed, so each feed around another one must pass the check on.</summary>
    [Theory]
    [InlineData(typeof(AarFuelAdapterFeed))]
    [InlineData(typeof(VatsimCallsignTrafficFeed))]
    [InlineData(typeof(TacticalLinkTrafficFusionFeed))]
    public void EveryFeedAroundAnotherOnePassesTheCheckOn(Type feed) => Assert.True(typeof(IFuelLinkSource).IsAssignableFrom(feed));

    /// <summary>The two faults of 2027-01-01, and the usual ones.</summary>
    [Theory]
    [InlineData("old library", 0, "cannot reach the AAR Bridge")]
    [InlineData("no simulator", 0, "MSFS is not connected")]
    [InlineData("silent bridge", 1, "It does not answer")]
    [InlineData("no unit", 2, "unit is unavailable: FUEL WEIGHT PER GALLON")]
    [InlineData("read only", 2, "unlimited fuel is switched on")]
    public async Task CheckOfTheFuelLinkNamesTheFaultAndStopsThere(string fault, int faultyStep, string text)
    {
        var bridge = new FlowBridge
        {
            Library = new("1.0", fault != "old library"),
            FuelReadDiagnostic = fault == "no unit" ? "unit is unavailable: FUEL WEIGHT PER GALLON" : null,
            ReadOnlyReason = fault == "read only" ? "unlimited fuel is switched on" : null
        };
        if (fault == "no simulator") bridge.Close();
        if (fault == "silent bridge") bridge.LostAnswers["HELLO"] = 99;

        var steps = await new MsfsAarFuelAdapter(bridge).CheckAsync(CancellationToken.None);

        Assert.Equal(3, steps.Count);
        Assert.False(steps[faultyStep].IsOk);
        Assert.Contains(text, steps[faultyStep].Text);
        Assert.All(steps.Skip(faultyStep + 1), step => Assert.Null(step.IsOk));
        Assert.DoesNotContain(bridge.Requests, request => request.Action == "APPLY_FUEL_DELTA");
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
        public SimConnectLibrary? Library { get; init; }
        public string? FuelReadDiagnostic { get; init; }
        public void Close() => IsConnected = false;
        public string[] WriteMethods { get; init; } = ["modern"];
        public string? RejectsMethod { get; init; }
        public string? ReadOnlyReason { get; set; }
        public bool ForgetsOperations { get; init; }
        public bool ClosesOnWrite { get; init; }
        public double FuelKg { get; private set; } = 100;
        public List<AarBridgeRequest> Requests { get; } = [];
        /// <summary>Loses this many answers per action.</summary>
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
                if (request.WriteMethod == RejectsMethod)
                    return Task.FromResult(new AarBridgeResponse { RequestId = request.RequestId, Action = request.Action, ProtocolVersion = 2, Status = "Failed" });
                if (_operations.TryAdd(request.OperationId!, request.DeltaKg!.Value)) FuelKg += request.DeltaKg.Value;
                operation = new AarBridgeOperation { OperationId = request.OperationId, State = "Running" };
            }
            else if (request.Action == "GET_OPERATION")
                operation = new AarBridgeOperation { OperationId = request.OperationId, State = !ForgetsOperations && _operations.ContainsKey(request.OperationId!) ? "Completed" : "Unknown" };

            if (LostAnswers.TryGetValue(request.Action, out var lost) && lost > 0)
            {
                LostAnswers[request.Action] = lost - 1;
                return Task.FromException<AarBridgeResponse>(new TimeoutException());
            }
            return Task.FromResult(new AarBridgeResponse
            {
                RequestId = request.RequestId,
                Action = request.Action,
                ProtocolVersion = request.ProtocolVersion,
                BridgeVersion = "1.2.0",
                Status = "Success",
                Operation = operation,
                Capabilities = FuelReadDiagnostic is null ? ["fuel.read", "fuel.write"] : [],
                Diagnostics = new AarBridgeDiagnostics { WriteMethods = ReadOnlyReason is null ? WriteMethods : [], FuelReadOnlyReason = ReadOnlyReason, FuelReadDiagnostic = FuelReadDiagnostic },
                FuelState = new AarBridgeFuelState
                {
                    SampledAtUtc = DateTimeOffset.UtcNow,
                    CurrentFuelKg = FuelKg,
                    CapacityKg = 1000,
                    FuelWeightPerGallonLb = 6.7,
                    Tanks = [new AarBridgeFuelTank { TankId = "tank-1", CurrentKg = FuelKg, CapacityKg = 1000 }]
                }
            });
        }
    }
}
