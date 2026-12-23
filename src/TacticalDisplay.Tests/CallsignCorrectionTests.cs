using System.Net.Http;
using System.Text.Json;
using TacticalDisplay.App.Data;
using TacticalDisplay.App.TacticalLink;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using TacticalLink.Server.Callsigns;
using TacticalLink.Server.Modules;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class CallsignCorrectionTests
{
    [Theory]
    [InlineData("HAWK 1-4", "HAWK3", "HAWK1", "HAWK2", "HAWK4")]
    [InlineData("HAWK 11-13", "HAWK11", "HAWK12", "HAWK13")]
    [InlineData("HAWK 1/3", "HAWK3", "HAWK1")]
    [InlineData("HAWK2?", "HAWK2")]
    [InlineData(null, "HAWK1", "VIPER1")]
    [InlineData(null, "OHABC", "OHABD")]
    [InlineData(null)]
    public void FlightIsNamedByWhatItsCallsignsShare(string? expected, params string[] callsigns) =>
        Assert.Equal(expected, FlightLabel.Create(callsigns));

    [Theory]
    [InlineData("TT:ATCCOM.AC_MODEL_A20N.0.text", "A20N", true)]
    [InlineData("F/A-18E", "F18S", false)]
    [InlineData("F/A-18", "F18S", true)]
    [InlineData("A332", "F18S", false)]
    [InlineData("", "F18S", false)]
    [InlineData("A long name of an aircraft", "F18S", false)]
    public void AircraftTypesAreCompared(string simulator, string flightPlan, bool expected) =>
        Assert.Equal(expected, AircraftTypeMatcher.IsSame(AircraftTypeMatcher.Normalize(simulator), AircraftTypeMatcher.Normalize(flightPlan)));

    [Fact]
    public async Task CorrectionMovesTheCallsignAndCanBeUndone()
    {
        var sharing = new FakeSharing();
        var inner = new VatsimCallsignTrafficFeedTests.ManualTrafficFeed();
        // Neither aircraft matches a pilot by itself, because the altitudes differ too much.
        await using var feed = CreateFeed(inner, sharing, 35000);
        TrafficSnapshot? last = null;
        feed.SnapshotReceived += (_, snapshot) => last = snapshot;
        var time = DateTimeOffset.UtcNow;
        await PublishUntilPilotsAreKnownAsync();

        feed.CorrectCallsign("1", "HAWK1");
        Publish();
        Assert.Equal(["HAWK1", null], last!.Contacts.Select(contact => contact.Callsign));
        Assert.Equal("HAWK1", feed.GetCorrectedCallsign("1"));
        Assert.Contains(sharing.Offered, contact => contact.Id == "1" && contact.Callsign == "HAWK1");

        feed.CorrectCallsign("2", "hawk1");
        Publish();
        Assert.Equal([null, "HAWK1"], last!.Contacts.Select(contact => contact.Callsign));
        Assert.True(last.Contacts[0].CallsignRevoked);
        Publish();
        Assert.Equal([null, "HAWK1"], last!.Contacts.Select(contact => contact.Callsign));

        feed.CorrectCallsign("2", null);
        Publish();
        Assert.All(last!.Contacts, contact => Assert.Null(contact.Callsign));
        Assert.True(last.Contacts[1].CallsignRevoked);
        Assert.Null(feed.GetCorrectedCallsign("2"));

        async Task PublishUntilPilotsAreKnownAsync()
        {
            for (var i = 0; i < 250; i++)
            {
                Publish();
                if (feed.GetCallsignChoices("1").Count > 0) break;
                await Task.Delay(20);
            }
            Assert.Equal(["HAWK1", "HAWK2"], feed.GetCallsignChoices("1").Select(choice => choice.Callsign));
            Assert.Equal("F18S", feed.GetCallsignChoices("1")[0].AircraftType);
        }

        void Publish()
        {
            time = time.AddSeconds(1.1);
            inner.Publish(new TrafficSnapshot(new OwnshipState("OWN", 60, 24, 5000, 0, 250, time),
                [Contact("1", 60.1, time), Contact("2", 60.2, time)], time));
        }
    }

    [Fact]
    public async Task FormationGetsTheCallsignsThatAnotherMemberKnows()
    {
        var sharing = new FakeSharing();
        var inner = new VatsimCallsignTrafficFeedTests.ManualTrafficFeed();
        await using var feed = CreateFeed(inner, sharing, 35000);
        TrafficSnapshot? last = null;
        feed.SnapshotReceived += (_, snapshot) => last = snapshot;
        var start = DateTimeOffset.UtcNow;

        // The other member sees the pair two seconds earlier. The second aircraft flies 400 metres to the right.
        (double Latitude, double Longitude) Position(int aircraft, double seconds) =>
            (60.1 + 420 * seconds / 3600 / 60, 24 + aircraft * 0.0072);
        for (var i = 0; i < 600 && last?.Contacts.All(contact => contact.Callsign is not null) != true; i++)
        {
            var seconds = i * 0.5;
            var now = start.AddSeconds(seconds);
            if (i % 10 == 0)
                sharing.Reports = [new SharedCallsignReport("tl_other", Enumerable.Range(0, 2).Select(aircraft =>
                {
                    var (latitude, longitude) = Position(aircraft, seconds);
                    return new VatsimPilotCandidate($"HAWK{aircraft + 1}", latitude, longitude, 5000, 420, 0, now);
                }).ToArray())];
            inner.Publish(new TrafficSnapshot(new OwnshipState("OWN", 60, 24, 5000, 0, 420, now), Enumerable.Range(0, 2).Select(aircraft =>
            {
                var (latitude, longitude) = Position(aircraft, seconds - 2);
                return new TrafficContactState(aircraft.ToString(), null, latitude, longitude, 5000, 0, 420, now);
            }).ToArray(), now));
            if (i < 100) await Task.Delay(5);
        }

        Assert.Equal(["HAWK1", "HAWK2"], last!.Contacts.Select(contact => contact.Callsign));
        // What came from others is not passed on.
        Assert.Empty(sharing.Offered);
    }

    [Fact]
    public async Task ServerPassesReportsOnlyToNearbyMembersAndOnlyValidAircraft()
    {
        var handler = new CallsignModuleHandler();
        var router = new ModuleRouter([handler]);
        var sent = new List<(string Recipient, string Payload)>();
        var peers = new[] { Peer("a", 60), Peer("b", 61), Peer("far", 10), Peer("old", 60) };

        await ReportAsync("b", "[]");
        await ReportAsync("far", "[]");
        await ReportAsync("a", """
            [{"callsign":"HAWK1","latitudeDeg":60,"longitudeDeg":24,"altitudeFt":5000,"headingDeg":0,"speedKt":400,"ageMs":100,"extra":"x"},
             {"callsign":"<b>","latitudeDeg":60,"longitudeDeg":24,"altitudeFt":5000,"headingDeg":0,"speedKt":400,"ageMs":100},
             {"callsign":"HAWK2","latitudeDeg":600,"longitudeDeg":24,"altitudeFt":5000,"headingDeg":0,"speedKt":400,"ageMs":100}, 5]
            """);
        await ReportAsync("a", """[{"callsign":"HAWK9","latitudeDeg":60,"longitudeDeg":24,"altitudeFt":5000,"headingDeg":0,"speedKt":400,"ageMs":100}]""");

        var (recipient, payload) = Assert.Single(sent);
        Assert.Equal("b", recipient);
        Assert.DoesNotContain("extra", payload);
        using var document = JsonDocument.Parse(payload);
        var received = DateTimeOffset.UtcNow;
        var report = CallsignSharingClient.ReadReport(document.RootElement, received)!;
        Assert.Equal("a", report.SenderId);
        var aircraft = Assert.Single(report.Aircraft);
        Assert.Equal("HAWK1", aircraft.Callsign);
        Assert.Equal(received.AddMilliseconds(-100), aircraft.LastUpdated);

        async Task ReportAsync(string participant, string aircraftJson)
        {
            using var envelope = JsonDocument.Parse($$"""
                {"module":"callsigns","moduleProtocolVersion":1,"messageId":"m1","kind":"CALLSIGN_REPORT","payload":{"aircraft":{{aircraftJson}} } }
                """);
            await router.RouteAsync(envelope.RootElement, new ModuleConnectionContext(participant, 1, () => true,
                (to, _, _, _, _, _, _, body) => { sent.Add((to, JsonSerializer.Serialize(body))); return true; },
                (_, _) => { }, peers.First(peer => peer.ParticipantId == participant), () => peers), CancellationToken.None);
        }
    }

    [Fact]
    public void ReportFromTheClientIsAcceptedByItsReader()
    {
        var now = DateTimeOffset.UtcNow;
        var payload = JsonSerializer.SerializeToElement(CallsignSharingClient.CreatePayload(
            [Contact("1", 60.1, now.AddMilliseconds(-250)) with { Callsign = "HAWK1" }, Contact("2", 60.2, now.AddSeconds(-20)) with { Callsign = "OLD1" }], now));

        var item = Assert.Single(payload.GetProperty("aircraft").EnumerateArray());
        Assert.Equal("HAWK1", item.GetProperty("callsign").GetString());
        Assert.Equal(250, item.GetProperty("ageMs").GetInt32());
    }

    private static TrafficContactState Contact(string id, double latitude, DateTimeOffset time) =>
        new(id, null, latitude, 24, 5000, 0, 250, time);

    private static AarPeerSnapshot Peer(string id, double latitude) => new(id, id, "1", "CALL", null, true, null, 1, new HashSet<string>(),
        new Dictionary<string, string>(), JsonSerializer.Deserialize<TacticalTelemetry>(
            $$"""{"sequence":1,"sampleTimestampUtc":"2026-12-01T12:00:00Z","latitudeDeg":{{latitude}},"longitudeDeg":24,"altitudeFt":5000}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    private static VatsimCallsignTrafficFeed CreateFeed(ITrafficDataFeed inner, ICallsignSharing sharing, int pilotAltitude) => new(inner,
        new TacticalDisplaySettings { VatsimDataFeedUrl = "https://unit.test/feed.json" }, () => null,
        new HttpClient(new VatsimCallsignTrafficFeedTests.JsonHandler($$"""
            {"general":{},"pilots":[
            {"callsign":"HAWK1","latitude":60.1,"longitude":24,"altitude":{{pilotAltitude}},"groundspeed":250,"heading":0,"flight_plan":{"aircraft_short":"F18S"} },
            {"callsign":"HAWK2","latitude":60.3,"longitude":24,"altitude":{{pilotAltitude}},"groundspeed":250,"heading":0,"flight_plan":null}]}
            """)), sharing);

    private sealed class FakeSharing : ICallsignSharing
    {
        public IReadOnlyList<SharedCallsignReport> Reports { get; set; } = [];
        public List<TrafficContactState> Offered { get; } = [];
        public IReadOnlyList<SharedCallsignReport> GetReports() => Reports;
        public void Offer(IReadOnlyList<TrafficContactState> identified) => Offered.AddRange(identified);
    }
}
