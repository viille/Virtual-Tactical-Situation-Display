using System.Diagnostics;
using System.IO;
using TacticalDisplay.App.Commands;
using TacticalDisplay.App.Services;
using TacticalDisplay.App.Storage;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.ViewModels;

public sealed record FlightItem(FlightRecord Flight, string Date, string Route)
{
    public string Name => $"{Date} {Route}";
}

/// <summary>What the flight log needs to know at one moment.</summary>
public sealed record FlightSample(OwnshipState Own, double? FuelKg, string? Area, string Callsign, string? AircraftType,
    IReadOnlyList<TrafficContactState> Contacts, Func<string, TargetCategory> Category);

/// <summary>Follows the flights of the user for the report, and records them for Tacview.</summary>
public sealed class FlightLogViewModel : ViewModelBase
{
    private const double AtAirportNm = 5;
    private static readonly TimeSpan TrackInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SaveInterval = TimeSpan.FromMinutes(1);

    private readonly TacticalDisplaySettings _settings;
    private readonly FlightLogStore _store;
    private readonly FlightRecorder _recorder;
    private readonly string _recordings;
    private readonly Func<CancellationToken, Task<VatsimFlightPlan?>> _findPlan;
    private readonly Func<CancellationToken, Task<AtcSectorCatalog>> _airportData;
    private readonly Action<string> _copy;
    private readonly Action _saveSettings;
    private readonly CancellationToken _token;
    private readonly FlightTracker _tracker = new();
    private readonly List<FlightRecord> _flights;
    private DateTimeOffset _trackedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _savedAt = DateTimeOffset.MinValue;
    private Task _closing = Task.CompletedTask;
    private bool _hasRecordedFlight;
    private bool _hasRecordingFailed;
    private bool _isReportReady;
    private string _warning = string.Empty;
    private string _message = string.Empty;
    private IReadOnlyList<FlightItem> _items = [];
    private FlightItem? _selected;
    private IReadOnlyList<FlightReportGroup> _groups = [];

    public FlightLogViewModel(TacticalDisplaySettings settings, FlightLogStore store, string recordings, string version,
        Func<CancellationToken, Task<VatsimFlightPlan?>> findPlan, Func<CancellationToken, Task<AtcSectorCatalog>> airportData,
        Action<string> copy, Action saveSettings, CancellationToken token)
    {
        (_settings, _store, _recordings, _findPlan, _airportData, _copy, _saveSettings, _token) = (settings, store, recordings, findPlan, airportData, copy, saveSettings, token);
        _recorder = new FlightRecorder(recordings, version);
        _flights = store.Load();
        if (_flights.FirstOrDefault() is { } last) _tracker.Resume(last, DateTimeOffset.UtcNow);
        RefreshCommand = new RelayCommand(() => _ = RefreshPlanAsync(Selected?.Flight, isAsked: true));
        CopyAllCommand = new RelayCommand(CopyAll);
        OpenFolderCommand = new RelayCommand(OpenFolder);
        ShowFlights();
    }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand CopyAllCommand { get; }
    public RelayCommand OpenFolderCommand { get; }

    public IReadOnlyList<FlightItem> Items { get => _items; private set => SetField(ref _items, value); }
    public IReadOnlyList<FlightReportGroup> Groups { get => _groups; private set => SetField(ref _groups, value); }
    public FlightReportHeader? Header => _selected is null ? null : FlightReport.Header(_selected.Flight, InUtc);
    /// <summary>The flight and its times side by side, the route below them, and the measured values as tiles.</summary>
    public FlightReportGroup? FlightGroup => Groups.ElementAtOrDefault(0);
    public FlightReportGroup? TimesGroup => Groups.ElementAtOrDefault(1);
    public FlightReportGroup? RouteGroup => Groups.ElementAtOrDefault(2);
    public FlightReportGroup? MeasuredGroup => Groups.ElementAtOrDefault(3);
    public bool HasFlights => Items.Count > 0;
    public bool HasNoFlights => Items.Count == 0;
    public string Message { get => _message; private set => SetField(ref _message, value); }
    /// <summary>The last flight has ended, and the user has not opened its report yet.</summary>
    public bool IsReportReady { get => _isReportReady; private set => SetField(ref _isReportReady, value); }
    public bool IsRecording => _recorder.IsRecording;

    /// <summary>Only the flight in the air can still be found on VATSIM.</summary>
    public bool CanRefresh => Selected?.Flight is { } flight && flight == _flights.FirstOrDefault();

    public bool HasRecording => Selected?.Flight.RecordingFile is { Length: > 0 };
    public string RecordingText => Selected?.Flight.RecordingFile is { Length: > 0 } file ? $"Tacview recording: {file}"
        : _settings.RecordFlights ? "No Tacview recording of this flight" : "Tacview recording is off. Turn it on in the settings under Logbook.";

