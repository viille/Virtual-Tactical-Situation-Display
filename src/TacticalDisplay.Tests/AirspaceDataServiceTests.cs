using System.Net;
using System.Text.Json;
using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class AirspaceDataServiceTests
{
    private const string GeoJson = """
        {"features":[{"geometry":{"type":"Polygon","coordinates":[[[25,60],[26,60],[26,61],[25,60]]]},"properties":{"name":"TRA1","type":"TRA"}}]}
        """;

    [Fact]
    public async Task BookingSurvivesFeedOutageAndIsReportedAsOld()
    {
        var feed = new Feed();
        using var service = new AirspaceDataService(new HttpClient(feed));
        var settings = feed.Settings();

        var loaded = await service.LoadAsync(settings, CancellationToken.None);
        Assert.Equal(1, AirspaceBookingVisibility.CountActive(loaded, DateTimeOffset.UtcNow));
        Assert.Null(service.ReservationWarning);

        foreach (var outage in new[] { "<html>login</html>", "{\"error\":true}", null })
        {
            feed.Reservations = outage;
            loaded = await service.LoadAsync(settings, CancellationToken.None);
            Assert.Equal(1, AirspaceBookingVisibility.CountActive(loaded, DateTimeOffset.UtcNow));
            Assert.Equal("bookings 1 min old", service.ReservationWarning);
        }

        // A working feed that no longer lists the booking ends it.
        feed.Reservations = "[]";
        loaded = await service.LoadAsync(settings, CancellationToken.None);
        Assert.Equal(0, AirspaceBookingVisibility.CountActive(loaded, DateTimeOffset.UtcNow));
        Assert.Null(service.ReservationWarning);
    }

    [Fact]
    public async Task AdizIsShownWithoutNetworkAndItsLineStaysInPlace()
    {
        var feed = new Feed { Static = "offline", Reservations = null };
        using var service = new AirspaceDataService(new HttpClient(feed));
        var adiz = (await service.LoadAsync(feed.Settings(), CancellationToken.None)).Where(AdizAirspace.IsAdiz).ToArray();
        Assert.Equal(["EFD400", "EFR100"], adiz.Select(area => area.Name).Order());
        Assert.Equal(adiz, (await AirspaceDataService.LoadLocalAdizAsync()).Where(AdizAirspace.IsAdiz));

        using var stream = typeof(AirspaceDataService).Assembly.GetManifestResourceStream("TacticalDisplay.App.Data.ADIZ.geojson")!;
        using var source = JsonDocument.Parse(stream);
        foreach (var feature in source.RootElement.GetProperty("features").EnumerateArray())
        {
            var original = feature.GetProperty("geometry").GetProperty("coordinates")[0].EnumerateArray()
                .Select(pair => new AirspaceCoordinate(pair[1].GetDouble(), pair[0].GetDouble())).ToArray();
            var shown = Assert.Single(adiz.Single(area => area.Name == feature.GetProperty("properties").GetProperty("name").GetString()).Polygons).Exterior;
            Assert.InRange(shown.Count, 100, 2500);
            Assert.True(original.Max(point => DistanceNm(point, shown)) <= AirspaceDataService.AdizToleranceNm * 1.05);
        }

        static double DistanceNm(AirspaceCoordinate point, IReadOnlyList<AirspaceCoordinate> line)
        {
            var scale = Math.Cos(point.LatitudeDeg * Math.PI / 180) * 60;
            var nearest = double.MaxValue;
            for (var i = 1; i < line.Count; i++)
            {
                var (ax, ay) = ((line[i - 1].LongitudeDeg - point.LongitudeDeg) * scale, (line[i - 1].LatitudeDeg - point.LatitudeDeg) * 60);
                var (bx, by) = ((line[i].LongitudeDeg - point.LongitudeDeg) * scale - ax, (line[i].LatitudeDeg - point.LatitudeDeg) * 60 - ay);
                var length = bx * bx + by * by;
                var along = length == 0 ? 0 : Math.Clamp(-(ax * bx + ay * by) / length, 0, 1);
                nearest = Math.Min(nearest, double.Hypot(ax + along * bx, ay + along * by));
            }

            return nearest;
        }
    }

    [Fact]
    public void OutlineKeepsItsCorners()
    {
        AirspaceCoordinate[] square = [new(60, 25), new(60, 25.5), new(60, 26), new(60.5, 26), new(61, 26), new(61, 25), new(60.5, 25), new(60, 25)];
        Assert.Equal([new(60, 25), new(60, 26), new(61, 26), new(61, 25), new(60, 25)], OutlineSimplifier.Simplify(square, 0.005));
    }

    [Fact]
    public async Task MissingBookingsAreReported()
    {
        var feed = new Feed { Reservations = null };
        using var service = new AirspaceDataService(new HttpClient(feed));
        var loaded = await service.LoadAsync(feed.Settings(), CancellationToken.None);
        Assert.Contains(loaded, area => area.Name == "TRA1");
        Assert.Equal("bookings unavailable", service.ReservationWarning);
    }

    [Theory]
    [InlineData("<html>captive portal</html>")]
    [InlineData("{\"message\":\"not found\"}")]
    [InlineData("{\"features\":[{\"geo")]
    public async Task InvalidStaticAirspaceIsNotCached(string invalid)
    {
        var feed = new Feed { Static = invalid };
        using var service = new AirspaceDataService(new HttpClient(feed));
        var settings = feed.Settings();
        Assert.DoesNotContain(await service.LoadAsync(settings, CancellationToken.None), area => area.Name == "TRA1");
        feed.Static = GeoJson;
        Assert.Contains(await service.LoadAsync(settings, CancellationToken.None), area => area.Name == "TRA1");
        // The good copy is then served from the cache.
        feed.Static = invalid;
        Assert.Contains(await service.LoadAsync(settings, CancellationToken.None), area => area.Name == "TRA1");
    }

    [Fact]
    public void OldActiveStatusDoesNotOutliveTheBooking()
    {
        var now = DateTimeOffset.UtcNow;
        bool IsActive(DateTimeOffset? start, DateTimeOffset? end, TimeSpan age)
        {
            var reservations = new Dictionary<string, List<AirspaceReservation>> { ["TRA1"] = [new(0, 1000, [], start, end, true)] };
            var kept = AirspaceDataService.WithoutExpiredActiveStatus(reservations, age, now)["TRA1"];
            return AirspaceBookingVisibility.CountActive([new AirspaceArea("TRA1", "TRA", 0, 10, false, null, null, [], Reservations: kept)], now) == 1;
        }

        Assert.True(IsActive(now.AddHours(-1), now.AddHours(1), TimeSpan.FromMinutes(60)));
        Assert.False(IsActive(now.AddHours(-2), now.AddMinutes(-1), TimeSpan.FromMinutes(5)));
        Assert.True(IsActive(null, null, TimeSpan.FromMinutes(10)));
        Assert.False(IsActive(null, null, TimeSpan.FromMinutes(20)));
    }

    private sealed class Feed : HttpMessageHandler
    {
        public string? Static { get; set; } = GeoJson;
        public string? Reservations { get; set; } = JsonSerializer.Serialize(new[]
        {
            new
            {
                status = "active",
                start = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeMilliseconds(),
                end = DateTimeOffset.UtcNow.AddMinutes(60).ToUnixTimeMilliseconds(),
                areas = new[] { new { area_id = "TRA1", lower = 0, upper = 200 } }
            }
        });

        // A unique address gives every test its own cache file.
        public TacticalDisplaySettings Settings() => new()
        {
            AirspaceDataBaseUrl = "https://static.test/" + Guid.NewGuid(),
            AirspaceFirCodes = ["efin"],
            AirspaceActivationUrl = "https://bookings.test/efin.json",
            AirspaceActivationUrls = ["https://bookings.test/efin.json"]
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = request.RequestUri!.Host == "static.test" ? Static : Reservations;
            return Task.FromResult(content is null
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });
        }
    }
}
