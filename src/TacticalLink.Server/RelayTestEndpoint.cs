using System.Security.Cryptography;
using TacticalDisplay.Core.Services;

internal static class RelayTestEndpoint
{
    private const string Issuer = "vtsd-relay-test";
    private const string Audience = "tactical-link-test";

    public static void MapIfConfigured(WebApplication app)
    {
        var testKey = Environment.GetEnvironmentVariable("TACTICAL_LINK_TEST_PUBLIC_KEY");
        var expiryText = Environment.GetEnvironmentVariable("TACTICAL_LINK_TEST_ENABLED_UNTIL");
        if (string.IsNullOrWhiteSpace(testKey))
            return;

        var now = DateTimeOffset.UtcNow;
        if (!DateTimeOffset.TryParseExact(expiryText, "yyyy-MM-dd'T'HH:mm:ss'Z'",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var enabledUntil) ||
            enabledUntil <= now || enabledUntil > now.AddHours(24) ||
            !HasSeparatePublicKey(testKey))
        {
            app.Logger.LogWarning("TacticalLink relay test endpoint disabled. Check the separate RSA key and UTC expiry window.");
            return;
        }

        var hub = new TacticalLinkHub(new PeerInterestResolver(), telemetryTokenLimit: 10,
            telemetryTokensPerSecond: 5, allowAuthRefresh: false);
        var slots = new SemaphoreSlim(4);
        app.Map("/v1/test-relay", async (HttpContext context) =>
        {
            if (DateTimeOffset.UtcNow >= enabledUntil)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            AuthenticatedParticipant identity;
            try
            {
                identity = TacticalJwtValidator.Validate(context.Request.Headers.Authorization.ToString(),
                    Issuer, Audience, null, testKey);
                var allowed = identity is { UserId: "test-1", VatsimCid: "1", Callsign: "TEST1", AircraftType: null }
                    or { UserId: "test-2", VatsimCid: "2", Callsign: "TEST2", AircraftType: null };
                if (!allowed || identity.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2) || identity.ExpiresAt > enabledUntil)
                    throw new UnauthorizedAccessException();
            }
            catch (UnauthorizedAccessException)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            if (!slots.Wait(0))
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            try
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                var remaining = identity.ExpiresAt - DateTimeOffset.UtcNow;
                lifetime.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                await hub.RunPeerAsync(socket, identity, lifetime.Token);
            }
            finally
            {
                slots.Release();
            }
        });
    }

    private static bool HasSeparatePublicKey(string testKey)
    {
        var productionKey = Environment.GetEnvironmentVariable("TACTICAL_LINK_JWT_PUBLIC_KEY");
        if (string.IsNullOrWhiteSpace(productionKey))
            return false;

        try
        {
            using var test = RSA.Create();
            using var production = RSA.Create();
            test.ImportFromPem(testKey.Replace("\\n", "\n"));
            production.ImportFromPem(productionKey.Replace("\\n", "\n"));
            return test.KeySize >= 2048 &&
                !test.ExportRSAPublicKey().AsSpan().SequenceEqual(production.ExportRSAPublicKey());
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            return false;
        }
    }
}
