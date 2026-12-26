using System.Globalization;
using System.Text;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Services;

/// <summary>Writes a flight in the text format of Tacview (ACMI 2.2).</summary>
public sealed class TacviewWriter
{
    /// <summary>Tacview shows it as a comment. The replay needs it for magnetic headings.</summary>
    internal const string VariationText = "Magnetic variation ";
    private const int OwnId = 1;
    private const double MetersPerFoot = 0.3048;
    private const double MetersPerSecondPerKnot = 1852.0 / 3600;
    /// <summary>Below this, the airflow is too weak for a meaningful angle of attack.</summary>
    private const double AngleOfAttackMinKt = 40;
    /// <summary>Aircraft this close are recorded as often as the own one, for formation flying and refueling.</summary>
    private const double CloseNm = 10;
    private static readonly TimeSpan CloseInterval = TimeSpan.FromSeconds(0.18);
    private static readonly TimeSpan FarInterval = TimeSpan.FromSeconds(0.95);
    private static readonly TimeSpan FuelInterval = TimeSpan.FromSeconds(5);

    private readonly TextWriter _output;
    private readonly DateTimeOffset _start;
    private readonly Dictionary<string, Track> _tracks = new(StringComparer.OrdinalIgnoreCase);
    private int _nextId = OwnId + 1;
    private double _frame = -1;
    private DateTimeOffset _ownAt = DateTimeOffset.MinValue;
    private DateTimeOffset _fuelAt = DateTimeOffset.MinValue;
    private string _ownProperties = string.Empty;
    private bool _hasVariation;

    private sealed class Track(int id, long generation)
    {
        public int Id { get; } = id;
        public long Generation { get; } = generation;
        public DateTimeOffset WrittenAt { get; set; } = DateTimeOffset.MinValue;
        public string Properties { get; set; } = string.Empty;
    }

    public TacviewWriter(TextWriter output, string version, DateTimeOffset start)
    {
        (_output, _start) = (output, start);
        var time = start.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        Line("FileType=text/acmi/tacview");
        Line("FileVersion=2.2");
        Line($"0,ReferenceTime={time}");
        Line($"0,RecordingTime={time}");
        Line($"0,DataRecorder=VTSD {Clean(version)}");
        Line("0,DataSource=VTSD");
        Line("0,Title=VTSD flight");
    }

    /// <param name="category">The symbol of a contact, for its color.</param>
    public void Write(OwnshipState own, string callsign, string? aircraftType, double? fuelKg,
        IReadOnlyList<TrafficContactState> contacts, Func<string, TargetCategory> category, DateTimeOffset now)
    {
        if (!_hasVariation && own.MagneticVariationDeg is { } variation)
        {
            _hasVariation = true;
            Line($"0,Comments={VariationText}{Number(variation, 1)}");
        }

        var lines = new List<(DateTimeOffset Time, string Text)>();
        if (own.Timestamp - _ownAt >= CloseInterval)
        {
            _ownAt = own.Timestamp;
            var text = $"{OwnId},{Position(own.LongitudeDeg, own.LatitudeDeg, own.AltitudeFt, own.HeadingDeg, own.PitchDeg, own.BankDeg)}{FlightValues(own)}";
            var properties = Properties(callsign.Length > 0 ? callsign : "OWN", aircraftType, "Blue");
            if (properties != _ownProperties) text += _ownProperties = properties;
            if (fuelKg is { } fuel && now - _fuelAt >= FuelInterval)
            {
                _fuelAt = now;
                text += $",FuelWeight={Number(fuel, 0)}";
            }

            lines.Add((own.Timestamp, text));
        }

        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var contact in contacts)
        {
            present.Add(contact.Id);
            if (_tracks.TryGetValue(contact.Id, out var track) && track.Generation != contact.Generation)
            {
                lines.Add((now, $"-{track.Id:x}"));
                track = null;
            }

            if (track is null) _tracks[contact.Id] = track = new Track(_nextId++, contact.Generation);
            var isClose = GeoMath.DistanceNm(own.LatitudeDeg, own.LongitudeDeg, contact.LatitudeDeg, contact.LongitudeDeg) <= CloseNm;
            if (contact.Timestamp - track.WrittenAt < (isClose ? CloseInterval : FarInterval)) continue;
            track.WrittenAt = contact.Timestamp;
            var text = $"{track.Id:x},{Position(contact.LongitudeDeg, contact.LatitudeDeg, contact.AltitudeFt, contact.HeadingDeg, contact.PitchDeg, contact.BankDeg)}";
            var properties = Properties(contact.Callsign ?? contact.FlightLabel ?? contact.SimulatorId ?? contact.Id, contact.AircraftType, category(contact.Id) switch
            {
                TargetCategory.Friend or TargetCategory.Own => "Blue",
                TargetCategory.Enemy => "Red",
                TargetCategory.Package => "Green",
                TargetCategory.Support => "Orange",
                // Tacview has no grey or white.
                _ => "Violet"
            });
            if (properties != track.Properties) text += track.Properties = properties;
            lines.Add((contact.Timestamp, text));
        }

