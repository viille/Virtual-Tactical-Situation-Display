using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.Data;

public sealed class VatsimCallsignTrafficFeed : ITrafficDataFeed, IAarPoseSource, IAarFuelAdapter, IOwnFuelSource, IAarBridgeRuntimeStatusSource, ICallsignCorrection, IFuelLinkSource
{
    private const string LogSource = "VATSIM";
    private const int RequiredStableCallsignMatches = 2;
    private const int RequiredStableFallbackCallsignMatches = 3;
    private static readonly TimeSpan RequiredFallbackObservationWindow = TimeSpan.FromSeconds(2);
    private const int RequiredStableCallsignSwitchMatches = 3;
    private const double StrongSwitchMaxDistanceNm = 0.75;
    private const double StrongSwitchMaxAltitudeDeltaFt = 400;
    // Long enough for gaps in the matching, but a pilot who has left must not keep the callsign for good.
    private static readonly TimeSpan ConfirmedCallsignRetention = TimeSpan.FromSeconds(180);
    private static readonly TimeSpan SnapshotHistoryRetention = TimeSpan.FromSeconds(60);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ITrafficDataFeed _inner;
    private readonly TacticalDisplaySettings _settings;
    private readonly HttpClient _httpClient;
    private readonly Func<VatsimOwnshipIdentity?> _getOwnshipIdentity;
    private readonly object _historyLock = new();
    private readonly object _pendingSnapshotLock = new();
    private readonly Queue<TrafficSnapshot> _snapshotHistory = new();
    private DateTimeOffset _lastHistoryAt;
    private readonly Dictionary<string, CallsignConfirmation> _callsignConfirmations = new(StringComparer.OrdinalIgnoreCase);
    // Matching compares every contact with every pilot nearby, and VATSIM changes only every 15 seconds.
    private static readonly TimeSpan MatchingInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan HistoryInterval = TimeSpan.FromMilliseconds(400);
    // A contact and its pilot are never matched farther apart than this.
    private const double PilotSearchMarginNm = 110;
    private const double MaxSimulatorIdDistanceNm = 30;
    private readonly CallsignTrajectoryEvidence _evidence = new();
    private readonly Dictionary<string, (string SimulatorId, string Callsign)> _simulatorCallsigns = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _matchedContactKeys = [];
    private IReadOnlyList<VatsimPilotCandidate>? _matchedPilots;
    private DateTimeOffset _matchedAt;
    private readonly CallsignPublicationOwnership _callSignOwnership = new();
    private const double CorrectionRangeNm = 40;
    private const int MaxCorrectionChoices = 40;
    private readonly ICallsignSharing? _sharing;
    private readonly Dictionary<string, CallsignTrajectoryEvidence> _sharedEvidence = new(StringComparer.Ordinal);
    // The user's corrections. Changes wait in the queue, because everything else here belongs to the thread that enriches.
    private readonly ConcurrentDictionary<string, string> _corrections = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<(string ContactId, string? Callsign)> _correctionRequests = new();
    private readonly HashSet<string> _pendingRevocations = new(StringComparer.OrdinalIgnoreCase);
    // Callsigns this client found out by itself with certainty. Only these are shared, so that a mistake does not go around.
    private readonly Dictionary<string, string> _certainCallsigns = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string[]> _possibleCallsigns = new(StringComparer.OrdinalIgnoreCase);
    private volatile TrafficSnapshot? _lastPublished;
    private volatile IReadOnlyList<VatsimPilotCandidate> _lastPilots = [];
    private readonly object _publicationLock = new();
    private IReadOnlyList<VatsimPilotCandidate> _cachedPilots = [];
    private Task<IReadOnlyList<VatsimPilotCandidate>>? _pilotRefresh;
    private DateTimeOffset _lastSuccessfulRefreshAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastRefreshAt = DateTimeOffset.MinValue;
    private bool _lastRefreshFailed;
    private bool _isEnriching;
    private TrafficSnapshot? _pendingSnapshot;
    private long _connectionEpoch;
    private long _lastObservedConnectionEpoch;
    private string _lastIdentityKey = string.Empty;
    private VatsimOwnshipIdentity? _effectiveOwnshipIdentity;
    private bool _identityStateResetPending;

