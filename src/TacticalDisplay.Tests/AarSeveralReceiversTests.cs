using System.Reflection;
using System.Text.Json;
using TacticalDisplay.App.Services;
using TacticalDisplay.App.TacticalLink;
using TacticalDisplay.App.ViewModels;
using TacticalDisplay.Core.Formatting;
using TacticalDisplay.Core.Models;
using TacticalLink.Server.Aar;
using TacticalLink.Server.Modules;
using Xunit;

namespace TacticalDisplay.Tests;

/// <summary>One tanker with several receivers, flown second by second with simulated aircraft that report and write their fuel.</summary>
public sealed class AarSeveralReceiversTests
{
    private const double Left = -19, Middle = 0, Right = 19;

    [Fact]
    public async Task TheServerLogNamesTheRefuelingAndNoOne()
    {
        var fleet = await Fleet.CreateAsync();
        var first = await fleet.StartRefuelingAsync("hornet1", 600, Left);
        var second = await fleet.AcceptAsync("hornet2", 600);
        await fleet.FlyAsync(5);
        await Assert.ThrowsAnyAsync<Exception>(() => fleet.SendAsync("tanker", "START_TRANSFER", new { operationId = second }, second));
        await fleet.SendAsync("tanker", "DISCONNECT", new { operationId = first }, first);
        await fleet.FlyAsync(5);

        // Both apps work the number out from the same operation id.
        var number = RefuelingNumber.From(first);
        Assert.Equal(6, number.Length);
        Assert.NotEqual(number, RefuelingNumber.From(second));
        var lines = fleet.Log.Where(line => line.Contains($"\"refueling\":\"{number}\"")).ToArray();
        foreach (var expected in new[] { "\"step\":\"REQUEST_ACCEPTED\"", "\"step\":\"REFUELING_STARTED\"", "\"step\":\"OPERATION_COMPLETE\"", "\"aircraft\":\"tanker\"", "\"aircraft\":\"receiver\"" })
            Assert.Contains(lines, line => line.Contains(expected));
        Assert.Contains(fleet.Log, line => line.Contains("aar_refused") && line.Contains(RefuelingNumber.From(second)) && line.Contains("START_TRANSFER"));
        Assert.DoesNotContain(fleet.Log, line => line.Contains("hornet", StringComparison.OrdinalIgnoreCase) || line.Contains("user-"));
    }

    [Fact]
    public async Task ThePanelShowsEveryReceiverAndSaysWhomEachButtonIsFor()
    {
        var fleet = await Fleet.CreateAsync();
        await fleet.StartRefuelingAsync("hornet1", 600, Left);
        fleet.Position["hornet2"] = Right;
        var second = await fleet.AcceptAsync("hornet2", 600);
        await fleet.ClearAsync(second);
        await fleet.FlyAsync(2);
        await fleet.RequestAsync("falcon1", 700);
        await fleet.RequestAsync("hornet3", 500);

        using var view = new PanelView(fleet, "tanker");
        var panel = view.Panel;
        Assert.Equal(["LEFT HORNET1|FUEL FLOW|True", "BOOM ---|HOSES IN USE|False", "CENTER ---|HOSES IN USE|False", "RIGHT HORNET2|CONTACT|False"],
            panel.Stations.Select(item => $"{item.Name}|{item.Detail}|{item.IsSelected}"));
        Assert.True(view.Aar.Stations[3].NeedsTanker);
        Assert.Equal(("STOP FUEL HORNET1", "LEFT HOSE", "BREAK AWAY - ALL", "BREAK AWAY HORNET1"), (panel.StepText, panel.StationText, panel.BreakawayText, panel.BreakawayOneText));
        Assert.Equal(("QUEUE 2 · 1200 KG", "HAS TO WAIT", 2), (panel.QueueTitle, panel.AcceptText, panel.Queue.Count));
        Assert.False(view.Aar.CanAcceptRequest);

        var first = panel.OperationId;
        Assert.Null(WebAarPanel.Execute(view.Aar, "select-station:Right:" + second));
        Assert.Equal(second, view.Panel.OperationId);
        Assert.Equal(("RIGHT HOSE", "HORNET2"), (view.Panel.StationText, view.Panel.PartnerTitle));
        Assert.EndsWith(" HORNET2", view.Panel.StepText);
        // A late tap on the tablet was for the other receiver.
        Assert.Equal(WebAarPanel.Changed, WebAarPanel.Execute(view.Aar, $"disconnect:{first}:DISCONNECT HORNET1"));
        Assert.Equal(WebAarPanel.Changed, WebAarPanel.Execute(view.Aar, $"step:{first}:STOP FUEL HORNET1"));
        Assert.Equal(WebAarPanel.Changed, WebAarPanel.Execute(view.Aar, $"set-plan:{first}:"));
        Assert.Null(WebAarPanel.Execute(view.Aar, $"set-plan:{second}:"));
    }

