using System.Net;
using System.Net.Http;
using TacticalDisplay.App.Services;
using TacticalDisplay.App.ViewModels;
using TacticalDisplay.Core.Models;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class QraTests
{
    private const string Pilots = """
        {"pilots":[{"callsign":"FIN535","latitude":61.0,"longitude":25.0,"altitude":34980,"cid":1},{"callsign":"OTHER","latitude":1,"longitude":1,"altitude":1}]}
        """;

    private readonly Server _server = new() { Pilots = Pilots };
    private TrafficContactState? _contact;
    private string? _chosen;

    // The form of the real list, with the fields that are not used left out.
    private static string Scramble(int id, string status, string callsign, string type = "A320/M-SDE3FGHIRWY/LB1", double ageMinutes = 5) => $$"""
        {"id":{{id}},"status":"{{status}}","atc_cid":null,"created_at":"{{DateTime.UtcNow.AddMinutes(-ageMinutes):yyyy-MM-dd'T'HH:mm:ss.fff'Z'}}","target_aircraft_type":"{{type}}","target_callsign":"{{callsign}}"}
        """;

    private QraViewModel Create(bool hasOwnship = true) => new(new TacticalDisplaySettings { VatsimDataFeedUrl = "https://unit.test/pilots" },
        new QraService(new HttpClient(_server)), () => hasOwnship ? new("own", 60, 25, 0, 0, 0, DateTimeOffset.UtcNow) : null,
        callsign => callsign == "FIN535" ? _contact : null, () => _chosen, id => _chosen = id, default);

    private static async Task<string> TurnOnAsync(QraViewModel qra)
    {
        qra.ToggleCommand.Execute(null);
        for (var attempt = 0; attempt < 250 && qra.Text.EndsWith("LOADING"); attempt++)
        {
            await Task.Delay(20);
            qra.Update(true, DateTimeOffset.UtcNow);
        }
        return qra.Text;
    }

    [Fact]
    public async Task ReadsOnlyValidAcceptedScramblesNewestFirst()
    {
        _server.List = $$"""
            [{{Scramble(1, "Accepted", "NSZ2EB", "", 9)}}, {{Scramble(2, "Open", "FIN1")}}, {{Scramble(3, "Completed", "FIN2")}}, {{Scramble(4, "Expired", "FIN3")}},
             {{Scramble(5, "accepted", " fin535 ")}}, {{Scramble(6, "Accepted", "?!")}}, {"id":7,"status":"Accepted","created_at":"later","target_callsign":"FIN4"}, 8]
            """;
        using var service = new QraService(new HttpClient(_server));
        var accepted = await service.LoadAcceptedAsync(default);
        Assert.Equal([(5L, "FIN535", "A320"), (1L, "NSZ2EB", "")], accepted.Select(scramble => (scramble.Id, scramble.Callsign, scramble.AircraftType)));
        Assert.Equal([new("FIN535", 61, 25, 34980)], await service.LoadPositionsAsync("https://unit.test/pilots", ["FIN535"], default));
    }

    [Fact]
    public async Task ShowsWhetherTheTargetIsOnlineAndWhereItIs()
    {
        _server.List = $"[{Scramble(1, "Accepted", "FIN535")}, {Scramble(2, "Accepted", "GONE1", "", 8)}]";
        var qra = Create();
        Assert.Equal("QRA FIN535 A320  ONLINE  000T  60 NM  35000 FT\nQRA GONE1  OFFLINE", await TurnOnAsync(qra));
        Assert.True(qra.IsCaution);
        qra.Update(false, DateTimeOffset.UtcNow);
        Assert.Equal("QRA: NOT SHOWN IN A REPLAY", qra.Text);
        qra.ToggleCommand.Execute(null);
        Assert.Equal("", qra.Text);
    }

    [Fact]
    public async Task WithoutAnAcceptedScrambleVatsimIsNotRead()
    {
        _server.List = $"[{Scramble(1, "Open", "FIN535")}, {Scramble(2, "Accepted", "FIN535", ageMinutes: 121)}]";
        Assert.Equal("QRA: NO ACCEPTED SCRAMBLE", await TurnOnAsync(Create()));
        _server.List = "[]";
        _server.PilotReads = 0;
        Assert.Equal("QRA: NO ACCEPTED SCRAMBLE", await TurnOnAsync(Create()));
        Assert.Equal(0, _server.PilotReads);
    }

    [Fact]
    public async Task TheListIsReadOnceEachTimeItIsTurnedOn()
    {
        _server.List = $"[{Scramble(1, "Accepted", "FIN535")}]";
        var qra = Create();
        await TurnOnAsync(qra);
        // The scramble stays, while the target leaves VATSIM.
        _server.List = "[]";
        _server.Pilots = "{\"pilots\":[]}";
        for (var second = 1; second <= 120; second++)
        {
            qra.Update(true, DateTimeOffset.UtcNow.AddSeconds(second));
            await Task.Delay(2);
        }
        Assert.Equal("QRA FIN535 A320  OFFLINE", qra.Text);
        Assert.Equal(1, _server.ListReads);
        Assert.InRange(_server.PilotReads, 5, 10);

        qra.ToggleCommand.Execute(null);
        Assert.Equal("QRA: NO ACCEPTED SCRAMBLE", await TurnOnAsync(qra));
        Assert.Equal(2, _server.ListReads);
    }

    [Fact]
    public async Task AFailedListIsNotReadAgainByItself()
    {
        var qra = Create();
        await TurnOnAsync(qra);
        for (var second = 1; second <= 60; second++) qra.Update(true, DateTimeOffset.UtcNow.AddSeconds(second));
        Assert.Equal(1, _server.ListReads);
    }

    [Fact]
    public async Task ANetworkFailureIsNotShownAsOffline()
    {
        Assert.Equal("QRA: LIST NOT AVAILABLE - TURN QRA OFF AND ON", await TurnOnAsync(Create()));
        _server.List = $"[{Scramble(1, "Accepted", "FIN535")}]";
        _server.Pilots = null;
        Assert.Equal("QRA FIN535 A320  NO VATSIM DATA", await TurnOnAsync(Create()));
    }

    [Fact]
    public async Task WithoutAnOwnPositionOnlyTheAltitudeIsShown()
    {
        _server.List = $"[{Scramble(1, "Accepted", "FIN535")}]";
        Assert.Equal("QRA FIN535 A320  ONLINE  35000 FT", await TurnOnAsync(Create(hasOwnship: false)));
    }

    [Fact]
    public async Task ChoosesTheTargetForInterceptOnce()
    {
        _server.List = $"[{Scramble(1, "Accepted", "FIN535")}]";
        var qra = Create();
        await TurnOnAsync(qra);
        Assert.Null(_chosen);

        _contact = new TrafficContactState("T1", "FIN535", 60.5, 25, 30000, 180, 400, DateTimeOffset.UtcNow);
        qra.Update(true, DateTimeOffset.UtcNow);
        Assert.Equal("T1", _chosen);
        Assert.Contains("000T  30 NM  30000 FT", qra.Text);
        _contact = _contact with { Id = "T2" };
        qra.Update(true, DateTimeOffset.UtcNow);
        Assert.Equal("T2", _chosen);
        // The pilot turned it off, and it stays off.
        _chosen = null;
        qra.Update(true, DateTimeOffset.UtcNow);
        Assert.Null(_chosen);
    }

    [Theory]
    [InlineData("MINE", false)]
    [InlineData(null, true)]
    public async Task LeavesTheChoiceToThePilot(string? chosen, bool hasSeveral)
    {
        _server.List = $"[{Scramble(1, "Accepted", "FIN535")}{(hasSeveral ? $",{Scramble(2, "Accepted", "GONE1")}" : "")}]";
        _chosen = chosen;
        _contact = new TrafficContactState("T1", "FIN535", 60.5, 25, 30000, 180, 400, DateTimeOffset.UtcNow);
        await TurnOnAsync(Create());
        Assert.Equal(chosen, _chosen);
    }

    private sealed class Server : HttpMessageHandler
    {
        public string? List { get; set; }
        public string? Pilots { get; set; }
        public int PilotReads { get; set; }
        public int ListReads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Reading must never start a scramble.
            Assert.Equal(HttpMethod.Get, request.Method);
            var isList = request.RequestUri!.AbsoluteUri == QraService.ListUrl;
            if (isList) ListReads++;
            else PilotReads++;
            return Task.FromResult((isList ? List : Pilots) is { } text
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) }
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }
}
