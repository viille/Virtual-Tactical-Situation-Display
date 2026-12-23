using System.Text.Json;
using TacticalDisplay.App.Data;
using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.TacticalLink;

/// <summary>
/// Sends the aircraft this client has identified and receives those of the others. Simulator object IDs differ on
/// every computer, so each aircraft is described by where it is seen and the receiver finds it by the shape of the formation.
/// </summary>
internal sealed class CallsignSharingClient : ITacticalLinkClientModule, ICallsignSharing, IDisposable
{
    public const string ModuleName = "callsigns";
    public const string ReportKind = "CALLSIGN_REPORT";
    private const int MaxAircraft = 64;
    private const int MaxSenders = 8;
    // The report is also what tells the server that this client wants the others' reports, so it is sent even when empty.
    private static readonly TimeSpan SendInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReportRetention = TimeSpan.FromSeconds(20);

    private readonly TacticalLinkClient _transport;
    private readonly CancellationToken _applicationToken;
    private readonly object _lock = new();
    private readonly Dictionary<string, (DateTimeOffset ReceivedAt, SharedCallsignReport Report)> _reports = new(StringComparer.Ordinal);
    private DateTimeOffset _lastSentAt = DateTimeOffset.MinValue;
    private volatile bool _unsupported;

    public CallsignSharingClient(TacticalLinkClient transport, CancellationToken applicationToken)
    {
        _transport = transport;
        _applicationToken = applicationToken;
        _transport.StateChanged += OnTransportStateChanged;
        _transport.RegisterModule(this);
    }

    public string Module => ModuleName;
    public int ProtocolVersion => 1;

    public IReadOnlyList<SharedCallsignReport> GetReports()
    {
        lock (_lock)
        {
            Prune(DateTimeOffset.UtcNow);
            return _reports.Values.Select(entry => entry.Report).ToArray();
        }
    }

    public void Offer(IReadOnlyList<TrafficContactState> identified)
    {
        if (_unsupported || _transport.ConnectionState != TacticalLinkConnectionState.Connected) return;
        var now = DateTimeOffset.UtcNow;
        lock (_lock)
        {
            if (now - _lastSentAt < SendInterval) return;
            _lastSentAt = now;
        }
        _ = SendAsync(CreatePayload(identified, now));
    }

    internal static object CreatePayload(IReadOnlyList<TrafficContactState> identified, DateTimeOffset now) => new
    {
        aircraft = identified.Where(contact => now - contact.Timestamp <= TimeSpan.FromSeconds(5)).Take(MaxAircraft).Select(contact => new
        {
            callsign = contact.Callsign,
            latitudeDeg = contact.LatitudeDeg,
            longitudeDeg = contact.LongitudeDeg,
            altitudeFt = contact.AltitudeFt,
            headingDeg = contact.HeadingDeg ?? 0,
            speedKt = contact.SpeedKt ?? 0,
            // An age needs no agreement between the clocks of two computers.
            ageMs = System.Math.Max(0, (int)(now - contact.Timestamp).TotalMilliseconds)
        }).ToArray()
    };

    public void HandleEvent(TacticalLinkModuleEvent message)
    {
        if (message.Module != Module) return;
        if (message.Kind == "MODULE_ERROR")
        {
            // An older server does not have this module. Do not ask again on this connection.
            _unsupported = true;
            DataSourceDebugLog.Info("TacticalLink", "Sharing callsigns is not available on this server");
            return;
        }
        if (message.Kind != ReportKind || ReadReport(message.Payload, DateTimeOffset.UtcNow) is not { } report) return;
        lock (_lock)
        {
            var now = DateTimeOffset.UtcNow;
            Prune(now);
            if (_reports.Count < MaxSenders || _reports.ContainsKey(report.SenderId)) _reports[report.SenderId] = (now, report);
        }
    }

    internal static SharedCallsignReport? ReadReport(JsonElement payload, DateTimeOffset receivedAt)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("senderParticipantId", out var sender) || sender.ValueKind != JsonValueKind.String ||
            !payload.TryGetProperty("aircraft", out var items) || items.ValueKind != JsonValueKind.Array)
            return null;
        var aircraft = new List<VatsimPilotCandidate>();
        foreach (var item in items.EnumerateArray().Take(MaxAircraft))
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("callsign", out var callsign) || callsign.ValueKind != JsonValueKind.String ||
                Number(item, "latitudeDeg", -90, 90) is not { } latitude || Number(item, "longitudeDeg", -180, 180) is not { } longitude ||
                Number(item, "altitudeFt", -2000, 100000) is not { } altitude || Number(item, "headingDeg", -360, 720) is not { } heading ||
                Number(item, "speedKt", 0, 5000) is not { } speed || Number(item, "ageMs", 0, 10000) is not { } age)
                continue;
            aircraft.Add(new VatsimPilotCandidate(callsign.GetString()!.Trim().ToUpperInvariant(), latitude, longitude,
                (int)altitude, (int)speed, (int)heading, receivedAt.AddMilliseconds(-age)));
        }
        return new SharedCallsignReport(sender.GetString()!, aircraft);
    }

    private static double? Number(JsonElement item, string name, double minimum, double maximum) =>
        item.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.Number && node.TryGetDouble(out var value) &&
        value >= minimum && value <= maximum ? value : null;

    private async Task SendAsync(object payload)
    {
        try { await _transport.SendModuleMessageAsync(Module, ProtocolVersion, ReportKind, null, payload, _applicationToken).ConfigureAwait(false); }
        catch (Exception ex)
        {
            DataSourceDebugLog.ThrottledDebug("TacticalLink", "callsign-report-failed", TimeSpan.FromSeconds(30), () => $"Callsign report not sent | error={ex.Message}");
        }
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var id in _reports.Where(pair => now - pair.Value.ReceivedAt > ReportRetention).Select(pair => pair.Key).ToArray()) _reports.Remove(id);
    }

    private void OnTransportStateChanged(object? sender, EventArgs e)
    {
        if (_transport.ConnectionState == TacticalLinkConnectionState.Connected) return;
        _unsupported = false;
        lock (_lock) _reports.Clear();
    }

    public void Dispose()
    {
        _transport.StateChanged -= OnTransportStateChanged;
        _transport.UnregisterModule(this);
    }
}
