using System.IO;
using System.IO.Compression;
using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class TacviewRecordingTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"vtsd-tacview-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private static OwnshipState Own(double second, double? pitch = 2, double? bank = -30) =>
        new("OWN", 60 + second / 1000, 25, 10000, 45, 300, Start.AddSeconds(second), PitchDeg: pitch, BankDeg: bank);

    private static TrafficContactState Contact(string id, double second, double latitude, string? callsign = null, double? bank = null, long generation = 0) =>
        new(id, callsign, latitude, 25, 20000, 90, 250, Start.AddSeconds(second), Generation: generation, AircraftType: "F18", PitchDeg: bank is null ? null : 1, BankDeg: bank);

    private static string[] Lines(StringWriter output) => output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void ConfirmedSimulatorCopyLeavesRecordingImmediatelyAndCanReturnAfterDisconnect()
    {
        var repository = new TrafficRepository();
        var fusion = new TrafficFusion();
        var output = new StringWriter();
        var writer = new TacviewWriter(output, "0.17.0", Start);
        var settings = new TacticalDisplaySettings();
        var classification = new ClassificationConfig();

        void Sample(int second, bool connected)
        {
            var own = Own(second);
            var copy = Contact("sim", second, 60.1);
            var wingman = Contact("wing", second, 60.101);
            var peer = new TacticalPeer("peer", "HN422", "F18", new HashSet<string>(),
                new Dictionary<string, string>(), new TacticalTelemetry(second, own.Timestamp, 60.1, 25, 20000, 90, 90, 250), TimeSpan.Zero);
            var snapshot = new TrafficSnapshot(own, [copy, wingman], own.Timestamp);
            var fused = fusion.Fuse(snapshot, connected ? [peer] : []);
            repository.ApplySnapshot(fused.ApplyTo(snapshot), classification, settings);
            writer.Write(own, "OWN", "F18", null, repository.Contacts.Select(t => t.Current).ToArray(),
                _ => TargetCategory.Unknown, own.Timestamp);
        }

        Sample(1, true);
        Sample(2, true);
        Assert.Equal(3, repository.Contacts.Count);
        Sample(3, true);
        Assert.Equal(2, repository.Contacts.Count);
        Assert.Contains(repository.Contacts, t => t.Current.Id == "wing");
        Assert.Contains(repository.Contacts, t => t.Current.Id == "tactical:peer");
        Assert.Contains("0,Event=LeftArea|2|", Lines(output));
        Assert.Contains("-2", Lines(output));

        Sample(4, false);
        Assert.Equal(2, repository.Contacts.Count);
        Assert.Contains(repository.Contacts, t => t.Current.Id == "sim");
    }

    [Fact]
    public void WritesTheHeaderAndTheOwnAircraft()
    {
        var output = new StringWriter();
        new TacviewWriter(output, "0.17.0", Start).Write(Own(1), "HN422", "F18", 2500, [], _ => TargetCategory.Unknown, Start.AddSeconds(1));
        var lines = Lines(output);
        Assert.Equal("FileType=text/acmi/tacview", lines[0]);
        Assert.Equal("FileVersion=2.2", lines[1]);
        Assert.Contains("0,ReferenceTime=2026-12-21T12:00:00.000Z", lines);
        Assert.Contains("#1", lines);
        Assert.Contains("1,T=25|60.001|3048|-30|2|45,Type=Air+FixedWing,Name=F18,CallSign=HN422,Color=Blue,FuelWeight=2500", lines);
    }

    [Fact]
    public void WritesAirspeedMachGForceAndAngleOfAttackOfTheOwnAircraft()
    {
        var output = new StringWriter();
        var writer = new TacviewWriter(output, "x", Start);
        writer.Write(Own(1) with { IndicatedAirspeedKt = 350, Mach = 0.8512, GForce = 4.257, AngleOfAttackDeg = 8.24 }, "A", null, null, [], _ => TargetCategory.Unknown, Start.AddSeconds(1));
        // Standing still, the airflow says nothing.
        writer.Write(Own(2) with { IndicatedAirspeedKt = 0, Mach = double.NaN, GForce = 1, AngleOfAttackDeg = 90 }, "A", null, null, [], _ => TargetCategory.Unknown, Start.AddSeconds(2));
        Assert.Contains(Lines(output), line => line.StartsWith("1,T=25|60.001|3048|-30|2|45,IAS=180.1,Mach=0.851,VerticalGForce=4.26,AOA=8.2,Type", StringComparison.Ordinal));
        Assert.Contains("1,T=25|60.002|3048|-30|2|45,IAS=0,VerticalGForce=1", Lines(output));
        // The replay reads past them.
        Assert.Equal(2, TacviewReader.Read(new StringReader(output.ToString())).EndSecond);
    }

    [Theory]
    [InlineData(TargetCategory.Friend, "Blue")]
    [InlineData(TargetCategory.Enemy, "Red")]
    [InlineData(TargetCategory.Package, "Green")]
    [InlineData(TargetCategory.Support, "Orange")]
    [InlineData(TargetCategory.Unknown, "Violet")]
    public void EachSymbolHasAColorThatTacviewKnows(TargetCategory category, string color)
    {
        var output = new StringWriter();
        new TacviewWriter(output, "x", Start).Write(Own(1), "A", null, null, [Contact("7", 1, 61)], _ => category, Start.AddSeconds(1));
        Assert.EndsWith($",Color={color}", Lines(output).Single(line => line.StartsWith("2,T", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutBankTacviewGetsTheHeading()
    {
        var output = new StringWriter();
        new TacviewWriter(output, "x", Start).Write(Own(1, null, null), "A", null, null, [Contact("7", 1, 61, "BAW1", 15)], _ => TargetCategory.Enemy, Start.AddSeconds(1));
        Assert.Contains(Lines(output), line => line.StartsWith("1,T=25|60.001|3048,HDG=45,", StringComparison.Ordinal));
        Assert.Contains(Lines(output), line => line.StartsWith("2,T=25|61|6096|15|1|90,", StringComparison.Ordinal) && line.EndsWith("CallSign=BAW1,Color=Red", StringComparison.Ordinal));
    }

    [Fact]
    public void CloseAircraftAreWrittenMoreOften()
    {
        var output = new StringWriter();
        var writer = new TacviewWriter(output, "x", Start);
        for (var i = 0; i < 25; i++)
            writer.Write(Own(i / 5.0), "A", null, null, [Contact("near", i / 5.0, 60 + 9.5 / 60), Contact("far", i / 5.0, 60 + 10.5 / 60)], _ => TargetCategory.Unknown, Start.AddSeconds(i / 5.0));
        Assert.Equal(25, Lines(output).Count(line => line.StartsWith("2,T", StringComparison.Ordinal)));
        Assert.Equal(5, Lines(output).Count(line => line.StartsWith("3,T", StringComparison.Ordinal)));
        // Names are written once, because they do not change.
        Assert.Equal(3, Lines(output).Count(line => line.Contains("CallSign", StringComparison.Ordinal)));
    }

    [Fact]
    public void AnAircraftThatLeavesOrIsReplacedGetsANewNumber()
    {
        var output = new StringWriter();
        var writer = new TacviewWriter(output, "x", Start);
        writer.Write(Own(0), "A", null, null, [Contact("7", 0, 61)], _ => TargetCategory.Unknown, Start);
        writer.Write(Own(1), "A", null, null, [Contact("7", 1, 65, generation: 1)], _ => TargetCategory.Unknown, Start.AddSeconds(1));
        writer.Write(Own(2), "A", null, null, [], _ => TargetCategory.Unknown, Start.AddSeconds(2));
        var lines = Lines(output);
        Assert.Contains("-2", lines);
        Assert.Contains(lines, line => line.StartsWith("3,T=25|65", StringComparison.Ordinal));
        Assert.Contains("0,Event=LeftArea|3|", lines);
        Assert.Equal("-3", lines[^1]);
    }

    [Fact]
    public void TimeNeverGoesBackAndTextCannotBreakTheFormat()
    {
        var output = new StringWriter();
        var writer = new TacviewWriter(output, "x", Start);
        writer.Write(Own(5), "A,B|C\n#99", null, null, [], _ => TargetCategory.Unknown, Start.AddSeconds(5));
        writer.Write(Own(5.5), "A,B|C\n#99", null, null, [Contact("7", 2, 61)], _ => TargetCategory.Unknown, Start.AddSeconds(5.5));
        writer.WriteEvent("Message", "ADIZ, 5 NM|x", Start.AddSeconds(4));
        var frames = Lines(output).Where(line => line[0] == '#').Select(line => double.Parse(line[1..], System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(frames.Order(), frames);
        Assert.Contains(Lines(output), line => line.Contains("CallSign=A B C #99,", StringComparison.Ordinal));
        Assert.Equal("0,Event=Message|1|ADIZ  5 NM x", Lines(output)[^1]);
    }

    [Fact]
    public async Task TheFileIsCompressedAtTheEnd()
    {
        var recorder = new FlightRecorder(_directory, "x");
        recorder.Start(Start);
        recorder.Write(Own(1), "A", null, null, [], _ => TargetCategory.Unknown, Start.AddSeconds(1));
        var name = recorder.FileName;
        await recorder.StopAsync(keep: true);
        Assert.False(recorder.IsRecording);
        var file = Assert.Single(Directory.GetFiles(_directory));
        Assert.Equal(name, Path.GetFileName(file));
        using var archive = ZipFile.OpenRead(file);
        using var reader = new StreamReader(Assert.Single(archive.Entries).Open());
        Assert.StartsWith("FileType=text/acmi/tacview\nFileVersion=2.2\n", await reader.ReadToEndAsync());
        Assert.EndsWith(".txt.acmi", archive.Entries[0].Name);
    }

    [Fact]
    public async Task ATaxiWithoutAFlightIsNotKept()
    {
        var recorder = new FlightRecorder(_directory, "x");
        recorder.Start(Start);
        await recorder.StopAsync(keep: false);
        Assert.Empty(Directory.GetFiles(_directory));
    }
}
