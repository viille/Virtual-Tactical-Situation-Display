using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.Services;

/// <summary>Loads the open VATSIM positions with their sectors and airports.</summary>
public sealed class VatsimAtcService : IDisposable
{
    // Boundaries: VAT-Spy Data Project, CC BY-SA 4.0. Downloaded instead of bundled, so they stay current.
    private const string SectorDataBaseUrl = "https://raw.githubusercontent.com/vatsimnetwork/vatspy-data-project/master";
    // Approach areas: SimAware TRACON Project. Also downloaded, and not needed for the rest.
    private const string ApproachDataUrl = "https://github.com/vatsimnetwork/simaware-tracon-project/releases/latest/download/TRACONBoundaries.geojson";
    private const string DefaultFeedUrl = "https://data.vatsim.net/v3/vatsim-data.json";
    // The METAR of every airport, so that the position of the user is not sent.
    private const string MetarUrl = "https://metar.vatsim.net/all";
    private static readonly TimeSpan SectorDataMaxAge = TimeSpan.FromDays(7);

    private static readonly TimeSpan ApproachRetryInterval = TimeSpan.FromMinutes(10);

    /// <summary>The common frequency where no position is open.</summary>
    public const string Unicom = "UNICOM 122.800";

    /// <summary>How long open sectors are shown while the feed is unavailable. An old frequency is worse than none.</summary>
    internal static readonly TimeSpan PositionMaxAge = TimeSpan.FromMinutes(5);

    private readonly HttpClient _httpClient;
    private readonly string _cacheDirectory;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _catalogGate = new(1, 1);
    private AtcSectorCatalog? _catalog;
    private DateTimeOffset _catalogLoadedAt;
    private DateTimeOffset? _approachesDueAt;
    private AtcOverview _overview = new([], []);
    private DateTimeOffset _sectorsLoadedAt = DateTimeOffset.MinValue;

    public VatsimAtcService() : this(new HttpClient { Timeout = TimeSpan.FromSeconds(20) }, AppDataPaths.AirspaceCacheDirectory, TimeProvider.System) { }

    internal VatsimAtcService(HttpClient httpClient, string cacheDirectory, TimeProvider clock)
    {
        _httpClient = httpClient;
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Tactical-Situation-Display");
        _cacheDirectory = cacheDirectory;
        _clock = clock;
    }

    /// <summary>Not for parallel calls. Returns the previous sectors for a few minutes when the feed does not answer.</summary>
    /// <exception cref="InvalidDataException">Nothing usable is available.</exception>
    /// <exception cref="HttpRequestException">Nothing usable is available.</exception>
    public async Task<AtcOverview> LoadAsync(string? feedUrl, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        try
        {
            var catalog = await GetCatalogAsync(cancellationToken).ConfigureAwait(false);
            if (now >= _approachesDueAt)
                _approachesDueAt = await TryAddApproachesAsync(catalog, cancellationToken).ConfigureAwait(false) ? null : now + ApproachRetryInterval;

            var uri = Uri.TryCreate(feedUrl, UriKind.Absolute, out var configured) && configured.Scheme is "http" or "https" ? configured : new Uri(DefaultFeedUrl);
            await using var stream = await _httpClient.GetStreamAsync(uri, cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            _overview = catalog.Locate(ReadPositions(document.RootElement));
            _sectorsLoadedAt = now;
            return _overview;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidDataException or InvalidOperationException or OperationCanceledException &&
            !cancellationToken.IsCancellationRequested)
        {
            DataSourceDebugLog.Warn("ATC", $"Open sectors unavailable | {ex.GetType().Name}: {ex.Message}");
            if (now - _sectorsLoadedAt <= PositionMaxAge) return _overview;
            _overview = new([], []);
            throw new InvalidDataException("Open VATSIM sectors could not be loaded.", ex);
        }
    }

    /// <summary>The sectors and airports of the world, without the open positions. Can be called at any time.</summary>
    public async Task<AtcSectorCatalog> GetCatalogAsync(CancellationToken cancellationToken)
    {
        await _catalogGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _clock.GetUtcNow();
            if (_catalog is null || now - _catalogLoadedAt > SectorDataMaxAge)
            {
                _catalog = await LoadCatalogAsync(cancellationToken).ConfigureAwait(false);
                _catalogLoadedAt = now;
                _approachesDueAt = now;
            }
            return _catalog;
        }
        finally
        {
            _catalogGate.Release();
        }
    }

    /// <summary>The QNH of every airport with a METAR. Can be called at any time.</summary>
    public async Task<IReadOnlyList<QnhReport>> LoadQnhAsync(CancellationToken cancellationToken)
    {
        var catalog = await GetCatalogAsync(cancellationToken).ConfigureAwait(false);
        var metars = await _httpClient.GetStringAsync(MetarUrl, cancellationToken).ConfigureAwait(false);
        var reports = QnhList.Parse(metars, catalog, _clock.GetUtcNow());
        return reports.Count > 0 ? reports : throw new InvalidDataException("The METAR list does not contain a QNH.");
    }