    public FlightItem? Selected
    {
        get => _selected;
        set
        {
            // The list clears the selection while its items change.
            if (value is null && Items.Count > 0) return;
            SetField(ref _selected, value);
            ShowReport();
        }
    }

    public bool InUtc
    {
        get => _settings.FlightReportsInUtc;
        set
        {
            _settings.FlightReportsInUtc = value;
            _saveSettings();
            Raise();
            ShowFlights();
        }
    }

    public void Open()
    {
        IsReportReady = false;
        Message = string.Empty;
        ShowFlights();
        if (Items.Count > 0) Selected = Items[0];
        if (_tracker.Current is { IsFinished: false } current) _ = RefreshPlanAsync(current, isAsked: false);
    }

    public void OnSwitched()
    {
        if (!_settings.RecordFlights) StopRecording();
        _hasRecordingFailed = false;
        if (!_settings.FlightReports) IsReportReady = false;
        Raise(nameof(RecordingText));
    }

    /// <summary>Called for each new position. The data for it is collected only when it is needed.</summary>
    public void Update(OwnshipState own, Func<FlightSample> getSample, DateTimeOffset now)
    {
        if (!_settings.FlightReports && !_settings.RecordFlights) return;
        var tracks = now < _trackedAt || now - _trackedAt >= TrackInterval;
        if (!tracks && !_recorder.IsRecording) return;
        var sample = getSample();
        if (tracks)
        {
            _trackedAt = now;
            OnEvent(_tracker.Update(own, sample.FuelKg, sample.Area, now), own, now);
            if (_tracker.IsAirborne && now - _savedAt >= SaveInterval) Save(now);
        }

        if (!_settings.RecordFlights || _hasRecordingFailed) return;
        try
        {
            if (_tracker.IsUnderWay && !_recorder.IsRecording) StartRecording(now);
            if (_recorder.IsRecording) _recorder.Write(own, sample.Callsign, sample.AircraftType, sample.FuelKg, sample.Contacts, sample.Category, now);
            if (!_tracker.IsUnderWay) StopRecording();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FailRecording(ex);
        }
    }

    /// <summary>Fuel that has moved in a refueling so far.</summary>
    public void NoteFuel(string operationId, bool isTanker, double kg)
    {
        if (kg <= 0 || _tracker.Current is not { IsFinished: false } flight) return;
        // It can still be listed after the flight in which it happened.
        if (_flights.Any(other => other != flight && (other.Given.ContainsKey(operationId) || other.Received.ContainsKey(operationId)))) return;
        // The crew can leave tanker mode while the operation is still listed, so its first side stays.
        if (flight.Given.ContainsKey(operationId)) isTanker = true;
        else if (flight.Received.ContainsKey(operationId)) isTanker = false;
        (isTanker ? flight.Given : flight.Received)[operationId] = kg;
    }

    /// <param name="key">Changes only when the warning is another one. The text can count down.</param>
    public void NoteWarning(string key, string text)
    {
        if (key == _warning) return;
        _warning = key;
        if (key.Length > 0) Note("Message", text);
    }

