using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using TacticalDisplay.App.Data;
using TacticalDisplay.App.Services;
using TacticalDisplay.App.TacticalLink;
using TacticalDisplay.App.ViewModels;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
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
        protocolVersion = 1,
        type = "MODULE_EVENT",
        module = "aar",
        moduleProtocolVersion = 1,
        transportSequence = ++_sequence,
        kind,
        operationId,
        operationRevision = operationId is null ? (int?)null : _sequence,
        payload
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
    public async Task FuelLinkCheckWaitsForTheAnswerOfTheServer()
    {
        var source = new FuelLink();
        var aar = new AarViewModel(_client, _fuel, _link, new TacticalDisplaySettings(), () => source, () => [], () => null, () => true, () => false, () => true, () => { }, CancellationToken.None);

        var check = aar.CheckFuelLinkAsync();
        Assert.False(aar.CheckFuelLinkCommand.CanExecute(null));
        Answer("FUEL_STATUS_ACCEPTED", new { adapterReady = true });
        await check;
        Assert.Equal([true, true], aar.FuelLinkSteps.Select(step => step.IsOk));

        AarViewModel.ServerAnswerTime = TimeSpan.FromMilliseconds(200);
        try
        {
            check = aar.CheckFuelLinkAsync();
            Answer("MODULE_ERROR", new { code = "AAR_NOT_ALLOWED", message = "Too old." });
            await check;
            Assert.Equal("The server refused: Too old.", aar.FuelLinkSteps[^1].Text);
        }
        finally { AarViewModel.ServerAnswerTime = TimeSpan.FromSeconds(8); }
        Assert.True(aar.CheckFuelLinkCommand.CanExecute(null));
    }

    [Fact]
    public void LateTapDoesNotGiveTheNextClearance()
    {
        Operation("Astern");
        var aar = CreateTanker();
        Assert.Equal("CLEAR CONTACT", WebAarPanel.Create(aar).StepText);
        Assert.Equal(WebAarPanel.Changed, WebAarPanel.Execute(aar, "step:op:CLEAR ASTERN"));
        // The same clearance, but for the receiver before this one.
        Assert.Equal(WebAarPanel.Changed, WebAarPanel.Execute(aar, "step:gone:CLEAR CONTACT"));
        Assert.Null(WebAarPanel.Execute(aar, "step:op:CLEAR CONTACT"));
    }

    [Theory]
    [InlineData("Accepted", true)]
    [InlineData("Astern", true)]
    [InlineData("Suspended", true)]
    [InlineData("ClearedContact", false)]
    [InlineData("Refueling", false)]
    public void TheAckHotkeyOnlyTakesTheRefuelingFurther(string state, bool isForward)
    {
        Operation(state);
        Assert.Equal(isForward, CreateTanker().IsPanelStepForward);
    }

    [Fact]
    public void ButtonsWorkOnlyWhenTheRefuelingAllowsThem()
    {
        Operation("Accepted");
        var aar = CreateTanker();
        var panel = WebAarPanel.Create(aar);
        Assert.True(panel is { IsTanker: true, HasOperation: true, CanBreakaway: true, CanDisconnect: true, CanHold: false, ShowJoin: false });
        Assert.Equal(WebAarPanel.NotPossible, WebAarPanel.Execute(aar, "hold:op:HOLD"));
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

    /// <summary>A server before 0.17 tells about a request, but does not send the queue again.</summary>
    [Fact]
    public void ANewRequestIsShownAtOnceWithAnOldServer()
    {
        CreateTanker().Dispose();
        for (var time = 0; time < 2; time++)
            Receive("REQUEST_QUEUED", new { requestId = "r1", receiverParticipantId = "p1", tankerParticipantId = "me", source = "ReceiverRequest", requestMode = "Fixed", requestedKg = 2000, queueOrder = 1, status = "Pending", transferMode = "Fuel" });
        var panel = WebAarPanel.Create(CreateTanker());
        Assert.Equal("r1", Assert.Single(panel.Queue).Id);
        Assert.StartsWith("ACCEPT ", panel.StepText);
        Assert.Equal("r1", panel.StepId);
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

    private void Peer(string id, bool isTanker, double latitude, double altitudeFt, double speedKt, double track = 0) => _link.HandleMessage(JsonSerializer.Serialize(new
    {
        protocolVersion = 1,
        type = "PEER_ENTER",
        participantId = id,
        callsign = id.ToUpperInvariant(),
        aircraftType = "A332",
        capabilities = new[] { isTanker ? "aar.tanker" : "aar.receiver" },
        operationalStates = isTanker ? new Dictionary<string, string> { ["tankerAvailability"] = "Available" } : [],
        telemetry = new { sequence = 1, sampleTimestampUtc = DateTimeOffset.UtcNow, latitudeDeg = latitude, longitudeDeg = 26.0, altitudeFt, headingDeg = track, groundTrackDeg = track, speedKt }
    }));

    private static OwnshipState Own(double altitudeFt, double speedKt) =>
        new("own", 65, 26, altitudeFt, 10, speedKt, DateTimeOffset.UtcNow, MagneticVariationDeg: 12, GroundTrackDeg: 0);

    [Theory]
    [InlineData("Available", true)]
    [InlineData("Busy", true)]
    [InlineData("Unavailable", false)]
    public void ReceiverCanQueueAtABusyTanker(string availability, bool isListed)
    {
        _link.HandleMessage(JsonSerializer.Serialize(new
        {
            protocolVersion = 1,
            type = "PEER_ENTER",
            participantId = "mmf52",
            callsign = "MMF52",
            aircraftType = "A332",
            capabilities = new[] { "aar.tanker" },
            operationalStates = new Dictionary<string, string> { ["tankerAvailability"] = availability }
        }));
        var aar = new AarViewModel(_client, _fuel, _link, new TacticalDisplaySettings(), () => null,
            () => [.. _link.NearbyPeers.Select(peer => new TacticalLinkPeerDisplay(peer.ParticipantId, peer.Callsign, peer.AircraftType ?? "", "", ""))],
            () => null, () => false, () => true, () => true, () => { }, CancellationToken.None);
        aar.NotifyContextChanged();
        Assert.Equal(isListed, WebAarPanel.Create(aar).Tankers.Count == 1);
        aar.Dispose();
    }

    [Fact]
    public void ReceiverHasATacanToItsTanker()
    {
        Peer("mmf52", true, 65.35, 20000, 300);
        var own = Own(20000, 400);
        var settings = new TacticalDisplaySettings { DirectionReferenceMode = DirectionReferenceMode.Magnetic };
        var aar = new AarViewModel(_client, _fuel, _link, settings, () => null,
            () => [.. _link.NearbyPeers.Select(peer => new TacticalLinkPeerDisplay(peer.ParticipantId, peer.Callsign, peer.AircraftType ?? "", "", ""))],
            () => own, () => false, () => true, () => true, () => { }, CancellationToken.None);
        aar.NotifyContextChanged();
        var panel = WebAarPanel.Create(aar);
        // 21 NM ahead to the north. The card is magnetic, with a variation of 12 degrees.
        Assert.True(panel.ShowTacan);
        Assert.Equal("0210", panel.TacanMiles);
        Assert.Equal(350, panel.TacanNeedle!.Value, 1);
        Assert.Equal(358, panel.TacanCard, 1);
        Assert.Equal(("SAME ALTITUDE AS TANKER", false), (panel.TankerAltitude, panel.IsTankerAltitudeWrong)); // still far away
        settings.TankerGuidance = false;
        aar.NotifyContextChanged();
        Assert.False(WebAarPanel.Create(aar).ShowTacan);
    }

    [Theory]
    [InlineData(65.35, 0, 0, true)] // right behind the tanker
    [InlineData(65.35, 355, 5, true)] // its track is to the right
    [InlineData(65.35, 10, -10, true)]
    [InlineData(64.65, 0, 0, false)] // on the same line, but in front of it
    [InlineData(64.65, 355, -5, false)]
    public void TheCourseBarIsTheTrackOfTheTanker(double latitude, double track, double deviation, bool isBehind)
    {
        Peer("mmf52", true, latitude, 20000, 300, track);
        var own = Own(20000, 400) with { MagneticVariationDeg = null };
        var aar = new AarViewModel(_client, _fuel, _link, new TacticalDisplaySettings(), () => null,
            () => [.. _link.NearbyPeers.Select(peer => new TacticalLinkPeerDisplay(peer.ParticipantId, peer.Callsign, peer.AircraftType ?? "", "", ""))],
            () => own, () => false, () => true, () => true, () => { }, CancellationToken.None);
        aar.NotifyContextChanged();
        own = own with { HeadingDeg = 90 }; // the own heading does not move the bar
        aar.NotifyContextChanged();
        var panel = WebAarPanel.Create(aar);
        Assert.Equal((track == 0 ? "360" : track.ToString("000"), isBehind), (panel.TacanCourse, panel.IsTacanCourseTo));
        Assert.Equal(deviation, panel.TacanDeviation!.Value, 0.2);
    }

    [Fact]
    public void AfterARejectedRequestTheSelectedTankerIsShown()
    {
        typeof(TacticalLinkClient).GetField("_participantId", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_link, "me");
        Peer("near", true, 65.1, 20000, 300);
        Peer("far", true, 65.35, 20000, 300);
        Receive("REQUEST_QUEUED", new { requestId = "r1", receiverParticipantId = "me", tankerParticipantId = "near", source = "ReceiverRequest", requestMode = "Full", queueOrder = 0, status = "Pending", transferMode = "Fuel" });
        Assert.StartsWith("006", Miles());
        Receive("REQUEST_REJECTED", new { requestId = "r1" });
        Assert.StartsWith("021", Miles());

        string Miles()
        {
            var aar = new AarViewModel(_client, _fuel, _link, new TacticalDisplaySettings(), () => null,
                () => [.. _link.NearbyPeers.Select(peer => new TacticalLinkPeerDisplay(peer.ParticipantId, peer.Callsign, peer.AircraftType ?? "", "", ""))],
                () => Own(20000, 400), () => false, () => true, () => true, () => { }, CancellationToken.None);
            aar.NotifyContextChanged();
            aar.SelectedAarTanker = aar.AvailableAarTankers.Single(tanker => tanker.ParticipantId == "far");
            aar.NotifyContextChanged();
            var miles = WebAarPanel.Create(aar).TacanMiles;
            aar.Dispose();
            return miles;
        }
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

    /// <summary>Like a real TACAN: straight through the air to the tanker.</summary>
    [Fact]
    public void TacanMeasuresTheSlantRangeToTheTanker()
    {
        Peer("mmf52", true, 65.05, 32152, 300);
        var own = Own(20000, 400);
        var aar = new AarViewModel(_client, _fuel, _link, new TacticalDisplaySettings(), () => null,
            () => [.. _link.NearbyPeers.Select(peer => new TacticalLinkPeerDisplay(peer.ParticipantId, peer.Callsign, peer.AircraftType ?? "", "", ""))],
            () => own, () => false, () => true, () => true, () => { }, CancellationToken.None);
        aar.NotifyContextChanged();
        // 3 NM ahead and 2 NM above.
        Assert.Equal("0036", WebAarPanel.Create(aar).TacanMiles);
        Assert.Equal("12200 FT BELOW TANKER", WebAarPanel.Create(aar).TankerAltitude);
        own = Own(32500, 400);
        aar.NotifyContextChanged();
        Assert.Equal(("300 FT ABOVE TANKER", true), (WebAarPanel.Create(aar).TankerAltitude, WebAarPanel.Create(aar).IsTankerAltitudeWrong));
    }

    [Fact]
    public void TankerEntersItsTrackOnTheTablet()
    {
        var aar = CreateTanker(own: Own(22000, 400));
        Assert.Null(WebAarPanel.Execute(aar, "track-fill"));
        var filled = WebAarPanel.Create(aar);
        Assert.Equal(("50", "10", "220", "400"), (filled.TrackLeg, filled.TrackWidth, filled.TrackLevel, filled.TrackSpeed));
        Assert.Matches(@"^\d{6}N\d{7}E$", filled.TrackAnchor);
        foreach (var command in new[] { "track-anchor:600000N 0250000E", "track-course:90", "track-leg:40,5", "track-side:TURNS LEFT" }) Assert.Null(WebAarPanel.Execute(aar, command));
        Assert.Equal(WebAarPanel.Changed, WebAarPanel.Execute(aar, "track-side:TURNS LEFT"));

        WebAarPanel.Execute(aar, "track-leg:500");
        WebAarPanel.Execute(aar, "track-share");
        Assert.False(WebAarPanel.Create(aar).HasTrack);
        WebAarPanel.Execute(aar, "track-leg:40,5");
        WebAarPanel.Execute(aar, "track-share");
        var shared = WebAarPanel.Create(aar);
        Assert.True(shared.HasTrack);
        Assert.StartsWith("FL220 GS 400", shared.TrackText);
        // Nothing has confirmed that the others have it.
        Assert.Contains("ONLY YOU", shared.TrackText);
        Assert.True(Assert.Single(shared.Tracks).IsOwn);

        WebAarPanel.Execute(aar, "track-remove");
        Assert.Empty(WebAarPanel.Create(aar).Tracks);
    }

    [Fact]
    public void SharedTrackFollowsTheHoldingOfTheTanker()
    {
        var own = Own(22000, 400);
        typeof(TacticalLinkClient).GetField("_participantId", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_link, "me");
        typeof(TacticalLinkClient).GetField("_localOperationalStates", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_link, new Dictionary<string, string> { ["tankerAvailability"] = "Available" });
        var settings = new TacticalDisplaySettings();
        var aar = new AarViewModel(_client, _fuel, _link, settings, () => null, () => [], () => own, () => true, () => false, () => true, () => { }, CancellationToken.None);
        aar.NotifyContextChanged();
        var flown = new TankerTrack(61, 26, 90, 30, 10, true, 24000, 420);
        void FlyLap(double from, double to)
        {
            for (var along = from; along < to; along += 0.1)
            {
                var at = flown.GetPoint(along);
                own = own with { LatitudeDeg = at.LatitudeDeg, LongitudeDeg = at.LongitudeDeg, GroundTrackDeg = at.CourseDeg, HeadingDeg = at.CourseDeg, SpeedKt = 420, AltitudeFt = 24000, PressureAltitudeFt = 24000 };
                aar.OnOwnship(own);
            }
        }

        // Nothing is shared that the crew has not shared.
        FlyLap(-30, flown.LengthNm);
        Assert.False(WebAarPanel.Create(aar).HasTrack);
        // The button fills in the holding, and not the place in the middle of the leg.
        FlyLap(-20, -10);
        WebAarPanel.Execute(aar, "track-fill");
        var filled = WebAarPanel.Create(aar);
        Assert.Equal(("240", "420", "TURNS RIGHT"), (filled.TrackLevel, filled.TrackSpeed, filled.TrackSideText));
        Assert.True(TankerTrack.TryParsePosition(filled.TrackAnchor, out var latitude, out var longitude));
        Assert.InRange(GeoMath.DistanceNm(61, 26, latitude, longitude), 0, 0.5);

        // A planned track that is wrong by a few miles.
        foreach (var command in new[] { "track-anchor:610500N 0261000E", "track-leg:50" }) WebAarPanel.Execute(aar, command);
        WebAarPanel.Execute(aar, "track-share");
        FlyLap(-10, flown.LengthNm);
        Assert.True(TankerTrack.TryParse(settings.AarTrack, out var shared));
        Assert.True(shared.IsCloseTo(flown), settings.AarTrack);
        Assert.Equal(shared.LegNm, double.Parse(WebAarPanel.Create(aar).TrackLeg, System.Globalization.CultureInfo.InvariantCulture));

        // What the crew types is kept, and a removed track stays away.
        WebAarPanel.Execute(aar, "track-leg:44");
        flown = flown with { AnchorLatitudeDeg = 61.5 };
        FlyLap(-30, flown.LengthNm);
        Assert.True(TankerTrack.TryParse(settings.AarTrack, out shared));
        Assert.True(shared.IsCloseTo(flown), settings.AarTrack);
        Assert.Equal("44", WebAarPanel.Create(aar).TrackLeg);
        WebAarPanel.Execute(aar, "track-remove");
        FlyLap(0, flown.LengthNm);
        Assert.False(WebAarPanel.Create(aar).HasTrack);
    }

    /// <summary>The servers before 0.17 only answer the command.</summary>
    [Fact]
    public void JoiningAsTankerIsNoticedWithAnOldServer()
    {
        Assert.False(_client.IsTankerJoined);
        Receive("TANKER_MODE_JOINED", new { availability = "Unavailable" });
        Assert.True(_client is { IsTankerJoined: true, IsTankerAvailable: false });
        Receive("TANKER_AVAILABILITY_UPDATED", new { availability = "Available" });
        Assert.True(_client.IsTankerAvailable);
        Receive("TANKER_MODE_LEFT", new { availability = "Off" });
        Assert.False(_client.IsTankerJoined);
    }

    [Fact]
    public void ServerWithoutTracksIsExplained()
    {
        Receive("MODULE_ERROR", new { code = "UNKNOWN_AAR_COMMAND", message = "Unsupported AAR command." });
        Assert.Contains("cannot share tracks", WebAarPanel.Create(CreateTanker()).Status);
    }

    /// <summary>A wrong name in the page leaves a text empty or a button dead without an error.</summary>
    [Fact]
    public void EveryNameOnThePageExists()
    {
        var page = File.ReadAllText(Path.Combine(Path.GetDirectoryName(SourcePath())!, "..", "TacticalDisplay.App", "Services", "WebDisplayServer.cs"));
        var known = typeof(WebAarPanel).GetProperties().Select(property => JsonNamingPolicy.CamelCase.ConvertName(property.Name)).ToHashSet();
        var names = Regex.Matches(page, @"data-(?:text|show|hide|enable|list|item|value|for)=""(\w+)""").Select(match => match.Groups[1].Value).Distinct().ToArray();
        Assert.True(names.Length > 25);
        Assert.All(names, name => Assert.Contains(name, known));

        // Without the id, these would be refused each time.
        Assert.All(["step", "hold", "disconnect", "breakaway-one", "move-station", "operation-mode", "set-plan", "reconcile"],
            action => Assert.Contains($"data-aar=\"{action}\" data-for=\"{(action == "step" ? "stepId" : "operationId")}\"", page));
        Assert.Contains("data-aar=\"return-next\" data-for=\"nextOperationId\"", page);

        var aar = CreateTanker();
        var actions = Regex.Matches(page, @"data-(?:aar|aar-select|amount)=""([\w:-]+)""").Select(match => match.Groups[1].Value).Distinct().ToArray();
        Assert.True(actions.Length > 25);
        Assert.All(actions, action => Assert.NotEqual("Unknown refueling command", WebAarPanel.Execute(aar, action)));
    }

    private static string SourcePath([CallerFilePath] string path = "") => path;

    /// <summary>Only the answer, because the whole message also reaches the window, which exists only on Windows.</summary>
    private void Answer(string kind, object payload) =>
        ((EventHandler<TacticalLinkModuleEvent>?)typeof(AarClient).GetField("EventReceived", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_client))!
        .Invoke(_client, new TacticalLinkModuleEvent("aar", 1, 1, kind, null, null, JsonSerializer.SerializeToElement(payload)));

    private sealed class FuelLink : IAarFuelAdapter, IFuelLinkSource
    {
        public event EventHandler<AarFuelReading>? FuelSampled { add { } remove { } }
        public bool IsAvailable => true;
        public bool CanReadFuel => true;
        public bool CanWriteFuel => true;
        public AarFuelReading? ReadFuel() => null;
        public Task<AarFuelApplyResult> ApplyFuelDeltaKgAsync(double deltaKg, CancellationToken cancellationToken) => throw new InvalidOperationException("The check must not change the fuel.");
        public Task<IReadOnlyList<FuelLinkStep>> CheckFuelLinkAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<FuelLinkStep>>([new("Fuel", true, "100 kg")]);
    }
}
