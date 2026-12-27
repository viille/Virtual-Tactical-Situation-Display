using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.Services;

public sealed class AirspaceDataService : IDisposable
{
    private static readonly TimeSpan StaticAirspaceCacheMaxAge = TimeSpan.FromHours(24);
    private const string LocalAdizResourceName = "TacticalDisplay.App.Data.ADIZ.geojson";

    /// <summary>How long bookings are kept while their feed is unavailable.</summary>
    internal static readonly TimeSpan ReservationMaxAge = TimeSpan.FromHours(3);

    /// <summary>A booking marked active stays active past its times only this long without a fresh confirmation.</summary>
    internal static readonly TimeSpan ActiveStatusMaxAge = TimeSpan.FromMinutes(15);

    /// <summary>Nine meters: less than a pixel even at the shortest range, but the outlines need only a sixth of their points.</summary>
    internal const double AdizToleranceNm = 0.005;

    private static readonly Lazy<Task<IReadOnlyList<AirspaceArea>>> LocalAdiz = new(() => Task.Run(ReadLocalAdiz));

    /// <summary>The ADIZ built into the program. It needs no network, so it can be shown at once.</summary>
    public static Task<IReadOnlyList<AirspaceArea>> LoadLocalAdizAsync() => LocalAdiz.Value;

    private readonly ConcurrentDictionary<string, ReservationSnapshot> _lastReservations = new(StringComparer.OrdinalIgnoreCase);
    private volatile string? _reservationWarning;

    /// <summary>Tells that shown bookings are old or missing; null when every feed answered.</summary>
    public string? ReservationWarning => _reservationWarning;

    private readonly HttpClient _httpClient;

    public AirspaceDataService() : this(new HttpClient { Timeout = TimeSpan.FromSeconds(10) }) { }

    internal AirspaceDataService(HttpClient httpClient) => _httpClient = httpClient;

    public async Task<IReadOnlyList<AirspaceArea>> LoadAsync(TacticalDisplaySettings settings, CancellationToken cancellationToken)
    {
        var baseUrl = settings.AirspaceDataBaseUrl.TrimEnd('/');
        var activeAirspaces = await LoadActiveAirspacesBestEffortAsync(settings, cancellationToken);
        var airspaces = new List<AirspaceArea>();

        foreach (var firCode in ResolveAirspaceFirCodes(settings))
        {
            var url = $"{baseUrl}/{firCode}.geojson";
            try
            {
                using var document = await LoadStaticAirspaceDocumentAsync(url, firCode, cancellationToken);
                airspaces.AddRange(ParseGeoJson(document.RootElement, activeAirspaces));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                DataSourceDebugLog.Warn("Airspace", $"Static airspace unavailable | fir={firCode} error={ex.Message}");
            }
        }

        airspaces = MergeAirspacesByName(airspaces);
        return await AddLocalAdizAirspacesAsync(airspaces);
    }

