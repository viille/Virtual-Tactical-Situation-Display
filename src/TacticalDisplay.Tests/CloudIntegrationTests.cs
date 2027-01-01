using System.Net;
using System.Text;
using TacticalDisplay.App.Cloud;
using TacticalDisplay.App.Rendering;
using TacticalDisplay.App.Security;
using TacticalDisplay.App.Storage;
using Xunit;
using Microsoft.Extensions.DependencyInjection;

namespace TacticalDisplay.Tests;

public sealed class CloudIntegrationTests
{
    [Fact]
    public async Task StartupRecoversWhenTheNetworkBecomesAvailableLater()
    {
        var root = Path.Combine(Path.GetTempPath(), "vtsd-startup-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var online = false;
            var client = CreateClient(request =>
            {
                if (!online) throw new HttpRequestException("no network");
                return request.RequestUri!.AbsolutePath.EndsWith("/me", StringComparison.Ordinal)
                    ? Json(HttpStatusCode.OK, "{\"user\":{\"id\":\"1\",\"displayName\":\"Pilot\",\"vatsimCid\":\"123\"}}")
                    : Json(HttpStatusCode.OK, "{\"collections\":[]}");
            }, "session");
            var telemetry = new RecordingTelemetry();
            var cache = new LocalCollectionCache(Path.Combine(root, "cache"));
            var content = new CloudContentStore(cache);
            var collections = new CollectionService(client, new KneepadSyncService(client), new MapFeatureSyncService(client), cache, content, telemetry);
            var auth = new AuthService(client, new DeviceLoginService(client, TimeSpan.Zero), new MemoryTokenStore("session"), telemetry);
            var startup = new CloudStartupService(auth, collections, new CloudOverlaySettingsStore(Path.Combine(root, "overlays.json")),
                new CloudPreferencesStore(Path.Combine(root, "preferences.json")), telemetry, content, [TimeSpan.FromMilliseconds(20)]);
            var recovered = 0;
            startup.Recovered += (_, _) => recovered++;

            await startup.InitializeAsync(CancellationToken.None);
            Assert.Equal(AuthStatus.OfflineUnknown, auth.State.Status);
            var background = startup.RunUntilInitializedAsync(CancellationToken.None);
            await Task.Delay(100);
            Assert.False(background.IsCompleted);
            online = true;
            await background.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(AuthStatus.SignedIn, auth.State.Status);
            Assert.Equal(1, recovered);
            Assert.Single(telemetry.Events, name => name == "app_started");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task DeviceLoginSurvivesAShortNetworkOutage()
    {
        var polls = 0;
        var client = CreateClient(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/start", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, $"{{\"requestId\":\"r\",\"requestToken\":\"t\",\"loginUrl\":\"https://dashboard.test/login\",\"expiresAt\":\"{DateTimeOffset.UtcNow.AddMinutes(1):O}\"}}");
            return ++polls switch
            {
                1 => throw new HttpRequestException("no network"),
                2 => Json(HttpStatusCode.BadGateway, "[]"),
                _ => Json(HttpStatusCode.OK, "{\"status\":\"completed\",\"sessionToken\":\"new-session\"}")
            };
        });

        var status = await new DeviceLoginService(client, TimeSpan.FromMilliseconds(1)).SignInAsync(_ => { }, CancellationToken.None);

        Assert.Equal("new-session", status.SessionToken);
        Assert.Equal(3, polls);
    }

    [Fact]
    public async Task PublicCollectionsRequestDoesNotRequireToken()
    {
        HttpRequestMessage? captured = null;
        var client = CreateClient(request =>
        {
            captured = request;
            return Json(HttpStatusCode.OK, "{\"collections\":[]}");
        });

        var result = await client.ListCollectionsAsync(CancellationToken.None);

        Assert.Empty(result.Collections);
        Assert.Null(captured!.Headers.Authorization);
    }

    [Fact]
    public async Task AuthenticatedRequestUsesStoredBearerToken()
    {
        HttpRequestMessage? captured = null;
        var client = CreateClient(request =>
        {
            captured = request;
            return Json(HttpStatusCode.OK, "{\"user\":{\"id\":\"1\",\"displayName\":\"Pilot\",\"vatsimCid\":\"123\"}}");
        }, "session-value");

        await client.GetMeAsync(CancellationToken.None);

        Assert.Equal("Bearer", captured!.Headers.Authorization?.Scheme);
        Assert.Equal("session-value", captured.Headers.Authorization?.Parameter);
    }

    [Fact]
    public async Task MissingTokenStopsAuthenticatedRequestLocally()
    {
        var called = false;
        var client = CreateClient(_ => { called = true; return Json(HttpStatusCode.OK, "{}"); });

        var error = await Assert.ThrowsAsync<CloudApiException>(() => client.GetMeAsync(CancellationToken.None));

        Assert.True(error.IsUnauthorized);
        Assert.False(called);
    }

    [Fact]
    public async Task ApiErrorsAreMappedCentrally()
    {
        var client = CreateClient(_ => Json(HttpStatusCode.TooManyRequests, "{\"error\":{\"code\":\"RATE_LIMITED\",\"message\":\"Wait\"}}"));

        var error = await Assert.ThrowsAsync<CloudApiException>(() => client.ListCollectionsAsync(CancellationToken.None));

        Assert.True(error.IsRateLimited);
        Assert.Equal("RATE_LIMITED", error.ErrorCode);
    }

    [Fact]
    public async Task FlatBackendErrorCodeIsPreserved()
    {
        var client = CreateClient(_ => Json(HttpStatusCode.Unauthorized, "{\"error\":\"UNAUTHORIZED\",\"message\":\"Authentication required.\"}"), "expired");

        var error = await Assert.ThrowsAsync<CloudApiException>(() => client.GetMeAsync(CancellationToken.None));

        Assert.Equal("UNAUTHORIZED", error.ErrorCode);
        Assert.True(error.IsUnauthorized);
    }

    [Fact]
    public async Task MalformedSuccessResponseIsRejected()
    {
        var client = CreateClient(_ => Json(HttpStatusCode.OK, "not-json"));

        var error = await Assert.ThrowsAsync<CloudApiException>(() => client.ListCollectionsAsync(CancellationToken.None));

        Assert.Equal("MALFORMED_RESPONSE", error.ErrorCode);
    }

    [Fact]
    public async Task AuthorizedCollectionCacheRoundTripsContent()
    {
        var root = Path.Combine(Path.GetTempPath(), "vtsd-cache-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new LocalCollectionCache(root);
            var collection = new Collection { Slug = "shared-pack", Name = "Shared", CurrentVersion = "1.2", Visibility = CollectionVisibility.Private, AccessSource = CollectionAccessSource.Shared };
            var pages = new[] { new KneepadPage { CollectionSlug = collection.Slug, Slug = "brief", Title = "Brief", ContentMarkdown = "# Safe" } };
            await cache.SaveCollectionAsync(collection, pages, []);

            var cached = Assert.Single(await cache.GetCachedCollectionsAsync());
            var page = Assert.Single(await cache.GetCachedPagesAsync(collection.Slug));
            Assert.Equal("1.2", cached.CachedVersion);
            Assert.Equal("# Safe", page.ContentMarkdown);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CacheRejectsPathTraversalSlug()
    {
        var cache = new LocalCollectionCache(Path.Combine(Path.GetTempPath(), "vtsd-cache-test-" + Guid.NewGuid().ToString("N")));
        await Assert.ThrowsAsync<ArgumentException>(() => cache.GetCachedPagesAsync("../private"));
    }

    [Fact]
    public async Task TelemetryRejectsSensitivePayloadKeys()
    {
        var telemetry = new CloudTelemetryService(CreateClient(_ => Json(HttpStatusCode.OK, "{}")), new CloudTelemetryConsent());
        var payload = new Dictionary<string, object?> { ["sessionToken"] = "secret" };

        await Assert.ThrowsAsync<ArgumentException>(() => telemetry.TrackAsync("api_error", payload));
    }

    [Fact]
    public async Task TelemetryIsSentOnlyWithConsentAndWithoutTheAccount()
    {
        var requests = new List<(string Body, bool HasToken)>();
        var consent = new CloudTelemetryConsent();
        var telemetry = new CloudTelemetryService(CreateClient(request =>
        {
            requests.Add((request.Content!.ReadAsStringAsync().Result, request.Headers.Authorization is not null));
            return Json(HttpStatusCode.Accepted, "{}");
        }, "session"), consent);

        await telemetry.TrackAsync("app_started");
        Assert.Empty(requests);

        consent.Allow("0123456789abcdef", "0.16.4");
        await telemetry.TrackAsync("app_started");
        await telemetry.TrackAsync("collections_fetched", new Dictionary<string, object?> { ["count"] = 2 });
        consent.Deny();
        await telemetry.TrackAsync("app_closed");

        Assert.Equal(2, requests.Count);
        Assert.All(requests, request => Assert.False(request.HasToken));
        Assert.Equal("{\"anonymousInstallId\":\"0123456789abcdef\",\"appVersion\":\"0.16.4\",\"platform\":\"windows\",\"eventName\":\"app_started\",\"eventPayload\":{}}", requests[0].Body);
        Assert.Contains("\"eventPayload\":{\"count\":2}", requests[1].Body);
    }

    [Fact]
    public async Task DeviceLoginShowsTheCodeBeforeTheBrowserOpens()
    {
        var steps = new List<string>();
        var client = CreateClient(request => request.RequestUri!.AbsolutePath.EndsWith("/start", StringComparison.Ordinal)
            ? Json(HttpStatusCode.OK, $"{{\"requestId\":\"id\",\"requestToken\":\"request\",\"userCode\":\"ABCD-EFGH\",\"loginUrl\":\"https://login.test/\",\"expiresAt\":\"{DateTimeOffset.UtcNow.AddMinutes(1):O}\"}}")
            : Json(HttpStatusCode.OK, "{\"status\":\"completed\",\"sessionToken\":\"session\"}"));

        await new DeviceLoginService(client, TimeSpan.Zero).SignInAsync(_ => steps.Add("browser"), CancellationToken.None, steps.Add);

        Assert.Equal(["ABCD-EFGH", "browser"], steps);
    }

    [Fact]
    public async Task OneUnreadableCollectionDoesNotStopTheOthers()
    {
        var root = Path.Combine(Path.GetTempPath(), "vtsd-partial-sync-" + Guid.NewGuid().ToString("N"));
        try
        {
            var client = CreateClient(request => request.RequestUri!.AbsolutePath switch
            {
                var path when path.Contains("/deleted/", StringComparison.Ordinal) => Json(HttpStatusCode.NotFound, "{\"error\":\"NOT_FOUND\"}"),
                var path when path.EndsWith("/pages", StringComparison.Ordinal) => Json(HttpStatusCode.OK, "{\"pages\":[]}"),
                _ => Json(HttpStatusCode.OK, "{\"mapFeatures\":[]}")
            });
            var cache = new LocalCollectionCache(root); var content = new CloudContentStore(cache);
            var service = new CollectionService(client, new KneepadSyncService(client), new MapFeatureSyncService(client), cache, content, new RecordingTelemetry());

            var failed = await service.SyncAllAsync([new Collection { Slug = "deleted", CurrentVersion = "1" }, new Collection { Slug = "works", CurrentVersion = "1" }], CancellationToken.None);

            Assert.Equal(1, failed);
            Assert.True(content.HasContent("works"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CollectionWithoutOfflineCopyIsSyncedAgainWhenItsVersionChanges()
    {
        var root = Path.Combine(Path.GetTempPath(), "vtsd-version-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var content = new CloudContentStore(new LocalCollectionCache(root));
            var first = new Collection { Slug = "online", CurrentVersion = "1.0.0", CacheOffline = false };
            Assert.True(content.NeedsSync(first));
            await content.StoreAuthorizedContentAsync(first, [], [], cacheOffline: false);
            Assert.False(content.NeedsSync(first));
            Assert.True(content.NeedsSync(new Collection { Slug = "online", CurrentVersion = "1.0.1", CacheOffline = false }));
            Assert.False(content.NeedsSync(new Collection { Slug = "online", CurrentVersion = "1.0.1", CacheOffline = false, ShowKneepadPages = false }));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CollectionIsLoadedAgainWhenTheAccessReturns(bool keepsOfflineCopy)
    {
        var root = Path.Combine(Path.GetTempPath(), "vtsd-return-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var content = new CloudContentStore(new LocalCollectionCache(root));
            var collection = new Collection { Slug = "shared", CurrentVersion = "1", CachedVersion = "1", CacheOffline = keepsOfflineCopy };
            await content.StoreAuthorizedContentAsync(collection, [], [], keepsOfflineCopy);
            content.ReconcileOnlineAuthorization([collection]);
            Assert.False(content.NeedsSync(collection));

            content.ReconcileOnlineAuthorization([]);
            content.ReconcileOnlineAuthorization([collection]);
            Assert.True(content.NeedsSync(collection));
            await content.StoreAuthorizedContentAsync(collection, [], [], keepsOfflineCopy);
            Assert.True(content.HasContent("shared"));
            Assert.False(content.NeedsSync(collection));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task OwnerCanForbidOfflineCopies()
    {
        var root = Path.Combine(Path.GetTempPath(), "vtsd-offline-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var allowed = "";
            var client = CreateClient(request => request.RequestUri!.AbsolutePath switch
            {
                var path when path.EndsWith("/pages", StringComparison.Ordinal) => Json(HttpStatusCode.OK, "{\"pages\":[]}"),
                var path when path.EndsWith("/map-features", StringComparison.Ordinal) => Json(HttpStatusCode.OK, "{\"mapFeatures\":[]}"),
                _ => Json(HttpStatusCode.OK, $"{{\"collections\":[{{\"slug\":\"demo\",\"currentVersion\":\"1\"{allowed}}}]}}")
            });
            var cache = new LocalCollectionCache(root); var content = new CloudContentStore(cache);
            var service = new CollectionService(client, new KneepadSyncService(client), new MapFeatureSyncService(client), cache, content, new RecordingTelemetry());

            // A service that does not send the setting allows copies, as before.
            await service.SyncAllAsync(await service.FetchAsync(CancellationToken.None), CancellationToken.None);
            Assert.True(Directory.Exists(Path.Combine(root, "demo")));

            allowed = ",\"allowOfflineCache\":false";
            var collection = Assert.Single(await service.FetchAsync(CancellationToken.None));
            Assert.False(Directory.Exists(Path.Combine(root, "demo")));
            Assert.True(collection.CacheOffline, "the user's own choice stays for when the owner allows copies again");

            await service.SyncAsync(collection, CancellationToken.None);
            Assert.True(content.HasContent("demo"));
            Assert.False(Directory.Exists(Path.Combine(root, "demo")));
            Assert.Empty(await cache.GetCachedCollectionsAsync());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task FailureToWriteTheCacheIsShownInsteadOfThrown()
    {
        var root = Path.Combine(Path.GetTempPath(), "vtsd-disk-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // A file where the cache folder should be: every write fails, as on a full or protected disk.
            await File.WriteAllTextAsync(Path.Combine(root, "cache"), "");
            var client = CreateClient(_ => Json(HttpStatusCode.OK, "{\"collections\":[]}")); var telemetry = new RecordingTelemetry();
            var cache = new LocalCollectionCache(Path.Combine(root, "cache")); var content = new CloudContentStore(cache);
            var overlays = new CloudOverlaySettingsStore(Path.Combine(root, "overlays.json")); var preferences = new CloudPreferencesStore(Path.Combine(root, "preferences.json"));
            var collections = new CollectionService(client, new KneepadSyncService(client), new MapFeatureSyncService(client), cache, content, telemetry);
            var auth = new AuthService(client, new DeviceLoginService(client, TimeSpan.Zero), new MemoryTokenStore(null), telemetry);
            using var viewModel = new CloudSettingsViewModel(auth, collections, overlays, preferences, telemetry, new CloudStartupService(auth, collections, overlays, preferences, telemetry, content));

            await viewModel.SyncAsync(CancellationToken.None);

            Assert.Equal("Error", viewModel.CloudStatus);
            Assert.False(viewModel.IsBusy);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void NewCollectionIsMarkedAsUpdateAvailable()
    {
        var collection = new Collection { CurrentVersion = "1.0", CachedVersion = null };
        Assert.True(collection.UpdateAvailable);
    }

    [Fact]
    public void ProductionCloudDependencyGraphResolves()
    {
        Assert.NotNull(CloudBootstrapper.Provider.GetRequiredService<CloudStartupService>());
        Assert.NotNull(CloudBootstrapper.Provider.GetRequiredService<DeviceLoginService>());
        Assert.NotNull(CloudBootstrapper.Provider.GetRequiredService<KneepadSyncService>());
        Assert.NotNull(CloudBootstrapper.Provider.GetRequiredService<MapFeatureSyncService>());
    }

    [Fact]
    public async Task DeviceLoginValidatesAndReturnsCompletedBackendSession()
    {
        HttpRequestMessage? statusRequest = null;
        var client = CreateClient(request => request.RequestUri!.AbsolutePath.EndsWith("/start", StringComparison.Ordinal)
            ? Json(HttpStatusCode.OK, $"{{\"requestId\":\"id\",\"requestToken\":\"request\",\"loginUrl\":\"https://login.test/\",\"expiresAt\":\"{DateTimeOffset.UtcNow.AddMinutes(1):O}\",\"pollIntervalSeconds\":1}}")
            : Capture(request, out statusRequest, Json(HttpStatusCode.OK, "{\"status\":\"completed\",\"sessionToken\":\"session\"}")));
        var service = new DeviceLoginService(client, TimeSpan.Zero);

        var result = await service.SignInAsync(_ => { }, CancellationToken.None);

        Assert.Equal("session", result.SessionToken);
        Assert.Equal(HttpMethod.Post, statusRequest!.Method);
        Assert.EndsWith("/api/v1/auth/device/status", statusRequest.RequestUri!.AbsolutePath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SuccessfulCollectionFetchCachesLastRemoteListForOfflineUse()
    {
        var root = Path.Combine(Path.GetTempPath(), "vtsd-list-cache-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new LocalCollectionCache(root);
            var client = CreateClient(_ => Json(HttpStatusCode.OK,
                "{\"collections\":[{\"slug\":\"public-pack\",\"name\":\"Public Pack\",\"currentVersion\":\"1\",\"accessSource\":\"public\",\"visibility\":\"public\"}]}"));
            var collections = new CollectionService(client, new KneepadSyncService(client), new MapFeatureSyncService(client),
                cache, new CloudContentStore(cache), new RecordingTelemetry());

            await collections.FetchAsync(CancellationToken.None);

            var cached = Assert.Single(await cache.GetCachedCollectionsAsync());
            Assert.Equal("public-pack", cached.Slug);
            Assert.Equal(CollectionAccessSource.Public, cached.AccessSource);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void CloudDtoParsesMapFeatureLabelsAndVisibility()
    {
        var response = System.Text.Json.JsonSerializer.Deserialize<CollectionMapFeaturesResponse>("""
        {
          "mapFeatures": [
            {
              "collectionSlug": "mission",
              "slug": "wp1",
              "name": "Fallback",
              "label": "ALPHA",
              "featureType": "waypoint",
              "geometryType": "point",
              "geometry": { "lat": 60.1, "lon": 24.9 },
              "visibleOnRadar": true,
              "orderIndex": 2
            }
          ]
        }
        """, JsonOptions.Options);

        var feature = Assert.Single(response!.MapFeatures);
        Assert.True(feature.VisibleOnRadar);
        Assert.Equal(MapFeatureType.Waypoint, feature.FeatureType);
        Assert.Equal(MapFeatureGeometryType.Point, feature.GeometryType);
        Assert.Equal("ALPHA", feature.TacticalLabel);
    }

    [Fact]
    public void CloudDtoAcceptsBackendEnumAliases()
    {
        var response = System.Text.Json.JsonSerializer.Deserialize<CollectionsResponse>("""
        {
          "collections": [
            {
              "slug": "mine",
              "name": "Mine",
              "currentVersion": "1",
              "accessSource": "owned",
              "visibility": "private"
            }
          ]
        }
        """, JsonOptions.Options);

        Assert.Equal(CollectionAccessSource.Owner, Assert.Single(response!.Collections).AccessSource);
    }

    [Fact]
    public void CloudDtoAcceptsNumericVatsimCid()
    {
        var response = System.Text.Json.JsonSerializer.Deserialize<MeResponse>("""
        {
          "user": {
            "id": "1",
            "displayName": "Pilot",
            "vatsimCid": 123456
          }
        }
        """, JsonOptions.Options);

        Assert.Equal("123456", response!.User.VatsimCid);
    }

    [Fact]
    public void ScopeProjectionPlacesPointNorthOfOwnshipAboveCenterInNorthUp()
    {
        var projected = ScopeProjection.ProjectGeographicToScope(
            centerX: 100,
            centerY: 100,
            radiusPixels: 90,
            ownLatitudeDeg: 60,
            ownLongitudeDeg: 24,
            targetLatitudeDeg: 60.1,
            targetLongitudeDeg: 24,
            selectedRangeNm: 40,
            ownHeadingDeg: 0,
            headingUp: false);

        Assert.Equal(100, projected.x, precision: 0);
        Assert.True(projected.y < 100);
    }

    [Fact]
    public void ScopeProjectionRotatesPointNorthOfOwnshipInHeadingUp()
    {
        var projected = ScopeProjection.ProjectGeographicToScope(
            centerX: 100,
            centerY: 100,
            radiusPixels: 90,
            ownLatitudeDeg: 60,
            ownLongitudeDeg: 24,
            targetLatitudeDeg: 60.1,
            targetLongitudeDeg: 24,
            selectedRangeNm: 40,
            ownHeadingDeg: 90,
            headingUp: true);

        Assert.True(projected.x < 100);
        Assert.Equal(100, projected.y, precision: 0);
    }

    [Theory]
    [InlineData(60, 24, 60.3, 24.5, 0, false)]
    [InlineData(60, 24, 59.8, 23.2, 217, true)]
    [InlineData(-35, 179.9, -35.1, 180.1, 90, true)]
    public void ScopeProjectionFindsThePlaceUnderAClick(double ownLat, double ownLon, double lat, double lon, double heading, bool headingUp)
    {
        var (x, y) = ScopeProjection.ProjectGeographicToScope(100, 120, 90, ownLat, ownLon, lat, lon, 40, heading, headingUp, clampToRange: false);
        var place = ScopeProjection.UnprojectFromScope(x, y, 100, 120, 90, ownLat, ownLon, 40, heading, headingUp);

        Assert.Equal(lat, place.latitudeDeg, precision: 6);
        Assert.Equal(lon > 180 ? lon - 360 : lon, place.longitudeDeg, precision: 6);
    }

    [Fact]
    public async Task ManualSyncKeepsNonCachedRemoteCollectionVisible()
    {
        var root = Path.Combine(Path.GetTempPath(), "vtsd-sync-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var handler = new Func<HttpRequestMessage, HttpResponseMessage>(request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.EndsWith("/collections", StringComparison.Ordinal))
                    return Json(HttpStatusCode.OK, "{\"collections\":[{\"slug\":\"cached\",\"name\":\"Cached\",\"currentVersion\":\"1\",\"accessSource\":\"public\",\"visibility\":\"public\"},{\"slug\":\"remote-only\",\"name\":\"Remote\",\"currentVersion\":\"1\",\"accessSource\":\"public\",\"visibility\":\"public\"}]}");
                if (path.EndsWith("/pages", StringComparison.Ordinal)) return Json(HttpStatusCode.OK, "{\"pages\":[{\"slug\":\"page\",\"title\":\"Page\",\"contentMarkdown\":\"# Page\"}]}");
                if (path.EndsWith("/map-features", StringComparison.Ordinal)) return Json(HttpStatusCode.OK, "{\"mapFeatures\":[]}");
                return Json(HttpStatusCode.NotFound, "{\"error\":\"NOT_FOUND\"}");
            });
            var client = CreateClient(handler); var telemetry = new RecordingTelemetry();
            var cache = new LocalCollectionCache(Path.Combine(root, "cache"));
            var content = new CloudContentStore(cache);
            var overlays = new CloudOverlaySettingsStore(Path.Combine(root, "overlays.json"));
            overlays.Save([new Collection { Slug = "remote-only", CacheOffline = false }]);
            var preferences = new CloudPreferencesStore(Path.Combine(root, "preferences.json"));
            var collections = new CollectionService(client, new KneepadSyncService(client), new MapFeatureSyncService(client), cache, content, telemetry);
            var auth = new AuthService(client, new DeviceLoginService(client, TimeSpan.Zero), new MemoryTokenStore(null), telemetry);
            var startup = new CloudStartupService(auth, collections, overlays, preferences, telemetry, content);
            var viewModel = new CloudSettingsViewModel(auth, collections, overlays, preferences, telemetry, startup);

            await viewModel.SyncAsync(CancellationToken.None);

            Assert.Equal(2, viewModel.Collections.Count);
            Assert.Single(await cache.GetCachedCollectionsAsync());
            var remoteOnly = Assert.Single(viewModel.Collections, item => item.Slug == "remote-only" && !item.CacheOffline);
            Assert.True(content.HasContent(remoteOnly.Slug));
            viewModel.SelectedCollection = remoteOnly;
            Assert.True(viewModel.CanOpenKneepad);
            remoteOnly.ShowKneepadPages = false;
            Assert.False(viewModel.CanOpenKneepad);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task RedeemUsesCompleteCollectionFromRefreshedBackendList()
    {
        var root = Path.Combine(Path.GetTempPath(), "vtsd-redeem-test-" + Guid.NewGuid().ToString("N"));
        var redeemed = false;
        try
        {
            var client = CreateClient(request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.EndsWith("/me", StringComparison.Ordinal)) return Json(HttpStatusCode.OK, "{\"user\":{\"id\":\"1\",\"displayName\":\"Pilot\",\"vatsimCid\":\"123\"}}");
                if (path.EndsWith("/share-codes/redeem", StringComparison.Ordinal)) { redeemed = true; return Json(HttpStatusCode.OK, "{\"collection\":{\"slug\":\"shared-pack\"}}"); }
                if (path.EndsWith("/collections", StringComparison.Ordinal))
                    return Json(HttpStatusCode.OK, redeemed
                        ? "{\"collections\":[{\"slug\":\"public\",\"name\":\"Public\",\"currentVersion\":\"1\",\"accessSource\":\"public\",\"visibility\":\"public\"},{\"slug\":\"shared-pack\",\"name\":\"Complete Shared Pack\",\"currentVersion\":\"2\",\"accessSource\":\"shared\",\"visibility\":\"private\"}]}"
                        : "{\"collections\":[{\"slug\":\"public\",\"name\":\"Public\",\"currentVersion\":\"1\",\"accessSource\":\"public\",\"visibility\":\"public\"}]}");
                return Json(HttpStatusCode.NotFound, "{\"error\":\"NOT_FOUND\"}");
            }, "session");
            var telemetry = new RecordingTelemetry(); var cache = new LocalCollectionCache(Path.Combine(root, "cache")); var content = new CloudContentStore(cache);
            var overlays = new CloudOverlaySettingsStore(Path.Combine(root, "overlays.json")); var preferences = new CloudPreferencesStore(Path.Combine(root, "preferences.json"));
            var collections = new CollectionService(client, new KneepadSyncService(client), new MapFeatureSyncService(client), cache, content, telemetry);
            var auth = new AuthService(client, new DeviceLoginService(client, TimeSpan.Zero), new MemoryTokenStore("session"), telemetry);
            var startup = new CloudStartupService(auth, collections, overlays, preferences, telemetry, content);
            var viewModel = new CloudSettingsViewModel(auth, collections, overlays, preferences, telemetry, startup);
            await viewModel.InitializeAsync(CancellationToken.None);

            var collection = await viewModel.RedeemAsync("not-recorded-in-telemetry", CancellationToken.None);

            Assert.NotNull(collection);
            Assert.Equal("Complete Shared Pack", collection.Name);
            Assert.Equal(CollectionAccessSource.Shared, collection.AccessSource);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    /// <summary>The settings can be closed before all collections have been loaded.</summary>
    [Fact]
    public void SavingAnIncompleteListKeepsTheChoicesForOtherCollections()
    {
        var root = Path.Combine(Path.GetTempPath(), "vtsd-overlays-" + Guid.NewGuid().ToString("N"));
        try
        {
            var overlays = new CloudOverlaySettingsStore(Path.Combine(root, "overlays.json"));
            overlays.Save([new Collection { Slug = "one", IsActive = true }, new Collection { Slug = "two", IsActive = true }]);
            overlays.Save([]);
            overlays.Save([new Collection { Slug = "two", IsActive = false }]);

            Collection one = new() { Slug = "one" }, two = new() { Slug = "two", IsActive = true };
            overlays.Apply([one, two]);
            Assert.True(one.IsActive);
            Assert.False(two.IsActive);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ExpiredSessionIsReportedAtEachStartUntilTheUserSignsOut()
    {
        var tokens = new MemoryTokenStore("old");
        for (var start = 0; start < 2; start++)
        {
            var auth = CreateAuth(_ => Json(HttpStatusCode.Unauthorized, "{\"error\":\"UNAUTHORIZED\"}"), tokens, out _);
            await auth.InitializeAsync(CancellationToken.None);
            Assert.Equal(AuthStatus.SessionExpired, auth.State.Status);
            if (start == 0) continue;
            await auth.SignOutAsync(CancellationToken.None);
            Assert.Equal(AuthStatus.SignedOut, auth.State.Status);
        }

        var next = CreateAuth(_ => throw new InvalidOperationException("No request without a token."), tokens, out _);
        await next.InitializeAsync(CancellationToken.None);
        Assert.Equal(AuthStatus.SignedOut, next.State.Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{}")]
    [InlineData(HttpStatusCode.Unauthorized, "<html>Sign in to this network</html>")]
    public async Task FailureOfTheNetworkIsNotAnExpiredSession(HttpStatusCode status, string body)
    {
        var auth = CreateAuth(_ => Json(status, body), new MemoryTokenStore("session"), out _);
        await auth.InitializeAsync(CancellationToken.None);
        Assert.Equal(AuthStatus.OfflineUnknown, auth.State.Status);
    }

    [Fact]
    public async Task SessionThatEndsWhileRunningIsReportedAndACancelledSignInKeepsTheWarning()
    {
        var expired = false;
        var tokens = new MemoryTokenStore("session");
        var auth = CreateAuth(request => expired
            ? Json(HttpStatusCode.Unauthorized, "{\"error\":\"UNAUTHORIZED\"}")
            : Json(HttpStatusCode.OK, "{\"user\":{\"id\":\"1\",\"displayName\":\"Pilot\",\"vatsimCid\":\"123\"}}"), tokens, out var otherClient);
        await auth.InitializeAsync(CancellationToken.None);
        Assert.Equal(AuthStatus.SignedIn, auth.State.Status);

        expired = true;
        await Assert.ThrowsAsync<CloudApiException>(() => otherClient.CreateTacticalLinkTokenAsync(CancellationToken.None));
        Assert.Equal(AuthStatus.SessionExpired, auth.State.Status);
        Assert.Equal("123", auth.State.User?.VatsimCid);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => auth.SignInAsync(_ => { }, new CancellationToken(true)));
        Assert.Equal(AuthStatus.SessionExpired, auth.State.Status);
    }

    [Fact]
    public async Task LateRefusalOfAnOldTokenDoesNotEndTheNewSession()
    {
        var tokens = new MemoryTokenStore("old");
        var auth = CreateAuth(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/me", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, "{\"user\":{\"id\":\"1\",\"displayName\":\"Pilot\",\"vatsimCid\":\"123\"}}");
            tokens.SetSessionTokenAsync("new");
            return Json(HttpStatusCode.Unauthorized, "{\"error\":\"UNAUTHORIZED\"}");
        }, tokens, out var client);
        await auth.InitializeAsync(CancellationToken.None);
        await Assert.ThrowsAsync<CloudApiException>(() => client.CreateTacticalLinkTokenAsync(CancellationToken.None));
        Assert.Equal(AuthStatus.SignedIn, auth.State.Status);
    }

    /// <summary>The account and the other services have their own clients, as in the app.</summary>
    private static AuthService CreateAuth(Func<HttpRequestMessage, HttpResponseMessage> response, MemoryTokenStore tokens, out VtsdCloudClient otherClient)
    {
        var session = new CloudSessionMonitor();
        VtsdCloudClient Client() => new(new HttpClient(new Handler(response)), new CloudOptions { BaseUri = new Uri("https://cloud.test/"), DashboardUri = new Uri("https://dashboard.test/") }, tokens, session);
        otherClient = Client();
        var client = Client();
        return new AuthService(client, new DeviceLoginService(client, TimeSpan.Zero), tokens, new RecordingTelemetry(), session);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectingSignsOutOnThisComputerAlsoWhenOffline(bool offline)
    {
        var root = Path.Combine(Path.GetTempPath(), "vtsd-disconnect-test-" + Guid.NewGuid().ToString("N"));
        var requests = new List<string>();
        try
        {
            var client = CreateClient(request =>
            {
                requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
                if (request.RequestUri.AbsolutePath.EndsWith("/me", StringComparison.Ordinal))
                    return Json(HttpStatusCode.OK, "{\"user\":{\"id\":\"1\",\"displayName\":\"Pilot\",\"vatsimCid\":\"123\"}}");
                if (offline) throw new HttpRequestException("offline");
                return Json(HttpStatusCode.OK, "{\"collections\":[]}");
            }, "session");
            var telemetry = new RecordingTelemetry(); var cache = new LocalCollectionCache(Path.Combine(root, "cache")); var content = new CloudContentStore(cache);
            var overlays = new CloudOverlaySettingsStore(Path.Combine(root, "overlays.json")); var preferences = new CloudPreferencesStore(Path.Combine(root, "preferences.json"));
            var collections = new CollectionService(client, new KneepadSyncService(client), new MapFeatureSyncService(client), cache, content, telemetry);
            var tokens = new MemoryTokenStore("session");
            var auth = new AuthService(client, new DeviceLoginService(client, TimeSpan.Zero), tokens, telemetry);
            await auth.InitializeAsync(CancellationToken.None);
            using var account = new CloudSettingsViewModel(auth, collections, overlays, preferences, telemetry, new CloudStartupService(auth, collections, overlays, preferences, telemetry, content));
            Assert.True(account.CanSignOut);
            Assert.False(account.CanSignIn);
            Assert.Contains("CID 123", account.AccountText);

            await account.SignOutAsync(CancellationToken.None);

            Assert.False(account.CanSignOut);
            Assert.True(account.CanSignIn);
            Assert.False(account.IsBusy);
            Assert.Null(await tokens.GetSessionTokenAsync());
            Assert.Contains("POST /api/v1/auth/logout", requests);
            // The account itself stays.
            Assert.DoesNotContain(requests, request => request.StartsWith("DELETE", StringComparison.Ordinal));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task OnlineAuthorizationRemovesStalePrivateContentFromSessionButKeepsOfflineCache()
    {
        var root = Path.Combine(Path.GetTempPath(), "vtsd-auth-reconcile-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new LocalCollectionCache(root); var content = new CloudContentStore(cache);
            var privateCollection = new Collection { Slug = "old-private", Name = "Old private", CurrentVersion = "1", Visibility = CollectionVisibility.Private };
            await cache.SaveCollectionAsync(privateCollection,
                [new KneepadPage { CollectionSlug = privateCollection.Slug, Slug = "page", Title = "Page" }], []);
            await content.LoadAuthorizedCacheAsync();
            Assert.True(content.HasContent(privateCollection.Slug));

            content.ReconcileOnlineAuthorization([new Collection { Slug = "public", Name = "Public", CurrentVersion = "1" }]);
            await content.LoadAuthorizedCacheAsync();

            Assert.False(content.HasContent(privateCollection.Slug));
            Assert.DoesNotContain(content.Collections, x => x.Slug == privateCollection.Slug);
            Assert.Contains(await cache.GetCachedCollectionsAsync(), x => x.Slug == privateCollection.Slug);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static VtsdCloudClient CreateClient(Func<HttpRequestMessage, HttpResponseMessage> response, string? token = null)
    {
        var http = new HttpClient(new Handler(response));
        return new VtsdCloudClient(http, new CloudOptions { BaseUri = new Uri("https://cloud.test/"), DashboardUri = new Uri("https://dashboard.test/") }, new MemoryTokenStore(token));
    }
    private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Capture(HttpRequestMessage request, out HttpRequestMessage captured, HttpResponseMessage response)
    {
        captured = request;
        return response;
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // A real connection refuses a cancelled request.
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(response(request));
        }
    }
    private sealed class MemoryTokenStore(string? token) : ISecureTokenStore
    {
        private string? _token = token;
        public Task<string?> GetSessionTokenAsync() => Task.FromResult(_token);
        public Task SetSessionTokenAsync(string value) { _token = value; return Task.CompletedTask; }
        public Task ClearSessionTokenAsync() { _token = null; return Task.CompletedTask; }
    }
    private sealed class RecordingTelemetry : ICloudTelemetryService
    {
        public List<string> Events { get; } = [];
        public Task TrackAsync(string eventName, IReadOnlyDictionary<string, object?>? payload = null, CancellationToken ct = default) { Events.Add(eventName); return Task.CompletedTask; }
    }
}
