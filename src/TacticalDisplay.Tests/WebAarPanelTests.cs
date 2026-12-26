using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using TacticalDisplay.App.Services;
using TacticalDisplay.App.TacticalLink;
using TacticalDisplay.App.ViewModels;
using TacticalDisplay.Core.Models;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class WebAarPanelTests : IDisposable
{
    private readonly TacticalLinkClient _link = new(null!);
    private readonly AarClient _client;
    private readonly AarFuelTransferCoordinator _fuel;
    private int _sequence;

    public WebAarPanelTests()
    {
        _client = new AarClient(_link, CancellationToken.None);
        _fuel = new AarFuelTransferCoordinator(_client, () => null, () => 0, CancellationToken.None);
    }

    public void Dispose()
    {
        _fuel.Dispose();
        _client.Dispose();
    }

    private void Receive(string kind, object payload, string? operationId = null) => _link.HandleMessage(JsonSerializer.Serialize(new
    {
        protocolVersion = 1, type = "MODULE_EVENT", module = "aar", moduleProtocolVersion = 1, transportSequence = ++_sequence, kind,
        operationId, operationRevision = operationId is null ? (int?)null : _sequence, payload
    }));

    private AarViewModel CreateTanker(bool isConnected = true, OwnshipState? own = null)
    {
        typeof(TacticalLinkClient).GetField("_participantId", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_link, "me");
        typeof(TacticalLinkClient).GetField("_localOperationalStates", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_link, new Dictionary<string, string> { ["tankerAvailability"] = "Available" });
        var aar = new AarViewModel(_client, _fuel, _link, new TacticalDisplaySettings(), () => null, () => [], () => own, () => true, () => false, () => isConnected, () => { }, CancellationToken.None);
        aar.NotifyContextChanged();
        return aar;
    }

    private void Queue(params string[] ids) => Receive("AAR_STATE", new
    {
        operations = Array.Empty<object>(),
        queue = new { pending = ids.Select((id, index) => new { requestId = id, receiverParticipantId = "p" + id, tankerParticipantId = "me", source = "ReceiverRequest", requestMode = "Fixed", requestedKg = 2000, queueOrder = index, status = "Pending", transferMode = "Fuel" }).ToArray() }
    });

    private void Operation(string state) => Receive("REQUEST_ACCEPTED", new { operationId = "op", state, slot = "Active", tankerParticipantId = "me", receiverParticipantId = "p1", plannedKg = 1000, transferMode = "Fuel" }, "op");

    [Fact]
    public void LateTapDoesNotGiveTheNextClearance()
    {
        Operation("Astern");
        var aar = CreateTanker();
        Assert.Equal("CLEAR CONTACT", WebAarPanel.Create(aar).StepText);
        Assert.Equal(WebAarPanel.Changed, WebAarPanel.Execute(aar, "step:CLEAR ASTERN"));
        Assert.Null(WebAarPanel.Execute(aar, "step:CLEAR CONTACT"));
    }

    [Fact]
    public void ButtonsWorkOnlyWhenTheRefuelingAllowsThem()
    {
        Operation("Accepted");
        var aar = CreateTanker();
        var panel = WebAarPanel.Create(aar);
        Assert.True(panel is { IsTanker: true, HasOperation: true, CanBreakaway: true, CanDisconnect: true, CanHold: false, ShowJoin: false });
        Assert.Equal(WebAarPanel.NotPossible, WebAarPanel.Execute(aar, "hold"));
        Assert.Null(WebAarPanel.Execute(aar, "breakaway"));
    }

    [Fact]
    public void NothingIsPossibleWithoutAConnection()
    {
        Operation("Contact");
        var aar = CreateTanker(isConnected: false);
        Assert.False(WebAarPanel.Create(aar).CanBreakaway);
        Assert.Equal(WebAarPanel.NotPossible, WebAarPanel.Execute(aar, "breakaway"));
    }

    [Fact]
    public void AcceptIsForTheTappedRequest()
    {
        Queue("r1", "r2");
        var aar = CreateTanker();
        Assert.True(WebAarPanel.Create(aar).Queue[0].IsSelected);
        Assert.Null(WebAarPanel.Execute(aar, "select-request:r2"));
        Assert.True(WebAarPanel.Create(aar).Queue[1].IsSelected);
        Assert.NotNull(WebAarPanel.Execute(aar, "accept:gone"));
        Assert.Equal("r2", aar.SelectedAarRequest?.RequestId);
    }

    [Fact]
    public void AmountsAndChoicesReachThePanel()
    {
        var aar = CreateTanker();
        Assert.Null(WebAarPanel.Execute(aar, "planned:1500,5"));
        Assert.Null(WebAarPanel.Execute(aar, "mode:dry"));
        var panel = WebAarPanel.Create(aar);
        Assert.Equal("1500.5", panel.PlannedAmount);
        Assert.True(panel.UseDry);
        Assert.Equal(WebAarPanel.Changed, WebAarPanel.Execute(aar, "request:REQUEST REFUEL"));
        Assert.Null(WebAarPanel.Execute(aar, "unit:LB"));
        Assert.Equal("LB", WebAarPanel.Create(aar).Unit);
    }

    private void Peer(string id, bool isTanker, double latitude, double altitudeFt, double speedKt) => _link.HandleMessage(JsonSerializer.Serialize(new
    {
        protocolVersion = 1, type = "PEER_ENTER", participantId = id, callsign = id.ToUpperInvariant(), aircraftType = "A332",
        capabilities = new[] { isTanker ? "aar.tanker" : "aar.receiver" },
        operationalStates = isTanker ? new Dictionary<string, string> { ["tankerAvailability"] = "Available" } : [],
        telemetry = new { sequence = 1, sampleTimestampUtc = DateTimeOffset.UtcNow, latitudeDeg = latitude, longitudeDeg = 26.0, altitudeFt, headingDeg = 0, groundTrackDeg = 0, speedKt }
    }));

    private static OwnshipState Own(double altitudeFt, double speedKt) =>
        new("own", 65, 26, altitudeFt, 10, speedKt, DateTimeOffset.UtcNow, MagneticVariationDeg: 12, GroundTrackDeg: 0);

    [Fact]
    public void ReceiverSeesTheWayToItsTanker()
    {
        Peer("mmf52", true, 65.35, 20000, 300);
        var own = Own(20000, 400);
        var aar = new AarViewModel(_client, _fuel, _link, new TacticalDisplaySettings { DirectionReferenceMode = DirectionReferenceMode.Magnetic }, () => null,
            () => [.. _link.NearbyPeers.Select(peer => new TacticalLinkPeerDisplay(peer.ParticipantId, peer.Callsign, peer.AircraftType ?? "", "", ""))],
            () => own, () => false, () => true, () => true, () => { }, CancellationToken.None);
        aar.NotifyContextChanged();
        var panel = WebAarPanel.Create(aar);
        // 21 NM ahead to the north. The magnetic variation is 12 degrees and the wind needs 10 degrees of drift correction.
        Assert.True(panel.ShowTacan);
        Assert.Equal("BRG 348M", panel.TacanBearing);
        Assert.Equal("0210", panel.TacanMiles);
        Assert.Equal(350, panel.TacanNeedle!.Value, 1);
        Assert.Equal("HDG 358M", panel.JoinTitle);
        Assert.Matches(@"^JOIN IN (11:5|12:0)\d\n", panel.JoinDetail); // 20 NM to gain with 100 kt
        Assert.Equal("SAME ALTITUDE", panel.JoinAltitude);
        Assert.NotNull(panel.JoinPoint);
        Assert.False(panel.IsJoinAltitudeWrong); // still far away
        own = Own(20000, 250);
        aar.NotifyContextChanged();
        Assert.Equal("TOO SLOW", WebAarPanel.Create(aar).JoinTitle);
    }

    [Fact]
    public void TankerSeesWhenEachReceiverArrives()
    {
        Queue("1");
        Peer("p1", false, 64.65, 19000, 400);
        var aar = CreateTanker(own: Own(20000, 300));
        Assert.Matches(@"^21 NM · (11:5|12:0)\d$", WebAarPanel.Create(aar).Queue[0].Range);
        Assert.False(WebAarPanel.Create(aar).ShowTacan);
        aar.Dispose();
        Operation("Accepted");
        aar = CreateTanker(own: Own(20000, 300));
        Assert.Matches(@"^ARRIVES IN (11:5|12:0)\d$", WebAarPanel.Create(aar).Arrival);
        aar.Dispose();
        Operation("Astern");
        Assert.Equal("", WebAarPanel.Create(CreateTanker(own: Own(20000, 300))).Arrival);
    }

    /// <summary>A wrong name in the page leaves a text empty or a button dead without an error.</summary>
    [Fact]
    public void EveryNameOnThePageExists()
    {
        var page = File.ReadAllText(Path.Combine(Path.GetDirectoryName(SourcePath())!, "..", "TacticalDisplay.App", "Services", "WebDisplayServer.cs"));
        var known = typeof(WebAarPanel).GetProperties().Select(property => JsonNamingPolicy.CamelCase.ConvertName(property.Name)).ToHashSet();
        var names = Regex.Matches(page, @"data-(?:text|show|hide|enable|list|item|value)=""(\w+)""").Select(match => match.Groups[1].Value).Distinct().ToArray();
        Assert.True(names.Length > 25);
        Assert.All(names, name => Assert.Contains(name, known));

        var aar = CreateTanker();
        var actions = Regex.Matches(page, @"data-(?:aar|aar-select|amount)=""([\w:-]+)""").Select(match => match.Groups[1].Value).Distinct().ToArray();
        Assert.True(actions.Length > 25);
        Assert.All(actions, action => Assert.NotEqual("Unknown refueling command", WebAarPanel.Execute(aar, action)));
    }

    private static string SourcePath([CallerFilePath] string path = "") => path;
}