    private async Task<Dictionary<string, List<AirspaceReservation>>> LoadActiveAirspacesBestEffortAsync(
        TacticalDisplaySettings settings,
        CancellationToken cancellationToken)
    {
        try
        {
            return await LoadActiveAirspacesAsync(settings, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            DataSourceDebugLog.Warn("Airspace", $"Active reservation feed unavailable; loading static airspace only | error={ex.Message}");
            _reservationWarning = "bookings unavailable";
            return [];
        }
    }

    private async Task<JsonDocument> LoadStaticAirspaceDocumentAsync(
        string url,
        string firCode,
        CancellationToken cancellationToken)
    {
        var cachePath = ResolveStaticAirspaceCachePath(url, firCode);
        if (IsFreshCache(cachePath, StaticAirspaceCacheMaxAge) &&
            await TryReadStaticAirspaceAsync(cachePath, cancellationToken) is { } cached)
        {
            return cached;
        }

        var tempPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var target = File.Create(tempPath))
            {
                await source.CopyToAsync(target, cancellationToken);
            }

            // Check before replacing the cache: a login page or a cut-off file must not stay there for a day.
            var downloaded = await TryReadStaticAirspaceAsync(tempPath, cancellationToken)
                ?? throw new InvalidDataException("The airspace response is not a GeoJSON feature collection.");
            try { File.Move(tempPath, cachePath, overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DataSourceDebugLog.Warn("Airspace", $"Static airspace cache could not be updated | fir={firCode} error={ex.Message}");
            }
            return downloaded;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (await TryReadStaticAirspaceAsync(cachePath, cancellationToken) is { } stale)
            {
                DataSourceDebugLog.Warn("Airspace", $"Static airspace refresh failed; using the saved copy | fir={firCode} error={ex.Message}");
                return stale;
            }

            throw;
        }
        finally
        {
            try { File.Delete(tempPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<JsonDocument?> TryReadStaticAirspaceAsync(string path, CancellationToken cancellationToken)
    {
        JsonDocument? document = null;
        try
        {
            await using var stream = File.OpenRead(path);
            document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("features", out var features) && features.ValueKind == JsonValueKind.Array)
            {
                return document;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }

        document?.Dispose();
        return null;
    }

    private static bool IsFreshCache(string path, TimeSpan maxAge) =>
        File.Exists(path) &&
        DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(path) < maxAge;

    private static string ResolveStaticAirspaceCachePath(string url, string firCode)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..16].ToLowerInvariant();
        return Path.Combine(AppDataPaths.AirspaceCacheDirectory, $"{firCode}-{hash}.geojson");
    }

    private async Task<Dictionary<string, List<AirspaceReservation>>> LoadActiveAirspacesAsync(TacticalDisplaySettings settings, CancellationToken cancellationToken)
    {
        var urls = ResolveAirspaceActivationUrls(settings);
        if (urls.Count == 0)
        {
            _reservationWarning = null;
            return [];
        }

        var activations = new Dictionary<string, List<AirspaceReservation>>(StringComparer.OrdinalIgnoreCase);
        var nowUtc = DateTimeOffset.UtcNow;
        TimeSpan? oldest = null;
        var missing = false;
        foreach (var url in urls)
        {
            IReadOnlyDictionary<string, List<AirspaceReservation>> reservations;
            try
            {
                var text = await _httpClient.GetStringAsync(url, cancellationToken);
                using var document = JsonDocument.Parse(text);
                var fresh = ParseReservationActivations(document.RootElement, nowUtc);
                _lastReservations[url] = new ReservationSnapshot(fresh, nowUtc);
                reservations = fresh;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                DataSourceDebugLog.Warn("Airspace", $"Active reservation feed unavailable | url={url} error={ex.Message}");
                if (!_lastReservations.TryGetValue(url, out var last) || nowUtc - last.FetchedAtUtc > ReservationMaxAge)
                {
                    missing = true;
                    continue;
                }

                var age = nowUtc - last.FetchedAtUtc;
                if (oldest is null || age > oldest) oldest = age;
                reservations = WithoutExpiredActiveStatus(last.Reservations, age, nowUtc);
            }

            foreach (var (name, reservationList) in reservations)
            {
                if (!activations.TryGetValue(name, out var existing)) activations[name] = existing = [];
                existing.AddRange(reservationList);
            }
        }

        _reservationWarning = missing ? "bookings unavailable"
            : oldest is { } staleAge ? $"bookings {System.Math.Max(1, (int)staleAge.TotalMinutes)} min old"
            : null;
        return activations;
    }

    /// <summary>
    /// The active status alone keeps a booking visible regardless of its times. Without a working feed nobody would ever end it,
    /// so an old copy falls back to the booking's own start and end.
    /// </summary>
    internal static IReadOnlyDictionary<string, List<AirspaceReservation>> WithoutExpiredActiveStatus(
        IReadOnlyDictionary<string, List<AirspaceReservation>> reservations, TimeSpan age, DateTimeOffset nowUtc) =>
        reservations.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.Select(reservation => reservation.IsActiveStatus && (age > ActiveStatusMaxAge || reservation.EndUtc < nowUtc)
                ? reservation with { IsActiveStatus = false }
                : reservation).ToList(),
            StringComparer.OrdinalIgnoreCase);

    private sealed record ReservationSnapshot(IReadOnlyDictionary<string, List<AirspaceReservation>> Reservations, DateTimeOffset FetchedAtUtc);

    private static Dictionary<string, List<AirspaceReservation>> ParseReservationActivations(JsonElement root, DateTimeOffset nowUtc)
    {
        var activations = new Dictionary<string, List<AirspaceReservation>>(StringComparer.OrdinalIgnoreCase);
        if (root.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The reservation response is not a list.");
        }

        foreach (var reservation in root.EnumerateArray())
        {
            var hasActiveStatus = string.Equals(
                ReadString(reservation, "status"),
                "active",
                StringComparison.OrdinalIgnoreCase);
            var activeFromUtc = default(DateTimeOffset);
            var activeUntilUtc = default(DateTimeOffset);
            var hasTimes = TryReadUnixMilliseconds(reservation, "start", out activeFromUtc) && TryReadUnixMilliseconds(reservation, "end", out activeUntilUtc) && activeUntilUtc > activeFromUtc;
            var isWithinActivationWindow = hasTimes && nowUtc >= activeFromUtc && nowUtc <= activeUntilUtc;
            var status = ReadString(reservation, "status");
            var isUpcoming = hasTimes && nowUtc < activeFromUtc && activeFromUtc <= nowUtc + AirspaceBookingVisibility.UpcomingBookingWindow &&
                (string.Equals(status, "reserved", StringComparison.OrdinalIgnoreCase) || string.Equals(status, "pending", StringComparison.OrdinalIgnoreCase));

            if ((!hasActiveStatus && !isWithinActivationWindow && !isUpcoming) ||
                !reservation.TryGetProperty("areas", out var areas) ||
                areas.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var area in areas.EnumerateArray())
            {
                var name = ReadString(area, "area_id");
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var polygons = area.TryGetProperty("coordinates", out var coordinates)
                    ? ParsePolygonCoordinates(coordinates)
                    : [];
                var candidate = new AirspaceReservation(
                    FlightLevelToAltitudeFt(ReadNullableInt(area, "lower")),
                    FlightLevelToAltitudeFt(ReadNullableInt(area, "upper")),
                    polygons, hasTimes ? activeFromUtc : null, hasTimes ? activeUntilUtc : null, hasActiveStatus,
                    string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase) || string.Equals(status, "canceled", StringComparison.OrdinalIgnoreCase));
                if (!activations.TryGetValue(name, out var list)) activations[name] = list = [];
                list.Add(candidate);
            }
        }

        return activations;
    }

