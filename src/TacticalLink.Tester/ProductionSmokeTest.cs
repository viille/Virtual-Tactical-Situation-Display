using System.Net;
using System.Net.WebSockets;
using System.Text.Json;

internal static class ProductionSmokeTest
{
    private static readonly Uri WebSocketEndpoint = new("wss://link.vtsd.app/v1");

    public static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var response = await http.GetAsync("https://link.vtsd.app/healthz", ct);
        response.EnsureSuccessStatusCode();
        using var health = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (health.RootElement.GetProperty("status").GetString() != "ok")
            throw new InvalidOperationException("Production did not report a healthy status.");

        var registry = health.RootElement.GetProperty("aarRegistry");
        var registryAvailable = registry.GetProperty("available").GetBoolean();
        Console.WriteLine(registryAvailable
            ? $"Production HTTPS is healthy. AAR registry v{registry.GetProperty("version")} is available."
            : "Production HTTPS is healthy. The AAR registry is unavailable.");

        using var anonymous = new ClientWebSocket();
        anonymous.Options.CollectHttpResponseDetails = true;
        try
        {
            await anonymous.ConnectAsync(WebSocketEndpoint, ct);
            throw new InvalidOperationException("Production accepted an unauthenticated WebSocket.");
        }
        catch (WebSocketException) when (anonymous.HttpStatusCode == HttpStatusCode.Unauthorized)
        {
            Console.WriteLine("Production WebSocket endpoint rejected an anonymous connection with HTTP 401.");
        }

        var token = Environment.GetEnvironmentVariable("VTSD_TEST_PRODUCTION_TOKEN")?.Trim();
        if (string.IsNullOrEmpty(token))
        {
            Console.WriteLine("Authenticated handshake skipped. No production test token was supplied.");
            return;
        }

        using var authenticated = new ClientWebSocket();
        authenticated.Options.SetRequestHeader("Authorization", "Bearer " + token);
        await authenticated.ConnectAsync(WebSocketEndpoint, ct);
        await RelaySmokeTest.ReadTypeAsync(authenticated, "CONNECTED", ct);
        await authenticated.CloseAsync(WebSocketCloseStatus.NormalClosure, "smoke check complete", ct);
        Console.WriteLine("Production accepted the signed identity and sent CONNECTED.");
    }
}
