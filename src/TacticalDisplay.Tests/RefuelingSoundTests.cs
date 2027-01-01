using System.Text.Json;
using TacticalDisplay.App.TacticalLink;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;
using static TacticalDisplay.Core.Models.AlertSound;

namespace TacticalDisplay.Tests;

public sealed class RefuelingSoundTests : IDisposable
{
    private readonly TacticalLinkClient _link = new(null!);
    private readonly AarClient _client;
    private readonly AarSoundTracker _tracker = new();
    private readonly List<AlertSound> _sounds = [];
    private readonly List<string?> _stations = [];
    private int _sequence;
    private int _revision;
    private bool _isReceiver;

    public RefuelingSoundTests()
    {
        _client = new AarClient(_link, CancellationToken.None);
        _client.EventReceived += (_, message) =>
        {
            if (_tracker.Update(_client.State, message, "tanker") is { } call) { _sounds.Add(call.Sound); _stations.Add(call.Station); }
        };
    }

    public void Dispose() => _client.Dispose();

    private void Receive(string kind, object payload, string? operationId = null) => _link.HandleMessage(JsonSerializer.Serialize(new
    {
        protocolVersion = 1,
        type = "MODULE_EVENT",
        module = "aar",
        moduleProtocolVersion = 1,
        transportSequence = ++_sequence,
        kind,
        operationId,
        operationRevision = operationId is null ? (int?)null : ++_revision,
        payload
    }));

    private void Change(string kind, string state, string id = "op") => Receive(kind, _isReceiver
        ? new { operationId = id, state, slot = "Active" }
        : new { operationId = id, state, slot = "Active", tankerParticipantId = "tanker", receiverParticipantId = "receiver" }, id);

    [Fact]
    public void WholeRefuelingCallsEachStepOnce()
    {
        Receive("REQUEST_QUEUED", new { requestId = "r1", tankerParticipantId = "tanker", receiverParticipantId = "receiver" });
        Change("REQUEST_ACCEPTED", "Accepted");
        Change("CLEARED_ASTERN", "Astern");
        Change("CLEARED_CONTACT", "ClearedContact");
        Change("CONTACT_CAPTURED", "Contact");
        // The full state comes every second.
        Receive("AAR_STATE", new { operations = new[] { new { operationId = "op", tankerParticipantId = "tanker", state = "Contact", slot = "Active", operationRevision = _revision } } });
        Change("REFUELING_STARTED", "Refueling");
        Change("TRANSFER_CONFIRMED", "Refueling");
        Change("PLANNED_AMOUNT_REACHED", "Contact");
        Change("OPERATION_COMPLETE", "Complete");
        Change("OPERATION_COMPLETE", "Complete");
        Assert.Equal([RefuelingRequest, Contact, FuelFlow, RefuelingComplete, Disconnect], _sounds);
    }

    [Fact]
    public void ReceiverHearsTheFuelFlowAndTheBreakaway()
    {
        _isReceiver = true;
        Change("CLEARED_CONTACT", "ClearedContact");
        Change("CONTACT_CAPTURED", "Contact");
        Change("REFUELING_STARTED", "Refueling");
        Change("PLANNED_AMOUNT_REACHED", "Contact");
        Change("CONTACT_RELEASED", "ClearedContact");
        Change("BREAKAWAY", "Breakaway");
        Assert.Equal([FuelFlow, Breakaway], _sounds);
    }

    [Theory]
    [InlineData("CONTACT_RELEASED", "ClearedContact", Disconnect)]
    [InlineData("HOLD", "Astern", Disconnect)]
    [InlineData("OPERATION_SUSPENDED", "Suspended", RefuelingStopped)]
    [InlineData("OPERATION_FAILED", "Failed", RefuelingStopped)]
    public void EveryLossOfContactIsCalled(string kind, string state, AlertSound expected)
    {
        Change("CLEARED_CONTACT", "ClearedContact");
        Change("CONTACT_CAPTURED", "Contact");
        Change(kind, state);
        Assert.Equal([Contact, expected], _sounds);
    }