    private static IReadOnlyList<AirspaceArea> ParseGeoJson(JsonElement root, IReadOnlyDictionary<string, List<AirspaceReservation>> activeAirspaces)
    {
        if (!root.TryGetProperty("features", out var features) || features.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var airspaces = new List<AirspaceArea>();
        foreach (var feature in features.EnumerateArray())
        {
            if (!feature.TryGetProperty("geometry", out var geometry) ||
                !geometry.TryGetProperty("type", out var geometryType) ||
                !geometry.TryGetProperty("coordinates", out var coordinates))
            {
                continue;
            }

            var polygons = geometryType.GetString() switch
            {
                "Polygon" => ParsePolygonCoordinates(coordinates),
                "MultiPolygon" => ParseMultiPolygonCoordinates(coordinates),
                _ => []
            };

            if (polygons.Count == 0)
            {
                continue;
            }

            var properties = feature.TryGetProperty("properties", out var p) ? p : default;
            var name = ReadString(properties, "name");
            activeAirspaces.TryGetValue(name, out var reservations);
            var activation = reservations?.FirstOrDefault();
            airspaces.Add(new AirspaceArea(
                name,
                ReadString(properties, "type"),
                ReadNullableInt(properties, "lowerFL"),
                ReadNullableInt(properties, "upperFL"),
                false,
                activation?.LowerAltitudeFt,
                activation?.UpperAltitudeFt,
                polygons,
                activation?.StartUtc, activation?.EndUtc, false, reservations));
        }

        foreach (var (name, reservations) in activeAirspaces)
        {
            if (airspaces.Any(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ||
                !reservations.Any(r => r.Polygons.Count > 0))
            {
                continue;
            }

            airspaces.Add(new AirspaceArea(
                name,
                "Reservation",
                null,
                null,
                false,
                null,
                null,
                reservations.First(r => r.Polygons.Count > 0).Polygons, Reservations: reservations));
        }

        return airspaces;
    }

    private static async Task<IReadOnlyList<AirspaceArea>> AddLocalAdizAirspacesAsync(
        IReadOnlyList<AirspaceArea> airspaces)
    {
        var localAirspaces = await LoadLocalAdizAsync();
        if (localAirspaces.Count == 0)
        {
            return airspaces;
        }

        var names = new HashSet<string>(airspaces.Select(static area => area.Name), StringComparer.OrdinalIgnoreCase);
        var merged = new List<AirspaceArea>(airspaces);
        foreach (var localAirspace in localAirspaces)
        {
            if (string.IsNullOrWhiteSpace(localAirspace.Name) || !names.Add(localAirspace.Name))
            {
                continue;
            }

            merged.Add(localAirspace);
        }

        return merged;
    }

    private static IReadOnlyList<AirspaceArea> ReadLocalAdiz()
    {
        using var stream = typeof(AirspaceDataService).Assembly.GetManifestResourceStream(LocalAdizResourceName);
        if (stream is null)
        {
            DataSourceDebugLog.Warn("Airspace", "The built-in ADIZ is missing");
            return [];
        }

        using var document = JsonDocument.Parse(stream);
        var adiz = ParseGeoJson(document.RootElement, new Dictionary<string, List<AirspaceReservation>>());
        var forbidden = adiz.Where(area => area.Name == "EFD400").SelectMany(area => area.Polygons)
            .Select(polygon => AdizAirspace.CreateForbiddenArea(polygon.Exterior)).OfType<AirspaceArea>().FirstOrDefault();
        if (forbidden is null) DataSourceDebugLog.Warn("Airspace", "The Russian border was not found in the built-in ADIZ");
        return (forbidden is null ? adiz : adiz.Append(forbidden))
            .Select(area => area with
            {
                Polygons = area.Polygons.Select(polygon => new AirspacePolygon(OutlineSimplifier.Simplify(polygon.Exterior, AdizToleranceNm))).ToArray()
            })
            .ToArray();
    }

    private static IReadOnlyList<string> ResolveAirspaceFirCodes(TacticalDisplaySettings settings)
    {
        var firCodes = settings.AirspaceFirCodes.Length > 0
            ? settings.AirspaceFirCodes
            : [settings.AirspaceFirCode];

        return firCodes
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<string> ResolveAirspaceActivationUrls(TacticalDisplaySettings settings)
    {
        var firCodes = ResolveAirspaceFirCodes(settings).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var urls = new List<string>();
        if (firCodes.Contains("efin"))
        {
            urls.Add("https://lara-backend.lusep.fi/data/reservations/efin.json");
        }

        if (firCodes.Contains("eett"))
        {
            urls.Add("https://lara-backend.lusep.fi/data/reservations/eett.json");
        }

        if (urls.Count == 0)
        {
            urls.AddRange(settings.AirspaceActivationUrls.Length > 0
                ? settings.AirspaceActivationUrls
                : [settings.AirspaceActivationUrl]);
        }

        return urls
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static List<AirspaceArea> MergeAirspacesByName(IEnumerable<AirspaceArea> airspaces)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<AirspaceArea>();
        foreach (var airspace in airspaces)
        {
            if (string.IsNullOrWhiteSpace(airspace.Name) || !names.Add(airspace.Name))
            {
                continue;
            }

            merged.Add(airspace);
        }

        return merged;
    }

    private static IReadOnlyList<AirspacePolygon> ParsePolygonCoordinates(JsonElement coordinates)
    {
        if (coordinates.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var exterior = coordinates.EnumerateArray().FirstOrDefault();
        var polygon = ParseLinearRing(exterior);
        return polygon is null ? [] : [polygon];
    }

    private static IReadOnlyList<AirspacePolygon> ParseMultiPolygonCoordinates(JsonElement coordinates)
    {
        if (coordinates.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var polygons = new List<AirspacePolygon>();
        foreach (var polygonCoordinates in coordinates.EnumerateArray())
        {
            var exterior = polygonCoordinates.EnumerateArray().FirstOrDefault();
            var polygon = ParseLinearRing(exterior);
            if (polygon is not null)
            {
                polygons.Add(polygon);
            }
        }

        return polygons;
    }

    private static AirspacePolygon? ParseLinearRing(JsonElement ring)
    {
        if (ring.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var points = new List<AirspaceCoordinate>();
        foreach (var pair in ring.EnumerateArray())
        {
            if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() < 2)
            {
                continue;
            }

            var longitude = pair[0].GetDouble();
            var latitude = pair[1].GetDouble();
            points.Add(new AirspaceCoordinate(latitude, longitude));
        }

        return points.Count < 2 ? null : new AirspacePolygon(points);
    }

    private static string ReadString(JsonElement properties, string name)
    {
        if (properties.ValueKind != JsonValueKind.Object ||
            !properties.TryGetProperty(name, out var property) ||
            property.ValueKind != JsonValueKind.String)
        {
            return string.Empty;
        }

        return property.GetString() ?? string.Empty;
    }

    private static int? ReadNullableInt(JsonElement properties, string name)
    {
        if (properties.ValueKind != JsonValueKind.Object ||
            !properties.TryGetProperty(name, out var property))
        {
            return null;
        }

        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var value))
        {
            return value;
        }

        if (property.ValueKind == JsonValueKind.String &&
            int.TryParse(property.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return value;
        }

        return null;
    }

    private static bool TryReadUnixMilliseconds(JsonElement properties, string name, out DateTimeOffset value)
    {
        value = default;
        if (properties.ValueKind != JsonValueKind.Object ||
            !properties.TryGetProperty(name, out var property))
        {
            return false;
        }

        long milliseconds;
        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out var number))
        {
            milliseconds = number;
        }
        else if (property.ValueKind == JsonValueKind.String &&
            long.TryParse(property.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
        {
            milliseconds = number;
        }
        else
        {
            return false;
        }

        try
        {
            value = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static int? FlightLevelToAltitudeFt(int? flightLevel) => flightLevel * 100;

    public void Dispose() => _httpClient.Dispose();

}