    /// <summary>Adds an event to the recording.</summary>
    public void Note(string kind, string text)
    {
        if (!_recorder.IsRecording) return;
        try { _recorder.WriteEvent(kind, text, DateTimeOffset.UtcNow); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { FailRecording(ex); }
    }

    /// <summary>In the air it can be a short break, so the flight stays open.</summary>
    public void OnDisconnected()
    {
        if (!_tracker.EndAfterLanding()) return;
        StopRecording();
        ShowReady();
    }

    /// <summary>Another simulator.</summary>
    public void Stop()
    {
        OnDisconnected();
        _tracker.Stop();
        StopRecording();
        Save(DateTimeOffset.UtcNow);
    }

    public void Close()
    {
        _tracker.EndAfterLanding();
        StopRecording();
        Save(DateTimeOffset.UtcNow);
        try { _closing.Wait(TimeSpan.FromSeconds(5)); }
        catch (AggregateException ex) { DataSourceDebugLog.Warn("Recording", $"Closing failed | {ex.InnerException?.Message}"); }
    }

    private void OnEvent(FlightEvent change, OwnshipState own, DateTimeOffset now)
    {
        if (change == FlightEvent.None) return;
        var flight = _tracker.Current;
        switch (change)
        {
            case FlightEvent.TookOff when flight is not null:
                _hasRecordedFlight = true;
                if (!_flights.Contains(flight) && _settings.FlightReports)
                {
                    IsReportReady = false;
                    _flights.Insert(0, flight);
                }

                if (_recorder.IsRecording) flight.RecordingFile = _recorder.FileName;
                Note("TakenOff", string.Empty);
                if (!flight.StartedInAir && flight.TakeoffAirport.Length == 0) _ = FindAirportAsync(own, name => flight.TakeoffAirport = name);
                _ = RefreshPlanAsync(flight, isAsked: false);
                break;
            case FlightEvent.Landed when flight is not null:
                Note("Landed", string.Empty);
                _ = FindAirportAsync(own, name => flight.LandingAirport = name);
                _ = RefreshPlanAsync(flight, isAsked: false);
                break;
            case FlightEvent.Finished:
                ShowReady();
                break;
            case FlightEvent.Lost:
                StopRecording();
                break;
        }

        Save(now);
        ShowFlights();
    }

    private void ShowReady()
    {
        Save(DateTimeOffset.UtcNow);
        IsReportReady = _settings.FlightReports;
        ShowFlights();
    }

    private async Task FindAirportAsync(OwnshipState own, Action<string> set)
    {
        try
        {
            var catalog = await _airportData(_token);
            var nearest = catalog.FindNearestAirports(own.LatitudeDeg, own.LongitudeDeg, 1).FirstOrDefault();
            if (nearest is null || GeoMath.DistanceNm(own.LatitudeDeg, own.LongitudeDeg, nearest.Location.LatitudeDeg, nearest.Location.LongitudeDeg) > AtAirportNm) return;
            set(nearest.Id);
            Save(DateTimeOffset.UtcNow);
            ShowFlights();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DataSourceDebugLog.Info("Flights", $"The airport was not found | {ex.Message}");
        }
    }

    private async Task RefreshPlanAsync(FlightRecord? flight, bool isAsked)
    {
        if (flight is null || !_settings.FlightReports) return;
        if (isAsked) Message = "Reading your flight plan from VATSIM...";
        try
        {
            var plan = await _findPlan(_token);
            // After the user has left VATSIM, the plan from the flight stays.
            if (plan is not null) flight.Plan = plan;
            if (isAsked) Message = plan is not null ? "The flight plan is up to date."
                : "You are not online on VATSIM, or VTSD does not know who you are. Sign in under Online in the settings.";
            if (plan is null) return;
            Save(DateTimeOffset.UtcNow);
            ShowFlights();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_token.IsCancellationRequested)
        {
            DataSourceDebugLog.Info("Flights", $"The flight plan was not read | {ex.Message}");
            if (isAsked) Message = "VATSIM did not answer. Try again.";
        }
        catch (OperationCanceledException) { }
    }

    private void StartRecording(DateTimeOffset now)
    {
        _recorder.Start(now);
        _hasRecordedFlight = _tracker.IsAirborne;
        if (_tracker.IsAirborne && _tracker.Current is { } flight) flight.RecordingFile = _recorder.FileName;
        Raise(nameof(IsRecording));
    }

    private void StopRecording()
    {
        if (!_recorder.IsRecording) return;
        _closing = Task.WhenAll(_closing, _recorder.StopAsync(_hasRecordedFlight));
        Raise(nameof(IsRecording));
    }

    private void FailRecording(Exception ex)
    {
        _hasRecordingFailed = true;
        DataSourceDebugLog.Warn("Recording", $"Recording stopped | {ex.Message}");
        Message = "The recording stopped, because its file cannot be written. Check the free space on the disk.";
        StopRecording();
    }

    private void Save(DateTimeOffset now)
    {
        _savedAt = now;
        if (_settings.FlightReports && _flights.Count > 0) _store.Save(_flights);
    }

    private void ShowFlights()
    {
        var shown = _selected?.Flight;
        Items = _flights.Select(flight => new FlightItem(flight, FlightReport.Date(flight, InUtc), FlightReport.Route(flight))).ToArray();
        SetField(ref _selected, Items.FirstOrDefault(item => item.Flight == shown) ?? Items.FirstOrDefault(), nameof(Selected));
        Raise(nameof(HasFlights));
        Raise(nameof(HasNoFlights));
        ShowReport();
    }

    private void ShowReport()
    {
        Groups = _selected is null ? [] : FlightReport.Build(_selected.Flight, InUtc, _settings.AarFuelUnit == "LB", CopyRow);
        foreach (var name in new[] { nameof(Header), nameof(FlightGroup), nameof(TimesGroup), nameof(RouteGroup), nameof(MeasuredGroup) }) Raise(name);
        Raise(nameof(RecordingText));
        Raise(nameof(HasRecording));
        Raise(nameof(CanRefresh));
    }

    private void CopyRow(FlightReportRow copied)
    {
        if (!TryCopy(copied.Value)) return;
        foreach (var row in Groups.SelectMany(group => group.Rows)) row.SetCopied(row == copied);
        Message = string.Empty;
    }

    private void CopyAll()
    {
        if (TryCopy(FlightReport.Text(Groups))) Message = "The whole report is copied.";
    }

    private bool TryCopy(string text)
    {
        try
        {
            _copy(text);
            return true;
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            Message = "Another program is using the clipboard. Try again.";
            return false;
        }
    }

    private void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(_recordings);
            Process.Start(new ProcessStartInfo { FileName = _recordings, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Message = $"The folder cannot be opened: {ex.Message}";
        }
    }
}
