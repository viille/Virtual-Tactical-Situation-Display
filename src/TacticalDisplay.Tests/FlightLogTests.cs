using System.IO;
using System.Text;
using TacticalDisplay.App.Services;
using TacticalDisplay.App.Storage;
using TacticalDisplay.App.ViewModels;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class FlightLogTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"vtsd-flights-{Guid.NewGuid():N}");
    private readonly TacticalDisplaySettings _settings = new() { FlightReportsInUtc = true };
    private readonly List<string> _copied = [];
    private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
    private double _seconds;
    private double _latitude = 60;

    private static readonly VatsimFlightPlan Plan = new("TEST422", "1000000", "Test Pilot", "IFR", "EFHK", "EFRO", "DCT", "REG/TST422 RMK/TEST", "35000", "F18");

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private FlightLogViewModel Create() => new(_settings, new FlightLogStore(Path.Combine(_directory, "flights.json")), Path.Combine(_directory, "recordings"), "x",
        _ => Task.FromResult<VatsimFlightPlan?>(Plan), _ => Task.FromException<AtcSectorCatalog>(new IOException("No airports")), _copied.Add, () => { }, CancellationToken.None);

    private void Fly(FlightLogViewModel log, double minutes, double speedKt, bool isOnGround)
    {
        for (var i = 0; i < minutes * 60; i++)
        {
            _seconds++;
            _latitude += speedKt / 3600 / 60;
            var own = new OwnshipState("OWN", _latitude, 25, isOnGround ? 300 : 20000, 0, speedKt, _start.AddSeconds(_seconds), IsOnGround: isOnGround);
            log.Update(own, () => new FlightSample(own, 3000, null, "TEST422", "F18", [], _ => TargetCategory.Unknown), own.Timestamp);
        }
    }

    private void FlyAWholeFlight(FlightLogViewModel log)
    {
        Fly(log, 2, 15, true);
        Fly(log, 44, 300, false);
        Fly(log, 3, 15, true);
        Fly(log, 3, 0, true);
    }

    private static FlightReportRow Row(FlightLogViewModel log, string name) => log.Groups.SelectMany(group => group.Rows).Single(row => row.Name == name);

    [Fact]
    public void GivenFuelStaysGivenAfterLeavingTankerMode()
    {
        var log = Create();
        Fly(log, 2, 15, true);
        Fly(log, 5, 300, false);
        log.NoteFuel("op", true, 5000);
        log.NoteFuel("op", false, 5000);
        var flight = log.Items[0].Flight;
        Assert.Equal((5000d, 0d), (flight.GivenKg, flight.ReceivedKg));
    }

    [Fact]
    public void FlightsThatCouldNotBeReadAtTheStartAreNotLost()
    {
        FlyAWholeFlight(Create());
        var path = Path.Combine(_directory, "flights.json");
        var store = new FlightLogStore(path);
        List<FlightRecord> flights;
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            flights = store.Load();
            Assert.Empty(flights);
            flights.Add(new FlightRecord());
            // Still held by the other program: nothing is written over it.
            store.Save(flights);
        }
        Assert.Single(new FlightLogStore(path).Load());
        store.Save(flights);
        Assert.Equal(2, new FlightLogStore(path).Load().Count);
        store.Save(flights);
        Assert.Equal(2, new FlightLogStore(path).Load().Count);
    }

    [Fact]
    public void DamagedFlightsAreKeptUnderAnotherName()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "flights.json");
        File.WriteAllText(path, "[{ damaged");
        var store = new FlightLogStore(path);
        var flights = store.Load();
        flights.Add(new FlightRecord());
        store.Save(flights);
        Assert.Single(new FlightLogStore(path).Load());
        Assert.Equal("[{ damaged", File.ReadAllText(Assert.Single(Directory.GetFiles(_directory, "flights.json.unread-*"))));
    }

    [Fact]
    public void TheReportIsReadyAfterParkingAndIsSaved()
    {
        var log = Create();
        Assert.True(log.HasNoFlights);
        FlyAWholeFlight(log);
        Assert.True(log.IsReportReady);
        log.Open();
        Assert.False(log.IsReportReady);
        Assert.Equal("0:44", Row(log, "Flight time").Value);
        Assert.Equal("0:49", Row(log, "Block time").Value);
        Assert.Equal("TST422", Row(log, "Tail number").Value);
        Assert.Equal("EFHK", Row(log, "Origin").Value);
        Assert.Equal(("EFHK", "EFRO", "0:44", ""), (log.Header!.From, log.Header.To, log.Header.FlightTime, log.Header.Note));
        Assert.Equal("TEST422  ·  F18  ·  TST422", log.Header.Identity);
        Assert.Matches(@"^\d\d/\d\d/\d{4}, \d\d:\d\d$", Row(log, "Departed").Value);
        Assert.False(Directory.Exists(Path.Combine(_directory, "recordings")));
        log.Close();
        var next = Create();
        Assert.Equal("0:44", Row(next, "Flight time").Value);
        Assert.Equal("Test Pilot", Row(next, "Commander").Value);
    }

    [Fact]
    public void CopiesOneFieldOrAll()
    {
        var log = Create();
        FlyAWholeFlight(log);
        log.Open();
        Row(log, "Callsign").CopyCommand.Execute(null);
        Assert.Equal("TEST422", _copied[^1]);
        Assert.True(Row(log, "Callsign").IsCopied);
        Row(log, "CID").CopyCommand.Execute(null);
        Assert.False(Row(log, "Callsign").IsCopied);
        log.CopyAllCommand.Execute(null);
        Assert.Contains("Flight time: 0:44", _copied[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void RecordsFromTaxiToParking()
    {
        _settings.RecordFlights = true;
        var log = Create();
        Fly(log, 1, 0, true);
        Assert.False(log.IsRecording);
        Fly(log, 2, 15, true);
        Assert.True(log.IsRecording);
        Fly(log, 5, 300, false);
        log.NoteWarning("Border", "RUSSIAN BORDER IN 0:50");
        log.NoteWarning("Border", "RUSSIAN BORDER IN 0:49");
        Fly(log, 1, 15, true);
        Fly(log, 3, 0, true);
        Assert.False(log.IsRecording);
        log.Close();
        var file = Assert.Single(Directory.GetFiles(Path.Combine(_directory, "recordings")));
        Assert.Equal(Path.GetFileName(file), log.Items[0].Flight.RecordingFile);
        using var archive = System.IO.Compression.ZipFile.OpenRead(file);
        using var reader = new StreamReader(archive.Entries[0].Open());
        var text = reader.ReadToEnd();
        Assert.Contains("Event=TakenOff|1|", text, StringComparison.Ordinal);
        Assert.Contains("Event=Landed|1|", text, StringComparison.Ordinal);
        Assert.Single(text.Split('\n'), line => line.Contains("RUSSIAN BORDER", StringComparison.Ordinal));
    }

    [Fact]
    public void ExplainsWhatIsMissing()
    {
        var header = FlightReport.Header(new FlightRecord { StartedInAir = true, IsFinished = true, LastSeenUtc = _start }, inUtc: true);
        Assert.Equal("--:--", header.FromTime);
        Assert.Contains("started in the air", header.Note, StringComparison.Ordinal);
        Assert.Contains("before the landing", header.Note, StringComparison.Ordinal);
        Assert.Contains("No VATSIM flight plan", header.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void NothingHappensWhenBothAreOff()
    {
        _settings.FlightReports = false;
        var log = Create();
        FlyAWholeFlight(log);
        log.Close();
        Assert.True(log.HasNoFlights);
        Assert.False(log.IsReportReady);
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public void ARefuelingCountsForOneFlightOnly()
    {
        var log = Create();
        Fly(log, 1, 15, true);
        Fly(log, 5, 300, false);
        log.NoteFuel("A", isTanker: false, 400);
        log.NoteFuel("A", isTanker: false, 900);
        Fly(log, 1, 15, true);
        Fly(log, 12, 0, true);
        Fly(log, 1, 15, true);
        Fly(log, 5, 300, false);
        log.NoteFuel("A", isTanker: false, 900);
        Assert.Equal(2, log.Items.Count);
        Assert.Equal(900, log.Items[1].Flight.ReceivedKg);
        Assert.Equal(0, log.Items[0].Flight.ReceivedKg);
        log.Selected = log.Items[1];
        Assert.Equal("900 KG", Row(log, "Fuel received").Value);
    }

    [Theory]
    [InlineData("1000001", null, "TEST2")]
    [InlineData(null, "test1", "TEST1")]
    [InlineData("5", "TEST1", null)]
    [InlineData(null, null, null)]
    public async Task FindsTheOwnFlightPlan(string? cid, string? callsign, string? expected)
    {
        const string feed = """
            {"pilots":[
              {"cid":1000000,"name":"One","callsign":"TEST1","flight_plan":null},
              {"cid":1000001,"name":"Two","callsign":"TEST2","flight_plan":{"flight_rules":"I","aircraft":"F18/M","aircraft_short":"F18","departure":"EFHK","arrival":"EFRO","altitude":"35000","remarks":"REG/T2","route":"DCT"}}
            ]}
            """;
        var plan = await VatsimFlightPlanService.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(feed)), cid, callsign, CancellationToken.None);
        Assert.Equal(expected, plan?.Callsign);
        if (expected == "TEST2") Assert.Equal(("IFR", "EFRO", "F18"), (plan!.FlightRules, plan.Destination, plan.AircraftType));
        if (expected == "TEST1") Assert.Equal(string.Empty, plan!.Origin);
    }
}
