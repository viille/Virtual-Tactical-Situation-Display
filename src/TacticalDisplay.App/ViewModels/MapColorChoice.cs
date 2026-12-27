using System.Windows.Input;
using System.Windows.Media;
using TacticalDisplay.App.Commands;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.ViewModels;

public sealed record MapColorOption(string Name, Brush Brush, bool IsSelected, ICommand Select);

/// <summary>One row of the color settings: the ready colors, and sliders for a color of the pilot's own.</summary>
public sealed class MapColorChoice : ViewModelBase
{
    private readonly Func<MapColor> _get;
    private readonly Action<string, bool> _set;
    private (double Hue, double Strength, double Brightness)? _custom;

    /// <param name="set">Takes the color, and whether it is final. While a slider moves, the color is not saved on every step.</param>
    public MapColorChoice(string title, Func<MapColor> get, Action<string, bool> set)
    {
        (Title, _get, _set) = (title, get, set);
        if (IsCustom) _custom = MapColors.Describe(get());
        SelectCustom = new RelayCommand(() =>
        {
            // The first time from the present color, later from the last one of the pilot's own.
            _custom ??= MapColors.Describe(_get());
            ApplyCustom(isFinal: true);
        });
    }

    public string Title { get; }
    public ICommand SelectCustom { get; }
    public bool IsCustom => MapColors.IsCustom(_get());

    public IReadOnlyList<MapColorOption> Options => MapColors.All.Select(color => new MapColorOption(color.Name, CreateBrush(color), color == _get(), new RelayCommand(() =>
    {
        _set(color.Name, true);
        Refresh();
    }))).ToArray();

    public double Hue
    {
        get => _custom?.Hue ?? MapColors.MinHue;
        set => Change((value, Strength, Brightness));
    }

    public double Strength
    {
        get => _custom?.Strength ?? 1;
        set => Change((Hue, value, Brightness));
    }

    public double Brightness
    {
        get => _custom?.Brightness ?? 1;
        set => Change((Hue, Strength, value));
    }

    public void Refresh()
    {
        Raise(nameof(Options));
        Raise(nameof(IsCustom));
        Raise(nameof(Hue));
        Raise(nameof(Strength));
        Raise(nameof(Brightness));
    }

    /// <summary>Hidden sliders also write their values, which must not replace a ready color.</summary>
    private void Change((double, double, double) color)
    {
        if (!IsCustom || _custom == color) return;
        _custom = color;
        ApplyCustom(isFinal: false);
    }

    private void ApplyCustom(bool isFinal)
    {
        var (hue, strength, brightness) = _custom!.Value;
        _set(MapColors.CreateCustom(hue, strength, brightness).Name, isFinal);
        if (isFinal) Refresh();
    }

    public static Brush CreateBrush(MapColor color)
    {
        var brush = new SolidColorBrush(Color.FromRgb(color.Red, color.Green, color.Blue));
        brush.Freeze();
        return brush;
    }
}
