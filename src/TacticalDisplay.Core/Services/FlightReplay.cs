using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Services;

/// <summary>A recorded flight. It gives the picture at any moment, in the same form as a simulator does.</summary>
public sealed class FlightReplay
{
    /// <summary>In a longer gap nobody knows where the aircraft was.</summary>
    private const double MaxGapSeconds = 5;
    /// <summary>The recorded times are rounded to 0.01 s, so the speed needs a longer stretch than one sample.</summary>
    private const double SpeedWindowSeconds = 1;
    private readonly ReplayTrack _own;
    private readonly IReadOnlyList<ReplayTrack> _others;
    private readonly double? _magneticVariationDeg;

    internal FlightReplay(DateTimeOffset start, double endSecond, ReplayTrack own, IReadOnlyList<ReplayTrack> others, IReadOnlyList<ReplayEvent> events, double? magneticVariationDeg)
    {
        (Start, _own, _others, _magneticVariationDeg) = (start, own, others, magneticVariationDeg);
        FirstSecond = own.Samples[0].Second;
        EndSecond = System.Math.Max(endSecond, FirstSecond);
        Events = events.Where(note => note.Second >= FirstSecond).OrderBy(note => note.Second).ToArray();
    }

    public DateTimeOffset Start { get; }
    public double FirstSecond { get; }
    public double EndSecond { get; }
    public IReadOnlyList<ReplayEvent> Events { get; }

    /// <summary>The symbols that the aircraft had, by the same number as in the snapshots.</summary>
    public IReadOnlyDictionary<string, ManualAffiliation> Marks => _others.ToDictionary(track => track.Id, track => track.Color switch
    {
        "Blue" => ManualAffiliation.Friendly,
        "Red" => ManualAffiliation.Enemy,
        "Green" => ManualAffiliation.Package,
        "Orange" => ManualAffiliation.Support,
        _ => ManualAffiliation.Unknown
    });

    /// <param name="session">Another number makes the display forget what it knew, such as after a jump in time.</param>
    public TrafficSnapshot GetSnapshot(double second, long session)
    {
        second = System.Math.Clamp(second, FirstSecond, EndSecond);
        var own = Find(_own, second)!.Value;
        var contacts = new List<TrafficContactState>();
        foreach (var track in _others)
        {
            if (second > track.EndSecond || Find(track, second) is not { } place) continue;
            contacts.Add(new TrafficContactState(track.Id, track.Callsign, place.Sample.LatitudeDeg, place.Sample.LongitudeDeg, place.Sample.AltitudeFt,
                place.Sample.HeadingDeg, place.SpeedKt, At(place.Sample.Second), GroundTrackDeg: place.TrackDeg, AircraftType: track.AircraftType,
                PitchDeg: place.Sample.PitchDeg, BankDeg: place.Sample.BankDeg));
        }

        return new TrafficSnapshot(new OwnshipState("OWN", own.Sample.LatitudeDeg, own.Sample.LongitudeDeg, own.Sample.AltitudeFt,
            own.Sample.HeadingDeg ?? own.TrackDeg ?? 0, own.SpeedKt, At(own.Sample.Second), _magneticVariationDeg, own.TrackDeg, session,
            PitchDeg: own.Sample.PitchDeg, BankDeg: own.Sample.BankDeg), contacts, At(second));
    }

    private DateTimeOffset At(double second) => Start.AddSeconds(second);

    private static (ReplaySample Sample, double? SpeedKt, double? TrackDeg)? Find(ReplayTrack track, double second)
    {
        if (Interpolate(track.Samples, second) is not { } sample) return null;
        // Without new samples the aircraft stays at its last place with the old time, so that the display shows it as old.
        if (sample.Second < second) return (sample, null, null);
        var before = Interpolate(track.Samples, System.Math.Max(second - SpeedWindowSeconds, track.Samples[0].Second)) ?? sample;
        var after = Interpolate(track.Samples, second + SpeedWindowSeconds) ?? sample;
        var seconds = after.Second - before.Second;
        if (seconds is < 0.3 or > MaxGapSeconds * 2) return (sample, null, null);
        var speed = GeoMath.DistanceNm(before.LatitudeDeg, before.LongitudeDeg, after.LatitudeDeg, after.LongitudeDeg) / seconds * 3600;
        return (sample, speed, speed < 2 ? null : GeoMath.InitialBearingDeg(before.LatitudeDeg, before.LongitudeDeg, after.LatitudeDeg, after.LongitudeDeg));
    }

    private static ReplaySample? Interpolate(IReadOnlyList<ReplaySample> samples, double second)
    {
        if (samples.Count == 0 || second < samples[0].Second) return null;
        int low = 0, high = samples.Count - 1;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (samples[middle].Second <= second) low = middle;
            else high = middle - 1;
        }

        var from = samples[low];
        if (low == samples.Count - 1 || from.Second == second) return from;
        var to = samples[low + 1];
        if (to.Second - from.Second > MaxGapSeconds || System.Math.Abs(to.LongitudeDeg - from.LongitudeDeg) > 180) return from;
        var part = (second - from.Second) / (to.Second - from.Second);
        return new ReplaySample(second, Between(from.LatitudeDeg, to.LatitudeDeg), Between(from.LongitudeDeg, to.LongitudeDeg), Between(from.AltitudeFt, to.AltitudeFt),
            Turn(from.HeadingDeg, to.HeadingDeg) is { } heading ? GeoMath.NormalizeDegrees(heading) : null,
            Turn(from.PitchDeg, to.PitchDeg), Turn(from.BankDeg, to.BankDeg));

        double Between(double a, double b) => a + (b - a) * part;
        double? Turn(double? a, double? b) => a is { } start && b is { } end ? start + GeoMath.SignedRelativeBearingDeg(start, end) * part : a;
    }
}

internal readonly record struct ReplaySample(double Second, double LatitudeDeg, double LongitudeDeg, double AltitudeFt, double? HeadingDeg, double? PitchDeg, double? BankDeg);

internal sealed class ReplayTrack(string id)
{
    public string Id { get; } = id;
    public string? Callsign { get; set; }
    public string? AircraftType { get; set; }
    public string? Color { get; set; }
    public List<ReplaySample> Samples { get; } = [];
    /// <summary>When the aircraft left. It is infinite for one that stayed to the end.</summary>
    public double EndSecond { get; set; } = double.PositiveInfinity;
}
