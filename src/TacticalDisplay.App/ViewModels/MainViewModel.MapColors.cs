using System.Windows.Input;
using System.Windows.Media;
using TacticalDisplay.App.Commands;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.ViewModels;

public sealed record MapColorOption(string Name, Brush Brush, bool IsSelected, ICommand Select);
public sealed record MapColorChoice(string Title, IReadOnlyList<MapColorOption> Options);

public sealed partial class MainViewModel
{
    private ICommand? _resetMapColorsCommand;

    public IReadOnlyList<MapColorChoice> MapColorChoices =>
    [
        CreateColorChoice("Active reservations", MapColors.Active(Settings), name => Settings.ActiveAirspaceColor = name),
        CreateColorChoice("Upcoming reservations", MapColors.Upcoming(Settings), name => Settings.UpcomingAirspaceColor = name),
        CreateColorChoice("Open ATC", MapColors.Atc(Settings), name => Settings.AtcColor = name)
    ];

    public TacticalPicture ColorPreviewPicture => MapColorPreview.CreatePicture(DateTimeOffset.UtcNow);
    public IReadOnlyList<AirspaceArea> ColorPreviewAirspaces => MapColorPreview.CreateAirspaces(DateTimeOffset.UtcNow);
    public IReadOnlyList<AtcSector> ColorPreviewAtcSectors => MapColorPreview.AtcSectors;
    public TacticalDisplaySettings ColorPreviewSettings => MapColorPreview.CreateSettings(Settings);

    public Brush AtcBrush => CreateColorBrush(MapColors.Atc(Settings));

    public ICommand ResetMapColorsCommand => _resetMapColorsCommand ??= new RelayCommand(() =>
    {
        Settings.ActiveAirspaceColor = Settings.UpcomingAirspaceColor = MapColors.DefaultReservation;
        Settings.AtcColor = MapColors.DefaultAtc;
        OnMapColorsChanged();
    });

    private MapColorChoice CreateColorChoice(string title, MapColor selected, Action<string> set) =>
        new(title, MapColors.All.Select(color => new MapColorOption(color.Name, CreateColorBrush(color), color == selected, new RelayCommand(() =>
        {
            set(color.Name);
            OnMapColorsChanged();
        }))).ToArray());

    private void OnMapColorsChanged()
    {
        SaveSettings();
        Raise(nameof(MapColorChoices));
        Raise(nameof(AtcBrush));
        Raise(nameof(ColorPreviewSettings));
        Raise(nameof(Settings));
    }

    private static Brush CreateColorBrush(MapColor color)
    {
        var brush = new SolidColorBrush(Color.FromRgb(color.Red, color.Green, color.Blue));
        brush.Freeze();
        return brush;
    }
}
