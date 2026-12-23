using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.Data;

/// <summary>A VATSIM pilot near a target, offered when the user corrects its callsign.</summary>
public sealed record CallsignChoice(string Callsign, string? AircraftType, double DistanceNm);

/// <summary>Lets the user decide the callsign of a target.</summary>
public interface ICallsignCorrection
{
    /// <summary>The callsigns that the target can be given, nearest first. Empty when the target names itself.</summary>
    IReadOnlyList<CallsignChoice> GetCallsignChoices(string contactId);
    string? GetCorrectedCallsign(string contactId);
    /// <param name="callsign">Null returns the target to automatic callsigns.</param>
    void CorrectCallsign(string contactId, string? callsign);
}

/// <summary>Aircraft that another TacticalLink member has identified, as that member's simulator shows them.</summary>
public sealed record SharedCallsignReport(string SenderId, IReadOnlyList<VatsimPilotCandidate> Aircraft);

/// <summary>Exchanges identified aircraft with the other TacticalLink members nearby.</summary>
public interface ICallsignSharing
{
    IReadOnlyList<SharedCallsignReport> GetReports();
    /// <summary>Hands over the aircraft whose callsign is certain. Must return at once.</summary>
    void Offer(IReadOnlyList<TrafficContactState> identified);
}
