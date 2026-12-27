using System.Globalization;
using System.Text.Json;
using TacticalDisplay.Core.Math;
using TacticalLink.Server.Modules;

namespace TacticalLink.Server.PushNumbers;

/// <summary>
/// Gives each open ATC station a short number. The number belongs to the station, so everyone who sees the station has the same one.
/// A member only gets numbers for the stations in the own request, never anything that another member wrote.
/// </summary>
public sealed class PushNumberModuleHandler(TimeProvider? timeProvider = null) : IModuleMessageHandler
{
    private const int MaxRequestedStations = 64;
    private const int MaxStations = 5000;
    /// <summary>Several full lists. It keeps one member from using up the numbers of everyone.</summary>
    private const int MaxStationsOfMember = 256;
    /// <summary>Far more than two lists of 100 NM reach, so that the same number is not used twice in one area.</summary>
    private const double ReuseDistanceNm = 1000;
    private static readonly TimeSpan MinimumInterval = TimeSpan.FromSeconds(1);
    /// <summary>A controller who reconnects, or a member who does, finds the same number again.</summary>
    private static readonly TimeSpan StationRetention = TimeSpan.FromMinutes(15);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly object _lock = new();
    private readonly Dictionary<(string Callsign, string Frequency), Station> _stations = [];
    private readonly Dictionary<string, DateTimeOffset> _requests = new(StringComparer.Ordinal);
    private long _order;

    public string Module => "push-numbers";
    public int ProtocolVersion => 1;

    public Task HandleAsync(ModuleCommandContext context, CancellationToken cancellationToken)
    {
        if (context.Kind != "GET_PUSH_NUMBERS")
        {
            context.Reply("MODULE_ERROR", null, null, new { messageId = context.MessageId, code = "UNKNOWN_KIND", message = "Unknown push number message." });
            return Task.CompletedTask;
        }
        if (context.CurrentPeer is not { Telemetry: { } own } peer) return Task.CompletedTask;

        var requested = ReadStations(context.Payload);
        object[] stations;
        lock (_lock)
        {
            var now = _timeProvider.GetUtcNow();
            if (_requests.TryGetValue(context.ParticipantId, out var previous) && now - previous < MinimumInterval) return Task.CompletedTask;
            Forget(now);
            _requests[context.ParticipantId] = now;
            stations = Number(requested, peer.UserId, own.LatitudeDeg, own.LongitudeDeg, now)
                .Select(object (item) => new { callsign = item.Key.Callsign, frequency = item.Key.Frequency, number = item.Number }).ToArray();
        }
        context.Reply("PUSH_NUMBERS", null, null, new { stations });
        return Task.CompletedTask;
    }

    private List<((string Callsign, string Frequency) Key, int Number)> Number(
        List<(string Callsign, string Frequency, int? Hint)> requested, string userId, double latitudeDeg, double longitudeDeg, DateTimeOffset now)
    {
        var added = _stations.Values.Count(station => station.UserId == userId);
        var keys = requested.Select(item => (item.Callsign, item.Frequency)).ToHashSet();
        // The numbers of the other stations in the area. Those of the request are added one by one, oldest first,
        // so that of two with the same number the older one keeps it.
        var used = _stations.Where(item => !keys.Contains(item.Key) &&
            GeoMath.DistanceNm(latitudeDeg, longitudeDeg, item.Value.LatitudeDeg, item.Value.LongitudeDeg) <= ReuseDistanceNm)
            .Select(item => item.Value.Number).ToHashSet();
        var numbers = new List<((string, string), int)>();
        foreach (var (callsign, frequency, hint) in requested.OrderBy(item => _stations.TryGetValue((item.Callsign, item.Frequency), out var station) ? station.Order : long.MaxValue)
            // After a restart of the server, the members still know the numbers. Those come before new ones.
            .ThenBy(item => item.Hint is null))
        {
            var key = (callsign, frequency);
            if (!_stations.TryGetValue(key, out var station))
            {
                if (_stations.Count >= MaxStations || added >= MaxStationsOfMember) continue;
                added++;
                station = new Station { UserId = userId, UserSeenAt = now, Order = _order++, Number = hint is { } known ? known : FindFree(used) };
                _stations[key] = station;
            }
            if (!used.Add(station.Number))
            {
                station.Number = FindFree(used);
                used.Add(station.Number);
            }
            // It counts for the member who added it, until that member has not asked for it for a while and another one does.
            if (station.UserId == userId || now - station.UserSeenAt > StationRetention) (station.UserId, station.UserSeenAt) = (userId, now);
            (station.LatitudeDeg, station.LongitudeDeg, station.SeenAt) = (latitudeDeg, longitudeDeg, now);
            numbers.Add((key, station.Number));
        }
        return numbers;
    }

    private static int FindFree(HashSet<int> used)
    {
        var number = 1;
        while (used.Contains(number)) number++;
        return number;
    }

    private void Forget(DateTimeOffset now)
    {
        foreach (var key in _stations.Where(item => now - item.Value.SeenAt > StationRetention).Select(item => item.Key).ToArray()) _stations.Remove(key);
        foreach (var id in _requests.Where(item => now - item.Value > MinimumInterval).Select(item => item.Key).ToArray()) _requests.Remove(id);
    }

    private static List<(string Callsign, string Frequency, int? Hint)> ReadStations(JsonElement payload)
    {
        var stations = new List<(string, string, int?)>();
        if (!payload.TryGetProperty("stations", out var items) || items.ValueKind != JsonValueKind.Array) return stations;
        var seen = new HashSet<(string, string)>();
        foreach (var item in items.EnumerateArray().Take(MaxRequestedStations))
        {
            if (item.ValueKind != JsonValueKind.Object || Text(item, "callsign") is not { Length: >= 2 and <= 24 } callsign ||
                !callsign.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_') ||
                Text(item, "frequency") is not { Length: 7 } frequency ||
                !double.TryParse(frequency, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var mhz) || mhz is < 118 or >= 137)
                continue;
            int? hint = item.TryGetProperty("number", out var node) && node.ValueKind == JsonValueKind.Number && node.TryGetInt32(out var number) && number is > 0 and < 1000 ? number : null;
            var key = (callsign.ToUpperInvariant(), frequency);
            if (seen.Add(key)) stations.Add((key.Item1, key.frequency, hint));
        }
        return stations;
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String ? node.GetString() : null;

    private sealed class Station
    {
        public required long Order { get; init; }
        public required int Number { get; set; }
        public required string UserId { get; set; }
        public DateTimeOffset UserSeenAt { get; set; }
        public double LatitudeDeg { get; set; }
        public double LongitudeDeg { get; set; }
        public DateTimeOffset SeenAt { get; set; }
    }
}