    internal static IReadOnlyList<AtcPosition> ReadPositions(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("controllers", out var controllers) || controllers.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The VATSIM feed does not contain controllers.");
        var positions = new List<AtcPosition>();
        // Automatic weather broadcasts are a separate list, which may be missing.
        var stations = controllers.EnumerateArray().AsEnumerable();
        if (root.TryGetProperty("atis", out var atis) && atis.ValueKind == JsonValueKind.Array) stations = stations.Concat(atis.EnumerateArray());
        foreach (var controller in stations)
        {
            if (controller.ValueKind != JsonValueKind.Object || ReadString(controller, "callsign") is not { Length: > 0 and <= 24 } callsign ||
                ReadString(controller, "frequency") is not { } frequency ||
                // Observers and controllers who have not opened a frequency yet are listed with 199.998.
                !double.TryParse(frequency, NumberStyles.Float, CultureInfo.InvariantCulture, out var mhz) || mhz is < 118 or >= 137)
                continue;
            if (controller.TryGetProperty("facility", out var facility) && facility.ValueKind == JsonValueKind.Number && facility.GetDouble() == 0) continue;
            positions.Add(new AtcPosition(callsign.ToUpperInvariant(), mhz.ToString("0.000", CultureInfo.InvariantCulture)));
        }
        return positions;

        static string? ReadString(JsonElement item, string name) =>
            item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
    }

    private async Task<AtcSectorCatalog> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        var dataPath = Path.Combine(_cacheDirectory, "vatspy.dat");
        var boundariesPath = Path.Combine(_cacheDirectory, "vatspy-boundaries.geojson");
        if (IsFresh(dataPath) && IsFresh(boundariesPath) && await TryReadCatalogAsync(dataPath, boundariesPath, cancellationToken).ConfigureAwait(false) is { } cached)
            return cached;

        try
        {
            var data = await _httpClient.GetStringAsync($"{SectorDataBaseUrl}/VATSpy.dat", cancellationToken).ConfigureAwait(false);
            var boundaries = await _httpClient.GetStringAsync($"{SectorDataBaseUrl}/Boundaries.geojson", cancellationToken).ConfigureAwait(false);
            // Read it before saving, so that a broken download does not replace a working copy.
            using var document = JsonDocument.Parse(boundaries);
            var catalog = AtcSectorCatalog.Parse(data, document.RootElement);
            try
            {
                Directory.CreateDirectory(_cacheDirectory);
                await File.WriteAllTextAsync(dataPath, data, cancellationToken).ConfigureAwait(false);
                await File.WriteAllTextAsync(boundariesPath, boundaries, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DataSourceDebugLog.Warn("ATC", $"Sector boundaries could not be saved | {ex.Message}");
            }
            return catalog;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (await TryReadCatalogAsync(dataPath, boundariesPath, cancellationToken).ConfigureAwait(false) is not { } saved) throw;
            DataSourceDebugLog.Warn("ATC", $"Sector boundaries could not be updated; using the saved copy | {ex.Message}");
            return saved;
        }
    }

    /// <summary>Approach areas are an extra: without them, the sectors, airports, and frequencies are still shown.</summary>
    private async Task<bool> TryAddApproachesAsync(AtcSectorCatalog catalog, CancellationToken cancellationToken)
    {
        var path = Path.Combine(_cacheDirectory, "approach-areas.geojson");
        if (IsFresh(path) && await TryReadAsync().ConfigureAwait(false)) return true;
        try
        {
            var text = await _httpClient.GetStringAsync(ApproachDataUrl, cancellationToken).ConfigureAwait(false);
            Add(text);
            try
            {
                Directory.CreateDirectory(_cacheDirectory);
                await File.WriteAllTextAsync(path, text, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DataSourceDebugLog.Warn("ATC", $"Approach areas could not be saved | {ex.Message}");
            }
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            DataSourceDebugLog.Warn("ATC", $"Approach areas could not be updated | {ex.Message}");
            return await TryReadAsync().ConfigureAwait(false);
        }

        void Add(string text)
        {
            using var document = JsonDocument.Parse(text);
            catalog.AddApproaches(document.RootElement);
        }

        async Task<bool> TryReadAsync()
        {
            try
            {
                Add(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException)
            {
                return false;
            }
        }
    }

    private bool IsFresh(string path) => File.Exists(path) && _clock.GetUtcNow() - File.GetLastWriteTimeUtc(path) < SectorDataMaxAge;

    private static async Task<AtcSectorCatalog?> TryReadCatalogAsync(string dataPath, string boundariesPath, CancellationToken cancellationToken)
    {
        try
        {
            var data = await File.ReadAllTextAsync(dataPath, cancellationToken).ConfigureAwait(false);
            await using var stream = File.OpenRead(boundariesPath);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            return AtcSectorCatalog.Parse(data, document.RootElement);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException)
        {
            return null;
        }
    }

    public void Dispose() => _httpClient.Dispose();
}
