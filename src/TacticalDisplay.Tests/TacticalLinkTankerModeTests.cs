using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using TacticalDisplay.App.TacticalLink;
using TacticalDisplay.Core.Models;
using TacticalLink.Server;
using TacticalDisplay.Core.Services;
using TacticalLink.Server.Aar;
using TacticalLink.Server.Modules;
using Xunit;

namespace TacticalDisplay.Tests;

/// <summary>The real client against the real server, joined by a socket in memory.</summary>
public sealed class TacticalLinkTankerModeTests
{
    [Fact]
    public async Task ClientKnowsThatItJoinedAsTanker()
    {
        using var server = new Server();
        var tanker = server.Connect("t", "KC135");
        await tanker.WaitFor(() => tanker.Link.LocalParticipantId is not null);
        tanker.Send("JOIN_AS_TANKER", new { });
        await tanker.WaitFor(() => tanker.Aar.State.LastEventKind == "TANKER_MODE_JOINED");
        await tanker.WaitFor(() => tanker.Aar.IsTankerJoined);
        tanker.Send("LEAVE_TANKER_MODE", new { });
        await tanker.WaitFor(() => !tanker.Aar.IsTankerJoined);
    }

    private const string Track = "60;25;90;50;10;L;22000;400";

    [Fact]
    public async Task ReceiverSeesTheTrackUntilTheTankerLeaves()
    {
        using var server = new Server();
        var tanker = server.Connect("t", "KC135");
        tanker.Send("SET_TANKER_TRACK", new { track = Track });
        await tanker.WaitFor(() => tanker.Aar.State.LastEventKind == "MODULE_ERROR");
        tanker.Send("JOIN_AS_TANKER", new { });
        tanker.Send("SET_TANKER_TRACK", new { track = Track });
        await tanker.WaitFor(() => tanker.Aar.State.SharedTrack == Track);

        // Also for someone who arrives later.
        var receiver = server.Connect("r", "F35A");
        string? Seen() => receiver.Link.NearbyPeers.FirstOrDefault()?.OperationalStates.GetValueOrDefault("tankerTrack");
        await receiver.WaitFor(() => Seen() == Track);

        tanker.Send("SET_TANKER_TRACK", new { track = "60;25;90;5000;10;L;22000;400" });
        await tanker.WaitFor(() => tanker.Aar.State.LastEventKind == "MODULE_ERROR");
        tanker.Send("SET_TANKER_AVAILABILITY", new { availability = "Available" });
        await receiver.WaitFor(() => receiver.Link.NearbyPeers.FirstOrDefault()?.OperationalStates.GetValueOrDefault("tankerAvailability") == "Available");
        Assert.Equal(Track, Seen());

        tanker.Send("SET_TANKER_TRACK", new { track = (string?)null });
        await receiver.WaitFor(() => receiver.Link.NearbyPeers.Count > 0 && Seen() is null);
        tanker.Send("SET_TANKER_TRACK", new { track = Track });
        await receiver.WaitFor(() => Seen() == Track);
        tanker.Send("LEAVE_TANKER_MODE", new { });
        await receiver.WaitFor(() => receiver.Link.NearbyPeers.Count > 0 && Seen() is null);
        Assert.False(tanker.Aar.IsTankerJoined);
    }

    [Theory]
    [InlineData("app", true)]
    [InlineData("restarted", false)]
    public async Task TrackSurvivesALostConnectionButNotARestart(string instance, bool isKept)
    {
        using var server = new Server();
        var tanker = server.Connect("t", "KC135");
        tanker.Send("JOIN_AS_TANKER", new { });
        tanker.Send("SET_TANKER_TRACK", new { track = Track });
        await tanker.WaitFor(() => tanker.Aar.State.SharedTrack == Track);
        var receiver = server.Connect("r", "F35A");
        string? Seen() => receiver.Link.NearbyPeers.FirstOrDefault()?.OperationalStates.GetValueOrDefault("tankerTrack");
        await receiver.WaitFor(() => Seen() == Track);

        var again = server.Connect("t", "KC135", instance);
        await again.WaitFor(() => again.Link.LocalParticipantId is not null && again.Link.LocalOperationalStates.ContainsKey("tankerTrack") == isKept);
        await again.WaitFor(() => again.Aar.IsTankerJoined == isKept);
        await receiver.WaitFor(() => receiver.Link.NearbyPeers.Count > 0 && (Seen() == Track) == isKept);
    }

