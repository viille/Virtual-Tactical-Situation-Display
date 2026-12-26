using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using TacticalDisplay.App.Cloud;
using TacticalDisplay.App.Security;
using TacticalDisplay.App.TacticalLink;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using TacticalLink.Server;
using TacticalLink.Server.Callsigns;
using TacticalLink.Server.Modules;
using TacticalLink.Server.PushNumbers;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class TacticalLinkReliabilityTests
{
    private static readonly TimeSpan TestLimit = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task FailedPassDoesNotEndTheLoopAndHealthReportsAStall()
    {
        var clock = new ManualClock();
        var monitor = new BackgroundLoopMonitor(clock);
        using var stop = new CancellationTokenSource();
        var passes = 0;
        var fail = true;
        var loop = monitor.RunAsync("test", TimeSpan.FromMilliseconds(5), () =>
        {
            Interlocked.Increment(ref passes);
            return Volatile.Read(ref fail) ? throw new InvalidOperationException("simulated") : Task.CompletedTask;
        }, stop.Token);

        await WaitUntilAsync(() => Volatile.Read(ref passes) >= 5);
        Assert.Empty(monitor.GetStalledLoops());
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(["test"], monitor.GetStalledLoops());
        Volatile.Write(ref fail, false);
        await WaitUntilAsync(() => monitor.GetStalledLoops().Count == 0);

        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ListedStationsGetPushNumbersWhenTheServerSupportsIt(bool supported)
    {
        var hub = CreateHub(moduleRouter: new ModuleRouter(supported ? [new PushNumberModuleHandler()] : []));
        await using var server = await Server.StartAsync(hub);
        await using var client = server.CreateClient("first");
        using var numbers = new PushNumberClient(client, CancellationToken.None);
        var errors = 0;
        client.ModuleEventReceived += (_, message) => { if (message.Kind == "MODULE_ERROR") Interlocked.Increment(ref errors); };
        await client.ConnectAsync(CancellationToken.None);
        await WaitUntilAsync(() => client.LocalParticipantId is not null);
        AtcListGroup[] list = [new("EFHK 4 NM", [new("EFHK_ATIS", "135.080"), new("EFHK_TWR", "118.600"), new("EFHK_GND", "121.800")])];
        await client.PublishTelemetryAsync(Ownship(60.0), CancellationToken.None);
        await Task.Delay(300);
        numbers.Ask(list);

        if (supported)
        {
            await WaitUntilAsync(() => numbers.HasNumbers);
            Assert.Equal(new int?[] { null, 1, 2 }, numbers.AddNumbers(list)[0].Positions.Select(position => position.PushNumber));
        }
        else
        {
            await WaitUntilAsync(() => Volatile.Read(ref errors) == 1);
            Assert.Null(numbers.AddNumbers(list)[0].Positions[1].PushNumber);
            Assert.Equal(TacticalLinkConnectionState.Connected, client.ConnectionState);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdentifiedAircraftReachAnotherClientWhenTheServerSupportsIt(bool supported)
    {
        var hub = CreateHub(moduleRouter: new ModuleRouter(supported ? [new CallsignModuleHandler()] : []));
        await using var server = await Server.StartAsync(hub);
        await using var first = server.CreateClient("first");
        await using var second = server.CreateClient("second");
        using var firstSharing = new CallsignSharingClient(first, CancellationToken.None);
        using var secondSharing = new CallsignSharingClient(second, CancellationToken.None);
        var errors = 0;
        first.ModuleEventReceived += (_, message) => { if (message.Kind == "MODULE_ERROR") Interlocked.Increment(ref errors); };
        await first.ConnectAsync(CancellationToken.None);
        await second.ConnectAsync(CancellationToken.None);
        await WaitUntilAsync(() => first.LocalParticipantId is not null && second.LocalParticipantId is not null);
        var step = 0;
        await WaitUntilAsync(() =>
        {
            if (step++ % 5 == 0)
            {
                _ = first.PublishTelemetryAsync(Ownship(60.0), CancellationToken.None);
                _ = second.PublishTelemetryAsync(Ownship(60.1), CancellationToken.None);
            }
            return first.NearbyPeers.Count == 1 && second.NearbyPeers.Count == 1;
        });

        // A client gets reports once it has sent one itself.
        secondSharing.Offer([]);
        await Task.Delay(300);
        firstSharing.Offer([new TrafficContactState("7", "HAWK1", 60.05, 25, 20000, 90, 300, DateTimeOffset.UtcNow)]);

        if (supported)
        {
            await WaitUntilAsync(() => secondSharing.GetReports().Count == 1);
            Assert.Equal("HAWK1", Assert.Single(secondSharing.GetReports()[0].Aircraft).Callsign);
            Assert.Empty(firstSharing.GetReports());
        }
        else
        {
            await WaitUntilAsync(() => Volatile.Read(ref errors) == 1);
            Assert.Equal(TacticalLinkConnectionState.Connected, first.ConnectionState);
        }
    }

    [Fact]
    public async Task PeersStillMeetAfterAnInterestRefreshFailed()
    {
        var resolver = new FailingResolver();
        var hub = CreateHub(resolver);
        await using var server = await Server.StartAsync(hub);
        await using var first = server.CreateClient("first");
        await using var second = server.CreateClient("second");
        await first.ConnectAsync(CancellationToken.None);
        await second.ConnectAsync(CancellationToken.None);
        await WaitUntilAsync(() => first.LocalParticipantId is not null && second.LocalParticipantId is not null);
        await Task.Delay(200);
        resolver.FailuresLeft = 3;
        var step = 0;
        await WaitUntilAsync(() =>
        {
            // The server closes connections that send much more than 45 samples a second.
            if (step++ % 5 == 0)
            {
                _ = first.PublishTelemetryAsync(Ownship(60.0), CancellationToken.None);
                _ = second.PublishTelemetryAsync(Ownship(60.1), CancellationToken.None);
            }
            return resolver.FailuresLeft <= 0 && first.NearbyPeers.Count == 1 && second.NearbyPeers.Count == 1;
        });
    }

    [Fact]
    public async Task ConnectionAbortedDuringSetupLeavesNoGhost()
    {
        var hub = CreateHub(grace: TimeSpan.FromMilliseconds(50));
        using var aborted = new CancellationTokenSource();
        aborted.Cancel();
        using var socket = new ClientWebSocket();
        await hub.RunPeerAsync(socket, Participant("ghost"), aborted.Token);
        Assert.Empty(hub.GetConnectedParticipantIds());
        await WaitUntilAsync(() => hub.GetLifecycleCounts() == (0, 0, 0, 0));
    }

    [Fact]
    public async Task DisconnectRemovesPresenceWithoutTheGracePeriod()
    {
        var hub = CreateHub(grace: TimeSpan.FromMinutes(5));
        await using var server = await Server.StartAsync(hub);
        await using var client = server.CreateClient("user");
        await client.ConnectAsync(CancellationToken.None);
        await WaitUntilAsync(() => client.LocalParticipantId is not null);
        await client.DisconnectAsync();
        await WaitUntilAsync(() => hub.GetLifecycleCounts().PeerCount == 0);
        Assert.Null(client.DisconnectReason);
    }

    [Fact]
    public async Task SecondInstanceTakesOverAndTheFirstStaysOut()
    {
        var hub = CreateHub();
        await using var server = await Server.StartAsync(hub);
        await using var first = server.CreateClient("same-user");
        await using var second = server.CreateClient("same-user");
        await first.ConnectAsync(CancellationToken.None);
        await WaitUntilAsync(() => first.LocalParticipantId is not null);
        await second.ConnectAsync(CancellationToken.None);
        await WaitUntilAsync(() => first.ConnectionState == TacticalLinkConnectionState.Disconnected);
        Assert.Contains("Another VTSD", first.DisconnectReason);
        await Task.Delay(500);
        Assert.Equal(2, server.Connections);
        Assert.Equal(TacticalLinkConnectionState.Connected, second.ConnectionState);

        await first.ConnectAsync(CancellationToken.None);
        Assert.Null(first.DisconnectReason);
        await WaitUntilAsync(() => second.ConnectionState == TacticalLinkConnectionState.Disconnected);
    }

    [Fact]
    public async Task OwnReconnectIsNotMistakenForAnotherInstance()
    {
        var hub = CreateHub();
        await using var server = await Server.StartAsync(hub);
        await using var client = server.CreateClient("user");
        await client.ConnectAsync(CancellationToken.None);
        for (var expected = 2; expected <= 4; expected++)
        {
            await WaitUntilAsync(() => client.ConnectionState == TacticalLinkConnectionState.Connected && hub.GetConnectedParticipantIds().Count == 1);
            server.AbortAll();
            await WaitUntilAsync(() => server.Connections == expected);
        }
        await WaitUntilAsync(() => client.ConnectionState == TacticalLinkConnectionState.Connected);
        Assert.Null(client.DisconnectReason);
    }

    [Fact]
    public async Task SilentConnectionIsReplacedButAnsweredPingsKeepItOpen()
    {
        var timings = FastTimings with { PingInterval = TimeSpan.FromMilliseconds(50), ReceiveIdleTimeout = TimeSpan.FromMilliseconds(600) };
        await using var silent = await Server.StartAsync(async (socket, token) => await DrainAsync(socket, token));
        await using var client = silent.CreateClient("user", timings);
        await client.ConnectAsync(CancellationToken.None);
        await WaitUntilAsync(() => silent.Connections >= 3);

        // A busy build machine can stand still for a second, which must not look like a silent connection.
        var idleLimit = TimeSpan.FromSeconds(3);
        await using var answering = await Server.StartAsync(CreateHub());
        await using var healthy = answering.CreateClient("user", timings with { ReceiveIdleTimeout = idleLimit });
        await healthy.ConnectAsync(CancellationToken.None);
        await Task.Delay(idleLimit + TimeSpan.FromSeconds(1.5));
        Assert.Equal(1, answering.Connections);
        Assert.Equal(TacticalLinkConnectionState.Connected, healthy.ConnectionState);
    }

    [Fact]
    public async Task TurningAutomaticReconnectOffStopsTheAttempts()
    {
        await using var server = await Server.StartAsync(async (socket, token) =>
        {
            // CONNECT, INTEREST_UPDATE and AUTH_REFRESH; then drop the line.
            for (var index = 0; index < 3; index++) await socket.ReceiveAsync(new byte[4096], token);
        });
        await using var client = server.CreateClient("user", FastTimings with { ReconnectDelays = [TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(30)] });
        await client.ConnectAsync(CancellationToken.None);
        await WaitUntilAsync(() => server.Connections == 2 && client.ConnectionState == TacticalLinkConnectionState.Degraded);
        client.SetAutoReconnect(false);
        await WaitUntilAsync(() => client.ConnectionState == TacticalLinkConnectionState.Disconnected);
        Assert.Equal(2, server.Connections);
    }

    [Fact]
    public async Task UnansweredHandshakeTimesOut()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var uri = new Uri($"ws://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/v1");
            await using var client = new TacticalLinkClient(Cloud("user"), uri, FastTimings with { ConnectTimeout = TimeSpan.FromMilliseconds(200) });
            await Assert.ThrowsAsync<TimeoutException>(() => client.ConnectAsync(CancellationToken.None).WaitAsync(TestLimit));
            Assert.Equal(TacticalLinkConnectionState.Disconnected, client.ConnectionState);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task AnswersFromTheRefuelingServerDoNotLeadToMoreQuestions()
    {
        var recorder = new RecordingModule();
        await using var server = await Server.StartAsync(CreateHub(moduleRouter: new ModuleRouter([recorder])));
        await using var client = server.CreateClient("user");
        using var aar = new AarClient(client, CancellationToken.None);
        await client.ConnectAsync(CancellationToken.None);
        await WaitUntilAsync(() => recorder.Count("GET_STATE") > 0);
        await Task.Delay(1500);
        Assert.InRange(recorder.Count("GET_STATE"), 1, 3);
        Assert.Equal(1, server.Connections);
    }

    [Fact]
    public async Task OnlyUnansweredCommandsAreRepeatedAfterAReconnectAndNotAllAtOnce()
    {
        var recorder = new RecordingModule();
        await using var server = await Server.StartAsync(CreateHub(moduleRouter: new ModuleRouter([recorder])));
        await using var client = server.CreateClient("user");
        await client.ConnectAsync(CancellationToken.None);
        await WaitUntilAsync(() => client.LocalParticipantId is not null);
        // The server refuses more than 20 at once.
        for (var batch = 0; batch < 2; batch++)
        {
            for (var index = 0; index < 12; index++) await client.SendModuleMessageAsync("aar", 1, "HOLD", null, new { index }, CancellationToken.None);
            await client.SendModuleMessageAsync("aar", 1, "FUEL_STATUS", null, new { }, CancellationToken.None);
            await Task.Delay(1000);
        }
        Assert.Equal(24, recorder.Count("HOLD"));

        server.AbortAll();
        await WaitUntilAsync(() => recorder.Count("HOLD") == 48);

        Assert.Equal(2, recorder.Count("FUEL_STATUS"));
        Assert.Equal(2, server.Connections);
    }

    /// <summary>Answers only questions about the state.</summary>
    private sealed class RecordingModule : IModuleMessageHandler
    {
        private readonly ConcurrentQueue<string> _kinds = new();
        public string Module => "aar";
        public int ProtocolVersion => 1;
        public int Count(string kind) => _kinds.Count(item => item == kind);

        public Task HandleAsync(ModuleCommandContext context, CancellationToken cancellationToken)
        {
            _kinds.Enqueue(context.Kind);
            if (context.Kind == "GET_STATE") context.Reply("AAR_STATE", null, null, new { });
            return Task.CompletedTask;
        }
    }

    private static readonly TacticalLinkClientTimings FastTimings = new()
    {
        ReconnectDelays = [TimeSpan.FromMilliseconds(20)]
    };

    // The test tokens are not signed, so refreshing them must stay off.
    private static TacticalLinkHub CreateHub(IPeerInterestResolver? resolver = null, TimeSpan? grace = null, ModuleRouter? moduleRouter = null) =>
        new(resolver ?? new PeerInterestResolver(), grace, controlTokenLimit: 1000, controlTokensPerSecond: 1000, allowAuthRefresh: false, moduleRouter: moduleRouter);

    private static AuthenticatedParticipant Participant(string userId) =>
        new(userId, "1234567", userId.ToUpperInvariant(), null, DateTimeOffset.UtcNow.AddMinutes(10));

    private static OwnshipState Ownship(double latitude) =>
        new("own", latitude, 25, 20000, 90, 300, DateTimeOffset.UtcNow);

    private static VtsdCloudClient Cloud(string userId) => new(
        new HttpClient(new TokenHandler(userId)),
        new CloudOptions { BaseUri = new Uri("https://cloud.test/"), DashboardUri = new Uri("https://dashboard.test/") },
        new TokenStore());

    private static async Task DrainAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        while (socket.State == WebSocketState.Open) await socket.ReceiveAsync(buffer, cancellationToken);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow + TestLimit;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "The expected state was not reached in time.");
            await Task.Delay(20);
        }
    }

    private sealed class Server : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly ConcurrentDictionary<WebSocket, bool> _sockets = new();
        private readonly Uri _uri;
        private int _connections;

        private Server(Func<WebSocket, string, CancellationToken, Task> run)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            _app = builder.Build();
            _app.UseWebSockets();
            _app.Map("/v1", async (HttpContext context) =>
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                _sockets[socket] = true;
                Interlocked.Increment(ref _connections);
                try { await run(socket, context.Request.Headers.Authorization.ToString()["Bearer ".Length..], context.RequestAborted); }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
                finally { _sockets.TryRemove(socket, out _); }
            });
            _app.StartAsync().GetAwaiter().GetResult();
            _uri = new Uri(_app.Urls.First().Replace("http", "ws", StringComparison.Ordinal) + "/v1");
        }

        public int Connections => Volatile.Read(ref _connections);

        public static Task<Server> StartAsync(TacticalLinkHub hub) =>
            Task.Run(() => new Server((socket, userId, token) => hub.RunPeerAsync(socket, Participant(userId), token)));

        public static Task<Server> StartAsync(Func<WebSocket, CancellationToken, Task> run) =>
            Task.Run(() => new Server((socket, _, token) => run(socket, token)));

        public TacticalLinkClient CreateClient(string userId, TacticalLinkClientTimings? timings = null) => new(Cloud(userId), _uri, timings ?? FastTimings);

        public void AbortAll()
        {
            foreach (var socket in _sockets.Keys)
            {
                // A connection can end by itself just before this.
                try { socket.Abort(); }
                catch (ObjectDisposedException) { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            AbortAll();
            await _app.DisposeAsync();
        }
    }

    private sealed class FailingResolver : IPeerInterestResolver
    {
        private readonly PeerInterestResolver _inner = new();
        public int FailuresLeft;

        public IReadOnlyList<string> Resolve(string participantId, IReadOnlyDictionary<string, TacticalTelemetry> positions, double radiusNm) =>
            Interlocked.Decrement(ref FailuresLeft) >= 0
                ? throw new NullReferenceException("simulated race")
                : _inner.Resolve(participantId, positions, radiusNm);
    }

    private sealed class TokenHandler(string userId) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { token = userId, callsign = userId, expiresAt = DateTimeOffset.UtcNow.AddMinutes(10) }),
                    Encoding.UTF8, "application/json")
            });
    }

    private sealed class TokenStore : ISecureTokenStore
    {
        public Task<string?> GetSessionTokenAsync() => Task.FromResult<string?>("session");
        public Task SetSessionTokenAsync(string token) => Task.CompletedTask;
        public Task ClearSessionTokenAsync() => Task.CompletedTask;
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = DateTimeOffset.UtcNow.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Advance(TimeSpan time) => Interlocked.Add(ref _ticks, time.Ticks);
    }
}
