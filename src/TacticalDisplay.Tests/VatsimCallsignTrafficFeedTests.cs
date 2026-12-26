using System.Net;
using System.Net.Http;
using System.Text;
using System.Collections.Concurrent;
using TacticalDisplay.App.Data;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class VatsimCallsignTrafficFeedTests
{
    [Fact]
    public async Task Enrichment_PublishesSimulatorTrafficWhileVatsimRefreshIsPending()
    {
        var handler = new BlockingHandler();
        var inner = new ManualTrafficFeed();
        var settings = new TacticalDisplaySettings { VatsimDataFeedUrl = "https://unit.test/feed.json" };
        await using var feed = new VatsimCallsignTrafficFeed(inner, settings, () => null, new HttpClient(handler));
        var published = System.Threading.Channels.Channel.CreateUnbounded<TrafficSnapshot>();
        feed.SnapshotReceived += (_, snapshot) => published.Writer.TryWrite(snapshot);

        var start = DateTimeOffset.UtcNow;
        try
        {
            inner.Publish(Snapshot(start, "FIRST1"));
            await handler.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            inner.Publish(Snapshot(start.AddSeconds(1), "SECOND1"));

            var first = await published.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            var second = await published.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(start, first.Timestamp);
            Assert.Equal("FIRST1", Assert.Single(first.Contacts).Callsign);
            Assert.Equal(start.AddSeconds(1), second.Timestamp);
            Assert.Equal("SECOND1", Assert.Single(second.Contacts).Callsign);
        }
        finally
        {
            handler.Release(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }

    [Fact]
    public async Task Enrichment_OwnshipIdentityChangeRevokesPreviouslyPublishedOwnCallsign()
    {
        var inner = new ManualTrafficFeed();
        var settings = new TacticalDisplaySettings { VatsimDataFeedUrl = "https://unit.test/feed.json" };
        VatsimOwnshipIdentity identity = new("99999", "OTHER");
        var feed = new VatsimCallsignTrafficFeed(
            inner,
            settings,
            () => identity,
            new HttpClient(new JsonHandler("""
                {"general":{},"pilots":[{"callsign":"OWN2","latitude":60.1,"longitude":24,"altitude":5000,"groundspeed":250,"heading":180,"cid":23456}]}
                """)));
        var firstPublished = new TaskCompletionSource<TrafficSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPublished = new TaskCompletionSource<TrafficSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishedCount = 0;
        feed.SnapshotReceived += (_, snapshot) =>
        {
            if (Interlocked.Increment(ref publishedCount) == 1) firstPublished.TrySetResult(snapshot);
            else secondPublished.TrySetResult(snapshot);
        };

        var now = DateTimeOffset.UtcNow;
        inner.Publish(Snapshot(now, null));
        var initial = await firstPublished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("OWN2", Assert.Single(initial.Contacts).Callsign);

        identity = new VatsimOwnshipIdentity("23456", null);
        inner.Publish(Snapshot(now.AddSeconds(1), null));
        var afterIdentityChange = await secondPublished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var contact = Assert.Single(afterIdentityChange.Contacts);
        Assert.Null(contact.Callsign);
        Assert.True(contact.CallsignRevoked);
        await feed.DisposeAsync();
    }

    [Fact]
    public async Task Enrichment_FormationBecomingAmbiguousRetainsConfirmedLabelsForActiveContactLifetime()
    {
        var inner = new ManualTrafficFeed();
        var settings = new TacticalDisplaySettings { VatsimDataFeedUrl = "https://unit.test/feed.json" };
        var feed = new VatsimCallsignTrafficFeed(inner, settings, () => null,
            new HttpClient(new JsonHandler("""
                {"general":{},"pilots":[{"callsign":"RETRO61","latitude":60.1,"longitude":24,"altitude":5000,"groundspeed":250,"heading":90},{"callsign":"RETRO62","latitude":60.12,"longitude":24,"altitude":5000,"groundspeed":250,"heading":90}]}
                """)));
        var published = new ConcurrentQueue<TrafficSnapshot>();
        using var signal = new SemaphoreSlim(0);
        feed.SnapshotReceived += (_, snapshot) =>
        {
            published.Enqueue(snapshot);
            signal.Release();
        };

        var start = DateTimeOffset.UtcNow;
        inner.Publish(FormationSnapshot(start, 60.1, 60.12));
        await signal.WaitAsync(TimeSpan.FromSeconds(5));
        var initial = published.Last();
        Assert.Equal("RETRO61", initial.Contacts[0].Callsign);
        Assert.Equal("RETRO62", initial.Contacts[1].Callsign);

        inner.Publish(FormationSnapshot(start.AddSeconds(1), 60.11, 60.11));
        await signal.WaitAsync(TimeSpan.FromSeconds(5));
        var ambiguous = published.Last();
        Assert.Equal("RETRO61", ambiguous.Contacts[0].Callsign);
        Assert.Equal("RETRO62", ambiguous.Contacts[1].Callsign);

        inner.Publish(FormationSnapshot(start.AddSeconds(16), 60.11, 60.11));
        await signal.WaitAsync(TimeSpan.FromSeconds(5));
        var retained = published.Last();
        Assert.Equal("RETRO61", retained.Contacts[0].Callsign);
        Assert.Equal("RETRO62", retained.Contacts[1].Callsign);

        inner.Publish(FormationSnapshot(start.AddSeconds(181), 60.11, 60.11));
        await signal.WaitAsync(TimeSpan.FromSeconds(5));
        var retainedLongTerm = published.Last();
        Assert.Equal("RETRO61", retainedLongTerm.Contacts[0].Callsign);
        Assert.Equal("RETRO62", retainedLongTerm.Contacts[1].Callsign);

        inner.Publish(FormationSnapshot(start.AddSeconds(182), 60.1, 60.12));
        await signal.WaitAsync(TimeSpan.FromSeconds(5));
        var confirmedAgain = published.Last();
        Assert.All(confirmedAgain.Contacts, contact =>
        {
            Assert.False(contact.CallsignRevoked);
            Assert.NotNull(contact.Callsign);
        });
        Assert.All(published, snapshot => Assert.Equal(
            snapshot.Contacts.Where(contact => contact.Callsign is not null)
                .Select(contact => contact.Callsign!.Trim().ToUpperInvariant()).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            snapshot.Contacts.Count(contact => contact.Callsign is not null)));
        await feed.DisposeAsync();
    }

    [Theory]
    [InlineData(100, "OLD1")]
    [InlineData(181, null)]
    public async Task Enrichment_CallsignIsReleasedOnlyAfterItsPilotHasBeenAwayForLong(int secondsAway, string? expected)
    {
        var inner = new ManualTrafficFeed();
        await using var feed = new VatsimCallsignTrafficFeed(inner, new TacticalDisplaySettings { VatsimDataFeedUrl = "https://unit.test/feed.json" },
            () => null, new HttpClient(new JsonHandler("""
                {"general":{},"pilots":[{"callsign":"OLD1","latitude":60.1,"longitude":24,"altitude":5000,"groundspeed":250,"heading":180},{"callsign":"FAR1","latitude":10,"longitude":24,"altitude":5000,"groundspeed":250,"heading":180}]}
                """)));
        var published = System.Threading.Channels.Channel.CreateUnbounded<TrafficSnapshot>();
        feed.SnapshotReceived += (_, snapshot) => published.Writer.TryWrite(snapshot);
        var start = DateTimeOffset.UtcNow;
        async Task<string?> PublishAsync(int seconds, double latitude, bool pilotAway)
        {
            var timestamp = start.AddSeconds(seconds);
            var contacts = new List<TrafficContactState> { new("T1", null, latitude, 24, 5000, 180, 250, timestamp) };
            // A direct contact reserves its callsign, which takes the pilot out of the candidates.
            if (pilotAway) contacts.Add(new("link", "OLD1", 61, 24, 5000, 180, 250, timestamp, Source: TrackSource.TacticalLink));
            inner.Publish(new TrafficSnapshot(new OwnshipState("OWN", 60, 24, 5000, 90, 250, timestamp), contacts, timestamp));
            var result = await published.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            return result.Contacts.Single(contact => contact.Id == "T1").Callsign;
        }

        Assert.Equal("OLD1", await PublishAsync(0, 60.1, pilotAway: false));
        await PublishAsync(secondsAway, 62, pilotAway: true);
        Assert.Equal(expected, await PublishAsync(secondsAway + 1, 62, pilotAway: false));
    }

    [Fact]
    public async Task Enrichment_FailingReceiverGetsEachSnapshotOnlyOnce()
    {
        var inner = new ManualTrafficFeed();
        await using var feed = new VatsimCallsignTrafficFeed(inner, new TacticalDisplaySettings { VatsimDataFeedUrl = "https://unit.test/feed.json" },
            () => null, new HttpClient(new JsonHandler("""{"general":{},"pilots":[]}""")));
        var received = 0;
        feed.SnapshotReceived += (_, _) => { received++; throw new InvalidOperationException("receiver failed"); };

        for (var second = 0; second < 2; second++)
            inner.Publish(Snapshot(DateTimeOffset.UtcNow.AddSeconds(second), null));

        Assert.Equal(2, received);
    }

    [Fact]
    public async Task Enrichment_WeakReplacementDoesNotExtendPreviousCallsign()
    {
        var inner = new ManualTrafficFeed();
        var settings = new TacticalDisplaySettings { VatsimDataFeedUrl = "https://unit.test/feed.json" };
        await using var feed = new VatsimCallsignTrafficFeed(inner, settings, () => null,
            new HttpClient(new JsonHandler("""
                {"general":{},"pilots":[{"callsign":"OLD1","latitude":60.1,"longitude":24,"altitude":5000,"groundspeed":250,"heading":180},{"callsign":"NEW1","latitude":60.2,"longitude":24,"altitude":5500,"groundspeed":250,"heading":180}]}
                """)));
        var published = System.Threading.Channels.Channel.CreateUnbounded<TrafficSnapshot>();
        feed.SnapshotReceived += (_, snapshot) => published.Writer.TryWrite(snapshot);

        var start = DateTimeOffset.UtcNow;
        var initial = Snapshot(start, null);
        inner.Publish(initial);
        var confirmed = await published.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("OLD1", Assert.Single(confirmed.Contacts).Callsign);

        foreach (var seconds in new[] { 10, 25, 31 })
        {
            var timestamp = start.AddSeconds(seconds);
            inner.Publish(new TrafficSnapshot(initial.Ownship with { Timestamp = timestamp },
                [initial.Contacts[0] with { LatitudeDeg = 60.2, Timestamp = timestamp }], timestamp));
            var result = await published.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            var contact = Assert.Single(result.Contacts);
            if (seconds < 31)
            {
                Assert.Equal("OLD1", contact.Callsign);
            }
            else
            {
                Assert.Null(contact.Callsign);
                Assert.True(contact.CallsignRevoked);
            }
        }
    }

    [Fact]
    public async Task Enrichment_DirectTacticalCallsignIsReservedBeforeVatsimConfirmation()
    {
        var inner = new ManualTrafficFeed();
        var settings = new TacticalDisplaySettings { VatsimDataFeedUrl = "https://unit.test/feed.json" };
        var feed = new VatsimCallsignTrafficFeed(inner, settings, () => null,
            new HttpClient(new JsonHandler("""{"general":{},"pilots":[{"callsign":"VIPER11","latitude":60.1,"longitude":24,"altitude":5000,"groundspeed":250,"heading":90,"cid":12345}]}""")));
        var received = new TaskCompletionSource<TrafficSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        feed.SnapshotReceived += (_, snapshot) => received.TrySetResult(snapshot);
        var now = DateTimeOffset.UtcNow;
        var snapshot = new TrafficSnapshot(new OwnshipState("OWN", 60, 24, 5000, 0, 250, now),
        [
            new TrafficContactState("sim:1", null, 60.1, 24, 5000, 90, 250, now),
            new TrafficContactState("tactical:random", "VIPER11", 60.1, 24, 5000, 90, 250, now, Source: TrackSource.TacticalLink)
        ], now);
        inner.Publish(snapshot);
        var published = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("VIPER11", Assert.Single(published.Contacts, contact => contact.Source == TrackSource.TacticalLink).Callsign);
        Assert.Null(Assert.Single(published.Contacts, contact => contact.Id == "sim:1").Callsign);
        await feed.DisposeAsync();
    }

    [Fact]
    public async Task Enrichment_KeepsMatchesWhenTheOwnPilotIsMissingDuringAnOutage()
    {
        var inner = new ManualTrafficFeed();
        var settings = new TacticalDisplaySettings { VatsimDataFeedUrl = "https://unit.test/feed.json" };
        await using var feed = new VatsimCallsignTrafficFeed(inner, settings, () => new VatsimOwnshipIdentity("99999", null), new HttpClient(new JsonHandler("""
            {"general":{},"pilots":[{"callsign":"OWN1","latitude":10,"longitude":10,"altitude":5000,"groundspeed":250,"heading":180,"cid":99999},
            {"callsign":"OTHER2","latitude":60.1,"longitude":24,"altitude":5000,"groundspeed":250,"heading":180,"cid":23456}]}
            """)));
        var published = System.Threading.Channels.Channel.CreateUnbounded<TrafficSnapshot>();
        feed.SnapshotReceived += (_, snapshot) => published.Writer.TryWrite(snapshot);
        var now = DateTimeOffset.UtcNow;
        inner.Publish(Snapshot(now, null));
        Assert.Equal("OTHER2", Assert.Single((await published.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Contacts).Callsign);

        // The last successful download is so old that its pilots no longer count.
        typeof(VatsimCallsignTrafficFeed).GetField("_lastSuccessfulRefreshAt", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(feed, now.AddHours(-1));
        inner.Publish(Snapshot(now.AddSeconds(1), null));

        var contact = Assert.Single((await published.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Contacts);
        Assert.Equal("OTHER2", contact.Callsign);
        Assert.False(contact.CallsignRevoked);
    }

    private static TrafficSnapshot Snapshot(DateTimeOffset timestamp, string? callsign) =>
        new(new OwnshipState("OWN", 60, 24, 5000, 90, 250, timestamp),
            [new TrafficContactState("T1", callsign, 60.1, 24, 5000, 180, 250, timestamp)], timestamp);

    private static TrafficSnapshot FormationSnapshot(DateTimeOffset timestamp, double firstLatitude, double secondLatitude) =>
        new(new OwnshipState("OWN", 60, 24, 5000, 0, 250, timestamp),
            [new TrafficContactState("T1", null, firstLatitude, 24, 5000, 90, 250, timestamp),
             new TrafficContactState("T2", null, secondLatitude, 24, 5000, 90, 250, timestamp)], timestamp);

    internal sealed class ManualTrafficFeed : ITrafficDataFeed
    {
        public event EventHandler<TrafficSnapshot>? SnapshotReceived;
        public event EventHandler<bool>? ConnectionChanged { add { } remove { } }
        public bool IsConnected => true;
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Publish(TrafficSnapshot snapshot) => SnapshotReceived?.Invoke(this, snapshot);
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource<HttpResponseMessage> _response =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RequestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release(HttpResponseMessage response) => _response.TrySetResult(response);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestStarted.TrySetResult();
            return await _response.Task.WaitAsync(cancellationToken);
        }
    }

    internal sealed class JsonHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
    }
}