    public VatsimCallsignTrafficFeed(
        ITrafficDataFeed inner,
        TacticalDisplaySettings settings,
        Func<VatsimOwnshipIdentity?>? getOwnshipIdentity = null,
        HttpClient? httpClient = null,
        ICallsignSharing? callsignSharing = null)
    {
        _sharing = callsignSharing;
        _inner = inner;
        _settings = settings;
        _getOwnshipIdentity = getOwnshipIdentity ?? (() => new VatsimOwnshipIdentity(null, settings.OwnCallsign));
        _httpClient = httpClient ?? new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(6)
        };
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Tactical-Situation-Display");
        _inner.SnapshotReceived += OnInnerSnapshotReceived;
        _inner.ConnectionChanged += OnInnerConnectionChanged;
        if (_inner is IAarPoseSource poseSource) poseSource.AarPoseSampled += OnAarPoseSampled;
        if (_inner is IAarFuelAdapter fuelAdapter) fuelAdapter.FuelSampled += OnFuelSampled;
        if (_inner is IAarBridgeRuntimeStatusSource bridgeStatus) bridgeStatus.BridgeRuntimeStateChanged += OnBridgeRuntimeStateChanged;
        DataSourceDebugLog.Info(LogSource, $"VATSIM callsign lookup enabled | feed={GetFeedUri()} refreshSeconds={Math.Clamp(_settings.VatsimCallsignRefreshSeconds, 15, 300):0}");
    }

    public event EventHandler<TrafficSnapshot>? SnapshotReceived;
    public event EventHandler<bool>? ConnectionChanged;
    public event EventHandler<OwnshipState>? AarPoseSampled;
    public event EventHandler<AarFuelReading>? FuelSampled;
    public event EventHandler<AarBridgeRuntimeState>? BridgeRuntimeStateChanged;
    public AarBridgeRuntimeState? BridgeRuntimeState => (_inner as IAarBridgeRuntimeStatusSource)?.BridgeRuntimeState;
    public string? BridgeVersion => (_inner as IAarBridgeRuntimeStatusSource)?.BridgeVersion;
    public string? BridgeDiagnostic => (_inner as IAarBridgeRuntimeStatusSource)?.BridgeDiagnostic;
    public bool AarSamplingEnabled
    {
        get => _inner is IAarPoseSource poseSource && poseSource.AarSamplingEnabled;
        set { if (_inner is IAarPoseSource poseSource) poseSource.AarSamplingEnabled = value; }
    }
    public bool IsConnected => _inner.IsConnected;
    public bool IsAvailable => _inner is IAarFuelAdapter adapter && adapter.IsAvailable;
    public bool CanReadFuel => _inner is IAarFuelAdapter adapter && adapter.CanReadFuel;
    public bool CanWriteFuel => _inner is IAarFuelAdapter adapter && adapter.CanWriteFuel;
    public Task<IReadOnlyList<FuelLinkStep>> CheckFuelLinkAsync(CancellationToken cancellationToken) =>
        (_inner as IFuelLinkSource)?.CheckFuelLinkAsync(cancellationToken) ?? Task.FromResult(FuelLinkStep.NotSupported);
    public AarFuelReading? ReadOwnFuel() => (_inner as IOwnFuelSource)?.ReadOwnFuel();
    public AarFuelReading? ReadFuel() => _inner is IAarFuelAdapter adapter ? adapter.ReadFuel() : null;
    public Task<AarFuelApplyResult> ApplyFuelDeltaKgAsync(double deltaKg, CancellationToken cancellationToken) => _inner is IAarFuelAdapter adapter
        ? adapter.ApplyFuelDeltaKgAsync(deltaKg, cancellationToken)
        : Task.FromResult(new AarFuelApplyResult(deltaKg, 0, AarFuelApplyStatus.Failed, "The selected simulator feed has no AAR fuel adapter."));

    public Task StartAsync(CancellationToken cancellationToken) =>
        _inner.StartAsync(cancellationToken);

    public Task StopAsync() =>
        _inner.StopAsync();

    public async ValueTask DisposeAsync()
    {
        _inner.SnapshotReceived -= OnInnerSnapshotReceived;
        _inner.ConnectionChanged -= OnInnerConnectionChanged;
        if (_inner is IAarPoseSource poseSource) poseSource.AarPoseSampled -= OnAarPoseSampled;
        if (_inner is IAarFuelAdapter fuelAdapter) fuelAdapter.FuelSampled -= OnFuelSampled;
        if (_inner is IAarBridgeRuntimeStatusSource bridgeStatus) bridgeStatus.BridgeRuntimeStateChanged -= OnBridgeRuntimeStateChanged;
        await _inner.DisposeAsync();
        _httpClient.Dispose();
        if (_pilotRefresh is { } refresh)
        {
            await Task.WhenAny(refresh).ConfigureAwait(false);
            _ = refresh.Exception;
        }
    }

    private void OnInnerConnectionChanged(object? sender, bool connected)
    {
        long connectionEpoch;
        if (!connected)
        {
            lock (_pendingSnapshotLock)
            {
                _connectionEpoch++;
                connectionEpoch = _connectionEpoch;
                _pendingSnapshot = null;
            }

            lock (_publicationLock) _callSignOwnership.Clear();
        }
        else
        {
            lock (_pendingSnapshotLock) connectionEpoch = _connectionEpoch;
        }

        DataSourceDebugLog.ThrottledDebug(LogSource, $"connection-{connected}-{connectionEpoch}", TimeSpan.FromSeconds(1),
            () => $"Callsign feed connection changed | connected={connected} connectionEpoch={connectionEpoch} ownershipCleared={!connected}");

        ConnectionChanged?.Invoke(sender, connected);
    }

    private void OnAarPoseSampled(object? sender, OwnshipState sample) => AarPoseSampled?.Invoke(this, sample);
    private void OnFuelSampled(object? sender, AarFuelReading sample) => FuelSampled?.Invoke(this, sample);
    private void OnBridgeRuntimeStateChanged(object? sender, AarBridgeRuntimeState state) => BridgeRuntimeStateChanged?.Invoke(this, state);

    private void OnInnerSnapshotReceived(object? sender, TrafficSnapshot snapshot)
    {
        RememberSnapshot(snapshot);
        lock (_pendingSnapshotLock)
        {
            _pendingSnapshot = snapshot;
            if (_isEnriching) return;
            _isEnriching = true;
        }

        EnrichPendingSnapshots();
    }

    private void EnrichPendingSnapshots()
    {
        while (true)
        {
            TrafficSnapshot? snapshot;
            long connectionEpoch;
            lock (_pendingSnapshotLock)
            {
                connectionEpoch = _connectionEpoch;
                snapshot = _pendingSnapshot;
                _pendingSnapshot = null;
                if (snapshot is null)
                {
                    _isEnriching = false;
                    return;
                }
            }

            EnrichAndPublishOne(snapshot, connectionEpoch);
        }
    }

    private void EnrichAndPublishOne(TrafficSnapshot snapshot, long connectionEpoch)
    {
        if (connectionEpoch != _lastObservedConnectionEpoch)
        {
            ClearMatches();
            _corrections.Clear();
            _lastObservedConnectionEpoch = connectionEpoch;
        }

        // The snapshot is handed on outside the lock and the enrichment: a slow or failing
        // receiver must not hold up connection changes or cause a second publication.
        if (Enrich(snapshot, connectionEpoch) is not { } published) return;
        try { SnapshotReceived?.Invoke(this, published); }
        catch (Exception ex)
        {
            // Letting this through would leave the feed marked as busy and stop every later snapshot.
            DataSourceDebugLog.ThrottledDebug(LogSource, "snapshot-receiver-failed", TimeSpan.FromSeconds(30),
                () => $"Snapshot receiver failed | error={ex}");
        }
    }

    private TrafficSnapshot? Enrich(TrafficSnapshot snapshot, long connectionEpoch)
    {
        try
        {
            var pilots = GetPilots();
            var allPilots = pilots;
            if (connectionEpoch != GetConnectionEpoch())
            {
                ClearMatches();
                return null;
            }
            var identity = _getOwnshipIdentity();
            var ownPilot = !string.IsNullOrWhiteSpace(identity?.Cid)
                ? pilots.FirstOrDefault(pilot => string.Equals(pilot.Cid, identity.Cid, StringComparison.OrdinalIgnoreCase))
                : null;
            if (ownPilot is not null && string.IsNullOrWhiteSpace(identity?.Callsign))
            {
                identity = identity! with { Callsign = ownPilot.Callsign };
            }
            else if (ownPilot is null)
            {
                // Missing from the data, for example during an outage: the last known callsign still counts.
                identity = GetPublicationIdentity();
            }
            ResetIdentityStateIfChanged(identity);
            pilots = ExcludeOwnshipPilots(pilots, identity);
            _lastPilots = pilots;
            TakeCorrectionRequests(snapshot);
            snapshot = ApplyCorrections(snapshot);
            snapshot = ApplySimulatorCallsigns(snapshot, pilots);
            var isMatchingRound = false;
            TrafficSnapshot confirmed;
            if (NeedsMatching(snapshot, allPilots))
            {
                isMatchingRound = true;
                var reservedCallsigns = snapshot.Contacts
                    .Where(contact => !string.IsNullOrWhiteSpace(contact.Callsign))
                    .Select(contact => contact.Callsign!)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                pilots = pilots.Where(pilot => !reservedCallsigns.Contains(pilot.Callsign)).ToArray();
                var searchRadiusNm = PilotSearchMarginNm + snapshot.Contacts.Select(contact => GeoMath.DistanceNm(
                    snapshot.Ownship.LatitudeDeg, snapshot.Ownship.LongitudeDeg, contact.LatitudeDeg, contact.LongitudeDeg)).DefaultIfEmpty().Max();
                var nearby = pilots.Where(pilot => GeoMath.DistanceNm(snapshot.Ownship.LatitudeDeg, snapshot.Ownship.LongitudeDeg,
                    pilot.LatitudeDeg, pilot.LongitudeDeg) <= searchRadiusNm).ToArray();
                var history = VatsimCallsignMatcher.IndexHistory(GetSnapshotHistory());
                var proposed = VatsimCallsignMatcher.EnrichSnapshotFromHistory(snapshot, history, nearby, identity);
                (proposed, var proven, var contradicted) = ApplyEvidence(snapshot, proposed, history, nearby);
                confirmed = ConfirmCallsignMatches(snapshot, proposed, history, pilots, proven, contradicted);
            }
            else
            {
                confirmed = ApplyConfirmedCallsigns(snapshot);
            }
            TrafficSnapshot published;
            lock (_pendingSnapshotLock)
            {
                if (connectionEpoch != _connectionEpoch)
                {
                    ClearMatches();
                    _lastObservedConnectionEpoch = _connectionEpoch;
                    return null;
                }

                published = FinishPublication(ReconcilePublication(confirmed, identity));
            }
            if (isMatchingRound) _sharing?.Offer(published.Contacts.Where(IsCertain).ToArray());

            LogEnrichmentSummary(snapshot, published, pilots);
            return published;
        }
        catch (Exception ex)
        {
            DataSourceDebugLog.ThrottledDebug(
                LogSource,
                "callsign-enrichment-failed",
                TimeSpan.FromSeconds(30),
                () => $"Callsign lookup failed; publishing simulator snapshot unchanged | error={ex.Message}");
            lock (_pendingSnapshotLock)
            {
                if (connectionEpoch == _connectionEpoch) return ReconcilePublication(snapshot, GetPublicationIdentity());
                ClearMatches();
                _lastObservedConnectionEpoch = _connectionEpoch;
                return null;
            }
        }
    }

    private void ClearMatches()
    {
        _callsignConfirmations.Clear();
        _evidence.Clear();
        _simulatorCallsigns.Clear();
        _sharedEvidence.Clear();
        _certainCallsigns.Clear();
        _possibleCallsigns.Clear();
        _matchedPilots = null;
    }

    public IReadOnlyList<CallsignChoice> GetCallsignChoices(string contactId)
    {
        if (_lastPublished is not { } snapshot || snapshot.Contacts.FirstOrDefault(contact => IsContact(contact, contactId)) is not { } target ||
            target.Source == TrackSource.TacticalLink)
            return [];
        var direct = snapshot.Contacts.Where(contact => contact.Source == TrackSource.TacticalLink && contact.Callsign is not null)
            .Select(contact => contact.Callsign!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _lastPilots.Where(pilot => !direct.Contains(pilot.Callsign))
            .Select(pilot => new CallsignChoice(pilot.Callsign, pilot.AircraftType,
                GeoMath.DistanceNm(target.LatitudeDeg, target.LongitudeDeg, pilot.LatitudeDeg, pilot.LongitudeDeg)))
            .Where(choice => choice.DistanceNm <= CorrectionRangeNm)
            .OrderBy(choice => choice.DistanceNm).Take(MaxCorrectionChoices).ToArray();
    }

    public string? GetCorrectedCallsign(string contactId) =>
        _lastPublished?.Contacts.FirstOrDefault(contact => IsContact(contact, contactId)) is { } target &&
        _corrections.TryGetValue(ContactIdentityKey(target), out var callsign) ? callsign : null;

    public void CorrectCallsign(string contactId, string? callsign) =>
        _correctionRequests.Enqueue((contactId, string.IsNullOrWhiteSpace(callsign) ? null : callsign.Trim().ToUpperInvariant()));

    private static bool IsContact(TrafficContactState contact, string contactId) =>
        string.Equals(contact.Id, contactId, StringComparison.OrdinalIgnoreCase);

    private void TakeCorrectionRequests(TrafficSnapshot snapshot)
    {
        while (_correctionRequests.TryDequeue(out var request))
        {
            if (snapshot.Contacts.FirstOrDefault(contact => IsContact(contact, request.ContactId)) is not { } target) continue;
            var key = ContactIdentityKey(target);
            // Whoever had the callsign must let go of it, or it would come back from there.
            foreach (var other in _corrections.Where(pair => pair.Key == key || SameCallsign(pair.Value, request.Callsign)).ToArray()) _corrections.TryRemove(other);
            foreach (var other in _callsignConfirmations.Where(pair => pair.Key == key || SameCallsign(pair.Value.ConfirmedCallsign, request.Callsign)).ToArray())
                _callsignConfirmations.Remove(other.Key);
            foreach (var contact in _lastPublished?.Contacts ?? [])
            {
                if (ContactIdentityKey(contact) != key && !SameCallsign(contact.Callsign, request.Callsign)) continue;
                _pendingRevocations.Add(ContactIdentityKey(contact));
                if (contact.Callsign is { } released) lock (_publicationLock) _callSignOwnership.Release(released);
            }
            if (request.Callsign is not null)
            {
                _corrections[key] = request.Callsign;
                lock (_publicationLock) _callSignOwnership.Release(request.Callsign);
            }
            ForgetEvidence(key, request.Callsign);
            _matchedPilots = null;
            DataSourceDebugLog.Info(LogSource, $"Callsign corrected by the user | contact={request.ContactId} callsign={request.Callsign ?? "automatic"}");
        }
    }

    private static bool SameCallsign(string? first, string? second) =>
        first is not null && second is not null && string.Equals(first.Trim(), second.Trim(), StringComparison.OrdinalIgnoreCase);

    private void ForgetEvidence(string key, string? callsign)
    {
        _evidence.Forget(key, callsign);
        foreach (var evidence in _sharedEvidence.Values) evidence.Forget(key, callsign);
    }

    private TrafficSnapshot ApplyCorrections(TrafficSnapshot snapshot) => _corrections.IsEmpty ? snapshot : snapshot with
    {
        Contacts = snapshot.Contacts.Select(contact => contact.Source != TrackSource.TacticalLink &&
            _corrections.TryGetValue(ContactIdentityKey(contact), out var callsign)
                ? contact with { Callsign = callsign, Source = TrackSource.SimConnectVatsim }
                : contact).ToArray()
    };

    private bool IsCertain(TrafficContactState contact)
    {
        if (contact.Source == TrackSource.TacticalLink || contact.Callsign is null) return false;
        var key = ContactIdentityKey(contact);
        return SameCallsign(_corrections.GetValueOrDefault(key), contact.Callsign) ||
            SameCallsign(_simulatorCallsigns.GetValueOrDefault(key).Callsign, contact.Callsign) ||
            SameCallsign(_certainCallsigns.GetValueOrDefault(key), contact.Callsign);
    }

    /// <summary>Revokes what a correction took away, and names the flight of the aircraft that cannot be told apart.</summary>
    private TrafficSnapshot FinishPublication(TrafficSnapshot snapshot)
    {
        if (_pendingRevocations.Count > 0 || _possibleCallsigns.Count > 0)
        {
            var known = snapshot.Contacts.Where(contact => contact.Callsign is not null).Select(contact => contact.Callsign!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            snapshot = snapshot with
            {
                Contacts = snapshot.Contacts.Select(contact =>
                {
                    var key = ContactIdentityKey(contact);
                    if (!string.IsNullOrWhiteSpace(contact.Callsign)) return contact;
                    if (_pendingRevocations.Contains(key)) contact = contact with { CallsignRevoked = true };
                    return _possibleCallsigns.TryGetValue(key, out var possible)
                        ? contact with { FlightLabel = FlightLabel.Create(possible.Where(callsign => !known.Contains(callsign))) }
                        : contact;
                }).ToArray()
            };
            _pendingRevocations.Clear();
        }
        _lastPublished = snapshot;
        return snapshot;
    }

    private bool NeedsMatching(TrafficSnapshot snapshot, IReadOnlyList<VatsimPilotCandidate> pilots)
    {
        var keys = snapshot.Contacts.Select(ContactIdentityKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ReferenceEquals(pilots, _matchedPilots) && (snapshot.Timestamp - _matchedAt).Duration() < MatchingInterval && keys.IsSubsetOf(_matchedContactKeys))
            return false;
        (_matchedContactKeys, _matchedPilots, _matchedAt) = (keys, pilots, snapshot.Timestamp);
        return true;
    }

    /// <summary>Between two matching rounds, contacts keep what the last round decided.</summary>
    private TrafficSnapshot ApplyConfirmedCallsigns(TrafficSnapshot snapshot) => snapshot with
    {
        Contacts = snapshot.Contacts.Select(contact =>
            string.IsNullOrWhiteSpace(contact.Callsign) && _callsignConfirmations.GetValueOrDefault(ContactIdentityKey(contact))?.ConfirmedCallsign is { } callsign
                ? contact with { Callsign = callsign, Source = TrackSource.SimConnectVatsim }
                : contact).ToArray()
    };

    /// <summary>
    /// Uses the ID that the program which drew the aircraft gave to it. It counts as a callsign only when a pilot with that callsign
    /// is online nearby, because the ID can also be a registration.
    /// </summary>
    private TrafficSnapshot ApplySimulatorCallsigns(TrafficSnapshot snapshot, IReadOnlyList<VatsimPilotCandidate> pilots)
    {
        if (snapshot.Contacts.All(contact => string.IsNullOrWhiteSpace(contact.SimulatorId))) return snapshot;
        var taken = snapshot.Contacts.Where(contact => !string.IsNullOrWhiteSpace(contact.Callsign)).Select(contact => contact.Callsign!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var shared = snapshot.Contacts.Where(contact => !string.IsNullOrWhiteSpace(contact.SimulatorId))
            .GroupBy(contact => contact.SimulatorId!, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1).Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var active = snapshot.Contacts.Select(ContactIdentityKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in _simulatorCallsigns.Keys.Where(key => !active.Contains(key)).ToArray()) _simulatorCallsigns.Remove(key);
        return snapshot with { Contacts = snapshot.Contacts.Select(Apply).ToArray() };

        TrafficContactState Apply(TrafficContactState contact)
        {
            if (!string.IsNullOrWhiteSpace(contact.Callsign) || string.IsNullOrWhiteSpace(contact.SimulatorId) ||
                taken.Contains(contact.SimulatorId) || shared.Contains(contact.SimulatorId))
                return contact;
            var key = ContactIdentityKey(contact);
            if (!_simulatorCallsigns.TryGetValue(key, out var known) || known.SimulatorId != contact.SimulatorId)
            {
                var pilot = pilots.FirstOrDefault(pilot => string.Equals(pilot.Callsign, contact.SimulatorId, StringComparison.OrdinalIgnoreCase) &&
                    GeoMath.DistanceNm(contact.LatitudeDeg, contact.LongitudeDeg, pilot.LatitudeDeg, pilot.LongitudeDeg) <= MaxSimulatorIdDistanceNm);
                if (pilot is null) return contact;
                _simulatorCallsigns[key] = known = (contact.SimulatorId, pilot.Callsign);
                ForgetEvidence(key, pilot.Callsign);
                DataSourceDebugLog.Debug(LogSource, $"Callsign from the simulator | contact={contact.Id} callsign={pilot.Callsign}");
            }
            return contact with { Callsign = known.Callsign, Source = TrackSource.SimConnectVatsim };
        }
    }

    /// <summary>Corrects the proposals with what several VATSIM updates have shown.</summary>
    /// <returns>The contacts whose callsign is proven, and those whose callsign has been shown to be wrong.</returns>
    private (TrafficSnapshot Proposed, HashSet<string> Proven, HashSet<string> Contradicted) ApplyEvidence(
        TrafficSnapshot original,
        TrafficSnapshot proposed,
        IReadOnlyDictionary<string, TrafficContactState[]> history,
        IReadOnlyList<VatsimPilotCandidate> pilots)
    {
        var open = original.Contacts.Where(contact => string.IsNullOrWhiteSpace(contact.Callsign) && contact.Source != TrackSource.TacticalLink).ToArray();
        _evidence.Observe(open, history, pilots, key => _callsignConfirmations.GetValueOrDefault(key)?.ConfirmedCallsign);
        var decisions = new Dictionary<string, string?>(_evidence.Resolve(original.Timestamp), StringComparer.OrdinalIgnoreCase);
        var active = original.Contacts.Select(ContactIdentityKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in _certainCallsigns.Keys.Where(key => !active.Contains(key)).ToArray()) _certainCallsigns.Remove(key);
        foreach (var pair in decisions) if (pair.Value is { } certain) _certainCallsigns[pair.Key] = certain;
        AddSharedDecisions(decisions, original.Timestamp, open, history, pilots);
        _possibleCallsigns = _evidence.Possible.Where(pair => decisions.GetValueOrDefault(pair.Key) is null)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var proven = decisions.Where(pair => pair.Value is not null).Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var provenCallsigns = decisions.Values.Where(callsign => callsign is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var openKeys = open.Select(ContactIdentityKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var contradicted = openKeys.Where(key => _callsignConfirmations.GetValueOrDefault(key)?.ConfirmedCallsign is { } callsign &&
            _evidence.IsContradicted(key, callsign)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (proposed with { Contacts = proposed.Contacts.Select(Correct).ToArray() }, proven, contradicted);

        TrafficContactState Correct(TrafficContactState contact)
        {
            var key = ContactIdentityKey(contact);
            if (!openKeys.Contains(key)) return contact;
            if (decisions.TryGetValue(key, out var decided)) return contact with { Callsign = decided };
            if (contact.Callsign is not { } callsign) return contact;
            if (provenCallsigns.Contains(callsign)) return contact with { Callsign = null };
            // Another aircraft far away often has a similar altitude, heading, and speed for a moment.
            var isFar = pilots.FirstOrDefault(pilot => string.Equals(pilot.Callsign, callsign, StringComparison.OrdinalIgnoreCase)) is { LastUpdated: not null } pilot &&
                GeoMath.DistanceNm(contact.LatitudeDeg, contact.LongitudeDeg, pilot.LatitudeDeg, pilot.LongitudeDeg) > CallsignTrajectoryEvidence.FarMatchNm;
            return isFar && !_evidence.IsFarMatchProven(key, callsign) ? contact with { Callsign = null } : contact;
        }
    }

    /// <summary>Uses what other members have found out for the aircraft that this client cannot tell apart.</summary>
    private void AddSharedDecisions(
        Dictionary<string, string?> decisions,
        DateTimeOffset now,
        IReadOnlyList<TrafficContactState> open,
        IReadOnlyDictionary<string, TrafficContactState[]> history,
        IReadOnlyList<VatsimPilotCandidate> pilots)
    {
        var reports = _sharing?.GetReports() ?? [];
        foreach (var sender in _sharedEvidence.Keys.Except(reports.Select(report => report.SenderId)).ToArray()) _sharedEvidence.Remove(sender);
        if (reports.Count == 0) return;
        // A report can only name a pilot who is online nearby, and never this aircraft itself.
        var online = pilots.Select(pilot => pilot.Callsign).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var shared = new List<(string Contact, string Callsign)>();
        foreach (var report in reports)
        {
            // Every computer draws the traffic with a delay of its own, so the reports are not mixed.
            if (!_sharedEvidence.TryGetValue(report.SenderId, out var evidence)) _sharedEvidence[report.SenderId] = evidence = new CallsignTrajectoryEvidence();
            evidence.Observe(open, history, report.Aircraft.Where(aircraft => online.Contains(aircraft.Callsign)).ToArray(), _ => null);
            shared.AddRange(evidence.Resolve(now).Where(pair => pair.Value is not null).Select(pair => (pair.Key, pair.Value!)));
        }
        var taken = decisions.Values.Where(callsign => callsign is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var agreed = shared.Distinct().ToArray();
        foreach (var (contact, callsign) in agreed)
        {
            // When the members disagree, nobody is believed.
            if (taken.Contains(callsign) || decisions.GetValueOrDefault(contact) is not null ||
                agreed.Count(other => other.Contact == contact || other.Callsign == callsign) != 1) continue;
            decisions[contact] = callsign;
        }
    }

    private long GetConnectionEpoch()
    {
        lock (_pendingSnapshotLock) return _connectionEpoch;
    }

    private static IReadOnlyList<VatsimPilotCandidate> ExcludeOwnshipPilots(
        IReadOnlyList<VatsimPilotCandidate> pilots,
        VatsimOwnshipIdentity? identity) => identity is null ? pilots : pilots.Where(pilot =>
            !(!string.IsNullOrWhiteSpace(identity.Cid)
                ? string.Equals(pilot.Cid, identity.Cid, StringComparison.OrdinalIgnoreCase)
                : !string.IsNullOrWhiteSpace(identity.Callsign) && string.Equals(pilot.Callsign, identity.Callsign, StringComparison.OrdinalIgnoreCase))).ToArray();

    private void ResetIdentityStateIfChanged(VatsimOwnshipIdentity? identity)
    {
        var identityKey = $"{identity?.Cid}|{identity?.Callsign}";
        if (string.Equals(identityKey, _lastIdentityKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        ClearMatches();
        _identityStateResetPending = true;
        var previousIdentityKey = _lastIdentityKey;
        lock (_publicationLock)
        {
            _callSignOwnership.Clear();
            _lastIdentityKey = identityKey;
            _effectiveOwnshipIdentity = identity;
        }
        DataSourceDebugLog.ThrottledDebug(LogSource, $"identity-reset-{identityKey}", TimeSpan.FromSeconds(1),
            () => $"Callsign ownership reset after ownship identity change | previousIdentity={previousIdentityKey} currentIdentity={identityKey}");
    }

    private VatsimOwnshipIdentity? GetPublicationIdentity()
    {
        var configured = _getOwnshipIdentity();
        lock (_publicationLock)
        {
            return !string.IsNullOrWhiteSpace(configured?.Cid) &&
                string.Equals(configured.Cid, _effectiveOwnshipIdentity?.Cid, StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(configured.Callsign) &&
                !string.IsNullOrWhiteSpace(_effectiveOwnshipIdentity?.Callsign)
                ? _effectiveOwnshipIdentity
                : configured;
        }
    }

    private TrafficSnapshot ReconcilePublication(TrafficSnapshot snapshot, VatsimOwnshipIdentity? identity)
    {
        lock (_publicationLock)
        {
            if (_identityStateResetPending)
            {
                snapshot = snapshot with
                {
                    Contacts = snapshot.Contacts.Select(contact => string.IsNullOrWhiteSpace(contact.Callsign)
                        ? contact with { CallsignRevoked = true }
                        : contact).ToArray()
                };
                _identityStateResetPending = false;
            }

            return _callSignOwnership.Reconcile(snapshot, identity?.Callsign, TimeSpan.FromSeconds(180));
        }
    }

    private IReadOnlyList<VatsimPilotCandidate> GetPilots()
    {
        var now = DateTimeOffset.UtcNow;
        var refreshInterval = TimeSpan.FromSeconds(Math.Clamp(_settings.VatsimCallsignRefreshSeconds, 15, 300));
        // After a failure the next attempt follows sooner, so that one bad request does not cost a whole interval.
        var retryInterval = _lastRefreshFailed ? TimeSpan.FromSeconds(Math.Min(15, refreshInterval.TotalSeconds)) : refreshInterval;
        if (_pilotRefresh is null && now - _lastRefreshAt >= retryInterval)
        {
            _lastRefreshAt = now;
            _pilotRefresh = RefreshPilotsAsync();
        }

        if (_pilotRefresh is { IsCompleted: true } completed)
        {
            _pilotRefresh = null;
            _lastRefreshFailed = !completed.IsCompletedSuccessfully;
            if (completed.IsCompletedSuccessfully)
            {
                _cachedPilots = completed.Result;
                _lastSuccessfulRefreshAt = now;
            }
            else
            {
                var error = completed.Exception?.GetBaseException().Message ?? "Request cancelled.";
                DataSourceDebugLog.ThrottledDebug(LogSource, "callsign-feed-refresh-failed",
                    TimeSpan.FromSeconds(30), () => $"VATSIM pilot feed refresh failed | error={error}");
            }
        }

        return now - _lastSuccessfulRefreshAt <= refreshInterval + TimeSpan.FromSeconds(40)
            ? _cachedPilots
            : [];
    }

    private async Task<IReadOnlyList<VatsimPilotCandidate>> RefreshPilotsAsync()
    {
        using var response = await _httpClient.GetAsync(GetFeedUri()).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        var feed = await JsonSerializer.DeserializeAsync<VatsimDataFeed>(stream, JsonOptions).ConfigureAwait(false);
        if (feed?.Pilots is null)
        {
            throw new JsonException("VATSIM feed did not contain a pilots array.");
        }

        return feed.Pilots
            .Where(static pilot => !string.IsNullOrWhiteSpace(pilot.Callsign))
            .Select(pilot => new VatsimPilotCandidate(
                pilot.Callsign.Trim().ToUpperInvariant(),
                pilot.Latitude,
                pilot.Longitude,
                pilot.Altitude,
                pilot.Groundspeed,
                pilot.Heading,
                pilot.LastUpdated ?? feed.General?.UpdateTimestamp,
                ReadCid(pilot.Cid),
                AircraftTypeMatcher.Normalize(pilot.FlightPlan?.AircraftShort)))
            .ToArray();
    }

    private void RememberSnapshot(TrafficSnapshot snapshot)
    {
        lock (_historyLock)
        {
            if (_snapshotHistory.Count > 0 && (snapshot.Timestamp - _lastHistoryAt).Duration() < HistoryInterval) return;
            _lastHistoryAt = snapshot.Timestamp;
            _snapshotHistory.Enqueue(snapshot);
            var cutoff = snapshot.Timestamp - SnapshotHistoryRetention;
            while (_snapshotHistory.Count > 0 && _snapshotHistory.Peek().Timestamp < cutoff)
            {
                _snapshotHistory.Dequeue();
            }
        }
    }

    private IReadOnlyList<TrafficSnapshot> GetSnapshotHistory()
    {
        lock (_historyLock)
        {
            return _snapshotHistory.ToArray();
        }
    }

    private TrafficSnapshot ConfirmCallsignMatches(
        TrafficSnapshot original,
        TrafficSnapshot enriched,
        IReadOnlyDictionary<string, TrafficContactState[]> history,
        IReadOnlyList<VatsimPilotCandidate> pilots,
        IReadOnlySet<string> proven,
        IReadOnlySet<string> contradicted)
    {
        var activeContactIds = enriched.Contacts
            .Select(ContactIdentityKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var contactId in _callsignConfirmations.Keys.Except(activeContactIds, StringComparer.OrdinalIgnoreCase).ToList())
        {
            _callsignConfirmations.Remove(contactId);
        }

        var pilotUpdatesByCallsign = pilots
            .Where(static pilot => !string.IsNullOrWhiteSpace(pilot.Callsign))
            .GroupBy(static pilot => pilot.Callsign.Trim().ToUpperInvariant(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                static group => group.Key,
                static group => group
                    .Select(static pilot => pilot.LastUpdated)
                    .Where(static lastUpdated => lastUpdated.HasValue)
                    .Max(),
                StringComparer.OrdinalIgnoreCase);

        var confirmedContacts = new List<TrafficContactState>(enriched.Contacts.Count);
        foreach (var pair in original.Contacts.Zip(enriched.Contacts))
        {
            var originalContact = pair.First;
            var enrichedContact = pair.Second;
            if (!string.IsNullOrWhiteSpace(originalContact.Callsign))
            {
                confirmedContacts.Add(enrichedContact);
                continue;
            }

            if (contradicted.Contains(ContactIdentityKey(enrichedContact)))
            {
                // The aircraft has flown away from the pilot it was taken for. Start over.
                _callsignConfirmations.Remove(ContactIdentityKey(enrichedContact));
                confirmedContacts.Add(enrichedContact with { Callsign = null, CallsignRevoked = true });
                continue;
            }

            if (string.IsNullOrWhiteSpace(enrichedContact.Callsign))
            {
                var contactIdentity = ContactIdentityKey(enrichedContact);
                if (_callsignConfirmations.TryGetValue(contactIdentity, out var previous) &&
                    previous.ConfirmedCallsign is not null && previous.LastConfirmedEvidenceAt is { } evidenceAt)
                {
                    // A pilot who is still online keeps the callsign even when the match is ambiguous for a long time.
                    // Without a feed there is nothing to compare with, so an outage alone never drops a callsign either.
                    if (pilots.Count > 0 && !pilotUpdatesByCallsign.ContainsKey(previous.ConfirmedCallsign) && originalContact.Timestamp - evidenceAt > ConfirmedCallsignRetention)
                    {
                        _callsignConfirmations.Remove(contactIdentity);
                        confirmedContacts.Add(enrichedContact with { CallsignRevoked = true });
                    }
                    else confirmedContacts.Add(enrichedContact with { Callsign = previous.ConfirmedCallsign });
                }
                else
                {
                    confirmedContacts.Add(enrichedContact);
                }

                continue;
            }

            var callsign = enrichedContact.Callsign.Trim().ToUpperInvariant();
            pilotUpdatesByCallsign.TryGetValue(callsign, out var pilotUpdateTime);
            var pilot = pilots.FirstOrDefault(candidate =>
                string.Equals(candidate.Callsign, callsign, StringComparison.OrdinalIgnoreCase));
            var matchDiagnostics = pilot is null
                ? VatsimMatchDiagnostics.None
                : VatsimCallsignMatcher.InspectMatch(originalContact, pilot);
            var isProven = proven.Contains(ContactIdentityKey(enrichedContact));
            if (!matchDiagnostics.IsMatch && pilot is not null && !isProven)
            {
                // The simulator and VATSIM timestamps/positions can be a few
                // seconds apart. Reuse the same historical evidence that
                // produced the assignment before counting a confirmation.
                matchDiagnostics = VatsimCallsignMatcher.InspectBestHistoricalMatch(
                    originalContact,
                    history,
                    [pilot]);
            }
            if (!matchDiagnostics.IsMatch && !isProven)
            {
                // Never display an unconfirmed candidate merely because the
                // assignment was produced from a stale or transient sample.
                confirmedContacts.Add(enrichedContact with { Callsign = null });
                continue;
            }
            var confirmation = UpdateCallsignConfirmation(
                ContactIdentityKey(enrichedContact),
                callsign,
                pilotUpdateTime,
                originalContact.Timestamp,
                isProven || IsStrongSwitchMatch(matchDiagnostics),
                matchDiagnostics.IsFallback && !isProven);
            DataSourceDebugLog.ThrottledDebug(
                LogSource,
                $"callsign-confirmation-{enrichedContact.Id}",
                TimeSpan.FromSeconds(5),
                () =>
                    "Callsign confirmation | " +
                    $"contact={enrichedContact.Id} callsign={callsign} count={confirmation.CandidateMatchCount} " +
                    $"confirmed={confirmation.Confirmed} pilotUpdated={pilotUpdateTime?.ToString("O") ?? "n/a"}");

            confirmedContacts.Add(enrichedContact with
            {
                Callsign = confirmation.ConfirmedCallsign,
                CallsignRevoked = confirmation.ConfirmedCallsign is null && confirmation.PreviousConfirmedCallsign is not null
            });
        }

        return enriched with
        {
            Contacts = confirmedContacts.Select(contact => contact with
            {
                Source = contact.Source == TrackSource.TacticalLink
                    ? TrackSource.TacticalLink
                    : string.IsNullOrWhiteSpace(contact.Callsign) ? TrackSource.SimConnect : TrackSource.SimConnectVatsim
            }).ToArray()
        };
    }

    private CallsignConfirmation UpdateCallsignConfirmation(
        string contactId,
        string callsign,
        DateTimeOffset? pilotUpdateTime,
        DateTimeOffset observationTime,
        bool strongMatch,
        bool fallbackMatch)
    {
        if (!_callsignConfirmations.TryGetValue(contactId, out var confirmation))
        {
            confirmation = new CallsignConfirmation(callsign, 0, null, null, null, false, null);
        }
        else if (!string.Equals(confirmation.CandidateCallsign, callsign, StringComparison.OrdinalIgnoreCase))
        {
            confirmation = confirmation with
            {
                CandidateCallsign = callsign,
                CandidateMatchCount = 0,
                CandidateFirstObservationTime = null
            };
        }

        var isSwitchCandidate = confirmation.ConfirmedCallsign is not null &&
            !string.Equals(confirmation.ConfirmedCallsign, callsign, StringComparison.OrdinalIgnoreCase);
        var count = isSwitchCandidate && !strongMatch
            ? 0
            : confirmation.CandidateMatchCount;
        // VATSIM's last_updated value can remain unchanged while the simulator
        // emits several new observations. Confirmation must follow observations,
        // otherwise a valid match remains unconfirmed forever and stationary
        // contacts are later removed by TrafficRepository.
        if (confirmation.LastObservationTime is null ||
            observationTime > confirmation.LastObservationTime.Value)
        {
            count++;
        }
        var firstObservationTime = confirmation.CandidateFirstObservationTime ?? observationTime;

        var confirmedCallsign = confirmation.ConfirmedCallsign;
        // A very close direct match is safe enough to show immediately. This
        // improves visibility for short-lived or stationary contacts while
        // ordinary and historical matches still require two observations.
        if (confirmedCallsign is null && strongMatch)
        {
            confirmedCallsign = callsign;
        }
        else if (confirmedCallsign is null &&
            count >= RequiredStableCallsignMatches &&
            (!fallbackMatch ||
                (count >= RequiredStableFallbackCallsignMatches &&
                    observationTime - firstObservationTime >= RequiredFallbackObservationWindow)))
        {
            confirmedCallsign = callsign;
        }
        else if (confirmedCallsign is not null &&
            !string.Equals(confirmedCallsign, callsign, StringComparison.OrdinalIgnoreCase) &&
            strongMatch &&
            count >= RequiredStableCallsignSwitchMatches)
        {
            confirmedCallsign = callsign;
        }

        var lastConfirmedEvidenceAt = confirmation.LastConfirmedEvidenceAt;
        if (string.Equals(confirmedCallsign, callsign, StringComparison.OrdinalIgnoreCase))
        {
            lastConfirmedEvidenceAt = observationTime;
        }
        else if (lastConfirmedEvidenceAt is DateTimeOffset evidenceAt &&
                 observationTime - evidenceAt > TimeSpan.FromSeconds(30))
        {
            confirmedCallsign = null;
            lastConfirmedEvidenceAt = null;
        }

        confirmation = confirmation with
        {
            CandidateMatchCount = count,
            LastPilotUpdateTime = pilotUpdateTime ?? confirmation.LastPilotUpdateTime,
            LastObservationTime = observationTime,
            LastConfirmedEvidenceAt = lastConfirmedEvidenceAt,
            CandidateFirstObservationTime = firstObservationTime,
            PreviousConfirmedCallsign = confirmation.ConfirmedCallsign,
            ConfirmedCallsign = confirmedCallsign,
            Confirmed = confirmedCallsign is not null
        };
        _callsignConfirmations[contactId] = confirmation;
        return confirmation;
    }

    private static bool IsStrongSwitchMatch(VatsimMatchDiagnostics diagnostics) =>
        diagnostics.IsMatch &&
        diagnostics.DistanceNm <= StrongSwitchMaxDistanceNm &&
        diagnostics.AltitudeDeltaFt <= StrongSwitchMaxAltitudeDeltaFt;

    private static string ContactIdentityKey(TrafficContactState contact) =>
        $"{contact.Id}@{contact.Generation}";

    private Uri GetFeedUri()
    {
        if (Uri.TryCreate(_settings.VatsimDataFeedUrl, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https")
        {
            return uri;
        }

        return new Uri("https://data.vatsim.net/v3/vatsim-data.json");
    }

    private static string? ReadCid(JsonElement? cid) => cid?.ValueKind switch
    {
        JsonValueKind.String => cid.Value.GetString(),
        JsonValueKind.Number => cid.Value.GetRawText(),
        _ => null
    };

    private static void LogEnrichmentSummary(
        TrafficSnapshot original,
        TrafficSnapshot enriched,
        IReadOnlyList<VatsimPilotCandidate> pilots)
    {
        DataSourceDebugLog.ThrottledDebug(
            LogSource,
            "callsign-enrichment-summary",
            TimeSpan.FromSeconds(10),
            () =>
            {
                var added = original.Contacts
                    .Zip(enriched.Contacts)
                    .Count(pair =>
                        string.IsNullOrWhiteSpace(pair.First.Callsign) &&
                        !string.IsNullOrWhiteSpace(pair.Second.Callsign));
                var missing = enriched.Contacts.Count(contact => string.IsNullOrWhiteSpace(contact.Callsign));
                return "Callsign enrichment summary | " +
                    $"contacts={original.Contacts.Count} pilots={pilots.Count} added={added} missing={missing}";
            });
    }

    private sealed record VatsimDataFeed(
        VatsimGeneral? General,
        IReadOnlyList<VatsimPilot>? Pilots);

    private sealed record VatsimGeneral(
        [property: JsonPropertyName("update_timestamp")]
        DateTimeOffset? UpdateTimestamp);

    private sealed record VatsimPilot(
        string Callsign,
        double Latitude,
        double Longitude,
        int Altitude,
        int Groundspeed,
        int Heading,
        [property: JsonPropertyName("last_updated")]
        DateTimeOffset? LastUpdated,
        [property: JsonPropertyName("cid")]
        JsonElement? Cid,
        [property: JsonPropertyName("flight_plan")]
        VatsimFlightPlan? FlightPlan = null);

    private sealed record VatsimFlightPlan(
        [property: JsonPropertyName("aircraft_short")]
        string? AircraftShort);

    private sealed record CallsignConfirmation(
        string CandidateCallsign,
        int CandidateMatchCount,
        DateTimeOffset? LastPilotUpdateTime,
        DateTimeOffset? LastObservationTime,
        string? ConfirmedCallsign,
        bool Confirmed,
        DateTimeOffset? CandidateFirstObservationTime,
        string? PreviousConfirmedCallsign = null,
        DateTimeOffset? LastConfirmedEvidenceAt = null);
}
