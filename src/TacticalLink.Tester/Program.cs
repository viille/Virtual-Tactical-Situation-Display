using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

if (args.Length != 0)
{
    if (args is ["--remote-relay", var keyPath])
    {
        await RelaySmokeTest.RunRemoteAsync(keyPath);
        return;
    }

    if (args is ["--create-relay-key", var privateKeyPath])
    {
        RelaySmokeTest.CreateKeyPair(privateKeyPath);
        return;
    }

    if (args is ["--production"])
    {
        await ProductionSmokeTest.RunAsync();
        return;
    }

    if (args.Length != 2 || args[0] != "--relay")
    {
        Console.Error.WriteLine("Usage: TacticalLink.Tester [--relay <server-exe> | --production | --remote-relay <private-pem> | --create-relay-key <private-pem>]");
        Environment.ExitCode = 2;
        return;
    }

    await RelaySmokeTest.RunAsync(args[1]);
    return;
}

var start = DateTimeOffset.UtcNow;
var settings = new TacticalDisplaySettings();
var classification = new ClassificationConfig();
var repository = new TrafficRepository();
var baseline = new TrafficRepository();
var ownship = new OwnshipState("ownship", 60, 25, 10000, 0, 250, start);
var simulator = new TrafficContactState("sim:1", "SIM01", 60.1, 25, 11000, 180, 250, start);
var first = new TrafficSnapshot(ownship, [simulator], start);
var second = new TrafficSnapshot(
    ownship with { LatitudeDeg = 60.001, Timestamp = start.AddSeconds(1) },
    [simulator with { LatitudeDeg = 60.099, Timestamp = start.AddSeconds(1) }],
    start.AddSeconds(1));
foreach (var snapshot in new[] { first, second })
{
    repository.ApplySnapshot(snapshot, classification, settings);
    baseline.ApplySnapshot(snapshot, classification, settings);
}

var expected = baseline.BuildPicture(settings).Targets.Single();
var peer = new TacticalPeer("peer", "TEST01", null, new HashSet<string>(),
    new Dictionary<string, string>(), null, null);
var telemetry = new TacticalTelemetry(1, start.AddSeconds(2), 60.04, 25, 10500, 180, 180, 250);
Update("Peer appears while simulator feed is idle", [peer with { LatestTelemetry = telemetry }], telemetry.SampleTimestampUtc);
var initialRange = Target("tactical:peer").RangeNm;
telemetry = telemetry with { Sequence = 2, SampleTimestampUtc = start.AddSeconds(3), LatitudeDeg = 60.03 };
Update("Peer moves without a new simulator sample", [peer with { LatestTelemetry = telemetry }], telemetry.SampleTimestampUtc);
Require(Target("tactical:peer").RangeNm < initialRange, "Peer range did not decrease.");

Update("Peer disconnects", [], start.AddSeconds(4));
Require(repository.Count == 1, "Disconnected peer remained visible.");

telemetry = telemetry with { Sequence = 1, SampleTimestampUtc = start.AddSeconds(5) };
Update("Peer reconnects", [peer with { LatestTelemetry = telemetry }], telemetry.SampleTimestampUtc);
_ = Target("tactical:peer");

Update("Old peer telemetry expires",
    [peer with { LatestTelemetry = telemetry }],
    telemetry.SampleTimestampUtc.AddSeconds(settings.RemoveAfterSeconds + 1));
Require(repository.Count == 1, "Expired peer remained visible.");
Console.WriteLine("All TacticalLink traffic checks passed.");

void Update(string scenario, IReadOnlyList<TacticalPeer> peers, DateTimeOffset timestamp)
{
    Console.WriteLine(scenario);
    repository.UpdateTacticalLinkPeers(peers, timestamp, classification, settings);
    var actual = Target("sim:1");
    Require(repository.Ownship == second.Ownship && actual.ClosureKt == expected.ClosureKt &&
        actual.RangeNm == expected.RangeNm && actual.IsStale == expected.IsStale &&
        actual.History.SequenceEqual(expected.History), "Peer update changed the simulator track or ownship.");
}

ComputedTarget Target(string id) => repository.BuildPicture(settings).Targets.Single(target => target.Id == id);

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
