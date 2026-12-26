using System.Globalization;
using System.Text.RegularExpressions;
using TacticalDisplay.App.Commands;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App.ViewModels;

/// <summary>One value of the report. A click copies it.</summary>
public sealed class FlightReportRow(string name, string value, string note, Action<FlightReportRow> copy) : ViewModelBase
{
    private bool _isCopied;

    public string Name { get; } = name;
    public string Value { get; } = value;
    public string Note { get; } = note;
    public bool HasNote => Note.Length > 0;
    public bool HasValue => Value.Length > 0;
    public bool IsCopied => _isCopied;
    public string CopyName => $"{Name}: {Value}. Copy";
    public RelayCommand CopyCommand => new(() => copy(this));
    internal void SetCopied(bool isCopied)
    {
        _isCopied = isCopied;
        Raise(nameof(IsCopied));
    }
}

public sealed record FlightReportGroup(string Name, IReadOnlyList<FlightReportRow> Rows)
{
    public IReadOnlyList<FlightReportRow> KnownRows { get; } = Rows.Where(row => row.HasValue).ToArray();
    public bool IsEmpty => KnownRows.Count == 0;
}

/// <summary>The top of the report.</summary>
public sealed record FlightReportHeader(string Identity, string Date, string From, string To, string FromTime, string ToTime, string FlightTime, string Note)
{
    public bool HasNote => Note.Length > 0;
}

/// <summary>The texts of the flight report.</summary>
public static partial class FlightReport
{
    private const double PoundsPerKg = 2.2046226218;
    private const double MetersPerFoot = 0.3048;
    private const double KilometersPerNm = 1.852;

