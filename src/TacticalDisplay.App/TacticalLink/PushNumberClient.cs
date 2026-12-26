using System.Text.Json;
using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App.TacticalLink;

/// <summary>Asks the server for the push numbers of the listed ATC stations, so that everyone has the same ones.</summary>
internal sealed class PushNumberClient : ITacticalLinkClientModule, IDisposable
{
    public const string ModuleName = "push-numbers";
    /// <summary>The list of everyone reaches equally far, so that a called number is also in the list of the others.</summary>
    public const double ListRangeNm = 100;
    private const int MaxStations = 64;
    // Asking again keeps the numbers alive on the server and notices a changed one.
    private static readonly TimeSpan RepeatInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MinimumInterval = TimeSpan.FromSeconds(2);
    /// <summary>A short break in the connection does not take the numbers away.</summary>
    internal static readonly TimeSpan Retention = TimeSpan.FromMinutes(2);

    private readonly TacticalLinkClient _transport;
    private readonly CancellationToken _applicationToken;
    private readonly object _lock = new();
    private Dictionary<(string Callsign, string Frequency), int> _numbers = [];
    private DateTimeOffset _receivedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _askedAt = DateTimeOffset.MinValue;
    private string _asked = string.Empty;
    private volatile bool _unsupported;

    public PushNumberClient(TacticalLinkClient transport, CancellationToken applicationToken)
    {
        _transport = transport;
        _applicationToken = applicationToken;
        _transport.StateChanged += OnTransportStateChanged;
        _transport.RegisterModule(this);
    }

    public string Module => ModuleName;
    public int ProtocolVersion => 1;

    /// <summary>The server has answered lately.</summary>
    public bool HasNumbers
    {
        get { lock (_lock) return DateTimeOffset.UtcNow - _receivedAt <= Retention; }
    }

    /// <summary>The same list with the known numbers.</summary>
    public IReadOnlyList<AtcListGroup> AddNumbers(IReadOnlyList<AtcListGroup> groups)
    {
        if (!HasNumbers) return groups;
        var numbers = _numbers;
        return groups.Select(group => group with
        {
            Positions = group.Positions.Select(position => numbers.TryGetValue((position.Callsign, position.Frequency), out var number) ? position with { PushNumber = number } : position).ToArray()
        }).ToArray();
    }

    public void Ask(IReadOnlyList<AtcListGroup> groups)
    {
        if (_unsupported || _transport.ConnectionState != TacticalLinkConnectionState.Connected) return;
        // Nobody pushes to a weather broadcast.
        var positions = groups.SelectMany(group => group.Positions).Where(position => position.Station != "ATIS").DistinctBy(position => position.Label).Take(MaxStations).ToArray();
        if (positions.Length == 0) return;
        var asked = string.Join('|', positions.Select(position => position.Label));
        object payload;
        lock (_lock)
        {
            var now = DateTimeOffset.UtcNow;
            if (now - _askedAt < (asked == _asked ? RepeatInterval : MinimumInterval)) return;
            _askedAt = now;
            _asked = asked;
            payload = new
            {
                stations = positions.Select(position => new
                {
                    callsign = position.Callsign,
                    frequency = position.Frequency,
                    number = _numbers.TryGetValue((position.Callsign, position.Frequency), out var number) ? number : (int?)null
                }).ToArray()
            };
        }
        _ = SendAsync(payload);
    }

    public void HandleEvent(TacticalLinkModuleEvent message)
    {
        if (message.Module != Module) return;
        if (message.Kind == "MODULE_ERROR")
        {
            // An older server does not have this module. Do not ask again on this connection.
            _unsupported = true;
            DataSourceDebugLog.Info("TacticalLink", "Push numbers are not available on this server");
            return;
        }
        if (message.Kind != "PUSH_NUMBERS" || ReadNumbers(message.Payload) is not { } numbers) return;
        lock (_lock)
        {
            _numbers = numbers;
            _receivedAt = DateTimeOffset.UtcNow;
        }
    }

    internal static Dictionary<(string Callsign, string Frequency), int>? ReadNumbers(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("stations", out var items) || items.ValueKind != JsonValueKind.Array) return null;
        var numbers = new Dictionary<(string, string), int>();
        foreach (var item in items.EnumerateArray().Take(MaxStations))
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("callsign", out var callsign) && callsign.ValueKind == JsonValueKind.String &&
                item.TryGetProperty("frequency", out var frequency) && frequency.ValueKind == JsonValueKind.String &&
                item.TryGetProperty("number", out var node) && node.ValueKind == JsonValueKind.Number && node.TryGetInt32(out var number) && number > 0)
                numbers[(callsign.GetString()!, frequency.GetString()!)] = number;
        return numbers;
    }

    private async Task SendAsync(object payload)
    {
        try { await _transport.SendModuleMessageAsync(Module, ProtocolVersion, "GET_PUSH_NUMBERS", null, payload, _applicationToken).ConfigureAwait(false); }
        catch (Exception ex)
        {
            DataSourceDebugLog.ThrottledDebug("TacticalLink", "push-numbers-failed", TimeSpan.FromSeconds(30), () => $"Push numbers not asked | error={ex.Message}");
        }
    }

    private void OnTransportStateChanged(object? sender, EventArgs e)
    {
        if (_transport.ConnectionState == TacticalLinkConnectionState.Connected) return;
        _unsupported = false;
        lock (_lock) _asked = string.Empty;
    }

    public void Dispose()
    {
        _transport.StateChanged -= OnTransportStateChanged;
        _transport.UnregisterModule(this);
    }
}
