using System.IO;
using TacticalDisplay.App.Data;
using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.ViewModels;

public sealed partial class MainViewModel
{
    private const string ReplayBanner = "REPLAY - NOT LIVE";
    private Dictionary<string, ManualTargetMetadata>? _liveTargetMetadata;

    public ReplayViewModel Replay { get; }
    public bool IsReplay => Replay is { IsActive: true };
    public bool ShowsBanner => IsDemo || IsReplay;

    /// <summary>What is shown now. A replay is not saved as the source, so the next start is live again.</summary>
    private string SourceMode => IsReplay ? DataSourceModes.Replay : Settings.DataSourceMode;
    /// <summary>For what concerns other pilots. The aircraft of a replay is not flying now.</summary>
    private OwnshipState? LiveOwnship => IsReplay ? null : _repository.Ownship;

    private ReplayViewModel CreateReplay() => new(Settings, GetReplayObstacle, feed => SwitchDataSourceAsync(Settings.DataSourceMode, forceRestart: true, feed));

    private string? GetReplayObstacle() =>
        !CanSwitchAirRefueling ? "Leave tanker mode or end the refueling first." :
        DataSourceModes.UsesSimulatorConnection(SourceMode) && SimConnected && (_flightState.IsAirborne || _latestOwnship?.IsOnGround == false) ? "You are flying. Open the replay after you have landed." :
        null;

    public Task OpenSelectedRecordingAsync()
    {
        var path = Path.Combine(AppDataPaths.RecordingsDirectory, Path.GetFileName(Flights.Selected?.Flight.RecordingFile ?? string.Empty));
        // It is compressed only after the flight.
        var text = path.Replace(".zip.acmi", ".txt.acmi", StringComparison.Ordinal);
        return Replay.OpenAsync(!File.Exists(path) && File.Exists(text) ? text : path);
    }

    /// <summary>The marks of a replay come from the recording. The ones of the user stay as they are.</summary>
    private void SetReplay(ReplayFeed? feed)
    {
        if (feed is not null)
        {
            _liveTargetMetadata ??= _manualTargetMetadata;
            _manualTargetMetadata = feed.Replay.Marks.ToDictionary(mark => mark.Key, mark => new ManualTargetMetadata { Id = mark.Key, Affiliation = mark.Value }, StringComparer.OrdinalIgnoreCase);
        }
        else if (_liveTargetMetadata is { } live)
        {
            (_manualTargetMetadata, _liveTargetMetadata) = (live, null);
        }

        Replay.SetFeed(feed);
        Raise(nameof(IsReplay));
        Raise(nameof(ManualTargetMetadata));
        Raise(nameof(AarTracks));
        Raise(nameof(AarJoinPoint));
    }

    // The bookings and the open ATC of today have nothing to do with a recorded flight.
    private IReadOnlyList<AirspaceArea> SelectAirspaces(IReadOnlyList<AirspaceArea> loaded) =>
        IsReplay ? loaded.Select(area => AdizAirspace.IsAdiz(area) || AdizAirspace.IsForbidden(area) ? area : area with
        {
            IsActive = false,
            IsUpcoming = false,
            Reservations = null,
            ReservationStartUtc = null,
            ReservationEndUtc = null,
            ActiveLowerAltitudeFt = null,
            ActiveUpperAltitudeFt = null
        }).ToArray() :
        IsDemo ? DemoScenario.WithActiveTsa(loaded) : loaded;

    private IReadOnlyList<AtcSector> SelectAtc(IReadOnlyList<AtcSector> loaded) =>
        IsReplay ? [] : IsDemo ? DemoScenario.WithOpenAirport(loaded) : loaded;
}