    [GeneratedRegex(@"\bREG/([A-Z0-9-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex Registration();

    public static string Date(FlightRecord flight, bool inUtc) => Zone(Start(flight), inUtc).ToString("d MMM yyyy  HH:mm", CultureInfo.InvariantCulture);

    public static string Route(FlightRecord flight)
    {
        var (from, to) = (Origin(flight), Destination(flight));
        return from.Length + to.Length > 0 ? $"{(from.Length > 0 ? from : "?")} → {(to.Length > 0 ? to : "?")}" : "Route not known";
    }

    public static FlightReportHeader Header(FlightRecord flight, bool inUtc)
    {
        static string OrDash(string text) => text.Length > 0 ? text : "––––";
        string Clock(DateTimeOffset? time) => time is { } known ? Zone(known, inUtc).ToString("HH:mm", CultureInfo.InvariantCulture) : "--:--";
        var landed = Measured(flight.Plan?.Destination, flight.LandingAirport, "landed at");
        var notes = new[]
        {
            flight.IsFinished ? string.Empty : "This flight is not finished yet.",
            flight.StartedInAir ? "VTSD was started in the air, so it does not know the takeoff." : string.Empty,
            flight.IsFinished && flight.LandingUtc is null ? "VTSD lost the simulator before the landing." : string.Empty,
            flight.Plan is null ? "No VATSIM flight plan was found." : landed.Length > 0 ? $"You landed at {flight.LandingAirport}." : string.Empty
        };
        return new(string.Join("  ·  ", new[] { flight.Plan?.Callsign, flight.Plan?.AircraftType, TailNumber(flight) }.Where(text => !string.IsNullOrEmpty(text))),
            Zone(Start(flight), inUtc).ToString("dddd d MMMM yyyy", CultureInfo.InvariantCulture) + (inUtc ? "  ·  UTC" : string.Empty),
            OrDash(Origin(flight)), OrDash(Destination(flight)), Clock(flight.TakeoffUtc), Clock(flight.LandingUtc),
            Duration(flight.LandingUtc - flight.TakeoffUtc), string.Join(" ", notes.Where(note => note.Length > 0)));
    }

    public static IReadOnlyList<FlightReportGroup> Build(FlightRecord flight, bool inUtc, bool inPounds, Action<FlightReportRow> copy)
    {
        var plan = flight.Plan;
        FlightReportRow Row(string name, string? value, string note = "") => new(name, value ?? string.Empty, note, copy);
        string Fuel(double? kg) => kg is not { } known ? string.Empty
            : $"{Math.Round(Math.Max(0, known) * (inPounds ? PoundsPerKg : 1)).ToString("0", CultureInfo.InvariantCulture)} {(inPounds ? "LB" : "KG")}";
        var hasRefueled = flight.GivenKg + flight.ReceivedKg >= 1;
        var times = new List<FlightReportRow>
        {
            Row("Departed", Time(flight.TakeoffUtc, inUtc)),
            Row("Arrived", Time(flight.LandingUtc, inUtc), flight.Landings > 1 ? $"Last of {flight.Landings} landings" : string.Empty),
            Row("Flight time", Duration(flight.LandingUtc - flight.TakeoffUtc)),
            Row("Off block", Time(flight.OffBlockUtc, inUtc)),
            Row("On block", Time(flight.OnBlockUtc, inUtc)),
            Row("Block time", Duration(flight.OnBlockUtc - flight.OffBlockUtc))
        };
        var measured = new List<FlightReportRow>
        {
            Row("Highest altitude", $"{Math.Round(flight.MaxAltitudeFt / 100) * 100:0} ft", $"{flight.MaxAltitudeFt * MetersPerFoot:0} m"),
            Row("Distance flown", $"{flight.DistanceNm.ToString("0", CultureInfo.InvariantCulture)} NM", $"{flight.DistanceNm * KilometersPerNm:0} km"),
            Row("Fuel used", Fuel(flight.FuelUsedKg), hasRefueled ? "without refueling" : string.Empty)
        };
        if (flight.GivenKg >= 1) measured.Add(Row("Fuel given", Fuel(flight.GivenKg)));
        if (flight.ReceivedKg >= 1) measured.Add(Row("Fuel received", Fuel(flight.ReceivedKg)));
        if (flight.AreaSeconds >= 1) measured.Add(Row("Time in TSA/TRA", Duration(TimeSpan.FromSeconds(flight.AreaSeconds)), string.Join(", ", flight.Areas)));
        return
        [
            new("Flight",
            [
                Row("Callsign", plan?.Callsign),
                Row("Aircraft", plan?.AircraftType),
                Row("Tail number", TailNumber(flight)),
                Row("Commander", plan?.Name),
                Row("CID", plan?.Cid)
            ]),
            new("Times", times),
            new("Route",
            [
                Row("Flight rules", plan?.FlightRules),
                Row("Origin", Origin(flight), Measured(plan?.Origin, flight.TakeoffAirport, "took off from")),
                Row("Destination", Destination(flight), Measured(plan?.Destination, flight.LandingAirport, "landed at")),
                Row("Route", plan?.Route),
                Row("Remarks", plan?.Remarks),
                Row("Altitude", plan?.Altitude)
            ]),
            new("Measured by VTSD", measured)
        ];
    }

    public static string Text(IEnumerable<FlightReportGroup> groups) => string.Join(Environment.NewLine,
        groups.SelectMany(group => group.Rows).Where(row => row.HasValue).Select(row => $"{row.Name}: {row.Value}"));

    private static string? TailNumber(FlightRecord flight) =>
        Registration().Match(flight.Plan?.Remarks ?? string.Empty) is { Success: true } tail ? tail.Groups[1].Value.ToUpperInvariant() : null;

    private static DateTimeOffset Start(FlightRecord flight) => flight.TakeoffUtc ?? flight.OffBlockUtc ?? flight.LandingUtc ?? flight.LastSeenUtc;
    private static DateTimeOffset Zone(DateTimeOffset time, bool inUtc) => inUtc ? time.ToUniversalTime() : time.ToLocalTime();

    private static string Origin(FlightRecord flight) => flight.Plan?.Origin is { Length: > 0 } planned ? planned : flight.TakeoffAirport;
    private static string Destination(FlightRecord flight) => flight.Plan?.Destination is { Length: > 0 } planned ? planned : flight.LandingAirport;

    private static string Measured(string? planned, string measured, string verb) => measured.Length == 0 ? string.Empty
        : string.IsNullOrEmpty(planned) ? "Nearest airport, no flight plan"
        : string.Equals(planned, measured, StringComparison.OrdinalIgnoreCase) ? string.Empty : $"From the flight plan. You {verb} {measured}";

    private static string Time(DateTimeOffset? time, bool inUtc) => time is not { } known ? string.Empty
        : Zone(known, inUtc).ToString("dd'/'MM'/'yyyy, HH:mm", CultureInfo.InvariantCulture);

    private static string Duration(TimeSpan? time) => time is not { } known || known < TimeSpan.Zero ? string.Empty
        : $"{(int)Math.Round(known.TotalMinutes) / 60}:{(int)Math.Round(known.TotalMinutes) % 60:00}";
}
