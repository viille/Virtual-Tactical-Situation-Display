using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TacticalDisplay.App.Data;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App;

/// <summary>Changes the symbol of a target, corrects its callsign, or gives it a name of the user's own.</summary>
public partial class TargetNameDialog : Window
{
    private readonly DateTimeOffset _ignoreRightClickUntil = DateTimeOffset.UtcNow.AddMilliseconds(500);
    private readonly bool _isInitialized;

    public TargetNameDialog(IReadOnlyList<CallsignChoice> choices, string? correctedCallsign, string? ownName, ManualAffiliation mark)
    {
        InitializeComponent();
        SymbolList.ItemsSource = new[] { new TargetSymbolOption(ManualAffiliation.Neutral, "Automatic", "VTSD chooses it from your callsign lists in the settings under Traffic", System.Windows.Media.Geometry.Empty, null, null) }.Concat(TargetSymbolOption.All).ToArray();
        SymbolList.SelectedValue = mark;
        NameBox.Text = ownName ?? string.Empty;
        CallsignPanel.Visibility = choices.Count > 0 || correctedCallsign is not null ? Visibility.Visible : Visibility.Collapsed;
        var items = new List<Item> { new(null, "Automatic") };
        if (correctedCallsign is not null && choices.All(choice => choice.Callsign != correctedCallsign)) items.Add(new Item(correctedCallsign, correctedCallsign));
        items.AddRange(choices.Select(choice => new Item(choice.Callsign, $"{choice.Callsign,-12}{choice.AircraftType ?? "",-7}{choice.DistanceNm,6:0.0} NM")));
        CallsignList.ItemsSource = items;
        CallsignList.SelectedItem = items.First(item => item.Callsign == correctedCallsign);
        NameBox.SelectAll();
        NameBox.Focus();
        _isInitialized = true;
    }

    /// <summary>Null for automatic callsigns.</summary>
    public string? Callsign => (CallsignList.SelectedItem as Item)?.Callsign;

    public ManualAffiliation Mark => SymbolList.SelectedValue is ManualAffiliation mark ? mark : ManualAffiliation.Neutral;

    public string OwnName => NameBox.Text.Trim();

    // An own name would hide the callsign that was just chosen.
    private void OnCallsignSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitialized && Callsign is not null) NameBox.Clear();
    }

    private void OnInitialRightClick(object sender, MouseButtonEventArgs e) => e.Handled = DateTimeOffset.UtcNow <= _ignoreRightClickUntil;

    private void OnInitialContextMenuOpening(object sender, ContextMenuEventArgs e) => e.Handled = DateTimeOffset.UtcNow <= _ignoreRightClickUntil;

    private void OnOkClicked(object sender, RoutedEventArgs e) => DialogResult = true;

    private sealed record Item(string? Callsign, string Text);
}
