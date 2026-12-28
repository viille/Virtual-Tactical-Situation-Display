using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace TacticalDisplay.App.Services;

/// <summary>A scramble that vFiAF pilots have accepted.</summary>
public sealed record QraScramble(long Id, string Callsign, string AircraftType, DateTimeOffset CreatedAt);

/// <param name="AltitudeFt">As the pilot's client reports it to VATSIM.</param>
public sealed record QraTargetPosition(string Callsign, double LatitudeDeg, double LongitudeDeg, double AltitudeFt);

/// <summary>Reads the accepted scrambles of vFiAF, and where their targets are on VATSIM. Nothing about the user is sent.</summary>
public sealed class QraService : IDisposable
{
    internal const string ListUrl = "https://backend.virtualfiaf.org/qra";
    private const int MaxListBytes = 4 * 1024 * 1024;

    /// <summary>The time limit of HttpClient ends when the headers arrive, so a body that stops would never end.</summary>
    private static readonly TimeSpan PositionsTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _client;
    private readonly TimeSpan _positionsTimeout;

    public QraService() : this(new HttpClient { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = MaxListBytes }) { }

    internal QraService(HttpClient client, TimeSpan? positionsTimeout = null)
    {
        _client = client;
        _positionsTimeout = positionsTimeout ?? PositionsTimeout;
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("Tactical-Situation-Display");
    }

    /// <returns>The accepted scrambles, the newest first. Open, completed, and expired ones are left out.</returns>
    public async Task<IReadOnlyList<QraScramble>> LoadAcceptedAsync(CancellationToken token)
    {
        await using var stream = new MemoryStream(await _client.GetByteArrayAsync(ListUrl, token).ConfigureAwait(false));
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("The scramble list has another form.");
        return document.RootElement.EnumerateArray().Select(ReadAccepted).OfType<QraScramble>().OrderByDescending(scramble => scramble.CreatedAt).ToArray();
    }

    private static QraScramble? ReadAccepted(JsonElement item)
    {
        if (!Text(item, "status").Equals("accepted", StringComparison.OrdinalIgnoreCase) ||
            !long.TryParse(Text(item, "id"), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
            !DateTimeOffset.TryParse(Text(item, "created_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var createdAt))
            return null;
        var callsign = Code(Text(item, "target_callsign"));
        // The type can have the equipment behind it, such as A320/M-SDE3FGHIRWY/LB1.
        return callsign.Length == 0 ? null : new QraScramble(id, callsign, Code(Text(item, "target_aircraft_type").Split('/')[0]), createdAt);
    }

    /// <returns>The targets that are online.</returns>
    public async Task<IReadOnlyList<QraTargetPosition>> LoadPositionsAsync(string url, IReadOnlyCollection<string> callsigns, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(_positionsTimeout);
        using var response = await _client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: limit.Token).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("pilots", out var pilots) || pilots.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The VATSIM data has no pilots.");
        var found = new List<QraTargetPosition>();
        foreach (var pilot in pilots.EnumerateArray())
        {
            var callsign = Text(pilot, "callsign").ToUpperInvariant();
            if (callsigns.Contains(callsign, StringComparer.OrdinalIgnoreCase) &&
                Number(pilot, "latitude") is { } latitude && Number(pilot, "longitude") is { } longitude && Number(pilot, "altitude") is { } altitude)
                found.Add(new QraTargetPosition(callsign, latitude, longitude, altitude));
        }
        return found;
    }

    /// <summary>Someone else typed it, so only what a callsign or an aircraft type can have is shown.</summary>
    private static string Code(string text)
    {
        const int longest = 12;
        var code = string.Concat(text.ToUpperInvariant().Where(letter => char.IsAsciiLetterOrDigit(letter) || letter is '-' or '_'));
        return code.Length <= longest ? code : code[..longest];
    }

    private static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? number : null;

    private static string Text(JsonElement element, string name) =>
        element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value) ? string.Empty : value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!.Trim(),
            JsonValueKind.Number => value.GetRawText(),
            _ => string.Empty
        };

    public void Dispose() => _client.Dispose();
}
