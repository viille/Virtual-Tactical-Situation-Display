using TacticalDisplay.App.Services;
using TacticalDisplay.App.Storage;

namespace TacticalDisplay.App.Cloud;

public sealed class CloudStartupService
{
    private readonly AuthService _auth; private readonly CollectionService _collections;
    private readonly CloudOverlaySettingsStore _overlays; private readonly CloudPreferencesStore _preferences;
    private readonly ICloudTelemetryService _telemetry; private readonly object _lock = new(); private Task? _initialization;
    private readonly IReadOnlyList<TimeSpan> _retryDelays; private bool _started; private volatile bool _completed;
    private readonly CloudContentStore _content;
    public CloudStartupService(AuthService auth, CollectionService collections, CloudOverlaySettingsStore overlays,
        CloudPreferencesStore preferences, ICloudTelemetryService telemetry, CloudContentStore content, IReadOnlyList<TimeSpan>? retryDelays = null)
    {
        _retryDelays = retryDelays ?? [TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)];
        _auth = auth; _collections = collections; _overlays = overlays; _preferences = preferences; _telemetry = telemetry; _content = content;
    }

    /// <summary>Raised when a retry succeeds after the first attempt failed. May arrive on any thread.</summary>
    public event EventHandler? Recovered;

    /// <summary>Joins the running attempt, or starts a new one if the previous attempt did not reach the service.</summary>
    public Task InitializeAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            if (_initialization is null || (_initialization.IsCompleted && !_completed)) _initialization = InitializeCoreAsync(ct);
            return _initialization;
        }
    }

    /// <summary>Retries in the background, because the network is often not ready yet when the computer has just started.</summary>
    public async Task RunUntilInitializedAsync(CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { await InitializeAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                DataSourceDebugLog.Warn("Cloud", $"Cloud startup failed | attempt={attempt + 1} error={ex.Message}");
            }

            if (_completed)
            {
                if (attempt > 0) Recovered?.Invoke(this, EventArgs.Empty);
                return;
            }

            await Task.Delay(_retryDelays[Math.Min(attempt, _retryDelays.Count - 1)], ct).ConfigureAwait(false);
        }
    }

    public Task TrackClosedAsync(CancellationToken ct) => _telemetry.TrackAsync("app_closed", ct: ct);
    public CloudContentStore Content => _content;
    private async Task InitializeCoreAsync(CancellationToken ct)
    {
        if (!_started)
        {
            await _content.LoadAuthorizedCacheAsync().ConfigureAwait(false);
            _started = true;
            await _telemetry.TrackAsync("app_started", ct: ct).ConfigureAwait(false);
            await _auth.InitializeAsync(ct).ConfigureAwait(false);
        }
        else if (_auth.State.Status == AuthStatus.OfflineUnknown) await _auth.InitializeAsync(ct).ConfigureAwait(false);

        try
        {
            var remote = (await _collections.FetchAsync(ct).ConfigureAwait(false)).ToList();
            var cached = (await _collections.LoadCachedAsync().ConfigureAwait(false)).ToDictionary(x => x.Slug, StringComparer.OrdinalIgnoreCase);
            _overlays.Apply(remote);
            _content.ReconcileOnlineAuthorization(remote);
            if (_preferences.Load().AutoSyncEnabled)
            {
                foreach (var collection in remote.Where(x =>
                             (x.CacheOffline && (!cached.TryGetValue(x.Slug, out var local) || !string.Equals(local.CachedVersion, x.CurrentVersion, StringComparison.Ordinal))) ||
                             (!x.CacheOffline && (x.ShowKneepadPages || x.ShowMapFeaturesOnRadar) && !_content.HasContent(x.Slug))))
                    await _collections.SyncAsync(collection, ct).ConfigureAwait(false);
            }

            _completed = _auth.State.Status != AuthStatus.OfflineUnknown;
        }
        catch (CloudApiException ex) { _completed = !ex.IsTransient; }
    }
}