    [Theory]
    [InlineData("OPERATION_STATE", "Refueling", null)]
    [InlineData("OPERATION_STATE", "Contact", null)]
    [InlineData("OPERATION_STATE", "Astern", Disconnect)]
    [InlineData("OPERATION_FAILED", "Failed", RefuelingStopped)]
    public void GapInTheFuelDataIsNotADisconnect(string kind, string state, AlertSound? expected)
    {
        Change("CONTACT_CAPTURED", "ClearedContact");
        Change("CONTACT_CAPTURED", "Contact");
        Change("REFUELING_STARTED", "Refueling");
        Receive("OPERATION_SUSPENDED", new { operation = new { operationId = "op", tankerParticipantId = "tanker", state = "Suspended", slot = "Active" }, reason = "FUEL_STATUS_TIMEOUT" }, "op");
        Receive("AAR_STATE", new { operations = new[] { new { operationId = "op", tankerParticipantId = "tanker", state = "Suspended", slot = "Active", operationRevision = _revision } } });
        var paused = _client.State.Operations["op"];
        Assert.Equal(AarOperationPhase.Refueling, paused.PausedFrom);
        Assert.Equal("Hold your position. It continues by itself.", AarPanelText.GetSignal(paused, false, true, "VIPER1").Detail);
        Assert.Equal("STOP_TRANSFER", AarPanelText.GetTankerStep(paused).Command);
        Assert.Equal([Contact, FuelFlow], _sounds);
        Change(kind, state);
        Assert.Equal(expected is { } sound ? [Contact, FuelFlow, sound] : [Contact, FuelFlow], _sounds);
        Assert.Null(_client.State.Operations["op"].PausedFrom);
    }

    [Fact]
    public void LostConnectionIsNotAFuelPause()
    {
        Change("CONTACT_CAPTURED", "Contact");
        Receive("OPERATION_SUSPENDED", new { operation = new { operationId = "op", tankerParticipantId = "tanker", state = "Suspended", slot = "Active" }, reason = "NETWORK_LOSS" }, "op");
        Assert.Equal("STOPPED", AarPanelText.GetSignal(_client.State.Operations["op"], false, true, "VIPER1").Title);
        Assert.Equal([RefuelingStopped], _sounds);
        Change("OPERATION_RECONCILED", "Accepted");
        Assert.Equal([RefuelingStopped, RefuelingContinues], _sounds);
    }

    [Fact]
    public void OwnLostConnectionIsCalledOnceAndContinues()
    {
        _isReceiver = true;
        Assert.Null(_tracker.NoteConnectionLost());
        Change("REFUELING_STARTED", "Refueling");
        Assert.Equal(RefuelingStopped, _tracker.NoteConnectionLost());
        Assert.Null(_tracker.NoteConnectionLost());
        Receive("AAR_STATE", new { operations = new[] { new { operationId = "op", state = "Suspended", slot = "Active", operationRevision = ++_revision } } });
        Assert.Empty(_sounds);
        Change("OPERATION_RECONCILED", "Accepted");
        Assert.Equal([RefuelingContinues], _sounds);
    }

    [Theory]
    [InlineData("NO_FUEL_PROGRESS", RefuelingStopped)]
    [InlineData("TANKER_RESERVE_REACHED", RefuelingStopped)]
    [InlineData("RECEIVER_FULL", RefuelingComplete)]
    [InlineData(null, null)]
    public void OnlyAStopThatNobodyOrderedIsCalled(string? reason, AlertSound? expected)
    {
        Change("REFUELING_STARTED", "Refueling");
        Receive("TRANSFER_STOPPED", new { operation = new { operationId = "op", tankerParticipantId = "tanker", state = "Contact", slot = "Active" }, reason }, "op");
        Assert.Equal(expected is { } sound ? [sound] : [], _sounds);
    }

    [Fact]
    public void AStopForgetsTheFuelFlowThatWaits()
    {
        OfferAt(0, TurnAway);
        NextAt(0);
        OfferAt(1, FuelFlow);
        OfferAt(2, RefuelingStopped);
        Assert.Equal(RefuelingStopped, NextAt(3));
        Assert.Null(NextAt(6));
    }

    [Fact]
    public void BreakawayCallsOnceFromAnyPhase()
    {
        Change("CLEARED_ASTERN", "Astern");
        Change("BREAKAWAY", "Breakaway");
        // The tanker that gave the command gets it as the answer too.
        Change("BREAKAWAY", "Breakaway");
        // Not known before, for example right after the program started.
        Change("BREAKAWAY", "Breakaway", "other");
        Assert.Equal([Breakaway, Breakaway], _sounds);
    }

