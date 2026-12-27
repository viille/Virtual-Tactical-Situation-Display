using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using TacticalDisplay.App.Data;
using TacticalDisplay.App.Services;
using TacticalDisplay.App.Storage;
using TacticalDisplay.App.TacticalLink;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.ViewModels;

public sealed partial class MainViewModel
{
    private readonly VatsimFlightPlanService _flightPlans = new();
    private readonly Dictionary<string, AarOperationPhase> _notedPhases = new(StringComparer.Ordinal);

    /// <summary>Knows whether the aircraft flies, also when the flight report is off.</summary>
    private readonly FlightTracker _flightState = new();

    public FlightLogViewModel Flights { get; }

    private FlightLogViewModel CreateFlightLog() => new(Settings, new FlightLogStore(AppDataPaths.FlightLogFilePath), AppDataPaths.RecordingsDirectory,
        AppVersionText, FindOwnPlanAsync, _atcService.GetCatalogAsync, text => Clipboard.SetDataObject(text, copy: true), SaveSettings, _runCts.Token);

    private Task<VatsimFlightPlan?> FindOwnPlanAsync(CancellationToken token)
    {
        var cid = _auth.State.User?.VatsimCid;
        return string.IsNullOrWhiteSpace(cid) && string.IsNullOrWhiteSpace(Settings.OwnCallsign)
            ? Task.FromResult<VatsimFlightPlan?>(null)
            : _flightPlans.FindAsync(Settings.VatsimDataFeedUrl, cid, Settings.OwnCallsign, token);
    }

    private void UpdateFlightLog(OwnshipState own)
    {
        // The made-up traffic and a replay are not a flight.
        if (!DataSourceModes.UsesSimulatorConnection(SourceMode)) return;
        var now = DateTimeOffset.UtcNow;
        // The next flight needs its own clearance.
        if (_flightState.Update(own, null, null, now) is FlightEvent.Finished or FlightEvent.Lost) HasAdizClearance = false;
        NoteRefueling();
        Flights.Update(own, () => Sample(own, now), now);
    }

    private FlightSample Sample(OwnshipState own, DateTimeOffset now)
    {
        // The targets on the scope have the names and symbols that the user gave.
        var shown = Picture?.Targets.ToDictionary(target => target.Id, StringComparer.OrdinalIgnoreCase) ?? [];
        var tracked = _repository.Contacts.ToDictionary(contact => contact.Current.Id, StringComparer.OrdinalIgnoreCase);
        var contacts = tracked.Values.Select(contact => shown.TryGetValue(contact.Current.Id, out var target) && !string.IsNullOrWhiteSpace(target.DisplayName)
            ? contact.Current with { Callsign = target.DisplayName } : contact.Current).ToArray();
        var plan = Flights.Items.FirstOrDefault()?.Flight is { IsFinished: false } flight ? flight.Plan : null;
        return new FlightSample(own, (_feed as IOwnFuelSource)?.ReadOwnFuel()?.CurrentFuelKg, AreaMonitor.FindArea(own, Airspaces, now),
            plan?.Callsign ?? _tacticalLink.LocalCallsign ?? Settings.OwnCallsign ?? string.Empty, _tacticalLink.LocalAircraftType ?? plan?.AircraftType,
            contacts, id => shown.TryGetValue(id, out var target) && target.Category != TargetCategory.Stale ? target.Category
                : tracked.TryGetValue(id, out var contact) ? contact.Category : TargetCategory.Unknown);
    }

    private void NoteRefueling()
    {
        var isTanker = _aarClient.IsTankerJoined;
        foreach (var operation in _aarClient.State.Operations.Values)
        {
            Flights.NoteFuel(operation.OperationId, isTanker, isTanker ? operation.TransferredKg : _aarFuelTransferCoordinator.GetWatermark(operation.OperationId));
            if (_notedPhases.TryGetValue(operation.OperationId, out var phase) && phase == operation.Phase) continue;
            _notedPhases[operation.OperationId] = operation.Phase;
            var text = operation.Phase switch
            {
                AarOperationPhase.Accepted => "AAR: accepted",
                AarOperationPhase.Astern => "AAR: cleared astern",
                AarOperationPhase.ClearedContact => "AAR: cleared contact",
                AarOperationPhase.Contact => "AAR: contact",
                AarOperationPhase.Refueling => "AAR: fuel flowing",
                AarOperationPhase.Suspended => "AAR: fuel interrupted",
                AarOperationPhase.Disconnecting => "AAR: disconnect",
                AarOperationPhase.Complete => "AAR: complete",
                AarOperationPhase.Breakaway => "AAR: BREAKAWAY",
                AarOperationPhase.Failed => "AAR: failed",
                AarOperationPhase.Cancelled => "AAR: cancelled",
                _ => string.Empty
            };
            if (text.Length > 0) Flights.Note(operation.Phase is AarOperationPhase.Contact or AarOperationPhase.Breakaway ? "Bookmark" : "Message", text);
        }
    }
}
