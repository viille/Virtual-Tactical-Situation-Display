using System.Net.WebSockets;
using System.IO;
using System.Text;
using System.Text.Json;
using TacticalDisplay.App.Cloud;
using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.TacticalLink;

/// <summary>Explicitly opt-in global TacticalLink connection; owns only transient peer state.</summary>
public sealed class TacticalLinkClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly VtsdCloudClient _cloud;
    private readonly Uri _serverUri;
    private readonly string _clientInstanceId = Guid.NewGuid().ToString("N");
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly object _telemetryLock = new();
    private readonly object _peerLock = new();
    private readonly Dictionary<string, TacticalPeer> _peers = new(StringComparer.Ordinal);
    /// <summary>A command without an answer is repeated after a reconnect. An older one belongs to a situation that is over.</summary>
    private static readonly TimeSpan CommandRetention = TimeSpan.FromMinutes(2);
    /// <summary>The server accepts 15 messages a second after the first 20.</summary>
    private static readonly TimeSpan ResendInterval = TimeSpan.FromMilliseconds(100);
    private readonly Dictionary<string, PendingModuleMessage> _pendingModuleMessages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Revision, string Fingerprint, DateTimeOffset SeenAt)> _operationRevisions = new(StringComparer.Ordinal);
    private const string ReplacedCloseReason = "reconnected";
    private static readonly TimeSpan ReconnectDelayStep = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan OperationRevisionRetention = TimeSpan.FromHours(24);
    private DateTimeOffset _nextOperationRevisionPrune;
    private readonly Dictionary<string, ITacticalLinkClientModule> _modules = new(StringComparer.Ordinal);
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _connectionCts;
    private Task? _receiveTask;
    private long _sequence;
    private long _moduleTransportSequence;
    private string? _participantId;
    private string? _callsign;
    private CancellationToken _applicationToken;
    private CancellationTokenSource? _reconnectCts;
    private Task? _reconnectTask;
    private bool _explicitDisconnectRequested;
    private HashSet<string> _localCapabilities = ["identity", "telemetry"];
    private Dictionary<string, string> _localOperationalStates = [];
    private bool _autoReconnect = true;
    private double _interestRadiusNm = 200;
    private bool _debugDiagnostics;
    private OwnshipState? _previousOwnship;
    private long _lastReceivedTick;
    private readonly ServerClockEstimator _serverClock = new();
    private bool _clockWarningLogged;
    private readonly TacticalLinkClientTimings _timings;

    public TacticalLinkClient(VtsdCloudClient cloud, Uri? serverUri = null) : this(cloud, serverUri, new TacticalLinkClientTimings()) { }

    internal TacticalLinkClient(VtsdCloudClient cloud, Uri? serverUri, TacticalLinkClientTimings timings)
    {
        _cloud = cloud;
        _timings = timings;
        _serverUri = serverUri ?? new Uri("wss://link.vtsd.app/v1");
    }

    public TacticalLinkConnectionState ConnectionState { get; private set; } = TacticalLinkConnectionState.Disconnected;
    internal bool ProtocolRejected => _explicitDisconnectRequested && ConnectionState == TacticalLinkConnectionState.Disconnected;
    public IReadOnlyList<TacticalPeer> NearbyPeers { get { lock (_peerLock) return _peers.Values.ToArray(); } }
    /// <summary>Why the link ended without a user request; null while connecting, connected or after a normal disconnect.</summary>
    public string? DisconnectReason { get; private set; }
    public string? LocalParticipantId => _participantId;
    /// <summary>Server time minus the clock of this PC. Positions are exchanged in server time so that PC clocks need not agree.</summary>
    public TimeSpan ServerClockOffset => _serverClock.Offset;
    public string? LocalCallsign => _callsign;
    public string? LocalAircraftType { get; private set; }
    public IReadOnlySet<string> LocalCapabilities => _localCapabilities;
    public IReadOnlyDictionary<string, string> LocalOperationalStates => _localOperationalStates;
    public event EventHandler? StateChanged;
    public event EventHandler<TacticalLinkModuleEvent>? ModuleEventReceived;
    public event EventHandler<string>? ModuleProtocolError;

    public async Task ConnectAsync(CancellationToken cancellationToken, bool autoReconnect = true, double interestRadiusNm = 200, bool debugDiagnostics = false)
    {
        if (ConnectionState is TacticalLinkConnectionState.Connected or TacticalLinkConnectionState.Connecting) return;
        _reconnectCts?.Cancel();
        if (_reconnectTask is not null) { try { await _reconnectTask.ConfigureAwait(false); } catch (OperationCanceledException) { } }
        _explicitDisconnectRequested = false;
        DisconnectReason = null;
        _applicationToken = cancellationToken;
        _autoReconnect = autoReconnect;
        _interestRadiusNm = System.Math.Clamp(interestRadiusNm, 10, 500);
        _debugDiagnostics = debugDiagnostics;
        SetState(TacticalLinkConnectionState.Connecting);
        try { await ConnectCoreAsync(cancellationToken).ConfigureAwait(false); }
        catch
        {
            MarkConnectionFailed();
            throw;
        }
    }

    private async Task ConnectCoreAsync(CancellationToken cancellationToken)
    {
        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectTimeout.CancelAfter(_timings.ConnectTimeout);
        try { await ConnectCoreAsync(connectTimeout.Token, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException ex) when (connectTimeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("TacticalLink did not respond in time.", ex);
        }
    }

    private async Task ConnectCoreAsync(CancellationToken connectToken, CancellationToken cancellationToken)
    {
        var token = await _cloud.CreateTacticalLinkTokenAsync(connectToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token.Token) || string.IsNullOrWhiteSpace(token.Callsign))
            throw new CloudApiException("VTSD Cloud did not return a complete TacticalLink identity.", errorCode: "TACTICAL_LINK_IDENTITY");

        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {token.Token}");
        _socket = socket;
        Interlocked.Exchange(ref _moduleTransportSequence, 0);
        await socket.ConnectAsync(_serverUri, connectToken).ConfigureAwait(false);
        if (_explicitDisconnectRequested) throw new OperationCanceledException("TacticalLink was disconnected while connecting.");
        _callsign = token.Callsign;
        _connectionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        SetState(TacticalLinkConnectionState.Connected);
        LocalAircraftType = token.AircraftType;
        await SendAsync(new { type = "CONNECT", clientInstanceId = _clientInstanceId }, connectToken).ConfigureAwait(false);
        await SendAsync(new { type = "INTEREST_UPDATE", radiusNm = _interestRadiusNm }, connectToken).ConfigureAwait(false);
        DataSourceDebugLog.Info("TacticalLink", $"Connected | callsign={(_debugDiagnostics ? token.Callsign : "hidden")} interestRadiusNm={_interestRadiusNm:0}");
        Interlocked.Exchange(ref _lastReceivedTick, Environment.TickCount64);
        _serverClock.Reset();
        _clockWarningLogged = false;
        _receiveTask = ReceiveLoopAsync(socket, _connectionCts.Token);
        _ = LivenessLoopAsync(socket, _connectionCts.Token);
        _ = RefreshPeerAgeLoopAsync(_connectionCts.Token);
        _ = AuthRefreshLoopAsync(_connectionCts.Token);
    }

    public async Task PublishTelemetryAsync(OwnshipState ownship, CancellationToken cancellationToken)
    {
        if (ConnectionState != TacticalLinkConnectionState.Connected) return;
        var groundTrack = ownship.GroundTrackDeg ?? ownship.HeadingDeg;
        var horizontalSpeedMps = ownship.SpeedKt * 0.514444;
        var trackRadians = groundTrack * (System.Math.PI / 180.0);
        double? verticalSpeedFpm = null;
        lock (_telemetryLock)
        {
            if (_previousOwnship is { } previous)
            {
                var elapsed = (ownship.Timestamp - previous.Timestamp).TotalSeconds;
                if (elapsed is > 0.05 and <= 3)
                {
                    var rate = (ownship.AltitudeFt - previous.AltitudeFt) * 60.0 / elapsed;
                    if (double.IsFinite(rate) && System.Math.Abs(rate) <= 20000) verticalSpeedFpm = rate;
                }
            }
            _previousOwnship = ownship;
        }
        var telemetry = new
        {
            type = "TELEMETRY",
            sequence = Interlocked.Increment(ref _sequence),
            sampleTimestampUtc = ownship.Timestamp + ServerClockOffset,
            latitudeDeg = ownship.LatitudeDeg,
            longitudeDeg = ownship.LongitudeDeg,
            altitudeFt = ownship.AltitudeFt,
            headingDeg = ownship.HeadingDeg,
            pitchDeg = ownship.PitchDeg is >= -90 and <= 90 ? ownship.PitchDeg : null,
            bankDeg = ownship.BankDeg is >= -180 and <= 180 ? ownship.BankDeg : null,
            groundTrackDeg = ownship.GroundTrackDeg,
            speedKt = ownship.SpeedKt,
            verticalSpeedFpm,
            velocityNorthMps = horizontalSpeedMps is { } northSpeed ? northSpeed * System.Math.Cos(trackRadians) : (double?)null,
            velocityEastMps = horizontalSpeedMps is { } eastSpeed ? eastSpeed * System.Math.Sin(trackRadians) : (double?)null,
            velocityDownMps = verticalSpeedFpm.HasValue ? -verticalSpeedFpm.Value * 0.00508 : (double?)null
        };
        await TrySendWithoutQueueingAsync(telemetry, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> SendModuleMessageAsync(string module, int moduleProtocolVersion, string kind, string? operationId,
        object payload, CancellationToken cancellationToken, string? messageId = null)
    {
        if (ConnectionState != TacticalLinkConnectionState.Connected) throw new InvalidOperationException("TacticalLink must be connected to send a module command.");
        var id = string.IsNullOrWhiteSpace(messageId) ? Guid.NewGuid().ToString("N") : messageId;
        if (id.Length > 80 || id.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_' and not '.'))
            throw new ArgumentException("The module message ID contains unsupported characters.", nameof(messageId));
        var payloadElement = JsonSerializer.SerializeToElement(payload, Json);
        // Only the newest of these is of use, so they are not stored and sent again.
        if (kind is "POSE_UPDATE" or CallsignSharingClient.ReportKind)
        {
            await TrySendWithoutQueueingAsync(new
            {
                type = "MODULE_MESSAGE",
                module,
                moduleProtocolVersion,
                messageId = id,
                kind,
                operationId,
                payload = payloadElement
            }, cancellationToken).ConfigureAwait(false);
            return id;
        }
        // These are sent again at intervals anyway, and an old one would tell something that is no longer true.
        if (kind is "FUEL_STATUS" or "GET_STATE" or "GET_PUSH_NUMBERS")
        {
            await SendModuleMessageAsync(new PendingModuleMessage(id, module, moduleProtocolVersion, kind, operationId, payloadElement, DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false);
            return id;
        }
        var pendingKey = module + "\n" + id;
        lock (_pendingModuleMessages)
        {
            PrunePendingModuleMessages();
            if (!_pendingModuleMessages.ContainsKey(pendingKey) && _pendingModuleMessages.Count >= 256)
                throw new InvalidOperationException("The pending module command limit has been reached.");
            _pendingModuleMessages[pendingKey] = new PendingModuleMessage(id, module, moduleProtocolVersion, kind, operationId, payloadElement, DateTimeOffset.UtcNow);
        }
        await SendPendingModuleMessageAsync(pendingKey, cancellationToken).ConfigureAwait(false);
        return id;
    }

    public void SetAutoReconnect(bool enabled) => _autoReconnect = enabled;

    public async Task SetInterestRadiusAsync(double radiusNm, CancellationToken cancellationToken)
    {
        _interestRadiusNm = System.Math.Clamp(radiusNm, 10, 500);
        if (ConnectionState == TacticalLinkConnectionState.Connected)
            await SendAsync(new { type = "INTEREST_UPDATE", radiusNm = _interestRadiusNm }, cancellationToken).ConfigureAwait(false);
    }

    public async Task DisconnectAsync()
    {
        _explicitDisconnectRequested = true;
        DisconnectReason = null;
        var socket = _socket;
        SetState(TacticalLinkConnectionState.Disconnected);
        // Cancelling the receive loop aborts the socket, so tell the server first; otherwise it keeps us through the reconnect grace period.
        if (socket is { State: WebSocketState.Open })
        {
            try
            {
                using var timeout = new CancellationTokenSource(_timings.DisconnectTimeout);
                await SendAsync(new { type = "DISCONNECT" }, timeout.Token).ConfigureAwait(false);
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "disconnect", timeout.Token).ConfigureAwait(false);
                if (_receiveTask is not null) await _receiveTask.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException or InvalidOperationException) { }
        }
        _reconnectCts?.Cancel();
        _connectionCts?.Cancel();
        if (_receiveTask is not null) { try { await _receiveTask.ConfigureAwait(false); } catch (OperationCanceledException) { } }
        if (_reconnectTask is not null) { try { await _reconnectTask.ConfigureAwait(false); } catch (OperationCanceledException) { } }
        socket?.Dispose();
        _socket = null;
        _connectionCts?.Dispose();
        _connectionCts = null;
        _reconnectCts?.Dispose();
        _reconnectCts = null;
        _reconnectTask = null;
        _receiveTask = null;
        lock (_peerLock) _peers.Clear();
        _participantId = null;
        _callsign = null;
        LocalAircraftType = null;
        _localCapabilities = ["identity", "telemetry"];
        _localOperationalStates = [];
        SetState(TacticalLinkConnectionState.Disconnected);
    }

    public TacticalLinkState Snapshot() => new(ConnectionState, LocalParticipantId, LocalCallsign, NearbyPeers);

    public void MarkConnectionFailed()
    {
        _socket?.Dispose();
        _socket = null;
        _connectionCts?.Cancel();
        _connectionCts?.Dispose();
        _connectionCts = null;
        _receiveTask = null;
        LocalAircraftType = null;
        _localCapabilities = ["identity", "telemetry"];
        _localOperationalStates = [];
        _participantId = null;
        _callsign = null;
        lock (_peerLock) _peers.Clear();
        SetState(TacticalLinkConnectionState.Disconnected);
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        var replaced = false;
        try
        {
            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                    Interlocked.Exchange(ref _lastReceivedTick, Environment.TickCount64);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        replaced = result.CloseStatus == WebSocketCloseStatus.EndpointUnavailable && result.CloseStatusDescription == ReplacedCloseReason;
                        return;
                    }
                    message.Write(buffer, 0, result.Count);
                    if (message.Length > 256 * 1024) throw new WebSocketException("TacticalLink message exceeded the size limit.");
                } while (!result.EndOfMessage);
                HandleMessage(Encoding.UTF8.GetString(message.ToArray()));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DataSourceDebugLog.Warn("TacticalLink", $"Connection interrupted | {ex.Message}");
            SetState(TacticalLinkConnectionState.Degraded);
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested && !_explicitDisconnectRequested)
            {
                _connectionCts?.Cancel();
                // Our own reconnects drop the old socket first, so this close means that another VTSD took over the account.
                // Reconnecting would throw that one out in turn, forever.
                if (replaced) EndParticipation("Another VTSD connected to TacticalLink with this account. Press Connect to take over.");
                else if (_autoReconnect)
                {
                    SetState(TacticalLinkConnectionState.Degraded);
                    if (_reconnectTask is null || _reconnectTask.IsCompleted)
                    {
                        _reconnectCts?.Dispose();
                        _reconnectCts = CancellationTokenSource.CreateLinkedTokenSource(_applicationToken);
                        _reconnectTask = ReconnectLoopAsync(_reconnectCts.Token);
                    }
                }
                else SetState(TacticalLinkConnectionState.Disconnected);
            }
        }
    }

    private void EndParticipation(string reason)
    {
        _explicitDisconnectRequested = true;
        DisconnectReason = reason;
        _connectionCts?.Cancel();
        SetState(TacticalLinkConnectionState.Disconnected);
    }

    /// <summary>Detects a link that died without a close, for example after sleep or a network change.</summary>
    private async Task LivenessLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        try
        {
            // The first ping measures the server clock before positions are compared with those of others.
            await SendPingAsync(cancellationToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(_timings.PingInterval);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                var idle = TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref _lastReceivedTick));
                if (idle > _timings.ReceiveIdleTimeout)
                {
                    DataSourceDebugLog.Warn("TacticalLink", $"No data received; reconnecting | idleSeconds={idle.TotalSeconds:0}");
                    socket.Abort();
                    return;
                }
                await SendPingAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DataSourceDebugLog.Warn("TacticalLink", $"Keepalive failed; reconnecting | {ex.Message}");
            socket.Abort();
        }
    }

    private async Task SendPingAsync(CancellationToken cancellationToken)
    {
        using var sendTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        sendTimeout.CancelAfter(_timings.ReceiveIdleTimeout);
        await SendAsync(new { type = "PING" }, sendTimeout.Token, _serverClock.PingSending).ConfigureAwait(false);
    }

    private async Task ReconnectLoopAsync(CancellationToken cancellationToken)
    {
        var backoff = new ReconnectBackoff(_timings.ReconnectDelays, _timings.StableConnection, jitter: 0.2);
        while (!cancellationToken.IsCancellationRequested && !_explicitDisconnectRequested)
        {
            // Wait in short steps so that switching automatic reconnect off takes effect at once.
            for (var remaining = backoff.NextDelay(); remaining > TimeSpan.Zero && _autoReconnect; remaining -= ReconnectDelayStep)
                await Task.Delay(remaining < ReconnectDelayStep ? remaining : ReconnectDelayStep, cancellationToken).ConfigureAwait(false);
            if (_explicitDisconnectRequested) return;
            if (!_autoReconnect)
            {
                SetState(TacticalLinkConnectionState.Disconnected);
                return;
            }
            try
            {
                _socket?.Dispose();
                _socket = null;
                _connectionCts?.Cancel();
                _connectionCts?.Dispose();
                _connectionCts = null;
                SetState(TacticalLinkConnectionState.Connecting);
                await ConnectCoreAsync(cancellationToken).ConfigureAwait(false);
                var connectedAt = Environment.TickCount64;
                if (_receiveTask is not null) await _receiveTask.ConfigureAwait(false);
                backoff.SessionEnded(TimeSpan.FromMilliseconds(Environment.TickCount64 - connectedAt));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                DataSourceDebugLog.Warn("TacticalLink", $"Reconnect attempt failed | {ex.Message}");
                _socket?.Dispose();
                _socket = null;
                SetState(TacticalLinkConnectionState.Degraded);
            }
        }
    }

    private async Task AuthRefreshLoopAsync(CancellationToken cancellationToken)
    {
        var retryDelay = TimeSpan.FromSeconds(5);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var token = await _cloud.CreateTacticalLinkTokenAsync(cancellationToken).ConfigureAwait(false);
                await SendAsync(new { type = "AUTH_REFRESH", token = token.Token }, cancellationToken).ConfigureAwait(false);
                retryDelay = TimeSpan.FromSeconds(5);
                var remaining = token.ExpiresAt - DateTimeOffset.UtcNow;
                var refreshIn = remaining - TimeSpan.FromSeconds(Random.Shared.Next(60, 91));
                if (refreshIn < TimeSpan.FromSeconds(5)) refreshIn = TimeSpan.FromSeconds(5);
                await Task.Delay(refreshIn, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (CloudApiException ex) when (ex.ErrorCode is "NO_ACTIVE_VATSIM_PILOT" or "UNAUTHORIZED" or "VATSIM_IDENTITY_REQUIRED" or "APP_SESSION_REQUIRED")
            {
                DataSourceDebugLog.Warn("TacticalLink", $"Authentication participation ended | {ex.ErrorCode}");
                EndParticipation(ex.ErrorCode == "NO_ACTIVE_VATSIM_PILOT"
                    ? "TacticalLink ended: no active VATSIM pilot connection was found. Press Connect when you are online again."
                    : "TacticalLink ended: sign in to VTSD Cloud again.");
                return;
            }
            catch (Exception ex)
            {
                DataSourceDebugLog.Warn("TacticalLink", $"Authentication refresh failed; retrying | {ex.Message}");
                await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
                retryDelay = TimeSpan.FromSeconds(System.Math.Min(60, retryDelay.TotalSeconds * 2));
            }
        }
    }

    private async Task RefreshPeerAgeLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                StateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    internal void HandleMessage(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("protocolVersion", out var version) || version.GetInt32() != TacticalLinkProtocol.Version)
        {
            EndParticipation("TacticalLink uses a newer protocol. Update VTSD.");
            return;
        }
        if (!root.TryGetProperty("type", out var typeNode)) return;
        var type = typeNode.GetString();
        var peerId = root.TryGetProperty("participantId", out var idNode) ? idNode.GetString() : null;
        if (type == "PEER_LEAVE" && peerId is not null)
        {
            lock (_peerLock) _peers.Remove(peerId);
        }
        else if (type is "PEER_ENTER" or "PEER_UPDATE" && peerId is not null)
        {
            var peer = JsonSerializer.Deserialize<TacticalPeerWire>(root.GetRawText(), Json);
            if (peer is not null) lock (_peerLock) _peers[peerId] = peer.ToDomain(ServerClockOffset);
        }
        else if (type == "TELEMETRY" && peerId is not null)
        {
            var telemetry = ToLocalClock(JsonSerializer.Deserialize<TacticalTelemetry>(root.GetProperty("telemetry").GetRawText(), Json), ServerClockOffset);
            if (telemetry is not null)
            {
                lock (_peerLock)
                    if (_peers.TryGetValue(peerId, out var existing))
                        _peers[peerId] = existing with { LatestTelemetry = telemetry, TelemetryAge = AgeOf(telemetry) };
            }
        }
        else if (type == "CONNECTED")
        {
            _participantId = peerId ?? _participantId;
            if (root.TryGetProperty("callsign", out var callsign)) _callsign = callsign.GetString() ?? _callsign;
            if (root.TryGetProperty("aircraftType", out var aircraftType)) LocalAircraftType = aircraftType.GetString();
            UpdateLocalCapabilities(root);
            _ = ResendPendingModuleMessagesAsync(_connectionCts?.Token ?? CancellationToken.None);
        }
        else if (type == "AUTH_REFRESHED")
        {
            if (root.TryGetProperty("callsign", out var refreshedCallsign)) _callsign = refreshedCallsign.GetString() ?? _callsign;
            if (root.TryGetProperty("aircraftType", out var aircraftType)) LocalAircraftType = aircraftType.GetString();
            UpdateLocalCapabilities(root);
        }
        else if (type == "PONG")
        {
            if (root.TryGetProperty("timestampUtc", out var serverTime) && serverTime.TryGetDateTimeOffset(out var serverTimestamp))
                _serverClock.PongReceived(serverTimestamp);
            if (!_clockWarningLogged && ServerClockOffset.Duration() > TimeSpan.FromSeconds(2))
            {
                _clockWarningLogged = true;
                DataSourceDebugLog.Warn("TacticalLink", $"The clock of this PC differs from the server by {-ServerClockOffset.TotalSeconds:0.0} s; positions are corrected for it");
            }
            return;
        }
        else if (type == "CAPABILITY_UPDATED")
        {
            UpdateLocalCapabilities(root);
        }
        else if (type == "MODULE_EVENT")
        {
            HandleModuleEvent(root);
        }
        else if (type == "ERROR" && root.TryGetProperty("code", out var codeNode) && codeNode.GetString() is "AUTH_REFRESH_REJECTED" or "IDENTITY_MISMATCH")
        {
            EndParticipation("TacticalLink rejected the refreshed identity. Press Connect to try again.");
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task SendAsync(object message, CancellationToken cancellationToken, Action? sending = null)
    {
        var socket = _socket;
        if (socket is not { State: WebSocketState.Open }) return;
        var bytes = SerializeVersioned(message);
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            sending?.Invoke();
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
        }
        finally { _sendLock.Release(); }
    }

    private async Task TrySendWithoutQueueingAsync(object message, CancellationToken cancellationToken)
    {
        if (!await _sendLock.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;
        try
        {
            var socket = _socket;
            if (socket is { State: WebSocketState.Open })
                await socket.SendAsync(SerializeVersioned(message), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
        }
        finally { _sendLock.Release(); }
    }

    private void HandleModuleEvent(JsonElement root)
    {
        if (!root.TryGetProperty("module", out var moduleNode) || moduleNode.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("moduleProtocolVersion", out var versionNode) || !versionNode.TryGetInt32(out var version) ||
            !root.TryGetProperty("transportSequence", out var sequenceNode) || !sequenceNode.TryGetInt64(out var transportSequence) ||
            !root.TryGetProperty("kind", out var kindNode) || kindNode.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("payload", out var payload))
        {
            ModuleProtocolError?.Invoke(this, "Malformed module event envelope.");
            return;
        }
        var lastTransport = Interlocked.Read(ref _moduleTransportSequence);
        if (transportSequence <= lastTransport) return;
        Interlocked.Exchange(ref _moduleTransportSequence, transportSequence);
        var module = moduleNode.GetString()!;
        var kind = kindNode.GetString()!;
        var operationId = root.TryGetProperty("operationId", out var opNode) && opNode.ValueKind == JsonValueKind.String ? opNode.GetString() : null;
        if (root.TryGetProperty("messageId", out var messageNode) && messageNode.ValueKind == JsonValueKind.String && messageNode.GetString() is { } messageId)
        {
            lock (_pendingModuleMessages) _pendingModuleMessages.Remove(module + "\n" + messageId);
        }
        long? revision = root.TryGetProperty("operationRevision", out var revisionNode) && revisionNode.ValueKind == JsonValueKind.Number && revisionNode.TryGetInt64(out var parsedRevision)
            ? parsedRevision : null;
        if (revision is < 1 || (revision.HasValue && string.IsNullOrWhiteSpace(operationId)))
        {
            ModuleProtocolError?.Invoke(this, "Operation events require an operation ID and positive revision.");
            return;
        }
        if (revision is { } currentRevision)
        {
            var now = DateTimeOffset.UtcNow;
            if (now >= _nextOperationRevisionPrune)
            {
                var cutoff = now - OperationRevisionRetention;
                foreach (var expired in _operationRevisions.Where(pair => pair.Value.SeenAt <= cutoff).Select(pair => pair.Key).ToArray())
                    _operationRevisions.Remove(expired);
                _nextOperationRevisionPrune = now.AddMinutes(1);
            }
            var key = module + ":" + operationId;
            var fingerprint = kind + "\n" + CanonicalJson(payload);
            if (_operationRevisions.TryGetValue(key, out var previous))
            {
                if (currentRevision < previous.Revision) return;
                if (currentRevision == previous.Revision)
                {
                    if (!StringComparer.Ordinal.Equals(previous.Fingerprint, fingerprint))
                        ModuleProtocolError?.Invoke(this, $"Conflicting {module} event content at operation revision {currentRevision}; request a fresh snapshot.");
                    return;
                }
            }
            _operationRevisions[key] = (currentRevision, fingerprint, now);
        }
        var moduleEvent = new TacticalLinkModuleEvent(module, version, transportSequence, kind, operationId, revision, payload.Clone());
        ITacticalLinkClientModule? handler;
        lock (_modules) _modules.TryGetValue(module, out handler);
        handler?.HandleEvent(moduleEvent);
        ModuleEventReceived?.Invoke(this, moduleEvent);
    }

    private async Task ResendPendingModuleMessagesAsync(CancellationToken cancellationToken)
    {
        string[] ids;
        lock (_pendingModuleMessages)
        {
            PrunePendingModuleMessages();
            ids = _pendingModuleMessages.OrderBy(pair => pair.Value.CreatedAt).Select(pair => pair.Key).ToArray();
        }
        foreach (var id in ids)
        {
            if (cancellationToken.IsCancellationRequested) return;
            await SendPendingModuleMessageAsync(id, cancellationToken).ConfigureAwait(false);
            await Task.Delay(ResendInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    internal void RegisterModule(ITacticalLinkClientModule module)
    {
        lock (_modules)
        {
            if (_modules.TryGetValue(module.Module, out var existing) && !ReferenceEquals(existing, module))
                throw new InvalidOperationException($"TacticalLink module '{module.Module}' is already registered.");
            _modules[module.Module] = module;
        }
    }

    internal void UnregisterModule(ITacticalLinkClientModule module)
    {
        lock (_modules)
        {
            if (_modules.TryGetValue(module.Module, out var existing) && ReferenceEquals(existing, module))
                _modules.Remove(module.Module);
        }
    }

    private async Task SendPendingModuleMessageAsync(string id, CancellationToken cancellationToken)
    {
        PendingModuleMessage? message;
        lock (_pendingModuleMessages) _pendingModuleMessages.TryGetValue(id, out message);
        if (message is null || ConnectionState != TacticalLinkConnectionState.Connected) return;
        await SendModuleMessageAsync(message, cancellationToken).ConfigureAwait(false);
    }

    private Task SendModuleMessageAsync(PendingModuleMessage message, CancellationToken cancellationToken) => SendAsync(new
    {
        type = "MODULE_MESSAGE",
        module = message.Module,
        moduleProtocolVersion = message.ProtocolVersion,
        messageId = message.MessageId,
        kind = message.Kind,
        operationId = message.OperationId,
        payload = message.Payload
    }, cancellationToken);

    private void PrunePendingModuleMessages()
    {
        var threshold = DateTimeOffset.UtcNow - CommandRetention;
        foreach (var id in _pendingModuleMessages.Where(pair => pair.Value.CreatedAt < threshold).Select(pair => pair.Key).ToArray())
            _pendingModuleMessages.Remove(id);
    }

    private static string CanonicalJson(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
            return "{" + string.Join(",", element.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal)
                .Select(property => JsonSerializer.Serialize(property.Name) + ":" + CanonicalJson(property.Value))) + "}";
        if (element.ValueKind == JsonValueKind.Array) return "[" + string.Join(",", element.EnumerateArray().Select(CanonicalJson)) + "]";
        return element.GetRawText();
    }

    internal static byte[] SerializeVersioned(object message)
    {
        var payload = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(message, Json), Json)!;
        payload["protocolVersion"] = JsonSerializer.SerializeToElement(TacticalLinkProtocol.Version);
        return JsonSerializer.SerializeToUtf8Bytes(payload, Json);
    }

    private void SetState(TacticalLinkConnectionState state)
    {
        if (ConnectionState == state) return;
        ConnectionState = state;
        if (state == TacticalLinkConnectionState.Disconnected)
        {
            lock (_peerLock) _peers.Clear();
            _participantId = null;
            _callsign = null;
            LocalAircraftType = null;
            _localCapabilities = ["identity", "telemetry"];
            _localOperationalStates = [];
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>An older server answers the command, but does not send the new state.</summary>
    internal void SetLocalOperationalState(string name, string value) => _localOperationalStates = new(_localOperationalStates) { [name] = value };

    private void UpdateLocalCapabilities(JsonElement root)
    {
        if (root.TryGetProperty("capabilities", out var capabilities) && capabilities.ValueKind == JsonValueKind.Array)
            _localCapabilities = capabilities.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!).ToHashSet(StringComparer.Ordinal);
        if (root.TryGetProperty("operationalStates", out var states) && states.ValueKind == JsonValueKind.Object)
            _localOperationalStates = JsonSerializer.Deserialize<Dictionary<string, string>>(states.GetRawText(), Json) ?? [];
        else _localOperationalStates = [];
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _sendLock.Dispose();
    }

    private static TacticalTelemetry? ToLocalClock(TacticalTelemetry? telemetry, TimeSpan serverClockOffset) =>
        telemetry is null ? null : telemetry with { SampleTimestampUtc = telemetry.SampleTimestampUtc - serverClockOffset };

    private static TimeSpan AgeOf(TacticalTelemetry telemetry)
    {
        var age = DateTimeOffset.UtcNow - telemetry.SampleTimestampUtc;
        return age > TimeSpan.Zero ? age : TimeSpan.Zero;
    }

    private sealed record PendingModuleMessage(string MessageId, string Module, int ProtocolVersion, string Kind, string? OperationId, JsonElement Payload, DateTimeOffset CreatedAt);

    private sealed class TacticalPeerWire
    {
        public string ParticipantId { get; set; } = "";
        public string Callsign { get; set; } = "";
        public string? AircraftType { get; set; }
        public HashSet<string> Capabilities { get; set; } = [];
        public Dictionary<string, string> OperationalStates { get; set; } = [];
        public TacticalTelemetry? Telemetry { get; set; }
        public TacticalPeer ToDomain(TimeSpan serverClockOffset)
        {
            var telemetry = ToLocalClock(Telemetry, serverClockOffset);
            return new(ParticipantId, Callsign, AircraftType, Capabilities, OperationalStates, telemetry,
                telemetry is null ? null : AgeOf(telemetry));
        }
    }
}

internal sealed record TacticalLinkClientTimings
{
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan DisconnectTimeout { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan ReceiveIdleTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan StableConnection { get; init; } = TimeSpan.FromSeconds(30);
    public IReadOnlyList<TimeSpan> ReconnectDelays { get; init; } =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30)];
}
