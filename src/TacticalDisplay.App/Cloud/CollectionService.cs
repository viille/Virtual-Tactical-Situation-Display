using TacticalDisplay.App.Storage;

namespace TacticalDisplay.App.Cloud;

public sealed class CollectionService
{
    private readonly VtsdCloudClient _client; private readonly KneepadSyncService _kneepads; private readonly MapFeatureSyncService _mapFeatures;
    private readonly ILocalCollectionCache _cache; private readonly CloudContentStore _content; private readonly ICloudTelemetryService _telemetry;
    public CollectionService(VtsdCloudClient client, KneepadSyncService kneepads, MapFeatureSyncService mapFeatures,
        ILocalCollectionCache cache, CloudContentStore content, ICloudTelemetryService telemetry)
    { _client = client; _kneepads = kneepads; _mapFeatures = mapFeatures; _cache = cache; _content = content; _telemetry = telemetry; }
    public Task<IReadOnlyList<Collection>> LoadCachedAsync() => _cache.GetCachedCollectionsAsync();
    public async Task<IReadOnlyList<Collection>> FetchAsync(CancellationToken ct)
    {
        try
        {
            var result = (await _client.ListCollectionsAsync(ct).ConfigureAwait(false)).Collections;
            await _cache.SaveCollectionsAsync(result).ConfigureAwait(false);
            // Removed here and not only when syncing, because automatic sync can be off.
            foreach (var collection in result.Where(x => !x.AllowOfflineCache && x.CachedVersion is not null))
            {
                await _cache.RemoveCollectionAsync(collection.Slug).ConfigureAwait(false);
                collection.CachedVersion = null; collection.LastSyncedAt = null;
            }
            await _telemetry.TrackAsync("collections_fetched", new Dictionary<string, object?> { ["count"] = result.Count }, ct).ConfigureAwait(false);
            return result;
        }
        catch (CloudApiException ex) { await _telemetry.TrackApiErrorAsync(ex).ConfigureAwait(false); throw; }
    }
    public async Task SyncAsync(Collection collection, CancellationToken ct)
    {
        try
        {
            var pages = await _kneepads.FetchAsync(collection.Slug, ct).ConfigureAwait(false);
            var features = await _mapFeatures.FetchAsync(collection.Slug, ct).ConfigureAwait(false);
            await _content.StoreAuthorizedContentAsync(collection, pages, features, collection.KeepsOfflineCopy).ConfigureAwait(false);
            await _telemetry.TrackAsync("collection_synced", ct: ct).ConfigureAwait(false);
        }
        catch (CloudApiException ex)
        {
            await _telemetry.TrackApiErrorAsync(ex).ConfigureAwait(false);
            await _telemetry.TrackAsync("sync_failed", ct: CancellationToken.None).ConfigureAwait(false); throw;
        }
    }
    /// <summary>
    /// Syncs each collection on its own, so that one that was just deleted or cannot be read does not stop the others.
    /// Stops when the service does not answer or the session has ended. Returns how many failed.
    /// </summary>
    public async Task<int> SyncAllAsync(IEnumerable<Collection> collections, CancellationToken ct)
    {
        var failed = 0;
        foreach (var collection in collections.ToList())
        {
            try { await SyncAsync(collection, ct).ConfigureAwait(false); }
            catch (CloudApiException ex) when (!ex.IsTransient && !ex.IsUnauthorized)
            {
                failed++;
                Services.DataSourceDebugLog.Warn("Cloud", $"Collection could not be synced | collection={collection.Slug} error={ex.Message}");
            }
        }
        return failed;
    }
    public Task RemoveCachedAsync(string collectionSlug) => _content.RemoveOfflineCacheAsync(collectionSlug);
    public async Task<RedeemShareCodeResponse> RedeemAsync(string code, CancellationToken ct)
    {
        try
        {
            var response = await _client.RedeemShareCodeAsync(code, ct).ConfigureAwait(false);
            await _telemetry.TrackAsync("share_code_redeemed", ct: ct).ConfigureAwait(false);
            return response;
        }
        catch (CloudApiException ex) { await _telemetry.TrackApiErrorAsync(ex).ConfigureAwait(false); throw; }
    }
}
