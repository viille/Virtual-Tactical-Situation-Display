using System.Net;
using System.Text.Json;
using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Models;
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
