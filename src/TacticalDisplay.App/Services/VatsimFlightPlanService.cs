using System.IO;
using System.Net.Http;
using System.Text.Json;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App.Services;

/// <summary>Reads the user's own flight plan from the public list of VATSIM. Nothing about the user is sent.</summary>
public sealed class VatsimFlightPlanService : IDisposable
{
    private readonly HttpClient _client = new() { Timeout = TimeSpan.FromSeconds(20) };

    public VatsimFlightPlanService() =>
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("Tactical-Situation-Display");

    /// <returns>Null when the user is not online.</returns>
    public async Task<VatsimFlightPlan?> FindAsync(string url, string? cid, string? callsign, CancellationToken token)
    {
        using var response = await _client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return await ReadAsync(stream, cid, callsign, token).ConfigureAwait(false);
    }

    internal static async Task<VatsimFlightPlan?> ReadAsync(Stream stream, string? cid, string? callsign, CancellationToken token)
    {
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("pilots", out var pilots) || pilots.ValueKind != JsonValueKind.Array) return null;
        var all = pilots.EnumerateArray().Where(pilot => pilot.ValueKind == JsonValueKind.Object).ToArray();
        // A CID belongs to one person, and a callsign to whoever uses it now.
        var own = !string.IsNullOrWhiteSpace(cid)
            ? all.FirstOrDefault(pilot => Text(pilot, "cid") == cid.Trim())
            : !string.IsNullOrWhiteSpace(callsign) ? all.FirstOrDefault(pilot => string.Equals(Text(pilot, "callsign"), callsign.Trim(), StringComparison.OrdinalIgnoreCase)) : default;
        if (own.ValueKind != JsonValueKind.Object) return null;
        var plan = own.TryGetProperty("flight_plan", out var filed) && filed.ValueKind == JsonValueKind.Object ? filed : default;
        var rules = Text(plan, "flight_rules");
        return new VatsimFlightPlan(Text(own, "callsign"), Text(own, "cid"), Text(own, "name"),
            rules switch { "I" => "IFR", "V" => "VFR", _ => rules },
            Text(plan, "departure"), Text(plan, "arrival"), Text(plan, "route"), Text(plan, "remarks"), Text(plan, "altitude"),
            Text(plan, "aircraft_short") is { Length: > 0 } type ? type : Text(plan, "aircraft"));
    }

    private static string Text(JsonElement element, string name) =>
        element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value) ? string.Empty : value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!.Trim(),
            JsonValueKind.Number => value.GetRawText(),
            _ => string.Empty
        };

    public void Dispose() => _client.Dispose();
}