    /// <summary>The server that runs before this fix only answers the command.</summary>
    [Fact]
    public void AnswerOfAnOldServerIsEnough()
    {
        var link = new TacticalLinkClient(null!);
        using var aar = new AarClient(link, CancellationToken.None);
        var sequence = 0;
        void Receive(string kind, string availability) => link.HandleMessage(JsonSerializer.Serialize(new
        {
            protocolVersion = 1,
            type = "MODULE_EVENT",
            module = "aar",
            moduleProtocolVersion = 1,
            transportSequence = ++sequence,
            kind,
            payload = new { availability }
        }));
        Receive("TANKER_MODE_JOINED", "Unavailable");
        Assert.True(aar is { IsTankerJoined: true, IsTankerAvailable: false });
        Receive("TANKER_AVAILABILITY_UPDATED", "Available");
        Assert.True(aar.IsTankerAvailable);
        Receive("TANKER_MODE_LEFT", "Off");
        Assert.False(aar.IsTankerJoined);
    }

    private sealed class Server : IDisposable
    {
        private readonly TacticalLinkHub _hub;
        private readonly CancellationTokenSource _stop = new();

        public Server()
        {
            var aar = new AarModuleHandler(new NoRegistry());
            _hub = new TacticalLinkHub(new PeerInterestResolver(), moduleRouter: new ModuleRouter([aar]), aarModuleHandler: aar);
        }

        public Crew Connect(string user, string type, string instance = "app")
        {
            var socket = new Socket();
            _ = _hub.RunPeerAsync(socket, new AuthenticatedParticipant(user, "1234567", user.ToUpperInvariant() + "1", type, DateTimeOffset.UtcNow.AddMinutes(2)), _stop.Token);
            return new Crew(socket, instance, _stop.Token);
        }

        public void Dispose() { _stop.Cancel(); _stop.Dispose(); }
    }

    private sealed class Crew
    {
        private readonly Socket _socket;
        private int _sequence;

        public Crew(Socket socket, string instance, CancellationToken token)
        {
            _socket = socket;
            Aar = new AarClient(Link, token);
            Write(new { protocolVersion = 1, type = "CONNECT", clientInstanceId = instance });
            Fly();
            _ = Task.Run(async () => { await foreach (var text in socket.ToClient.Reader.ReadAllAsync(token)) Link.HandleMessage(text); }, token);
        }

        public TacticalLinkClient Link { get; } = new(null!);
        public AarClient Aar { get; }

        public void Fly() => Write(new { protocolVersion = 1, type = "TELEMETRY", sequence = ++_sequence, sampleTimestampUtc = DateTimeOffset.UtcNow, latitudeDeg = 60, longitudeDeg = 25, altitudeFt = 22000, headingDeg = 90, groundTrackDeg = 90, speedKt = 400 });
        public void Send(string kind, object payload) => Write(new { protocolVersion = 1, type = "MODULE_MESSAGE", module = "aar", moduleProtocolVersion = 1, messageId = Guid.NewGuid().ToString("N"), kind, payload });
        private void Write(object message) => _socket.ToServer.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(message));

        public async Task WaitFor(Func<bool> condition)
        {
            for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(50);
            Assert.True(condition(), $"Last event {Aar.State.LastEventKind}, error {Aar.State.LastError}");
        }
    }

    private sealed class NoRegistry : IAarRegistryProvider
    {
        public AarRegistrySnapshot? Current => null;
        public bool IsAvailable => false;
        public string? Status => null;
        public event EventHandler? Changed { add { } remove { } }
    }

    private sealed class Socket : WebSocket
    {
        public Channel<byte[]> ToServer { get; } = Channel.CreateUnbounded<byte[]>();
        public Channel<string> ToClient { get; } = Channel.CreateUnbounded<string>();
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override void Dispose() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            var bytes = await ToServer.Reader.ReadAsync(cancellationToken);
            bytes.CopyTo(buffer.AsSpan());
            return new(bytes.Length, WebSocketMessageType.Text, true);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            ToClient.Writer.TryWrite(Encoding.UTF8.GetString(buffer));
            return Task.CompletedTask;
        }
    }
}
