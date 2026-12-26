using TacticalDisplay.App.Commands;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App.ViewModels;

/// <summary>One button beside the radar that can be hidden.</summary>
public sealed class ScopeButton(string id, string name, string text, bool isEssential, Action<ScopeButton, bool> setShown) : ViewModelBase
{
    private bool _isShown = true;

    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Text { get; } = text;
    public bool IsEssential { get; } = isEssential;

    /// <summary>The choice of the user.</summary>
    public bool IsShown { get => _isShown; set => setShown(this, value); }

    internal void Set(bool isShown) => SetField(ref _isShown, isShown, nameof(IsShown));
}

/// <summary>
/// Which buttons are beside the radar, on the computer and the tablet. A hidden button keeps its hotkey.
/// RNG, N/HDG, MAP, settings, warnings, and BREAKAWAY always stay.
/// </summary>
public sealed class ScopeButtons : ViewModelBase
{
    private readonly TacticalDisplaySettings _settings;
    private readonly Func<string, bool> _isInUse;
    private readonly Action _save;
    private string[] _hidden = [];

    /// <param name="isInUse">A hidden button comes back while its function is on, so that it can be turned off.</param>
    public ScopeButtons(TacticalDisplaySettings settings, Func<string, bool> isInUse, Action save)
    {
        (_settings, _isInUse, _save) = (settings, isInUse, save);
        ScopeButton Button(string id, string name, string text, bool isEssential = false) => new(id, name, text, isEssential, SetShown);
        All =
        [
            Button("TGT", "TGT", "Size of the target symbols"),
            Button("LBL", "LBL", "How much is shown next to each target"),
            Button("TRAIL", "TRAIL", "Trails of the traffic"),
            Button("DCLR", "DCLR", "Only the nearest traffic"),
            Button("INT", "INT", "Heading to a target"),
            Button("LARA", "LARA", "Reserved military airspace", true),
            Button("ATC", "ATC", "Open ATC and frequencies", true),
            Button("BE", "BE", "Bullseye"),
            Button("MAPLIGHT", "MAP + −", "Brightness of the map"),
            Button("LBLLIGHT", "LBL + −", "Background of the labels"),
            Button("KNEE", "KNEE", "Kneepad", true),
            Button("TAC", "TAC", "TacticalLink and refueling", true),
            Button("WEB", "WEB", "Tablet display on or off"),
            Button("REPORT", "REPORT", "Report of your last flights")
        ];
        ShowAllCommand = new RelayCommand(() => Choose(false));
        ShowEssentialCommand = new RelayCommand(() => Choose(true));
        foreach (var button in All) button.Set(!settings.HiddenButtons.Contains(button.Id, StringComparer.OrdinalIgnoreCase));
        Refresh();
    }

    public IReadOnlyList<ScopeButton> All { get; }
    public RelayCommand ShowAllCommand { get; }
    public RelayCommand ShowEssentialCommand { get; }
    public bool ShowsAll => All.All(button => button.IsShown);
    public bool ShowsEssential => All.All(button => button.IsShown == button.IsEssential);

    /// <summary>The buttons that are not on the screen now.</summary>
    public IReadOnlyList<string> Hidden => _hidden;

    /// <summary>For the window. "KNEE-", "TAC-", and "WEB-" are the lines between the buttons at the bottom.</summary>
    public bool this[string id] => id switch
    {
        "KNEE-" => this["KNEE"] && (this["TAC"] || this["WEB"] || this["REPORT"]),
        "TAC-" => this["TAC"] && (this["WEB"] || this["REPORT"]),
        "WEB-" => this["WEB"] && this["REPORT"],
        _ => !_hidden.Contains(id)
    };

    public void Choose(bool onlyEssential)
    {
        foreach (var button in All) button.Set(!onlyEssential || button.IsEssential);
        Save();
    }

    /// <summary>Called when a function may have been turned on or off.</summary>
    public void Refresh()
    {
        var hidden = All.Where(button => !button.IsShown && !_isInUse(button.Id) || button.Id == "REPORT" && !_settings.FlightReports).Select(button => button.Id).ToArray();
        if (hidden.SequenceEqual(_hidden)) return;
        _hidden = hidden;
        Raise("Item[]");
        Raise(nameof(Hidden));
    }

    private void SetShown(ScopeButton button, bool isShown)
    {
        if (button.IsShown == isShown) return;
        button.Set(isShown);
        Save();
    }

    private void Save()
    {
        _settings.HiddenButtons = [.. All.Where(button => !button.IsShown).Select(button => button.Id)];
        _save();
        Raise(nameof(ShowsAll));
        Raise(nameof(ShowsEssential));
        Refresh();
    }
}
