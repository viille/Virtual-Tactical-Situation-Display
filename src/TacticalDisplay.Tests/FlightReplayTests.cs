using System.IO;
using System.IO.Compression;
using TacticalDisplay.App.Data;
using TacticalDisplay.App.ViewModels;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class FlightReplayTests : IDisposable
{
    private static readonly DateTimeOffset _start = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"vtsd-replay-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    /// <summary>Two minutes to the north at 300 kt. A friend stays for the first minute, and an enemy flies east.</summary>
    internal static string Record()
    {
        var output = new StringWriter();
        var writer = new TacviewWriter(output, "0.17.0", _start);
        for (var tenth = 0; tenth <= 1200; tenth += 2)
        {
            var second = tenth / 10.0;
            var now = _start.AddSeconds(second);
            var own = new OwnshipState("OWN", 60 + second * 300 / 3600 / 60, 25, 10000 + second * 10, 350 + second / 6 >= 360 ? second / 6 - 10 : 350 + second / 6, 300, now, 9.5, PitchDeg: 2, BankDeg: 20);
            var contacts = new List<TrafficContactState> { new("7", "BAW1", 61, 25 + second / 1000, 20000, 90, 100, now, AircraftType: "A320") };
            if (second <= 60) contacts.Add(new TrafficContactState("8", "HAWK2", 60.5, 25, 20000, null, 0, now));
            writer.Write(own, "TEST1", "F18", 3000, contacts, id => id == "7" ? TargetCategory.Enemy : TargetCategory.Friend, now);
            if (tenth == 300) writer.WriteEvent("Bookmark", "AAR: contact", now);
            if (tenth == 900) writer.WriteEvent("Message", "ADIZ - TURN AWAY", now);
        }

        return output.ToString();
    }

    private static FlightReplay Read() => TacviewReader.Read(new StringReader(Record()));

    [Fact]
    public void GivesBackWhatWasRecorded()
    {
        var replay = Read();
        Assert.Equal((_start, 0, 120), (replay.Start, replay.FirstSecond, replay.EndSecond));
        var snapshot = replay.GetSnapshot(30.1, 5);
        var own = snapshot.Ownship;
        Assert.Equal(60 + 30.1 * 300 / 3600 / 60, own.LatitudeDeg, 4);
        Assert.Equal(10301, own.AltitudeFt, 0);
        Assert.Equal(355, own.HeadingDeg, 0);
        Assert.InRange(own.SpeedKt!.Value, 298, 302);
        Assert.InRange(Math.Abs(GeoMath.SignedRelativeBearingDeg(0, own.GroundTrackDeg!.Value)), 0, 1);
        Assert.Equal((9.5, 5L, _start.AddSeconds(30.1)), (own.MagneticVariationDeg!.Value, own.SessionGeneration, own.Timestamp));
        Assert.Equal(2, snapshot.Contacts.Count);
        var enemy = snapshot.Contacts.Single(contact => contact.Callsign == "BAW1");
        Assert.Equal(("A320", 90.0), (enemy.AircraftType, enemy.HeadingDeg!.Value));
        Assert.InRange(enemy.SpeedKt!.Value, 95, 115);
        Assert.Equal(ManualAffiliation.Enemy, replay.Marks[enemy.Id]);
        Assert.Contains(ManualAffiliation.Friendly, replay.Marks.Values);
        Assert.Equal([(30.0, "AAR: contact", true), (90.0, "ADIZ - TURN AWAY", false)], replay.Events.Select(note => (note.Second, note.Text, note.IsImportant)));
    }

    [Fact]
    public void AnAircraftLeavesWhenItLeftInTheFlight() => Assert.Equal("BAW1", Assert.Single(Read().GetSnapshot(100, 1).Contacts).Callsign);

    [Fact]
    public void TheHeadingTurnsThroughNorthTheShortWay()
    {
        var replay = Read();
        for (var second = 55.0; second < 65; second += 0.05) Assert.InRange(Math.Abs(GeoMath.SignedRelativeBearingDeg(0, replay.GetSnapshot(second, 1).Ownship.HeadingDeg)), 0, 1.2);
    }

    [Fact]
    public void AfterALongGapThePositionIsShownAsOld()
    {
        const string text = "FileType=text/acmi/tacview\nFileVersion=2.2\n0,ReferenceTime=2026-12-21T12:00:00Z\n0,DataRecorder=VTSD 1\n#0\n1,T=25|60|1000\n#1\n1,T=25|60.01|1000\n#60\n1,T=25|61|1000\n";
        var snapshot = TacviewReader.Read(new StringReader(text)).GetSnapshot(30, 1);
        Assert.Equal((60.01, _start.AddSeconds(1), _start.AddSeconds(30)), (snapshot.Ownship.LatitudeDeg, snapshot.Ownship.Timestamp, snapshot.Timestamp));
    }

    [Theory]
    [InlineData("hello", "not a Tacview file")]
    [InlineData("FileType=text/acmi/tacview\n0,ReferenceTime=2026-12-21T12:00:00Z\n0,DataRecorder=Another\n1,T=1|2|3\n", "only its own")]
    [InlineData("FileType=text/acmi/tacview\n0,ReferenceTime=2026-12-21T12:00:00Z\n0,DataRecorder=VTSD 1\n1,T=a|b\n", "empty")]
    public void SaysWhyAFileCannotBeReplayed(string text, string reason) =>
        Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => TacviewReader.Read(new StringReader(text))).Message, StringComparison.Ordinal);

    [Fact]
    public void ReadsCompressedAndPlainFiles()
    {
        Directory.CreateDirectory(_directory);
        var plain = Path.Combine(_directory, "a.txt.acmi");
        File.WriteAllText(plain, Record(), new System.Text.UTF8Encoding(true));
        var compressed = Path.Combine(_directory, "a.zip.acmi");
        using (var archive = ZipFile.Open(compressed, ZipArchiveMode.Create)) archive.CreateEntryFromFile(plain, "a.txt.acmi");
        Assert.Equal(120, TacviewReader.ReadFile(plain).EndSecond);
        Assert.Equal(120, TacviewReader.ReadFile(compressed).EndSecond);
    }

    [Fact]
    public void TheFeedPlaysPausesAndStopsAtTheEnd()
    {
        var feed = new ReplayFeed(Read(), () => 60);
        Assert.Equal(_start.AddSeconds(1), Assert.Single(feed.Step(TimeSpan.FromSeconds(1), false)).Timestamp);
        feed.Speed = 8;
        Assert.Equal(_start.AddSeconds(9), Assert.Single(feed.Step(TimeSpan.FromSeconds(1), false)).Timestamp);
        feed.SetPlaying(false);
        Assert.Empty(feed.Step(TimeSpan.FromSeconds(1), false));
        // Now and then the same moment again, so that the display does not take the pause for a lost connection.
        Assert.Equal(_start.AddSeconds(9), Assert.Single(feed.Step(TimeSpan.FromSeconds(1), true)).Timestamp);
        feed.SetPlaying(true);
        feed.Step(TimeSpan.FromSeconds(100), false);
        Assert.Equal((120.0, false), (feed.Position, feed.IsPlaying));
        feed.SetPlaying(true);
        Assert.Equal(0, feed.Position);
    }

    [Fact]
    public void AfterAJumpTheTrailsAreThereAtOnce()
    {
        var settings = new TacticalDisplaySettings { TrailLengthSeconds = 40 };
        var feed = new ReplayFeed(Read(), () => settings.TrailLengthSeconds);
        var repository = new TrafficRepository();
        repository.ApplySnapshot(feed.Step(TimeSpan.FromSeconds(1), false)[0], new ClassificationConfig(), settings);
        foreach (var target in (double[])[100, 50])
        {
            feed.Seek(target);
            foreach (var snapshot in feed.Step(TimeSpan.Zero, false)) repository.ApplySnapshot(snapshot, new ClassificationConfig(), settings);
            Assert.Equal(_start.AddSeconds(target), repository.Ownship!.Timestamp);
            var history = repository.Contacts.Single(contact => contact.Current.Callsign == "BAW1").History;
            Assert.InRange((history[^1].Timestamp - history[0].Timestamp).TotalSeconds, 35, 41);
            Assert.Null(repository.BuildPicture(settings).OutdatedText);
        }
    }

    [Fact]
    public async Task TheControlsStepThroughTheEvents()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "a.txt.acmi");
        File.WriteAllText(path, Record());
        string? obstacle = "You are flying.";
        ReplayViewModel replay = null!;
        replay = new ReplayViewModel(new TacticalDisplaySettings { FlightReportsInUtc = true }, () => obstacle, feed => { replay.SetFeed(feed); return Task.CompletedTask; });
        await replay.OpenAsync(path);
        Assert.Equal((false, "You are flying."), (replay.IsActive, replay.Message));

        obstacle = null;
        await replay.OpenAsync(path);
        Assert.Equal((true, ""), (replay.IsActive, replay.Message));
        Assert.True(replay.PlaysSound);
        Assert.Equal("12:00:00Z / 12:02:00Z", replay.TimeText);
        Assert.Equal([0.25, 0.75], replay.Marks.Select(mark => mark.Part));
        replay.NextCommand.Execute(null);
        Assert.Equal(25, replay.Position);
        replay.NextCommand.Execute(null);
        Assert.Equal(85, replay.Position);
        replay.NextCommand.Execute(null);
        Assert.Equal(85, replay.Position);
        replay.PreviousCommand.Execute(null);
        Assert.Equal(25, replay.Position);
        replay.PreviousCommand.Execute(null);
        Assert.Equal(0, replay.Position);
        replay.Position = 92;
        Assert.Equal("12:01:30Z  ADIZ - TURN AWAY", replay.EventText);
        replay.SpeedCommand.Execute(null);
        Assert.Equal(("2x", false), (replay.SpeedText, replay.PlaysSound));
        await replay.ExitAsync();
        Assert.False(replay.IsActive);
        await replay.OpenAsync(Path.Combine(_directory, "gone.zip.acmi"));
        Assert.Contains("no longer", replay.Message, StringComparison.Ordinal);
    }
}
