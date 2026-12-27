namespace TacticalDisplay.Core.Models;

/// <summary>One flight of the user, for the flight report. Times are UTC, and unknown ones are null.</summary>
public sealed class FlightRecord
{
    public DateTimeOffset? OffBlockUtc { get; set; }
    public DateTimeOffset? TakeoffUtc { get; set; }
    public DateTimeOffset? LandingUtc { get; set; }
    public DateTimeOffset? OnBlockUtc { get; set; }
    /// <summary>VTSD was started, or lost the simulator, during the flight.</summary>
    public bool StartedInAir { get; set; }
    public bool IsFinished { get; set; }
    public int Landings { get; set; }

    public DateTimeOffset LastSeenUtc { get; set; }
    public double LastLatitudeDeg { get; set; }
    public double LastLongitudeDeg { get; set; }
    public double? TakeoffLatitudeDeg { get; set; }
    public double? TakeoffLongitudeDeg { get; set; }
    public string TakeoffAirport { get; set; } = string.Empty;
    public string LandingAirport { get; set; } = string.Empty;

    public double MaxAltitudeFt { get; set; }
    public double DistanceNm { get; set; }
    public double? FuelAtStartKg { get; set; }
    public double? FuelAtEndKg { get; set; }
    /// <summary>By refueling, in kilograms.</summary>
    public Dictionary<string, double> Given { get; set; } = [];
    public Dictionary<string, double> Received { get; set; } = [];
    public double AreaSeconds { get; set; }
    public List<string> Areas { get; set; } = [];

    public VatsimFlightPlan? Plan { get; set; }
    public string Nature { get; set; } = string.Empty;
    /// <summary>The Tacview recording, or empty.</summary>
    public string RecordingFile { get; set; } = string.Empty;

    /// <summary>Without what was given to and received from others. Null when the fuel is not known.</summary>
    public double? FuelUsedKg => FuelAtStartKg - FuelAtEndKg + ReceivedKg - GivenKg;
    public double GivenKg => Given.Values.Sum();
    public double ReceivedKg => Received.Values.Sum();
}

/// <summary>The user as VATSIM knows them, with the flight plan they have filed.</summary>
public sealed record VatsimFlightPlan(
    string Callsign,
    string Cid,
    string Name,
    string FlightRules,
    string Origin,
    string Destination,
    string Route,
    string Remarks,
    string Altitude,
    string AircraftType);
