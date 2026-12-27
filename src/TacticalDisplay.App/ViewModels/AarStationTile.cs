using System.Diagnostics;
using TacticalDisplay.App.Commands;
using TacticalDisplay.App.TacticalLink;

namespace TacticalDisplay.App.ViewModels;

/// <summary>One boom or hose of the tanker with its receiver. The tile stays the same while its content changes, so a click is never lost.</summary>
public sealed class AarStationTile : ViewModelBase
{
    private string _callsign = string.Empty;
    private string _status = string.Empty;
    private string _detail = string.Empty;
    private AarLight _light;
    private bool _isFlashing;
    private bool _isSelected;
    private bool _needsTanker;
    private string _actionId = string.Empty;
    private long _changedAt;

    internal AarStationTile(string station, RelayCommand select)
    {
        Station = station;
        Title = AarPanelText.GetShortStation(station);
        SelectCommand = select;
    }

    public string Station { get; }
    public string Title { get; }
    public RelayCommand SelectCommand { get; }
    /// <summary>What a press does now: it shows this refueling, or calls this request. A press that was for something else is refused.</summary>
    public string ActionId
    {
        get => _actionId;
        internal set
        {
            if (_actionId == value) return;
            _actionId = value;
            _changedAt = Stopwatch.GetTimestamp();
        }
    }
    internal bool HasJustChanged => Stopwatch.GetElapsedTime(_changedAt) < TimeSpan.FromMilliseconds(700);
    public string Callsign { get => _callsign; internal set => SetField(ref _callsign, value); }
    public string Status { get => _status; internal set => SetField(ref _status, value); }
    /// <summary>The fuel given, or the distance of a receiver that is on its way.</summary>
    public string Detail { get => _detail; internal set => SetField(ref _detail, value); }
    public AarLight Light { get => _light; internal set => SetField(ref _light, value); }
    public bool IsFlashing { get => _isFlashing; internal set => SetField(ref _isFlashing, value); }
    /// <summary>The panel below shows this receiver.</summary>
    public bool IsSelected { get => _isSelected; internal set => SetField(ref _isSelected, value); }
    /// <summary>The receiver is in contact, or was, and waits for the tanker while the panel shows another one.</summary>
    public bool NeedsTanker { get => _needsTanker; internal set => SetField(ref _needsTanker, value); }
}