    [Fact]
    public void EndWithoutContactAndOwnRequestAreSilent()
    {
        Receive("REQUEST_QUEUED", new { requestId = "r1", tankerParticipantId = "someone", receiverParticipantId = "tanker" });
        Change("CLEARED_ASTERN", "Astern");
        Change("OPERATION_COMPLETE", "Complete");
        // A refueling that was already going on when the program started.
        Receive("AAR_STATE", new { operations = new[] { new { operationId = "old", state = "Refueling", slot = "Active", operationRevision = 1 } } });
        Assert.Empty(_sounds);
    }

    private readonly AlertSoundQueue _queue = new();
    private AlertSound? NextAt(double second) => _queue.Next(DateTimeOffset.UnixEpoch.AddSeconds(second), _ => TimeSpan.FromSeconds(3))?.Sound;
    private void OfferAt(double second, AlertSound sound) => _queue.Offer(sound, DateTimeOffset.UnixEpoch.AddSeconds(second));

    [Fact]
    public void CallsForAnotherReceiverAreKept()
    {
        var now = DateTimeOffset.UnixEpoch;
        AlertCall? Next(double second) => _queue.Next(now.AddSeconds(second), _ => TimeSpan.FromSeconds(3));
        _queue.Offer(TurnAway, now);
        Next(0);
        _queue.Offer(new(Contact, "Left"), now);
        _queue.Offer(new(Contact, "Right"), now);
        _queue.Offer(new(Disconnect, "Right"), now);
        Assert.Equal(new(Contact, "Left"), Next(3));
        Assert.Equal(new(Disconnect, "Right"), Next(6));
        Assert.Null(Next(7.9));
    }

    [Theory]
    [InlineData(true, false, "Left")]
    [InlineData(false, false, null)]
    [InlineData(true, true, null)]
    public void OnlyATankerWithSeveralReceiversHearsTheHose(bool several, bool isReceiver, string? expected)
    {
        void Report(string state) => Receive("AAR_STATE", new
        {
            queue = new { severalReceivers = several },
            operations = new[] { new
        {
            operationId = "op", tankerParticipantId = isReceiver ? null : "tanker", state, slot = "Active", station = "Left", operationRevision = ++_revision
        } }
        });
        Report("Contact");
        Report("Refueling");
        Report("Suspended");
        Report("Accepted");
        Report("Breakaway");
        Assert.Equal([FuelFlow, RefuelingStopped, RefuelingContinues, Breakaway], _sounds);
        Assert.Equal([expected, expected, expected, null], _stations);
    }

    [Fact]
    public void BreakawayInterruptsAndTheOthersWait()
    {
        OfferAt(0, TurnAway);
        Assert.Equal(TurnAway, NextAt(0));
        OfferAt(1, RefuelingRequest);
        Assert.Null(NextAt(1));
        OfferAt(1, Breakaway);
        Assert.Equal(Breakaway, NextAt(1));
        OfferAt(2, TurnAway);
        Assert.Null(NextAt(3.9));
        Assert.Equal(TurnAway, NextAt(4));
        Assert.Equal(RefuelingRequest, NextAt(7));
        Assert.Null(NextAt(20));
    }

    [Fact]
    public void OldCallsAreForgotten()
    {
        OfferAt(0, AdizTurnAway);
        NextAt(0);
        OfferAt(1, Contact);
        OfferAt(2, Disconnect);
        Assert.Equal(Disconnect, NextAt(3));
        Assert.Null(NextAt(6));
        OfferAt(10, RefuelingComplete);
        Assert.Null(NextAt(19));
    }

    [Fact]
    public void SilencingOneKindLeavesTheOthers()
    {
        var now = DateTimeOffset.UnixEpoch;
        OfferAt(0, AdizTurnAway);
        NextAt(0);
        OfferAt(0, RefuelingRequest);
        Assert.False(_queue.Silence(sound => sound == AdizAhead, now));
        Assert.True(_queue.Silence(sound => !AlertSoundQueue.IsRefueling(sound), now));
        Assert.Equal(RefuelingRequest, NextAt(0));
    }
}
