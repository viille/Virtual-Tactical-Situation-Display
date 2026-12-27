using System.Text.Json;
using TacticalDisplay.App.TacticalLink;
using TacticalDisplay.Core.Models;
using TacticalLink.Server.Modules;
using TacticalLink.Server.PushNumbers;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class PushNumberTests
{
    private readonly Clock _clock = new();
    private PushNumberModuleHandler _server;

    public PushNumberTests() => _server = new PushNumberModuleHandler(_clock);

    [Fact]
    public async Task EveryoneGetsTheSameNumbers()
    {
        Assert.Equal(new[] { 1, 2, 3 }, await Ask("lead", 60, "EFIN_D_CTR", "EFHK_TWR", "EFHK_GND"));
        // Another order, another position, and one more station.
        Assert.Equal(new[] { 3, 4, 1 }, await Ask("wing", 61, "EFHK_GND", "EFTP_TWR", "EFIN_D_CTR"));
        Assert.Equal(new[] { 4, 2 }, await Ask("late", 60.5, "EFTP_TWR", "EFHK_TWR"));
    }

    [Fact]
    public async Task NumberStaysForAWhileAndIsThenFree()
    {
        await Ask("lead", 60, "EFIN_D_CTR", "EFHK_TWR");
        for (var i = 0; i < 14; i++)
        {
            _clock.Now += TimeSpan.FromMinutes(1);
            await Ask("lead", 60, "EFIN_D_CTR");
        }
        Assert.Equal(new[] { 1, 2 }, await Ask("wing", 60, "EFIN_D_CTR", "EFHK_TWR"));
        _clock.Now += TimeSpan.FromMinutes(14);
        await Ask("lead", 60, "EFIN_D_CTR");
        _clock.Now += TimeSpan.FromMinutes(2);
        Assert.Equal(new[] { 1, 2 }, await Ask("lead", 60, "EFIN_D_CTR", "EFTU_TWR"));
    }

    [Fact]
    public async Task FarAwayTheNumbersStartAgainAndAreNotDoubledWhenTheAreasMeet()
    {
        Assert.Equal(new[] { 1 }, await Ask("north", 60, "EFIN_D_CTR"));
        Assert.Equal(new[] { 1 }, await Ask("south", 20, "HECC_CTR"));
        // One aircraft sees both: the older one keeps its number.
        Assert.Equal(new[] { 2, 1 }, await Ask("middle", 40, "HECC_CTR", "EFIN_D_CTR"));
        Assert.Equal(new[] { 2 }, await Ask("south2", 20, "HECC_CTR"));
    }

    [Fact]
    public async Task NumbersSurviveARestartOfTheServer()
    {
        _server = new PushNumberModuleHandler(_clock);
        var numbers = await Send("lead", 60, new
        {
            stations = new object[]
        {
            new { callsign = "EFTU_TWR", frequency = "118.300" },
            new { callsign = "EFHK_TWR", frequency = "118.600", number = 1 },
            new { callsign = "EFIN_D_CTR", frequency = "121.300", number = 7 }
        }
        });
        Assert.Equal(1, numbers!["EFHK_TWR"]);
        Assert.Equal(7, numbers["EFIN_D_CTR"]);
        Assert.Equal(2, numbers["EFTU_TWR"]);
    }

    [Fact]
    public async Task InvalidStationsAndFloodsAreIgnored()
    {
        var numbers = await Send("lead", 60, new
        {
            stations = new object[]
        {
            1, new { callsign = "<b>", frequency = "118.600" }, new { callsign = "EFHK_TWR", frequency = "99.0000" },
            new { callsign = "EFHK_TWR", frequency = "118.600", number = -4 }, new { callsign = "EFHK_TWR", frequency = "118.600" }
        }
        });
        Assert.Equal(1, Assert.Single(numbers!).Value);
        Assert.Null(await Send("lead", 60, new { stations = Array.Empty<object>() }, wait: false));
    }

    [Fact]
    public async Task OneMemberCannotUseUpTheNumbersOfEveryone()
    {
        var given = 0;
        for (var round = 0; round < 120; round++)
            given += (await Send("flood", 60, new { stations = Enumerable.Range(0, 64).Select(index => new { callsign = $"FAKE{round}_{index}", frequency = "118.600" }) }))!.Count;
        Assert.Equal(256, given);
        Assert.Single(await Ask("lead", 60, "EFHK_TWR"));
        // The numbers that the member already has stay.
        Assert.Single(await Ask("flood", 60, "FAKE0_0"));
    }

    [Fact]
    public async Task StationCountsForTheMemberWhoStillUsesIt()
    {
        for (var round = 0; round < 4; round++) await Ask("first", 60, [.. Enumerable.Range(0, 64).Select(index => $"S{round}_{index}")]);
        for (var minute = 0; minute < 16; minute++)
        {
            _clock.Now += TimeSpan.FromMinutes(1);
            for (var round = 0; round < 4; round++) await Ask($"other{round}", 60, [.. Enumerable.Range(0, 64).Select(index => $"S{round}_{index}")]);
        }
        Assert.Single(await Ask("first", 60, "EFHK_TWR"));
    }

    [Fact]
    public void ReadsOnlyValidNumbers()
    {
        var payload = JsonSerializer.SerializeToElement(new { stations = new object[] { new { callsign = "A_TWR", frequency = "118.600", number = 3 }, new { callsign = "B_TWR", number = 4 }, 5 } });
        Assert.Equal(3, Assert.Single(PushNumberClient.ReadNumbers(payload)!).Value);
        Assert.Null(PushNumberClient.ReadNumbers(JsonSerializer.SerializeToElement(new { })));
    }

    private async Task<int[]> Ask(string participant, double latitudeDeg, params string[] callsigns)
    {
        var numbers = await Send(participant, latitudeDeg, new { stations = callsigns.Select(callsign => new { callsign, frequency = "118.600" }) });
        return callsigns.Select(callsign => numbers![callsign]).ToArray();
    }

    private async Task<Dictionary<string, int>?> Send(string participant, double latitudeDeg, object payload, bool wait = true)
    {
        if (wait) _clock.Now += TimeSpan.FromSeconds(2);
        Dictionary<string, int>? result = null;
        var telemetry = new TacticalTelemetry(1, _clock.Now, latitudeDeg, 25, 20000, 0, 0, 360);
        var peer = new AarPeerSnapshot(participant, participant, "1", participant, null, true, null, 1, new HashSet<string>(), new Dictionary<string, string>(), telemetry);
        var connection = new ModuleConnectionContext(participant, 1, () => true, (recipient, _, _, kind, _, _, _, reply) =>
        {
            Assert.Equal((participant, "PUSH_NUMBERS"), (recipient, kind));
            result = PushNumberClient.ReadNumbers(JsonSerializer.SerializeToElement(reply))!.ToDictionary(item => item.Key.Callsign, item => item.Value);
            return true;
        }, (_, _) => { }, peer);
        await _server.HandleAsync(new ModuleCommandContext(connection, new ModuleCommand("push-numbers", 1, "m", "GET_PUSH_NUMBERS", null, JsonSerializer.SerializeToElement(payload))), CancellationToken.None);
        return result;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
