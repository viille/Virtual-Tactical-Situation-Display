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

        public Crew Connect(string user, string type)
        {
            var socket = new Socket();
            _ = _hub.RunPeerAsync(socket, new AuthenticatedParticipant(user, "1234567", user.ToUpperInvariant() + "1", type, DateTimeOffset.UtcNow.AddMinutes(2)), _stop.Token);
            return new Crew(socket, _stop.Token);
        }

        public void Dispose() { _stop.Cancel(); _stop.Dispose(); }
    }

    private sealed class Crew
    {
        private readonly Socket _socket;
        private int _sequence;

        public Crew(Socket socket, CancellationToken token)
        {
            _socket = socket;
            Aar = new AarClient(Link, token);
            Write(new { protocolVersion = 1, type = "CONNECT", clientInstanceId = "app" });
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
