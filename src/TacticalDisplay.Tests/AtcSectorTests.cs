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
    public void NeighbourSectorIsCutAndLabelledInsideTheScope()
    {
        // 15 NM north of the border, so most of both sectors is far outside a 40 NM scope.
        var sectors = Catalog().Resolve([new("EFIN_CTR", "121.300"), new("EETT_CTR", "134.000"), new("EGTT_CTR", "127.000")]);

        var arranged = AtcSectorLayout.Arrange(sectors, 60.25, 25, 40);

        Assert.Equal(["EETT", "EFIN"], arranged.Select(sector => sector.Id));
        var label = arranged[0].LabelPosition!;
        Assert.InRange(label.LatitudeDeg, 59.5, 60);
        Assert.InRange(GeoDistance(label, 60.25, 25), 15, 40);
        Assert.All(arranged.SelectMany(sector => sector.Polygons).SelectMany(polygon => polygon.Exterior),
            point => Assert.InRange(point.LatitudeDeg, 60.25 - 161 / 60d, 60.25 + 161 / 60d));
    }

    [Fact]
    public void SectorThatFillsTheScopeDoesNotCoverTheOwnshipWithItsLabel()
    {
        var sectors = Catalog().Resolve([new("EFIN_CTR", "121.300")]);

        Assert.Null(Assert.Single(AtcSectorLayout.Arrange(sectors, 65, 25, 40)).LabelPosition);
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
        Assert.Equal(["EFHK_ATIS 135.075", "EFHK_DEL 121.850", "HEL_GND 121.800", "EFHK_E_TWR 118.600", "EFHK_GCA 123.300", "EFHK_APP 119.100"], airport.Lines);
        Assert.Equal(["NOWHERE_TWR", "XX_CTR"], overview.Unplaced.Select(position => position.Callsign));
        Assert.Equal(airport.Lines, Assert.Single(AtcSectorLayout.Arrange(overview.Sectors, 60.5, 25, 80)).Lines);
        Assert.Equal(["EFHK ATIS DEL GND TWR GCA APP"], Assert.Single(AtcSectorLayout.Arrange(overview.Sectors, 60.5, 25, 120)).Lines);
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

    private static AtcSectorCatalog Catalog()
    {
        using var document = JsonDocument.Parse(Boundaries);
        return AtcSectorCatalog.Parse(VatSpy, document.RootElement);
    }

    private static double GeoDistance(AirspaceCoordinate point, double latitude, double longitude) =>
        TacticalDisplay.Core.Math.GeoMath.DistanceNm(latitude, longitude, point.LatitudeDeg, point.LongitudeDeg);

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
        public int BoundaryRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith(".geojson")) BoundaryRequests++;
            var text = path.EndsWith(".geojson") ? Boundaries : path.EndsWith(".dat") ? VatSpy : FeedWorks ? Feed : null;
            return Task.FromResult(text is null
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) });
        }
    }
}
