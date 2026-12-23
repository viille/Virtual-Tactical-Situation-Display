using System.Collections.Concurrent;
using System.Text.Json;
using TacticalDisplay.Core.Math;
using TacticalLink.Server.Modules;

namespace TacticalLink.Server.Callsigns;

/// <summary>Passes the aircraft that one member has identified on to the members nearby. Nothing is stored.</summary>
public sealed class CallsignModuleHandler(TimeProvider? timeProvider = null) : IModuleMessageHandler
{
    private const int MaxAircraft = 64;
    private const double RangeNm = 150;
    private static readonly TimeSpan MinimumInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MemberRetention = TimeSpan.FromSeconds(30);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    // Only clients that report themselves get reports, so older clients never see a message they do not know.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _members = new(StringComparer.Ordinal);

    public string Module => "callsigns";
    public int ProtocolVersion => 1;
    internal int MemberCount => _members.Count;

    public Task HandleAsync(ModuleCommandContext context, CancellationToken cancellationToken)
    {
        if (context.Kind != "CALLSIGN_REPORT")
        {
            context.Reply("MODULE_ERROR", null, null, new { messageId = context.MessageId, code = "UNKNOWN_KIND", message = "Unknown callsign message." });
            return Task.CompletedTask;
        }

        var now = _timeProvider.GetUtcNow();
        foreach (var member in _members.Where(member => now - member.Value > MemberRetention).ToArray()) _members.TryRemove(member);
        if (_members.TryGetValue(context.ParticipantId, out var previous) && now - previous < MinimumInterval) return Task.CompletedTask;
        _members[context.ParticipantId] = now;

        var aircraft = ReadAircraft(context.Payload);
        if (aircraft.Count == 0 || context.CurrentPeer?.Telemetry is not { } sender) return Task.CompletedTask;
        var report = new { senderParticipantId = context.ParticipantId, aircraft };
        foreach (var peer in context.GetPeers())
            if (peer.ParticipantId != context.ParticipantId && _members.ContainsKey(peer.ParticipantId) && peer.Telemetry is { } receiver &&
                GeoMath.DistanceNm(sender.LatitudeDeg, sender.LongitudeDeg, receiver.LatitudeDeg, receiver.LongitudeDeg) <= RangeNm)
                context.SendEvent(peer.ParticipantId, "CALLSIGN_REPORT", null, null, report);
        return Task.CompletedTask;
    }

    /// <summary>Copies only the known, valid fields, so that a client cannot send anything else to the others.</summary>
    private static List<object> ReadAircraft(JsonElement payload)
    {
        var aircraft = new List<object>();
        if (!payload.TryGetProperty("aircraft", out var items) || items.ValueKind != JsonValueKind.Array) return aircraft;
        foreach (var item in items.EnumerateArray().Take(MaxAircraft))
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("callsign", out var node) || node.ValueKind != JsonValueKind.String ||
                node.GetString() is not { Length: >= 2 and <= 12 } callsign || !callsign.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_') ||
                Number(item, "latitudeDeg", -90, 90) is not { } latitudeDeg || Number(item, "longitudeDeg", -180, 180) is not { } longitudeDeg ||
                Number(item, "altitudeFt", -2000, 100000) is not { } altitudeFt || Number(item, "headingDeg", -360, 720) is not { } headingDeg ||
                Number(item, "speedKt", 0, 5000) is not { } speedKt || Number(item, "ageMs", 0, 10000) is not { } ageMs)
                continue;
            aircraft.Add(new { callsign, latitudeDeg, longitudeDeg, altitudeFt, headingDeg, speedKt, ageMs });
        }
        return aircraft;
    }

    private static double? Number(JsonElement item, string name, double minimum, double maximum) =>
        item.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.Number && node.TryGetDouble(out var value) &&
        value >= minimum && value <= maximum ? value : null;
}
