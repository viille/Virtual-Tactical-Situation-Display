using System.Globalization;
using System.IO;
using TacticalDisplay.App.Commands;
using TacticalDisplay.App.Controls;
using TacticalDisplay.App.Data;
using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.ViewModels;

/// <summary>The controls of a replay.</summary>
public sealed class ReplayViewModel : ViewModelBase
{
    private const double EventShownSeconds = 10;
    /// <summary>"Previous" soon after an event means the one before it.</summary>
    private const double PreviousGraceSeconds = 3;
    private const double LeadSeconds = 5;
    private static readonly double[] Speeds = [1, 2, 4, 8, 16];

    private readonly TacticalDisplaySettings _settings;
    private readonly Func<string?> _getObstacle;
    private readonly Func<ReplayFeed?, Task> _switch;
    private ReplayFeed? _feed;
    private IReadOnlyList<ReplayMark> _marks = [];
    private string _message = string.Empty;
    private string _fileName = string.Empty;
    private bool _isBusy;

    /// <param name="getObstacle">Why a replay cannot start now, or null.</param>
    /// <param name="switchTo">Shows a replay, or the simulator again for null.</param>
    public ReplayViewModel(TacticalDisplaySettings settings, Func<string?> getObstacle, Func<ReplayFeed?, Task> switchTo)
    {
        (_settings, _getObstacle, _switch) = (settings, getObstacle, switchTo);
        PlayCommand = new RelayCommand(() => { _feed?.SetPlaying(!IsPlaying); Refresh(); });
        SpeedCommand = new RelayCommand(NextSpeed);
        PreviousCommand = new RelayCommand(() => GoTo(Events.LastOrDefault(note => note.Second < Position + LeadSeconds - PreviousGraceSeconds)?.Second - LeadSeconds ?? StartSecond));
        NextCommand = new RelayCommand(() => { if (Events.FirstOrDefault(note => note.Second > Position + LeadSeconds + 0.5) is { } next) GoTo(next.Second - LeadSeconds); });
        ExitCommand = new RelayCommand(() => _ = ExitAsync());
    }

    /// <summary>The display has to come to the front.</summary>
    public event EventHandler? Started;

    public RelayCommand PlayCommand { get; }
    public RelayCommand SpeedCommand { get; }
    public RelayCommand PreviousCommand { get; }
    public RelayCommand NextCommand { get; }
    public RelayCommand ExitCommand { get; }

    private IReadOnlyList<ReplayEvent> Events => _feed?.Replay.Events ?? [];
    public bool IsActive => _feed is not null;
    public bool IsPlaying => _feed?.IsPlaying == true;
    /// <summary>At another speed the calls would come on top of each other.</summary>
    public bool PlaysSound => IsPlaying && _feed?.Speed == 1;
    public string PlayText => IsPlaying ? "PAUSE" : "PLAY";
    public string SpeedText => $"{(_feed?.Speed ?? 1).ToString("0", CultureInfo.InvariantCulture)}x";
    public string FileName => _fileName;
    public double StartSecond => _feed?.Replay.FirstSecond ?? 0;
    public double EndSecond => _feed?.Replay.EndSecond ?? 1;
    public IReadOnlyList<ReplayMark> Marks => _marks;
    public string Message { get => _message; private set => SetField(ref _message, value); }

    public double Position
    {
        get => _feed?.Position ?? 0;
        set
        {
            if (_feed is not null && Math.Abs(value - _feed.Position) > 0.05) GoTo(value);
        }
    }

    public string TimeText => _feed is null ? string.Empty : $"{Clock(Position)} / {Clock(EndSecond)}";

    /// <summary>What VTSD noted at this moment of the flight.</summary>
    public string EventText => Events.LastOrDefault(note => note.Second <= Position) is { } last && Position - last.Second <= EventShownSeconds
        ? $"{Clock(last.Second)}  {last.Text}" : string.Empty;

    public async Task OpenAsync(string path)
    {
        if (_isBusy) return;
        if (_getObstacle() is { } obstacle)
        {
            Message = obstacle;
            return;
        }

        _isBusy = true;
        Message = "Opening the recording...";
        try
        {
            var replay = await Task.Run(() => TacviewReader.ReadFile(path));
            // The user may have taken off while a long recording was read.
            if (_getObstacle() is { } late)
            {
                Message = late;
                return;
            }

            var feed = new ReplayFeed(replay, () => _settings.TrailLengthSeconds);
            _fileName = Path.GetFileName(path);
            await _switch(feed);
            Message = string.Empty;
            Started?.Invoke(this, EventArgs.Empty);
        }
        catch (InvalidDataException ex)
        {
            Message = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DataSourceDebugLog.Info("Replay", $"The recording was not opened | {ex.Message}");
            Message = ex is FileNotFoundException or DirectoryNotFoundException ? "The recording is no longer on this computer." : "The recording cannot be opened.";
        }
        finally
        {
            _isBusy = false;
        }
    }

    public Task ExitAsync() => _feed is null ? Task.CompletedTask : _switch(null);

    /// <summary>Called when the display has changed to a replay or back.</summary>
    internal void SetFeed(ReplayFeed? feed)
    {
        _feed = feed;
        var length = Math.Max(1, EndSecond - StartSecond);
        _marks = Events.Select(note => new ReplayMark(Math.Clamp((note.Second - StartSecond) / length, 0, 1), note.IsImportant)).ToArray();
        foreach (var name in new[] { nameof(IsActive), nameof(FileName), nameof(StartSecond), nameof(EndSecond), nameof(Marks) }) Raise(name);
        Refresh();
    }

    internal void Refresh()
    {
        foreach (var name in new[] { nameof(Position), nameof(TimeText), nameof(EventText), nameof(PlayText), nameof(SpeedText), nameof(IsPlaying) }) Raise(name);
    }

    private void NextSpeed()
    {
        if (_feed is null) return;
        _feed.Speed = Speeds[(Array.IndexOf(Speeds, _feed.Speed) + 1) % Speeds.Length];
        Refresh();
    }

    private void GoTo(double second)
    {
        _feed?.Seek(second);
        Refresh();
    }

    private string Clock(double second)
    {
        var time = _feed!.Replay.Start.AddSeconds(second);
        return (_settings.FlightReportsInUtc ? time.ToUniversalTime() : time.ToLocalTime()).ToString("HH:mm:ss", CultureInfo.InvariantCulture) + (_settings.FlightReportsInUtc ? "Z" : string.Empty);
    }
}
