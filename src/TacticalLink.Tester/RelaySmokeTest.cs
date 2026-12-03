using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TacticalDisplay.Core.Models;

internal static class RelaySmokeTest
{
    private const string Issuer = "vtsd-relay-test";
    private const string Audience = "tactical-link-test";

    public static void CreateKeyPair(string privateKeyPath)
    {
        using var key = RSA.Create(3072);
        var publicKeyPath = privateKeyPath + ".pub";
        using var privateFile = new StreamWriter(new FileStream(privateKeyPath, FileMode.CreateNew));
        using var publicFile = new StreamWriter(new FileStream(publicKeyPath, FileMode.CreateNew));
        privateFile.Write(key.ExportPkcs8PrivateKeyPem());
        publicFile.Write(key.ExportSubjectPublicKeyInfoPem());
        Console.WriteLine($"Install only the public key on the server: {publicKeyPath}");
    }

    public static async Task RunRemoteAsync(string privateKeyPath)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        using var key = RSA.Create();
        key.ImportFromPem(await File.ReadAllTextAsync(privateKeyPath, deadline.Token));
        var endpoint = new Uri("wss://link.vtsd.app/v1/test-relay");
        await ExpectUnauthorizedAsync(endpoint, null, deadline.Token);
        await RunScenarioAsync(endpoint, key, deadline.Token);
    }

    public static async Task RunAsync(string serverPath)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = deadline.Token;
        using var key = RSA.Create(2048);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var start = new ProcessStartInfo(Path.GetFullPath(serverPath)) { UseShellExecute = false };
        start.Environment["TACTICAL_LINK_LISTEN_URL"] = $"http://127.0.0.1:{port}";
        using var productionKey = RSA.Create(2048);
        start.Environment["TACTICAL_LINK_JWT_PUBLIC_KEY"] = productionKey.ExportSubjectPublicKeyInfoPem();
        start.Environment["TACTICAL_LINK_TEST_PUBLIC_KEY"] = key.ExportSubjectPublicKeyInfoPem();
        start.Environment["TACTICAL_LINK_TEST_ENABLED_UNTIL"] = DateTimeOffset.UtcNow.AddMinutes(10).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        start.Environment.Remove("TACTICAL_LINK_JWT_KEY_ID");
        start.Environment["TACTICAL_LINK_AAR_REGISTRY_URL"] = $"http://127.0.0.1:{port}/unused-test-registry";
        start.Environment["TACTICAL_LINK_AAR_REGISTRY_CACHE_PATH"] = Path.Combine(Path.GetTempPath(), $"vtsd-relay-{Guid.NewGuid():N}.json");
        start.Environment["Logging__LogLevel__Default"] = "Error";
        using var server = Process.Start(start) ?? throw new InvalidOperationException("Could not start TacticalLink Server.");
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            while (true)
            {
                if (server.HasExited)
                    throw new InvalidOperationException($"TacticalLink Server exited with code {server.ExitCode}.");
                try
                {
                    using var response = await http.GetAsync($"http://127.0.0.1:{port}/healthz", ct);
                    response.EnsureSuccessStatusCode();
                    break;
                }
                catch (HttpRequestException)
                {
                    await Task.Delay(150, ct);
                }
            }

            var endpoint = new Uri($"ws://127.0.0.1:{port}/v1/test-relay");
            await ExpectUnauthorizedAsync(endpoint, null, ct);
            await ExpectUnauthorizedAsync(endpoint, CreateToken(productionKey, "1"), ct);
            await ExpectUnauthorizedAsync(new Uri($"ws://127.0.0.1:{port}/v1"), CreateToken(key, "1"), ct);
            await RunScenarioAsync(endpoint, key, ct);
        }
        finally
        {
            if (!server.HasExited)
                server.Kill(entireProcessTree: true);
            await server.WaitForExitAsync();
        }
    }

    private static async Task RunScenarioAsync(Uri endpoint, RSA key, CancellationToken ct)
    {
        using var first = await ConnectAsync(endpoint, CreateToken(key, "1"), ct);
        using var second = await ConnectAsync(endpoint, CreateToken(key, "2"), ct);
        await PublishAsync(first, 1, 60, ct);
        await PublishAsync(second, 1, 60.01, ct);
        var entered = await ReadTypeAsync(first, "PEER_ENTER", ct);
        var peerId = entered.GetProperty("participantId").GetString();
        var firstEntered = await ReadTypeAsync(second, "PEER_ENTER", ct);
        if (entered.GetProperty("callsign").GetString() != "TEST2" || firstEntered.GetProperty("callsign").GetString() != "TEST1")
            throw new InvalidOperationException("The expected callsigns did not discover each other.");
        Console.WriteLine("Two authenticated peers discovered each other.");

        await PublishAsync(second, 2, 60.02, ct);
        var relayed = await ReadTypeAsync(first, "TELEMETRY", ct);
        if (relayed.GetProperty("participantId").GetString() != peerId ||
            relayed.GetProperty("telemetry").GetProperty("sequence").GetInt64() != 2 ||
            relayed.GetProperty("telemetry").GetProperty("latitudeDeg").GetDouble() != 60.02)
            throw new InvalidOperationException("The server relayed unexpected telemetry.");
        await PublishAsync(first, 2, 60.03, ct);
        var reverse = await ReadTypeAsync(second, "TELEMETRY", ct);
        if (reverse.GetProperty("participantId").GetString() != firstEntered.GetProperty("participantId").GetString() ||
            reverse.GetProperty("telemetry").GetProperty("sequence").GetInt64() != 2 ||
            reverse.GetProperty("telemetry").GetProperty("latitudeDeg").GetDouble() != 60.03)
            throw new InvalidOperationException("The reverse telemetry relay failed.");
        Console.WriteLine("The server relayed updated telemetry in both directions.");

        await SendAsync(second, new { type = "DISCONNECT" }, ct);
        var left = await ReadTypeAsync(first, "PEER_LEAVE", ct);
        if (left.GetProperty("participantId").GetString() != peerId)
            throw new InvalidOperationException("The wrong participant left.");
        using var reconnected = await ConnectAsync(endpoint, CreateToken(key, "2"), ct);
        await PublishAsync(reconnected, 1, 60.02, ct);
        var returned = await ReadTypeAsync(first, "PEER_ENTER", ct);
        if (returned.GetProperty("callsign").GetString() != "TEST2")
            throw new InvalidOperationException("The expected peer did not return.");
        Console.WriteLine("Disconnect and reconnect passed. All relay checks passed.");
    }

    private static async Task ExpectUnauthorizedAsync(Uri endpoint, string? token, CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        if (token is not null)
            socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
        try
        {
            await socket.ConnectAsync(endpoint, ct);
            throw new InvalidOperationException("The server accepted a connection that should have been rejected.");
        }
        catch (WebSocketException) when (socket.HttpStatusCode == HttpStatusCode.Unauthorized)
        {
        }
    }

    private static async Task<ClientWebSocket> ConnectAsync(Uri endpoint, string token, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
            await socket.ConnectAsync(endpoint, ct);
            await ReadTypeAsync(socket, "CONNECTED", ct);
            await SendAsync(socket, new { type = "CONNECT" }, ct);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static string CreateToken(RSA key, string identity)
    {
        static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var header = Encode(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256" }));
        var payload = Encode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = Issuer,
            aud = Audience,
            sub = "test-" + identity,
            user_id = "test-" + identity,
            vatsim_cid = identity,
            callsign = "TEST" + identity,
            exp = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds()
        }));
        var data = header + "." + payload;
        return data + "." + Encode(key.SignData(Encoding.ASCII.GetBytes(data), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    private static Task PublishAsync(ClientWebSocket socket, int sequence, double latitude, CancellationToken ct) =>
        SendAsync(socket, new
        {
            type = "TELEMETRY", sequence, sampleTimestampUtc = DateTimeOffset.UtcNow,
            latitudeDeg = latitude, longitudeDeg = 25, altitudeFt = 10000,
            headingDeg = 90, groundTrackDeg = 90, speedKt = 250
        }, ct);

    private static Task SendAsync(ClientWebSocket socket, object message, CancellationToken ct)
    {
        var payload = JsonSerializer.SerializeToElement(message).EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value);
        payload["protocolVersion"] = JsonSerializer.SerializeToElement(TacticalLinkProtocol.Version);
        return socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(payload)), WebSocketMessageType.Text, true, ct);
    }

    internal static async Task<JsonElement> ReadTypeAsync(ClientWebSocket socket, string type, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var message = new MemoryStream();
        while (true)
        {
            var frame = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (frame.MessageType == WebSocketMessageType.Close)
                throw new InvalidOperationException($"The server closed the connection while waiting for {type}.");
            if (message.Length + frame.Count > 65536)
                throw new InvalidOperationException("Unexpectedly large server message.");
            message.Write(buffer, 0, frame.Count);
            if (!frame.EndOfMessage)
                continue;
            using var json = JsonDocument.Parse(message.ToArray());
            var receivedType = json.RootElement.GetProperty("type").GetString();
            if (receivedType == "ERROR")
                throw new InvalidOperationException($"Server returned {json.RootElement} while waiting for {type}.");
            if (receivedType == type)
                return json.RootElement.Clone();
            message.SetLength(0);
        }
    }
}
