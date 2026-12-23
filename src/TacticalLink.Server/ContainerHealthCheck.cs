namespace TacticalLink.Server;

/// <summary>Lets the container check itself; the runtime image has no tool for making HTTP requests.</summary>
internal static class ContainerHealthCheck
{
    public static async Task<int> RunAsync()
    {
        var configured = Environment.GetEnvironmentVariable("TACTICAL_LINK_LISTEN_URL")?.Split(';')[0] ?? "http://0.0.0.0:8080";
        var address = configured.Replace("0.0.0.0", "127.0.0.1").Replace("*", "127.0.0.1").Replace("+", "127.0.0.1").TrimEnd('/');
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var response = await client.GetAsync($"{address}/healthz");
            if (response.IsSuccessStatusCode) return 0;
            Console.Error.WriteLine($"Unhealthy: HTTP {(int)response.StatusCode}");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            Console.Error.WriteLine($"Unhealthy: {ex.Message}");
        }

        return 1;
    }
}
