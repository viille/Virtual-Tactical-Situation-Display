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
        start.Environment["TACTICAL_LINK_JWT_PUBLIC_KEY"] = key.ExportSubjectPublicKeyInfoPem();
        start.Environment["TACTICAL_LINK_JWT_ISSUER"] = "vtsd-local-test";
        start.Environment["TACTICAL_LINK_JWT_AUDIENCE"] = "vtsd-local-relay";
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

            var endpoint = new Uri($"ws://127.0.0.1:{port}/v1");
            using var first = await ConnectAsync(endpoint, CreateToken(key, "1"), ct);
            using var second = await ConnectAsync(endpoint, CreateToken(key, "2"), ct);
            await PublishAsync(first, 1, 60, ct);
            await PublishAsync(second, 1, 60.01, ct);
            var entered = await ReadTypeAsync(first, "PEER_ENTER", ct);
            var peerId = entered.GetProperty("participantId").GetString();
            await ReadTypeAsync(second, "PEER_ENTER", ct);
            Console.WriteLine("Two authenticated peers discovered each other.");

            await PublishAsync(second, 2, 60.02, ct);
            var relayed = await ReadTypeAsync(first, "TELEMETRY", ct);
            if (relayed.GetProperty("participantId").GetString() != peerId ||
                relayed.GetProperty("telemetry").GetProperty("sequence").GetInt64() != 2 ||
                relayed.GetProperty("telemetry").GetProperty("latitudeDeg").GetDouble() != 60.02)
                throw new InvalidOperationException("The server relayed unexpected telemetry.");
            Console.WriteLine("The server relayed updated telemetry.");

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
        finally
        {
            if (!server.HasExited)
                server.Kill(entireProcessTree: true);
            await server.WaitForExitAsync();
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
            iss = "vtsd-local-test",
            aud = "vtsd-local-relay",
            sub = "test-" + identity,
            user_id = "test-" + identity,
            vatsim_cid = identity,
            callsign = "TEST" + identity,
            exp = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds()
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

    private static async Task<JsonElement> ReadTypeAsync(ClientWebSocket socket, string type, CancellationToken ct)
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
