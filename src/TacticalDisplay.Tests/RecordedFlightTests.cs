using System.Globalization;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

/// <summary>Flies parts of real recordings again. TestData/flights/make-extract.py makes them, without callsigns, places, and dates.</summary>
public sealed class RecordedFlightTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    /// <summary>Two TacticalLink aircraft in formation turn by 58 degrees. MSFS drew a copy of each, and VTSD showed all four.</summary>
    [Fact]
    public void AFormationInATurnHasNoCopies()
    {
        var (frames, shown) = Fly("formation-turn.csv", groundTrackOfCopies: null);

        Assert.InRange(frames, 90, 110);
        // A pair needs three samples before its copy is taken away.
        Assert.Equal(0, shown[3..].Sum());
    }

    /// <summary>MSFS answered 0 for the ground track of other aircraft. With that, the recording shows the fault again, so the test above can find it.</summary>
    [Fact]
    public void TheRecordingShowsTheFaultWithTheOldGroundTrack()
    {
        var (frames, shown) = Fly("formation-turn.csv", groundTrackOfCopies: 0);

        Assert.True(shown.Count(copies => copies > 0) > frames / 2);
    }

    /// <returns>The number of simulator samples, and how many copies were shown at each.</returns>
    private static (int Frames, int[] Shown) Fly(string file, double? groundTrackOfCopies)
    {
        var samples = Read(file);
        var fusion = new TrafficFusion();
        var own = new OwnshipState("own", 1, 0, 15000, 0, 300, Start);
        var shown = new List<int>();
        foreach (var second in samples.Where(sample => sample.Aircraft.StartsWith("copy", StringComparison.Ordinal)).Select(sample => sample.Second).Distinct())
        {
            var latest = samples.Where(sample => sample.Second <= second).GroupBy(sample => sample.Aircraft).Select(group => group.Last()).ToArray();
            var copies = latest.Where(sample => sample.Aircraft.StartsWith("copy", StringComparison.Ordinal)).Select(sample => new TrafficContactState(
                sample.Aircraft, null, sample.Latitude, sample.Longitude, sample.AltitudeFt, sample.HeadingDeg, sample.Motion.SpeedKt, sample.Time,
                GroundTrackDeg: groundTrackOfCopies)).ToArray();
            var peers = latest.Where(sample => sample.Aircraft.StartsWith("link", StringComparison.Ordinal)).Select(sample => new TacticalPeer(
                sample.Aircraft, sample.Aircraft, null, new HashSet<string>(), new Dictionary<string, string>(),
                new TacticalTelemetry(1, sample.Time, sample.Latitude, sample.Longitude, sample.AltitudeFt, sample.HeadingDeg, sample.Motion.TrackDeg, sample.Motion.SpeedKt,
                    VelocityNorthMps: sample.Motion.NorthMps, VelocityEastMps: sample.Motion.EastMps), TimeSpan.Zero)).ToArray();
            var result = fusion.Fuse(new TrafficSnapshot(own, copies, Start.AddSeconds(second)), peers);
            shown.Add(result.Contacts.Count(contact => contact.Source == TrackSource.SimConnect));
        }

        return (shown.Count, [.. shown]);
    }

    private static Sample[] Read(string file)
    {
        var rows = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "TestData", "flights", file)).Skip(1).Select(line => line.Split(',')).Select(cells =>
        {
            double Number(int cell) => double.Parse(cells[cell], CultureInfo.InvariantCulture);
            return new Sample(Number(0), cells[1], Number(2), Number(3), Number(4), Number(5));
        }).ToArray();
        // The recording has no speeds, so they come from the way flown in about two seconds.
        foreach (var track in rows.GroupBy(row => row.Aircraft).Select(group => group.ToArray()))
            for (var index = 0; index < track.Length; index++)
            {
                var before = track.LastOrDefault(row => row.Second <= track[index].Second - 1) ?? track[0];
                var after = track.FirstOrDefault(row => row.Second >= track[index].Second + 1) ?? track[^1];
                var seconds = after.Second - before.Second;
                track[index].Motion = new((after.North - before.North) / seconds, (after.East - before.East) / seconds);
            }
        return rows;
    }

    private sealed record Motion(double NorthMps, double EastMps)
    {
        public double SpeedKt => Math.Sqrt(NorthMps * NorthMps + EastMps * EastMps) * 1.94384;
        public double TrackDeg => GeoMath.NormalizeDegrees(Math.Atan2(EastMps, NorthMps) * 180 / Math.PI);
    }

    private sealed record Sample(double Second, string Aircraft, double North, double East, double AltitudeFt, double HeadingDeg)
    {
        public Motion Motion { get; set; } = null!;
        public DateTimeOffset Time => Start.AddSeconds(Second);
        public double Latitude => North / 111_320;
        public double Longitude => East / 111_320;
    }
}