    /// <summary>These buttons say the same for each receiver, so only the id tells whom a late tap was for.</summary>
    [Fact]
    public async Task ALateTapIsNotForTheReceiverThatIsShownNow()
    {
        var fleet = await Fleet.CreateAsync();
        var first = await fleet.AcceptAsync("hornet1", 600);
        var second = await fleet.AcceptAsync("hornet2", 600);
        using var view = new PanelView(fleet, "tanker");
        var tapped = view.Panel;
        Assert.Equal((first, first, first), (tapped.OperationId, tapped.NextOperationId, tapped.StepId));
        string[] Commands(string id) => [$"operation-mode:{id}:{tapped.ModeText}", $"set-plan:{id}:", $"return-next:{id}:{tapped.BackToQueueText}"];

        Assert.Null(WebAarPanel.Execute(view.Aar, "select-station:Right:" + second));
        Assert.Equal((tapped.ModeText, tapped.BackToQueueText), (view.Panel.ModeText, view.Panel.BackToQueueText));
        Assert.All(Commands(first), command => Assert.Equal(WebAarPanel.Changed, WebAarPanel.Execute(view.Aar, command)));
        Assert.All(Commands(second), command => Assert.Null(WebAarPanel.Execute(view.Aar, command)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheMapMarksEachReceiverWithItsHose(bool severalReceivers)
    {
        var fleet = await Fleet.CreateAsync(severalReceivers: severalReceivers);
        await fleet.AcceptAsync("hornet1", 600);
        if (severalReceivers) await fleet.AcceptAsync("hornet2", 600);
        using var view = new PanelView(fleet, "tanker", own: new OwnshipState("own", 60, 25, 20000, 300, 280, DateTimeOffset.UtcNow));
        Assert.Equal(severalReceivers ? ["L 210", "R 30"] : [], view.Panel.Marks.Select(mark => $"{mark.Letter} {mark.DirectionDeg:0}"));
        Assert.All(view.Panel.Marks, mark => Assert.InRange(mark.At.LatitudeDeg, 59.9, 60.1));
        using var receiver = new PanelView(fleet, "hornet1", own: new OwnshipState("own", 60, 25, 20000, 300, 280, DateTimeOffset.UtcNow));
        Assert.Empty(receiver.Panel.Marks);
    }

    [Fact]
    public async Task TheTankerCallsTheNextOneToAFreeHose()
    {
        var fleet = await Fleet.CreateAsync();
        await fleet.RequestAsync("hornet1", 500);
        using (var view = new PanelView(fleet, "tanker", refresh: true))
        {
            Assert.Equal(("CALL HORNET1 TO LEFT", "CALL TO LEFT", "BREAK AWAY", false), (view.Panel.StepText, view.Panel.AcceptText, view.Panel.BreakawayText, view.Panel.CanBreakaway));
            Assert.Equal(["CALL HORNET1", "", "CALL HORNET1", "CALL HORNET1"], view.Panel.Stations.Select(item => item.Detail)); // a probe does not fit the boom
            Assert.Equal(WebAarPanel.Changed, WebAarPanel.Execute(view.Aar, "select-station:Right:another"));
        }

        await fleet.SendAsync("tanker", "ACCEPT_REQUEST", new { requestId = fleet.Requests["hornet1"] });
        await fleet.RequestAsync("falcon1", 500);
        await fleet.RequestAsync("hornet2", 500);
        using (var view = new PanelView(fleet, "tanker"))
        {
            Assert.Equal(("CLEAR ASTERN HORNET1", "MOVE TO RIGHT", true), (view.Panel.StepText, view.Panel.MoveStationText, view.Panel.HasNext));
            Assert.Equal("HAS TO WAIT", view.Panel.AcceptText); // the boom is not used with a hose
            Assert.Equal("CALL HORNET2", view.Aar.Stations[3].Status); // the first one in the queue that fits
            Assert.Null(WebAarPanel.Execute(view.Aar, "select-request:" + fleet.Requests["hornet2"]));
            Assert.Equal("CALL TO RIGHT", view.Panel.AcceptText);
        }
    }

    [Fact]
    public async Task AWaitingReceiverSeesItsPlaceAndWhoIsAtTheTanker()
    {
        var fleet = await Fleet.CreateAsync();
        await fleet.StartRefuelingAsync("hornet1", 600, Left);
        await fleet.RequestAsync("falcon1", 700);
        await fleet.RequestAsync("hornet3", 500);
        await fleet.FlyAsync(1);
        using (var view = new PanelView(fleet, "hornet3"))
        {
            Assert.Equal("NUMBER 2 IN THE QUEUE", view.Panel.Title);
            Assert.Equal("Wait at Echelon Left\nLEFT HOSE: HORNET1, FUEL FLOW", view.Panel.Detail);
            Assert.Equal("CANCEL REQUEST", view.Panel.StepText);
        }

        await fleet.SendAsync("tanker", "ACCEPT_REQUEST", new { requestId = fleet.Requests["hornet3"] });
        using (var view = new PanelView(fleet, "hornet3"))
            Assert.Equal(("GO ECHELON LEFT", "RIGHT HOSE", "DISCONNECT", "BREAK AWAY"), (view.Panel.Title, view.Panel.StationText, view.Panel.StepText, view.Panel.BreakawayText));
    }

    [Fact]
    public async Task WithoutTheSwitchThePanelIsAsBefore()
    {
        var fleet = await Fleet.CreateAsync(severalReceivers: false);
        await fleet.AcceptAsync("hornet1", 600);
        await fleet.RequestAsync("hornet2", 700);
        using var view = new PanelView(fleet, "tanker");
        Assert.Single(view.Panel.Queue);
        Assert.Empty(view.Panel.Stations);
        Assert.Equal(("CLEAR ASTERN", "ACCEPT", "BREAK AWAY", "DISCONNECT", ""), (view.Panel.StepText, view.Panel.AcceptText, view.Panel.BreakawayText, view.Panel.DisconnectText, view.Panel.StationText));
        Assert.False(view.Aar.ShowStations);
    }

    /// <summary>The app of one crew, with everything that the server has sent to it.</summary>
    private sealed class PanelView : IDisposable
    {
        private readonly TacticalLinkClient _link = new(null!);
        private readonly AarClient _client;
        private readonly AarFuelTransferCoordinator _fuel;

        public PanelView(Fleet fleet, string id, bool refresh = false, OwnshipState? own = null)
        {
            if (refresh) fleet.SendAsync(id, "GET_STATE", new { }).GetAwaiter().GetResult();
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(TacticalLinkClient).GetField("_participantId", hidden)!.SetValue(_link, id);
            if (id == "tanker") typeof(TacticalLinkClient).GetField("_localOperationalStates", hidden)!.SetValue(_link, new Dictionary<string, string> { ["tankerAvailability"] = fleet.Availability });
            _client = new AarClient(_link, CancellationToken.None);
            _fuel = new AarFuelTransferCoordinator(_client, () => null, () => 0, CancellationToken.None);
            foreach (var other in fleet.Position.Keys.Where(other => other != id))
                _link.HandleMessage(JsonSerializer.Serialize(new
                {
                    protocolVersion = 1,
                    type = "PEER_ENTER",
                    participantId = other,
                    callsign = other.ToUpperInvariant(),
                    aircraftType = "F18",
                    capabilities = new[] { "aar.receiver" },
                    operationalStates = new Dictionary<string, string>(),
                    telemetry = new { sequence = 1, sampleTimestampUtc = DateTimeOffset.UtcNow, latitudeDeg = 60, longitudeDeg = 25, altitudeFt = 19900, headingDeg = 300, groundTrackDeg = 300, speedKt = 280 }
                }));
            var sequence = 0;
            foreach (var (kind, operationId, revision, payload) in fleet.EventsFor(id))
                _link.HandleMessage(JsonSerializer.Serialize(new { protocolVersion = 1, type = "MODULE_EVENT", module = "aar", moduleProtocolVersion = 1, transportSequence = ++sequence, kind, operationId, operationRevision = revision, payload }));
            Aar = new AarViewModel(_client, _fuel, _link, new TacticalDisplaySettings(), () => null, () => [], () => own, () => id == "tanker", () => id != "tanker", () => true, () => { }, CancellationToken.None);
            Aar.NotifyContextChanged();
        }

        public AarViewModel Aar { get; }
        public WebAarPanel Panel => WebAarPanel.Create(Aar);

        public void Dispose()
        {
            Aar.Dispose();
            _fuel.Dispose();
            _client.Dispose();
        }
    }

    [Fact]
    public async Task TwoReceiversTakeFuelAtTheSameTime()
    {
        var fleet = await Fleet.CreateAsync(tankerFuelKg: 20_000);
        var first = await fleet.StartRefuelingAsync("hornet1", 600, Left);
        var second = await fleet.StartRefuelingAsync("hornet2", 600, Right);
        Assert.Equal("Left", fleet.Station(first));
        Assert.Equal("Right", fleet.Station(second));

        await fleet.FlyAsync(20);
        // 20 kg/s for each of them, although the tanker writes one portion at a time.
        // The first one also took fuel while the second one made contact.
        Assert.InRange(fleet.Fuel("hornet1") - 1000, 360, 450);
        Assert.InRange(fleet.Fuel("hornet2") - 1000, 340, 420);
        Assert.Equal(1, fleet.MostOpenTankerWrites);

        await fleet.FlyAsync(20);
        Assert.Equal(1600, fleet.Fuel("hornet1"), 1);
        Assert.Equal(1600, fleet.Fuel("hornet2"), 1);
        Assert.Equal(20_000 - 1200, fleet.Fuel("tanker"), 1);
    }

    [Fact]
    public async Task ASlowTankerSimulatorGivesBothTheFullRate()
    {
        var fleet = await Fleet.CreateAsync();
        fleet.TankerWriteTime = TimeSpan.FromSeconds(3);
        await fleet.StartRefuelingAsync("hornet1", 3000, Left);
        await fleet.StartRefuelingAsync("hornet2", 3000, Right);
        await fleet.FlyAsync(12);
        var (first, second) = (fleet.Fuel("hornet1"), fleet.Fuel("hornet2"));
        await fleet.FlyAsync(60);
        Assert.InRange(fleet.Fuel("hornet1") - first, 1000, 1330);
        Assert.InRange(fleet.Fuel("hornet2") - second, 1000, 1330);
        Assert.Equal(1, fleet.MostOpenTankerWrites);
    }

    [Fact]
    public async Task ABreakawayDuringAWriteIsCountedBeforeTheOtherContinues()
    {
        var fleet = await Fleet.CreateAsync();
        fleet.TankerWriteTime = TimeSpan.FromSeconds(3);
        var first = await fleet.StartRefuelingAsync("hornet1", 900, Left);
        await fleet.StartRefuelingAsync("hornet2", 900, Right);
        while (!fleet.IsTankerWriting(first)) await fleet.FlyAsync(1);
        await fleet.SendAsync("hornet1", "BREAKAWAY", new { }, first);
        await fleet.FlyAsync(80);
        Assert.Equal(1900, fleet.Fuel("hornet2"), 1);
        Assert.Equal(1, fleet.MostOpenTankerWrites);
        // Everything that left the tanker is in one of the two receivers.
        Assert.Equal(20_000 - fleet.Fuel("tanker"), fleet.Fuel("hornet1") - 1000 + 900, 1);
    }

    [Fact]
    public async Task TheBoomIsUsedAloneAndTheHosesAreTheSameForEveryone()
    {
        var fleet = await Fleet.CreateAsync();
        var left = await fleet.AcceptAsync("hornet1", 500);
        Assert.Contains("In use now: Left", await fleet.RefusedAsync("falcon1", 500));
        var right = await fleet.AcceptAsync("hornet2", 500);
        Assert.Contains("has to wait", await fleet.RefusedAsync("hornet3", 500));
        Assert.Equal(["Left:InUse", "Boom:Blocked", "Center:Blocked", "Right:InUse"], await fleet.StationsAsync());

        await fleet.SendAsync("tanker", "DISCONNECT", new { }, left);
        Assert.Contains("In use now: Right", await fleet.ErrorAsync("ACCEPT_REQUEST", new { requestId = fleet.Requests["falcon1"] }));
        await fleet.SendAsync("tanker", "DISCONNECT", new { }, right);
        var boom = (await fleet.SendAsync("tanker", "ACCEPT_REQUEST", new { requestId = fleet.Requests["falcon1"] })).GetProperty("operationId").GetString()!;
        Assert.Equal("Boom", fleet.Station(boom));
        Assert.Contains("In use now: Boom", await fleet.ErrorAsync("ACCEPT_REQUEST", new { requestId = fleet.Requests["hornet3"] }));
        Assert.Contains("cannot use this station", await fleet.ErrorAsync("SET_STATION", new { station = "Left" }, boom));
    }

    [Fact]
    public async Task ThereIsNoContactBehindTheWrongHose()
    {
        var fleet = await Fleet.CreateAsync();
        var operation = await fleet.AcceptAsync("hornet1", 500, "Right");
        await fleet.ClearAsync(operation);
        foreach (var position in new[] { Left, Middle })
        {
            fleet.Position["hornet1"] = position;
            await fleet.FlyAsync(3);
            Assert.Equal("ClearedContact", fleet.State(operation));
        }
        fleet.Position["hornet1"] = Right;
        await fleet.FlyAsync(3);
        Assert.Equal("Contact", fleet.State(operation));
    }

    [Fact]
    public async Task TogetherTheyNeverTakeTheReserve()
    {
        var fleet = await Fleet.CreateAsync(tankerFuelKg: 3000, reserveKg: 2000);
        var first = await fleet.StartRefuelingAsync("hornet1", 500, Left);
        var second = await fleet.StartRefuelingAsync("hornet2", 500, Right);
        fleet.TankerBurnKgPerSecond = 5;
        await fleet.FlyAsync(60);

        Assert.All([first, second], operation => Assert.Equal("Contact", fleet.State(operation)));
        // Only the engines of the tanker may go below the reserve after the flow has ended.
        Assert.True(3000 - fleet.GivenKg - fleet.BurnedAtLastPortionKg >= 2000, $"given {fleet.GivenKg}, burned {fleet.BurnedAtLastPortionKg}");
        Assert.True(fleet.GivenKg > 700, $"given {fleet.GivenKg}");
    }

    [Fact]
    public async Task ALostReceiverDoesNotStopTheOther()
    {
        var fleet = await Fleet.CreateAsync();
        var lost = await fleet.StartRefuelingAsync("hornet1", 900, Left);
        var other = await fleet.StartRefuelingAsync("hornet2", 900, Right);
        await fleet.FlyAsync(5);
        fleet.Disconnect("hornet1");
        var before = fleet.Fuel("hornet2");
        for (var second = 0; second < 20; second++)
        {
            await fleet.FlyAsync(1);
            Assert.Equal("Refueling", fleet.State(other));
        }
        Assert.InRange(fleet.Fuel("hornet2") - before, 300, 440);
        Assert.Equal("Suspended", fleet.State(lost));
        await fleet.FlyAsync(41);
        Assert.Equal("Failed", fleet.State(lost));
        Assert.Equal("Busy", fleet.Availability);
    }

    [Fact]
    public async Task ALostTankerContinuesWithBothByItself()
    {
        var fleet = await Fleet.CreateAsync();
        var first = await fleet.StartRefuelingAsync("hornet1", 900, Left);
        var second = await fleet.StartRefuelingAsync("hornet2", 900, Right);
        await fleet.FlyAsync(8);
        fleet.Disconnect("tanker");
        Assert.All([first, second], operation => Assert.Equal("Suspended", fleet.State(operation)));
        await fleet.FlyAsync(45);
        Assert.All([first, second], operation => Assert.Equal("Suspended", fleet.State(operation)));
        fleet.Reconnect("tanker");
        await fleet.FlyAsync(2);
        Assert.All([first, second], operation => Assert.Equal("Accepted", fleet.State(operation)));
        Assert.Equal("Busy", fleet.Availability);
        Assert.Equal(["Left:InUse", "Boom:Blocked", "Center:Blocked", "Right:InUse"], await fleet.StationsAsync());
        foreach (var operation in new[] { first, second }) await fleet.ClearAsync(operation);
        await fleet.FlyAsync(2);
        foreach (var operation in new[] { first, second }) await fleet.SendAsync("tanker", "START_TRANSFER", new { }, operation);
        await fleet.FlyAsync(60);
        Assert.Equal(1900, fleet.Fuel("hornet1"), 1);
        Assert.Equal(1900, fleet.Fuel("hornet2"), 1);
        Assert.Equal(20_000 - 1800, fleet.Fuel("tanker"), 1);
    }

    [Fact]
    public async Task AWriteThatWasOpenWhenTheConnectionWasLostIsCountedBeforeItContinues()
    {
        var fleet = await Fleet.CreateAsync();
        fleet.TankerWriteTime = TimeSpan.FromSeconds(4);
        var operation = await fleet.StartRefuelingAsync("hornet1", 900, Left);
        while (!fleet.IsTankerWriting(operation)) await fleet.FlyAsync(1);
        fleet.Disconnect("tanker");
        fleet.Reconnect("tanker");
        await fleet.FlyAsync(1);
        // Both crews are back, but the simulator of the tanker is still writing.
        Assert.True(fleet.IsTankerWriting(operation));
        Assert.Equal("Suspended", fleet.State(operation));
        Assert.Contains("still being counted", await fleet.ErrorAsync("RECONCILE", new { }, operation));
        await fleet.FlyAsync(6);
        Assert.Equal("Accepted", fleet.State(operation));
        await fleet.ClearAsync(operation);
        await fleet.FlyAsync(2);
        await fleet.SendAsync("tanker", "START_TRANSFER", new { }, operation);
        await fleet.FlyAsync(80);
        Assert.Equal(1900, fleet.Fuel("hornet1"), 1);
        Assert.Equal(20_000 - 900, fleet.Fuel("tanker"), 1);
    }

    [Fact]
    public async Task ALostRequestKeepsItsPlaceForAMinute()
    {
        var fleet = await Fleet.CreateAsync();
        await fleet.RequestAsync("hornet1", 100);
        await fleet.RequestAsync("hornet2", 100);
        fleet.Disconnect("hornet1");
        await fleet.FlyAsync(50);
        fleet.Reconnect("hornet1");
        await fleet.FlyAsync(20);
        Assert.Equal([fleet.Requests["hornet1"], fleet.Requests["hornet2"]], await fleet.QueueAsync());
        fleet.Disconnect("hornet1");
        await fleet.FlyAsync(61);
        Assert.Equal([fleet.Requests["hornet2"]], await fleet.QueueAsync());
    }

    [Fact]
    public async Task TheNextReceiverMovesUpWhenItReturnsAfterTheFirstHasLeft()
    {
        var fleet = await Fleet.CreateAsync(severalReceivers: false);
        var first = await fleet.AcceptAsync("hornet1", 100);
        var next = await fleet.AcceptAsync("hornet2", 100);
        fleet.Disconnect("hornet2");
        await fleet.SendAsync("tanker", "DISCONNECT", new { }, first);
        fleet.Reconnect("hornet2");
        await fleet.FlyAsync(2);
        await fleet.SendAsync("tanker", "CLEAR_ASTERN", new { }, next);
        Assert.Equal("Astern", fleet.State(next));
    }

    [Fact]
    public async Task BreakAwayForAllKeepsTheQueue()
    {
        var fleet = await Fleet.CreateAsync();
        var refueling = await fleet.StartRefuelingAsync("hornet1", 900, Left);
        var called = await fleet.AcceptAsync("hornet2", 900);
        await fleet.RequestAsync("hornet3", 500);
        await fleet.FlyAsync(3);
        await fleet.SendAsync("tanker", "BREAKAWAY", new { all = true });

        Assert.Equal("Breakaway", fleet.State(refueling));
        Assert.Equal("Accepted", fleet.State(called));
        Assert.Equal("BREAKAWAY", fleet.LastKind("hornet1"));
        Assert.Equal([fleet.Requests["hornet3"]], await fleet.QueueAsync());
        Assert.Equal("Busy", fleet.Availability);
    }

    [Fact]
    public async Task ABreakawayOfOneReceiverLeavesTheOther()
    {
        var fleet = await Fleet.CreateAsync();
        var first = await fleet.StartRefuelingAsync("hornet1", 900, Left);
        var second = await fleet.StartRefuelingAsync("hornet2", 900, Right);
        await fleet.FlyAsync(3);
        await fleet.SendAsync("hornet1", "BREAKAWAY", new { }, first);
        await fleet.FlyAsync(3);
        Assert.Equal("Breakaway", fleet.State(first));
        Assert.Equal("Refueling", fleet.State(second));
    }

    [Fact]
    public async Task TwentyReceiversWaitAndTheTankerChangesTheirOrder()
    {
        var fleet = await Fleet.CreateAsync(hornets: 22);
        await fleet.AcceptAsync("hornet1", 100);
        await fleet.AcceptAsync("hornet2", 100);
        for (var number = 3; number <= 22; number++) await fleet.RequestAsync("hornet" + number, 100);
        await fleet.FlyAsync(1);
        Assert.Equal((20, 20), fleet.QueuePosition("hornet22"));

        await fleet.SendAsync("tanker", "MOVE_QUEUE_ENTRY", new { requestId = fleet.Requests["hornet22"], position = 0 });
        await fleet.SendAsync("tanker", "MOVE_QUEUE_ENTRY", new { requestId = fleet.Requests["hornet3"], position = 15 });
        await fleet.FlyAsync(1);
        Assert.Equal((1, 20), fleet.QueuePosition("hornet22"));
        Assert.Equal((16, 20), fleet.QueuePosition("hornet3"));
        var queue = await fleet.QueueAsync();
        Assert.Equal(20, queue.Length);
        Assert.Equal(fleet.Requests["hornet22"], queue[0]);

        var told = fleet.EventCount("QUEUE_POSITION");
        await fleet.FlyAsync(3);
        Assert.Equal(told, fleet.EventCount("QUEUE_POSITION"));
    }

    [Fact]
    public async Task ACalledReceiverCanGoBackToTheFrontOfTheQueue()
    {
        var fleet = await Fleet.CreateAsync();
        var called = await fleet.AcceptAsync("hornet1", 100);
        await fleet.RequestAsync("hornet2", 100);
        await fleet.SendAsync("tanker", "RETURN_TO_PENDING", new { position = 0 }, called);
        Assert.Equal([fleet.Requests["hornet1"], fleet.Requests["hornet2"]], await fleet.QueueAsync());
        Assert.Equal("Available", fleet.Availability);
    }

    [Fact]
    public async Task ATankerWithoutAFittingSystemRefusesTheRequest()
    {
        var fleet = await Fleet.CreateAsync(tankerMethods: ["WingDrogue"]);
        Assert.Contains("no boom or hose that fits", await fleet.ErrorAsync("REQUEST_REFUEL", new { tankerParticipantId = "tanker", full = false, requestedKg = 100 }, sender: "falcon1"));
    }

    [Fact]
    public async Task AnOlderTankerAppKeepsOneActiveAndOneNextReceiver()
    {
        var fleet = await Fleet.CreateAsync(severalReceivers: false);
        var first = await fleet.AcceptAsync("hornet1", 100);
        var next = await fleet.AcceptAsync("falcon1", 100);
        Assert.Contains("CommittedNext slot is occupied", await fleet.RefusedAsync("hornet2", 100));
        Assert.Null(fleet.Station(first));
        await fleet.FlyAsync(1);
        Assert.Equal(0, fleet.EventCount("QUEUE_POSITION"));
        await fleet.SendAsync("tanker", "DISCONNECT", new { }, first);
        await fleet.SendAsync("tanker", "CLEAR_ASTERN", new { }, next);
        Assert.Equal("Astern", fleet.State(next));
    }

    [Theory]
    [InlineData("Left", new string[0], true)]
    [InlineData("Left", new[] { "Right" }, true)]
    [InlineData("Left", new[] { "Left" }, false)]
    [InlineData("Boom", new[] { "Left" }, false)]
    [InlineData("Center", new[] { "Boom" }, false)]
    [InlineData("Right", new[] { "Boom" }, false)]
    public void OnlyTheTwoWingHosesAreUsedTogether(string station, string[] occupied, bool expected) =>
        Assert.Equal(expected, AarStations.CanUse(station, occupied));

    private sealed class Fleet
    {
        private readonly TestClock _clock = new();
        private readonly Dictionary<string, AarPeerSnapshot> _peers = [];
        private readonly Dictionary<string, double> _fuel = [];
        private readonly Dictionary<string, Dictionary<string, double>> _applied = [];
        private readonly Dictionary<string, (string? Station, string State)> _operations = [];
        private readonly List<(string Recipient, string Kind, string? OperationId, long? Revision, JsonElement Payload)> _events = [];
        private readonly List<(string Recipient, string OperationId, long Revision, JsonElement Payload, DateTimeOffset Done)> _proposals = [];
        private readonly AarModuleHandler _handler;
        private readonly ModuleRouter _router;
        private readonly HashSet<string> _offline = [];
        private int _nextId;
        private double _burnedKg;

        public Dictionary<string, double> Position { get; } = [];
        public Dictionary<string, string> Requests { get; } = [];
        public List<string> Log { get; } = [];
        public int MostOpenTankerWrites { get; private set; }
        public double GivenKg { get; private set; }
        public double BurnedAtLastPortionKg { get; private set; }
        public double TankerBurnKgPerSecond { get; set; }
        public TimeSpan TankerWriteTime { get; set; }
        public string Availability { get; private set; } = "";

        private Fleet(string[] tankerMethods, int hornets)
        {
            AarAircraftProfile[] profiles =
            [
                new("mrtt", "MRTT", ["A332"], true, true, false, tankerMethods.Select(method => new AarTankerSystem(method, method == "Boom" ? 60 : 20, "confirmed_aircraft_specific_value", [])).ToArray(), [], [], null, ""),
                new("hornet", "Hornet", ["F18"], true, false, true, [], [new("Probe", 20, "confirmed_aircraft_specific_value", [])], [], null, ""),
                new("falcon", "Falcon", ["F16"], true, false, true, [], [new("BoomReceptacle", 20, "confirmed_aircraft_specific_value", [])], [], null, "")
            ];
            _handler = new AarModuleHandler(new Registry(profiles), timeProvider: _clock, contactConfiguration: new AarContactConfiguration(
                CaptureDebounce: TimeSpan.Zero, ReleaseDebounce: TimeSpan.Zero, MaximumPoseAge: TimeSpan.FromSeconds(2), MaximumAlignmentGap: TimeSpan.FromSeconds(2)))
            {
                Log = Log.Add
            };
            _handler.EventReady += item => Receive(item.ParticipantId, item.Kind, item.OperationId, item.OperationRevision, JsonSerializer.SerializeToElement(item.Payload));
            _handler.OperationalStateChangeRequested += change => Availability = change.Value;
            _router = new ModuleRouter([_handler]);
            Add("tanker", "A332", "aar.tanker");
            for (var number = 1; number <= hornets; number++) Add("hornet" + number, "F18", "aar.receiver");
            Add("falcon1", "F16", "aar.receiver");
        }

        public static async Task<Fleet> CreateAsync(double tankerFuelKg = 20_000, double reserveKg = 2000, bool severalReceivers = true, string[]? tankerMethods = null, int hornets = 3)
        {
            var fleet = new Fleet(tankerMethods ?? ["Boom", "CenterlineDrogue", "WingDrogue"], hornets);
            fleet._fuel["tanker"] = tankerFuelKg;
            await fleet.ReportAsync();
            await fleet.SendAsync("tanker", "JOIN_AS_TANKER", severalReceivers ? new { severalReceivers = true } : new { });
            await fleet.SendAsync("tanker", "SET_PROTECTED_RESERVE", new { protectedReserveKg = reserveKg });
            await fleet.SendAsync("tanker", "SET_TANKER_AVAILABILITY", new { availability = "Available" });
            return fleet;
        }

        private void Add(string id, string type, string capability)
        {
            _peers[id] = new(id, "user-" + id, "100" + _peers.Count, id.ToUpperInvariant(), type, true, "instance-" + id, 1, new HashSet<string>([capability]), new Dictionary<string, string>(), Telemetry());
            _fuel[id] = 1000;
            _applied[id] = [];
            Position[id] = 0;
            _handler.OnParticipantConnected(_peers[id]);
        }

        public double Fuel(string id) => _fuel[id];
        public string State(string operationId) => _handler.OperationForTests(operationId)!.Value.State;
        public string? Station(string operationId) => _operations[operationId].Station;
        public bool IsTankerWriting(string operationId) => _proposals.Any(item => item.Recipient == "tanker" && item.OperationId == operationId);
        public (string Kind, string? OperationId, long? Revision, JsonElement Payload)[] EventsFor(string id) =>
            [.. _events.Where(item => item.Recipient == id && item.Kind != "TRANSFER_PROPOSAL").Select(item => (item.Kind, item.OperationId, item.Revision, item.Payload))];
        public string LastKind(string id) => _events.Last(item => item.Recipient == id).Kind;
        public int EventCount(string kind) => _events.Count(item => item.Kind == kind);

        public (int Position, int Count) QueuePosition(string id)
        {
            var payload = _events.Last(item => item.Recipient == id && item.Kind == "QUEUE_POSITION").Payload;
            return (payload.GetProperty("position").GetInt32(), payload.GetProperty("count").GetInt32());
        }

        public async Task RequestAsync(string receiver, double kg)
        {
            var reply = await SendAsync(receiver, "REQUEST_REFUEL", new { tankerParticipantId = "tanker", full = false, requestedKg = kg });
            Requests[receiver] = reply.GetProperty("requestId").GetString()!;
        }

        public async Task<string> AcceptAsync(string receiver, double kg, string? station = null)
        {
            await RequestAsync(receiver, kg);
            return (await SendAsync("tanker", "ACCEPT_REQUEST", new { requestId = Requests[receiver], station })).GetProperty("operationId").GetString()!;
        }

        public async Task<string> RefusedAsync(string receiver, double kg)
        {
            await RequestAsync(receiver, kg);
            return await ErrorAsync("ACCEPT_REQUEST", new { requestId = Requests[receiver] });
        }

        public async Task ClearAsync(string operationId)
        {
            await SendAsync("tanker", "CLEAR_ASTERN", new { }, operationId);
            await SendAsync("tanker", "CLEAR_CONTACT", new { }, operationId);
        }

        public async Task<string> StartRefuelingAsync(string receiver, double kg, double position)
        {
            Position[receiver] = position;
            var operation = await AcceptAsync(receiver, kg);
            await ClearAsync(operation);
            await FlyAsync(1);
            Assert.Equal("Contact", State(operation));
            await SendAsync("tanker", "START_TRANSFER", new { }, operation);
            return operation;
        }

        private async Task<JsonElement> QueueViewAsync() => (await SendAsync("tanker", "GET_STATE", new { })).GetProperty("queue");
        public async Task<string[]> QueueAsync() => [.. (await QueueViewAsync()).GetProperty("pending").EnumerateArray().Select(item => item.GetProperty("requestId").GetString()!)];
        public async Task<string[]> StationsAsync() => [.. (await QueueViewAsync()).GetProperty("stations").EnumerateArray().Select(item => $"{item.GetProperty("station").GetString()}:{item.GetProperty("state").GetString()}")];

        public void Disconnect(string id)
        {
            _offline.Add(id);
            _peers[id] = _peers[id] with { IsConnected = false };
            _handler.OnParticipantDisconnected("user-" + id, id, explicitDisconnect: false);
        }

        public void Reconnect(string id)
        {
            _offline.Remove(id);
            _peers[id] = _peers[id] with { IsConnected = true, ConnectionGeneration = _peers[id].ConnectionGeneration + 1 };
            _handler.OnParticipantConnected(_peers[id]);
        }

        /// <summary>Each quarter of a second: fuel and position reports, the server's own work, and the answers of the simulators.</summary>
        public async Task FlyAsync(int seconds)
        {
            for (var tick = 0; tick < seconds * 4; tick++)
            {
                _clock.Advance(TimeSpan.FromMilliseconds(250));
                _fuel["tanker"] -= TankerBurnKgPerSecond / 4;
                _burnedKg += TankerBurnKgPerSecond / 4;
                if (tick % 4 == 0) await ReportAsync();
                await SendPosesAsync();
                _handler.ProcessLifecycleTick();
                MostOpenTankerWrites = Math.Max(MostOpenTankerWrites, _proposals.Count(item => item.Recipient == "tanker"));
                foreach (var proposal in _proposals.Where(item => item.Done <= _clock.GetUtcNow()).ToArray())
                {
                    _proposals.Remove(proposal);
                    await WriteFuelAsync(proposal);
                }
            }
        }

        private async Task WriteFuelAsync((string Recipient, string OperationId, long Revision, JsonElement Payload, DateTimeOffset Done) proposal)
        {
            var (id, operationId, revision, payload, _) = proposal;
            var delta = payload.GetProperty("deltaKg").GetDouble();
            var target = payload.GetProperty("targetCumulativeKg").GetDouble();
            _fuel[id] += id == "tanker" ? -delta : delta;
            if (id == "tanker") (GivenKg, BurnedAtLastPortionKg) = (GivenKg + delta, _burnedKg);
            _applied[id][operationId] = target;
            if (_offline.Contains(id)) return;
            await SendAsync(id, "TRANSFER_ACK", new
            {
                proposalId = payload.GetProperty("proposalId").GetString(),
                operationRevision = revision,
                targetCumulativeKg = target,
                appliedCumulativeKg = target,
                appliedKg = delta
            }, operationId, "transfer-ack-" + payload.GetProperty("proposalId").GetString());
        }

        private async Task ReportAsync()
        {
            foreach (var id in _peers.Keys.Where(id => !_offline.Contains(id)).ToArray())
            {
                _peers[id] = _peers[id] with { Telemetry = Telemetry() };
                await SendAsync(id, "FUEL_STATUS", new
                {
                    currentFuelKg = _fuel[id],
                    capacityKg = id == "tanker" ? 110_000 : 5000,
                    adapterReady = true,
                    appliedOperations = _applied[id].Select(pair => new { operationId = pair.Key, transferredKg = pair.Value }).ToArray()
                });
            }
        }

        private async Task SendPosesAsync()
        {
            var now = _clock.GetUtcNow();
            object Pose(int milliseconds, double behind, double right, double altitude) => new
            {
                timestampUtc = now.AddMilliseconds(milliseconds),
                latitudeDeg = 60d - behind / 111_000,
                longitudeDeg = 25d + right / 55_800,
                altitudeMeters = altitude,
                headingDeg = 0d,
                velocityNorthMps = 100d,
                velocityEastMps = 0d,
                velocityDownMps = 0d
            };
            if (!_offline.Contains("tanker")) await SendAsync("tanker", "POSE_UPDATE", Pose(0, 0, 0, 10_000));
            foreach (var id in _peers.Keys.Where(id => id != "tanker" && !_offline.Contains(id)).ToArray()) await SendAsync(id, "POSE_UPDATE", Pose(5, 30, Position[id], 9990));
            if (!_offline.Contains("tanker")) await SendAsync("tanker", "POSE_UPDATE", Pose(10, 0, 0, 10_000));
        }

        public async Task<string> ErrorAsync(string kind, object payload, string? operationId = null, string sender = "tanker")
        {
            var reply = await RouteAsync(sender, kind, payload, operationId, null);
            Assert.Equal("MODULE_ERROR", reply.Kind);
            return reply.Payload.GetProperty("message").GetString()!;
        }

        public async Task<JsonElement> SendAsync(string sender, string kind, object payload, string? operationId = null, string? messageId = null)
        {
            var reply = await RouteAsync(sender, kind, payload, operationId, messageId);
            Assert.False(reply.Kind == "MODULE_ERROR", $"{sender} {kind}: {reply.Payload}");
            return reply.Payload;
        }

        private async Task<(string? Kind, JsonElement Payload)> RouteAsync(string sender, string kind, object payload, string? operationId, string? messageId)
        {
            using var envelope = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                type = "MODULE_MESSAGE",
                module = "aar",
                moduleProtocolVersion = 1,
                messageId = messageId ?? "msg-" + ++_nextId,
                kind,
                operationId,
                payload
            }));
            (string? Kind, JsonElement Payload) reply = default;
            var connection = new ModuleConnectionContext(sender, _peers[sender].ConnectionGeneration, () => true,
                (recipient, _, _, eventKind, id, revision, correlation, content) =>
                {
                    var element = JsonSerializer.SerializeToElement(content);
                    if (correlation is not null) reply = (eventKind, element);
                    Receive(recipient, eventKind, id, revision, element);
                    return true;
                },
                (_, value) => Availability = value, _peers[sender], () => _peers.Values.ToArray());
            await _router.RouteAsync(envelope.RootElement, connection, CancellationToken.None);
            return reply;
        }

        private void Receive(string recipient, string kind, string? operationId, long? revision, JsonElement payload)
        {
            if (kind is "POSE_IGNORED" or "FUEL_STATUS_ACCEPTED") return;
            _events.Add((recipient, kind, operationId, revision, payload));
            if (kind == "TRANSFER_PROPOSAL") _proposals.Add((recipient, operationId!, revision!.Value, payload, _clock.GetUtcNow() + (recipient == "tanker" ? TankerWriteTime : TimeSpan.Zero)));
            if (operationId is not null && payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("station", out var station) && payload.TryGetProperty("state", out var state))
                _operations[operationId] = (station.GetString(), state.GetString()!);
        }

        private TacticalDisplay.Core.Models.TacticalTelemetry Telemetry() => new(1, _clock.GetUtcNow(), 60, 25, 10_000, 0, 0, 250);

        private sealed class Registry(AarAircraftProfile[] profiles) : IAarRegistryProvider
        {
            public AarRegistrySnapshot? Current { get; } = new(1, 1, DateTimeOffset.UtcNow, profiles);
            public bool IsAvailable => true;
            public string? Status => null;
            public event EventHandler? Changed { add { } remove { } }
        }
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan time) => _now += time;
    }
}
