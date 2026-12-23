using System.Globalization;
using System.Net.Http;
using TacticalDisplay.App.Data;
using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class CallsignAssignmentTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    // Metres ahead of and right of the leader, flying north.
    private static readonly (double Ahead, double Right)[] Fingertip = [(0, 0), (-185, 185), (-185, -185), (-370, -370)];

    [Fact]
    public void CloseFormationIsToldApartByItsShape()
    {
        // The simulator draws everyone three seconds late, which is more than the spacing.
        var decisions = Fly(Fingertip, updates: 4, delaySeconds: 3);

        Assert.Equal(4, decisions.Count);
        for (var i = 0; i < 4; i++) Assert.Equal($"HAWK{i}", decisions[Key(i)]);
    }

    [Fact]
    public void FormationTooTightToTellApartGetsNoCallsignInsteadOfAGuess()
    {
        var decisions = Fly([(0, 0), (-10, 10)], updates: 4, delaySeconds: 2);

        Assert.Equal(2, decisions.Count);
        Assert.All(decisions.Values, Assert.Null);
    }

    [Fact]
    public void AircraftThatCannotBeToldApartKeepTheirPossibleCallsigns()
    {
        var evidence = new CallsignTrajectoryEvidence();
        Fly([(0, 0), (-10, 10)], updates: 4, delaySeconds: 2, evidence);

        Assert.Equal(["HAWK0", "HAWK1"], evidence.Possible[Key(0)].Order());
    }

    [Fact]
    public void TightFormationIsKnownFromHowItJoinedUp()
    {
        // One mile apart for the first minute, and then 30 metres.
        var decisions = Fly([(0, 0), (-30, 30)], updates: 12, delaySeconds: 3, joinsUpFromMetres: 1852);

        Assert.Equal("HAWK0", decisions[Key(0)]);
        Assert.Equal("HAWK1", decisions[Key(1)]);
    }

    [Fact]
    public void AircraftTypeTellsTheTankerFromTheFighter()
    {
        // Line astern alone is not enough.
        (double, double)[] trail = [(0, 0), (-150, 0)];
        Assert.All(Fly(trail, updates: 4, delaySeconds: 3).Values, Assert.Null);

        var decisions = Fly(trail, updates: 4, delaySeconds: 3, types: ["A332", "F18"]);
        Assert.Equal("HAWK0", decisions[Key(0)]);
        Assert.Equal("HAWK1", decisions[Key(1)]);
    }

    [Fact]
    public void AircraftFarFromItsPilotNeedsAConstantOffset()
    {
        var evidence = new CallsignTrajectoryEvidence();
        Fly([(0, 0)], updates: 5, delaySeconds: 0, evidence, simulatorOffsetNm: 20);
        Assert.True(evidence.IsFarMatchProven(Key(0), "HAWK0"));

        evidence = new CallsignTrajectoryEvidence();
        Fly([(0, 0)], updates: 5, delaySeconds: 0, evidence, simulatorOffsetNm: 20, driftNmPerUpdate: 0.5);
        Assert.False(evidence.IsFarMatchProven(Key(0), "HAWK0"));
    }

    [Fact]
    public void CallsignIsContradictedWhenTheAircraftFliesAway()
    {
        var evidence = new CallsignTrajectoryEvidence();
        Fly([(0, 0)], updates: 5, delaySeconds: 0, evidence, driftNmPerUpdate: 2, confirmed: "HAWK0");

        Assert.True(evidence.IsContradicted(Key(0), "HAWK0"));
    }

    [Theory]
    [InlineData("HAWK2", "HAWK2")]
    [InlineData("OH-ABC", null)]
    [InlineData("FAR9", null)]
    public async Task SimulatorIdIsUsedOnlyWhenThatPilotIsOnlineNearby(string simulatorId, string? expected)
    {
        var inner = new VatsimCallsignTrafficFeedTests.ManualTrafficFeed();
        // The altitudes differ too much for a match by position.
        await using var feed = new VatsimCallsignTrafficFeed(inner,
            new TacticalDisplaySettings { VatsimDataFeedUrl = "https://unit.test/feed.json" }, () => null,
            new HttpClient(new VatsimCallsignTrafficFeedTests.JsonHandler("""
                {"general":{},"pilots":[{"callsign":"HAWK2","latitude":60.1,"longitude":24,"altitude":35000,"groundspeed":250,"heading":180},
                {"callsign":"FAR9","latitude":10,"longitude":24,"altitude":35000,"groundspeed":250,"heading":180}]}
                """)));
        var published = new TaskCompletionSource<TrafficSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        feed.SnapshotReceived += (_, snapshot) => published.TrySetResult(snapshot);
        var now = DateTimeOffset.UtcNow;

        inner.Publish(new TrafficSnapshot(new OwnshipState("OWN", 60, 24, 5000, 90, 250, now),
            [new TrafficContactState("1", null, 60.1, 24, 5000, 180, 250, now, SimulatorId: simulatorId)], now));

        var result = await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(expected, Assert.Single(result.Contacts).Callsign);
    }

    [Fact]
    public void LogLimitsEachSourceAndCountsTheRest()
    {
        var buffer = new DataSourceDebugLog.LogLineBuffer(2);
        Assert.True(buffer.Add("SimConnect", "a\n", limited: true));
        Assert.False(buffer.Add("SimConnect", "b\n", limited: true));
        buffer.Add("SimConnect", "c\n", limited: true);
        buffer.Add("SimConnect", "warning\n", limited: false);
        buffer.Add("Other", "d\n", limited: true);

        Assert.Equal("a\nb\nwarning\nd\nSimConnect:1\n", buffer.Take((source, count) => $"{source}:{count}\n"));
        Assert.Equal("", buffer.Take((_, _) => "unexpected"));
    }

    private static string Key(int aircraft) => $"{aircraft}@0";

    private static IReadOnlyDictionary<string, string?> Fly(
        (double Ahead, double Right)[] formation,
        int updates,
        double delaySeconds,
        CallsignTrajectoryEvidence? evidence = null,
        double simulatorOffsetNm = 0,
        double driftNmPerUpdate = 0,
        string? confirmed = null,
        double joinsUpFromMetres = 0,
        string[]? types = null)
    {
        const double speedKt = 420;
        evidence ??= new CallsignTrajectoryEvidence();
        var history = new List<TrafficSnapshot>();
        (double Latitude, double Longitude) Position(int aircraft, double seconds, double eastNm) => (
            60 + (speedKt * seconds / 3600 + formation[aircraft].Ahead / 1852) / 60,
            25 + ((formation[aircraft].Right + (seconds < 60 ? aircraft * joinsUpFromMetres : 0)) / 1852 + eastNm) / 60 / System.Math.Cos(System.Math.PI / 3));

        for (var update = 1; update <= updates; update++)
        {
            for (var seconds = update * 15.0 - 15; seconds < update * 15; seconds += 0.5)
            {
                var time = Start.AddSeconds(seconds);
                history.Add(new TrafficSnapshot(new OwnshipState("OWN", 60, 25, 20000, 0, speedKt, time),
                    Enumerable.Range(0, formation.Length).Select(i =>
                    {
                        var (latitude, longitude) = Position(i, seconds - delaySeconds, simulatorOffsetNm + driftNmPerUpdate * seconds / 15);
                        return new TrafficContactState(i.ToString(CultureInfo.InvariantCulture), null, latitude, longitude, 20000, 0, speedKt, time, AircraftType: types?[i]);
                    }).ToArray(), time));
            }

            var reported = update * 15 - 2;
            var pilots = Enumerable.Range(0, formation.Length).Reverse().Select(i =>
            {
                var (latitude, longitude) = Position(i, reported, 0);
                return new VatsimPilotCandidate($"HAWK{i}", latitude, longitude, 20000, (int)speedKt, 0, Start.AddSeconds(reported), $"{i}", types?[i]);
            }).ToArray();
            evidence.Observe(history[^1].Contacts, VatsimCallsignMatcher.IndexHistory(history), pilots, _ => confirmed);
        }

        return evidence.Resolve(history[^1].Timestamp);
    }
}
