using System.Windows.Input;
using System.Windows.Media;
using TacticalDisplay.App.Commands;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.ViewModels;

public sealed partial class MainViewModel
{
    private ICommand? _resetMapColorsCommand;
    private IReadOnlyList<MapColorChoice>? _mapColorChoices;

    public IReadOnlyList<MapColorChoice> MapColorChoices => _mapColorChoices ??=
    [
        CreateColorChoice("Active reservations", () => MapColors.Active(Settings), name => Settings.ActiveAirspaceColor = name),
        CreateColorChoice("Upcoming reservations", () => MapColors.Upcoming(Settings), name => Settings.UpcomingAirspaceColor = name),
        CreateColorChoice("Open ATC", () => MapColors.Atc(Settings), name => Settings.AtcColor = name)
    ];

    public TacticalPicture ColorPreviewPicture => MapColorPreview.CreatePicture(DateTimeOffset.UtcNow);
    public IReadOnlyList<AirspaceArea> ColorPreviewAirspaces => MapColorPreview.CreateAirspaces(DateTimeOffset.UtcNow);
    public IReadOnlyList<AtcSector> ColorPreviewAtcSectors => MapColorPreview.AtcSectors;
    public TacticalDisplaySettings ColorPreviewSettings => MapColorPreview.CreateSettings(Settings);

    public Brush AtcBrush => MapColorChoice.CreateBrush(MapColors.Atc(Settings));

    public ICommand ResetMapColorsCommand => _resetMapColorsCommand ??= new RelayCommand(() =>
    {
        Settings.ActiveAirspaceColor = Settings.UpcomingAirspaceColor = MapColors.DefaultReservation;
        Settings.AtcColor = MapColors.DefaultAtc;
        OnMapColorsChanged(isFinal: true);
        foreach (var choice in MapColorChoices) choice.Refresh();
    });

    private MapColorChoice CreateColorChoice(string title, Func<MapColor> get, Action<string> set) => new(title, get, (name, isFinal) =>
    {
        set(name);
        OnMapColorsChanged(isFinal);
    });

    private void OnMapColorsChanged(bool isFinal)
    {
        // The settings window saves the last step of a slider when it closes.
        if (isFinal) SaveSettings();
        Raise(nameof(AtcBrush));
        Raise(nameof(ColorPreviewSettings));
        Raise(nameof(Settings));
    }
}
