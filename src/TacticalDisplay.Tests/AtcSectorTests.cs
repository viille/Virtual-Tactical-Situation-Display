using System.Net;
using System.Text.Json;
using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class AtcSectorTests : IDisposable
{
    private const string VatSpy = """
        ;comment
        [Airports]
        EFHK|Helsinki Vantaa|60.317222|24.963333|HEL|EFIN|0
        [FIRs]
        ;ICAO|NAME|CALLSIGN PREFIX|FIR BOUNDARY
        EFIN|Helsinki||EFIN
        EFIN-C|Helsinki ACC (C)|EFIN_C|EFIN-C
        EGTT|London|LON|EGTT
        EETT|Tallinn||EETT
        [UIRs]
        BALT|Baltic Control|EFIN,EETT,MISSING
        """;
    private const string Boundaries = """
        {"type":"FeatureCollection","features":[
        {"type":"Feature","properties":{"id":"EFIN"},"geometry":{"type":"MultiPolygon","coordinates":[[[[20,60],[30,60],[30,70],[20,70],[20,60]]]]}},
        {"type":"Feature","properties":{"id":"EFIN-C"},"geometry":{"type":"MultiPolygon","coordinates":[[[[20,60],[30,60],[30,62],[20,62],[20,60]]]]}},
        {"type":"Feature","properties":{"id":"EETT"},"geometry":{"type":"Polygon","coordinates":[[[20,57],[30,57],[30,60],[20,60],[20,57]]]}},
        {"type":"Feature","properties":{"id":"EGTT"},"geometry":{"type":"Polygon","coordinates":[[[-5,50],[1,50],[1,54],[-5,54],[-5,50]]]}}]}
        """;
    private const string Approaches = """
        {"type":"FeatureCollection","features":[
        {"type":"Feature","properties":{"id":"EFHK","prefix":["EFHK","HEL"],"name":"Helsinki Radar"},"geometry":{"type":"MultiPolygon","coordinates":[[[[24,60],[26,60],[26,61],[24,61],[24,60]]]]}},
        {"type":"Feature","properties":{"id":"EFRO_R","prefix":["EFRO_R"],"suffix":"TWR"},"geometry":{"type":"Polygon","coordinates":[[[25,66],[27,66],[27,67],[25,67],[25,66]]]}},
        {"type":"Feature","properties":{"id":"SCT","prefix":["SCT"]},"geometry":{"type":"Polygon","coordinates":[[[-119,33],[-117,33],[-117,35],[-119,35],[-119,33]]]}}]}
        """;
    private const string Feed = """
        {"controllers":[
        {"callsign":"EFIN_C_CTR","frequency":"121.3","facility":6},
        {"callsign":"EFHK_APP","frequency":"119.100","facility":5},
        {"callsign":"EFIN_CTR","frequency":"199.998","facility":6},
        {"callsign":"XX_OBS","frequency":"122.800","facility":0},
        {"callsign":null,"frequency":"122.800"}],
        "atis":[{"callsign":"EFHK_ATIS","frequency":"135.075","facility":4}]}
        """;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"vtsd-atc-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Theory]
    [InlineData("EFIN_CTR", "EFIN")]
    [InlineData("EFIN_C_CTR", "EFIN-C")]
    [InlineData("EFIN_C_1_CTR", "EFIN-C")]
    [InlineData("EFIN_X_CTR", "EFIN")]
    [InlineData("EFIN__CTR", "EFIN")]
    [InlineData("LON_S_CTR", "EGTT")]
    [InlineData("BALT_CTR", "EETT,EFIN")]
    [InlineData("EFHK_E_APP", "EFHK")]
    [InlineData("HEL_DEP", "EFHK")]
    [InlineData("EFHK_TWR", "EFHK")]
    [InlineData("ZZZZ_CTR", "")]
    [InlineData("CTR", "")]
    public void CallsignFindsItsArea(string callsign, string expected)
    {
        var sectors = Catalog().Resolve([new AtcPosition(callsign, "121.300")]);

        Assert.Equal(expected, string.Join(",", sectors.Select(sector => sector.Id)));
    }

    [Fact]
    public void PositionsOfOneAreaAreGrouped()
    {
        var sector = Assert.Single(Catalog().Resolve([new("EFIN_X_CTR", "132.000"), new("EFIN_CTR", "121.300")]));

        Assert.Equal(["EFIN_CTR 121.300", "EFIN_X_CTR 132.000"], sector.Positions.Select(position => position.Label));
    }

    [Fact]
    public void OnlySectorsAroundTheOwnshipAreNamed()
    {
        var sectors = Catalog().Resolve([new("EFIN_CTR", "121.300"), new("EFIN_C_CTR", "132.000"), new("EETT_CTR", "134.000"), new("EFHK_APP", "119.100")]);

        Assert.Equal(["EFIN_CTR", "EFIN_C_CTR"], AtcSectorLayout.FindPositionsAt(sectors, 61, 25).Select(position => position.Callsign));
        Assert.Equal(["EFIN_CTR"], AtcSectorLayout.FindPositionsAt(sectors, 65, 25).Select(position => position.Callsign));
        Assert.Empty(AtcSectorLayout.FindPositionsAt(sectors, 65, 40));
    }

    [Fact]
    public void NeighbourSectorIsCutToTheSurroundings()
    {
        // 15 NM north of the border, so most of both sectors is far outside a 40 NM scope.
        var sectors = Catalog().Resolve([new("EFIN_CTR", "121.300"), new("EETT_CTR", "134.000"), new("EGTT_CTR", "127.000")]);

        var arranged = AtcSectorLayout.Arrange(sectors, 60.25, 25, 40);

        Assert.Equal(["EETT", "EFIN"], arranged.Select(sector => sector.Id));
        Assert.All(arranged.SelectMany(sector => sector.Polygons).SelectMany(polygon => polygon.Exterior),
            point => Assert.InRange(point.LatitudeDeg, 60.25 - 161 / 60d, 60.25 + 161 / 60d));
    }

    [Fact]
    public void FrequenciesAreListedFromTheOwnSectorOutwards()
    {
        var sectors = Catalog().Resolve([new("EETT_CTR", "134.000"), new("EGTT_CTR", "127.000"), new("EFHK_TWR", "118.600"), new("EFIN_CTR", "121.300")]);

        var list = AtcSectorLayout.List(sectors, 60.5, 25, 40);

        Assert.Equal(["YOUR SECTOR", "EFHK 11 NM", "OTHER SECTORS"], list.Select(group => group.Title));
        Assert.Equal(["EFIN_CTR", "EFHK_TWR", "EETT_CTR"], list.SelectMany(group => group.Positions).Select(position => position.Callsign));
        Assert.Equal(["YOUR SECTOR"], AtcSectorLayout.List(sectors, 65, 25, 40).Select(group => group.Title));
        Assert.Empty(AtcSectorLayout.List(sectors, 0, 0, 40));
    }

    [Fact]
    public void ApproachIsShownOnlyInsideTheRange()
    {
        var sectors = Catalog().Resolve([new("EFHK_APP", "119.100")]);

        Assert.Single(AtcSectorLayout.Arrange(sectors, 60.5, 25, 40));
        Assert.Empty(AtcSectorLayout.Arrange(sectors, 62, 25, 40));
    }

    [Fact]
    public void EveryPositionOfAnAirportIsShownInOnePlace()
    {
        AtcPosition[] open = [new("EFHK_APP", "119.100"), new("HEL_GND", "121.800"), new("EFHK_E_TWR", "118.600"), new("EFHK_DEL", "121.850"),
            new("EFHK_ATIS", "135.075"), new("EFHK_GCA", "123.300"), new("NOWHERE_TWR", "118.000"), new("XX_CTR", "130.000")];

        var overview = Catalog().Locate(open);

        var airport = Assert.Single(overview.Sectors);
        Assert.Equal("EFHK", airport.Id);
        Assert.Equal(["EFHK_ATIS 135.075", "EFHK_DEL 121.850", "HEL_GND 121.800", "EFHK_E_TWR 118.600", "EFHK_GCA 123.300", "EFHK_APP 119.100"], airport.Positions.Select(position => position.Label));
        Assert.Equal(["NOWHERE_TWR", "XX_CTR"], overview.Unplaced.Select(position => position.Callsign));
    }

    [Theory]
    [InlineData("EFHK_APP", "EFHK")]
    [InlineData("EFHK_E_APP", "EFHK")]
    [InlineData("HEL_DEP", "EFHK")]
    [InlineData("SCT_APP", "SCT")]
    [InlineData("EFRO_R_TWR", "EFRO_R")]
    [InlineData("EFRO__TWR", "")]
    [InlineData("EFHK_TWR", "")]
    [InlineData("EFIN_CTR", "")]
    public void OnlyApproachAndRadarTowersHaveAnApproachArea(string callsign, string expected)
    {
        var areas = Catalog(withApproaches: true).Resolve([new(callsign, "121.300")]).Where(sector => sector.IsApproach);

        Assert.Equal(expected, string.Join(",", areas.Select(area => area.Id)));
    }

    [Fact]
    public void ApproachOfOneAreaIsFilledOnce()
    {
        var areas = Catalog(withApproaches: true).Resolve([new("EFHK_APP", "119.100"), new("HEL_APP", "129.850")]).Where(sector => sector.IsApproach);

        Assert.Equal(2, Assert.Single(areas).Positions.Count);
    }

    [Fact]
    public void ApproachIsListedOnceAndAlsoWhenItsAirportIsOutOfRange()
    {
        var sectors = Catalog(withApproaches: true).Resolve([new("EFHK_APP", "119.100")]);

        Assert.Equal(["EFHK 11 NM"], AtcSectorLayout.List(sectors, 60.5, 25, 40).Select(group => group.Title));
        Assert.Equal(["YOUR SECTOR"], AtcSectorLayout.List(sectors, 60.9, 25, 20).Select(group => group.Title));
        Assert.Equal(["OTHER SECTORS"], AtcSectorLayout.List(sectors, 61.1, 25, 20).Select(group => group.Title));
    }

    [Fact]
    public void AirportTellsItsOpenServices()
    {
        var airport = Assert.Single(Catalog().Resolve([new("EFHK_APP", "119.100"), new("EFHK_DEP", "119.900"), new("EFHK_E_TWR", "118.600"),
            new("EFHK_GND", "121.800"), new("EFHK_ATIS", "135.075")]));

        Assert.Equal("G T A", airport.Services);
    }

    [Fact]
    public async Task ApproachAreasAreOptionalAndTriedAgain()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var handler = new Handler();
        using var service = new VatsimAtcService(new HttpClient(handler), _directory, clock);

        Assert.DoesNotContain((await service.LoadAsync(null, CancellationToken.None)).Sectors, sector => sector.IsApproach);
        handler.Approaches = Approaches;
        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Contains((await service.LoadAsync(null, CancellationToken.None)).Sectors, sector => sector.IsApproach);

        // The saved copy is enough for the next start.
        using var next = new VatsimAtcService(new HttpClient(new Handler()), _directory, clock);
        Assert.Contains((await next.LoadAsync(null, CancellationToken.None)).Sectors, sector => sector.IsApproach);
    }

    [Fact]
    public void SectorAcrossTheDateLineStaysInOnePiece()
    {
        var sector = new AtcSector("PAC", [new("PAC_CTR", "121.300")],
            [new AirspacePolygon([new(50, 175), new(50, -175), new(55, -175), new(55, 175)])], null);

        Assert.Single(AtcSectorLayout.FindPositionsAt([sector], 52, 179));
        Assert.Single(AtcSectorLayout.FindPositionsAt([sector], 52, -179));
        Assert.Empty(AtcSectorLayout.FindPositionsAt([sector], 52, 0));
        Assert.Single(AtcSectorLayout.Arrange([sector], 52, -179, 40));
    }

    [Fact]
    public async Task OnlyOpenFrequenciesAreShownAndKeptBrieflyDuringAnOutage()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var handler = new Handler();
        using var service = new VatsimAtcService(new HttpClient(handler), _directory, clock);

        var sectors = (await service.LoadAsync("https://feed.test/data.json", CancellationToken.None)).Sectors;
        Assert.Equal(["EFHK_ATIS 135.075", "EFHK_APP 119.100", "EFIN_C_CTR 121.300"], sectors.SelectMany(sector => sector.Positions).Select(position => position.Label));

        handler.FeedWorks = false;
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(2, (await service.LoadAsync("https://feed.test/data.json", CancellationToken.None)).Sectors.Count);
        clock.Advance(TimeSpan.FromMinutes(2));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.LoadAsync("https://feed.test/data.json", CancellationToken.None));
        handler.FeedWorks = true;
        Assert.Equal(2, (await service.LoadAsync("https://feed.test/data.json", CancellationToken.None)).Sectors.Count);
        Assert.Equal(1, handler.BoundaryRequests);
    }

    [Fact]
    public async Task SavedBoundariesAreUsedWhenANewDownloadIsBroken()
    {
        using (var first = new VatsimAtcService(new HttpClient(new Handler()), _directory, TimeProvider.System))
            await first.LoadAsync(null, CancellationToken.None);
        var clock = new ManualClock(DateTimeOffset.UtcNow.AddDays(8));
        var handler = new Handler { Boundaries = "<html>login</html>" };
        using var second = new VatsimAtcService(new HttpClient(handler), _directory, clock);

        Assert.Equal(2, (await second.LoadAsync(null, CancellationToken.None)).Sectors.Count);
        Assert.Equal(1, handler.BoundaryRequests);
    }

    [Fact]
    public async Task QnhIsListedForAirportsWithAFreshReportWithinRange()
    {
        // Just after midnight on the first day of a month, with a report from the evening before.
        var now = new DateTimeOffset(2027, 3, 1, 0, 10, 0, TimeSpan.Zero);
        using var service = new VatsimAtcService(new HttpClient(new Handler()), _directory, new ManualClock(now));

        var reports = await service.LoadQnhAsync(CancellationToken.None);

        Assert.Equal(new DateTimeOffset(2027, 2, 28, 23, 50, 0, TimeSpan.Zero), Assert.Single(reports).Time);
        var group = QnhList.List(reports, 61.317222, 24.963333, 100, false, now)!;
        Assert.Equal("QNH hPa", group.Title);
        Assert.Equal("EFHK 60 NM Q 0998", Assert.Single(group.Positions).Label);
        Assert.Null(QnhList.List(reports, 61.317222, 24.963333, 50, false, now));
        Assert.Null(QnhList.List(reports, 61.317222, 24.963333, 100, false, now.AddHours(2)));
    }

    [Theory]
    [InlineData("Q0990", false, "Q 0990")]
    [InlineData("Q0990", true, "A 2923")]
    [InlineData("Q1013", true, "A 2991")]
    [InlineData("A2992", true, "A 2992")]
    [InlineData("A2992", false, "Q 1013")]
    [InlineData("A3019", false, "Q 1022")]
    public void QnhIsShownInTheChosenUnit(string reported, bool inInches, string expected) =>
        Assert.Equal(expected, QnhList.Format(reported, inInches));

    [Theory]
    [InlineData("EFHK 281150Z 20015KT 9999 BKN012 03/01 Q0998 NOSIG", "Q0998")]
    [InlineData("METAR EFHK 281150Z AUTO 20015KT 10SM CLR 03/01 A2992 RMK AO2 SLP132=", "A2992")]
    [InlineData("EFHK 281150Z 20015KT CAVOK 03/01 Q1013 RMK A2992", "Q1013")]
    [InlineData("EFHK 281150Z AUTO 20015KT //// 03/01 Q////", null)]
    [InlineData("EFHK 151150Z 20015KT CAVOK 03/01 Q1013", null)]
    [InlineData("EFXX 281150Z 20015KT CAVOK 03/01 Q1013", null)]
    [InlineData("<html>login</html>", null)]
    public void QnhIsReadAsReported(string metar, string? expected) =>
        Assert.Equal(expected, QnhList.Parse(metar, Catalog(), new DateTimeOffset(2027, 2, 28, 12, 0, 0, TimeSpan.Zero)).SingleOrDefault()?.Qnh);

    private static AtcSectorCatalog Catalog(bool withApproaches = false)
    {
        using var document = JsonDocument.Parse(Boundaries);
        var catalog = AtcSectorCatalog.Parse(VatSpy, document.RootElement);
        if (!withApproaches) return catalog;
        using var approaches = JsonDocument.Parse(Approaches);
        catalog.AddApproaches(approaches.RootElement);
        return catalog;
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public void Advance(TimeSpan time) => _now += time;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class Handler : HttpMessageHandler
    {
        public bool FeedWorks { get; set; } = true;
        public string Boundaries { get; init; } = AtcSectorTests.Boundaries;
        public string? Approaches { get; set; }
        public int BoundaryRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var isApproaches = path.EndsWith("/TRACONBoundaries.geojson");
            if (path.EndsWith(".geojson") && !isApproaches) BoundaryRequests++;
            var text = request.RequestUri.Host == "metar.vatsim.net" ? "EFHK 282350Z 20015KT 9999 BKN012 03/01 Q0998\nEFZZ 282350Z 20015KT CAVOK 03/01 Q1001\n" : isApproaches ? Approaches : path.EndsWith(".geojson") ? Boundaries : path.EndsWith(".dat") ? VatSpy : FeedWorks ? Feed : null;
            return Task.FromResult(text is null
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) });
        }
    }
}