        foreach (var id in _tracks.Keys.Where(id => !present.Contains(id)).ToArray())
        {
            lines.Add((now, $"0,Event=LeftArea|{_tracks[id].Id:x}|"));
            lines.Add((now, $"-{_tracks[id].Id:x}"));
            _tracks.Remove(id);
        }

        // Each aircraft was measured at a time of its own.
        foreach (var (time, text) in lines.OrderBy(line => line.Time))
        {
            MoveTo(time < now ? time : now);
            Line(text);
        }
    }

    /// <param name="kind">Message, Bookmark, TakenOff, or Landed.</param>
    public void WriteEvent(string kind, string text, DateTimeOffset now)
    {
        MoveTo(now);
        Line($"0,Event={kind}|{OwnId}|{Clean(text)}");
    }

    private void MoveTo(DateTimeOffset time)
    {
        var frame = System.Math.Round(System.Math.Max(0, (time - _start).TotalSeconds), 2);
        if (frame <= _frame) return;
        _frame = frame;
        Line($"#{Number(frame, 2)}");
    }

    // Without bank and pitch, Tacview works them out from HDG and the flight path.
    private static string Position(double longitude, double latitude, double altitudeFt, double? heading, double? pitch, double? bank)
    {
        var place = $"T={Number(longitude, 7)}|{Number(latitude, 7)}|{Number(altitudeFt * MetersPerFoot, 2)}";
        return heading is not { } yaw ? place :
            pitch is { } up && bank is { } right ? $"{place}|{Number(right, 1)}|{Number(up, 1)}|{Number(yaw, 1)}" :
            $"{place},HDG={Number(yaw, 1)}";
    }

    private static string FlightValues(OwnshipState own) =>
        Value("IAS", own.IndicatedAirspeedKt * MetersPerSecondPerKnot, 1) +
        Value("Mach", own.Mach, 3) +
        Value("VerticalGForce", own.GForce, 2) +
        Value("AOA", own.IndicatedAirspeedKt >= AngleOfAttackMinKt ? own.AngleOfAttackDeg : null, 1);

    private static string Value(string name, double? value, int decimals) =>
        value is { } number && double.IsFinite(number) ? $",{name}={Number(number, decimals)}" : string.Empty;

    private static string Properties(string callsign, string? aircraftType, string color) =>
        $",Type=Air+FixedWing,Name={(string.IsNullOrWhiteSpace(aircraftType) ? "Unknown" : Clean(aircraftType))},CallSign={Clean(callsign)},Color={color}";

    private static string Number(double value, int decimals) => System.Math.Round(value, decimals).ToString("0.#######", CultureInfo.InvariantCulture);

    // A comma, a bar, a backslash, and a line break have a meaning of their own in the format.
    private static string Clean(string text)
    {
        var clean = new StringBuilder(text.Length);
        foreach (var character in text) clean.Append(character is ',' or '|' or '\\' || char.IsControl(character) ? ' ' : character);
        return clean.ToString().Trim();
    }

    private void Line(string text)
    {
        _output.Write(text);
        _output.Write('\n');
    }
}
