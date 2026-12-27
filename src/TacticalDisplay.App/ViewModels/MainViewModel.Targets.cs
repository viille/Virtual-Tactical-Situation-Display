using System.Runtime.CompilerServices;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.ViewModels;

/// <summary>Which symbol a target has: marked by the user, or known from the callsign lists.</summary>
public sealed partial class MainViewModel
{
    private bool _callsignListsSaveFailed;

    public IReadOnlyList<TargetSymbolOption> TargetSymbols => TargetSymbolOption.All;

    public string FriendCallsignsText
    {
        get => Join(_classification.FriendCallsigns);
        set => SetCallsigns(_classification.FriendCallsigns, value);
    }

    public string PackageCallsignsText
    {
        get => Join(_classification.PackageCallsigns);
        set => SetCallsigns(_classification.PackageCallsigns, value);
    }

    public string SupportCallsignsText
    {
        get => Join(_classification.SupportCallsigns);
        set => SetCallsigns(_classification.SupportCallsigns, value);
    }

    public void CycleTargetAffiliation(string targetId)
    {
        var shown = Picture?.Targets.FirstOrDefault(target => string.Equals(target.Id, targetId, StringComparison.OrdinalIgnoreCase))?.Category ?? TargetCategory.Unknown;
        SetTargetMark(targetId, TargetMarks.Next(TargetMarks.Apply(shown, GetTargetMark(targetId))));
    }

    /// <summary><see cref="ManualAffiliation.Neutral"/> when VTSD chooses the symbol itself.</summary>
    public ManualAffiliation GetTargetMark(string targetId) =>
        _manualTargetMetadata.TryGetValue(targetId, out var metadata) ? metadata.Affiliation : ManualAffiliation.Neutral;

    public void SetTargetMark(string targetId, ManualAffiliation mark)
    {
        if (!_manualTargetMetadata.TryGetValue(targetId, out var metadata))
        {
            metadata = new ManualTargetMetadata { Id = targetId };
            _manualTargetMetadata[targetId] = metadata;
        }

        metadata.Affiliation = mark;
        SaveManualTargets();
        Raise(nameof(ManualTargetMetadata));
        RefreshPicture();
    }

    private static string Join(IEnumerable<string> callsigns) => string.Join(", ", callsigns.Order(StringComparer.Ordinal));

    private void SetCallsigns(HashSet<string> callsigns, string text, [CallerMemberName] string? propertyName = null)
    {
        var typed = TargetMarks.ParseCallsigns(text);
        if (!callsigns.SetEquals(typed))
        {
            callsigns.Clear();
            callsigns.UnionWith(typed);
            SaveCallsignLists();
        }

        Raise(propertyName!);
    }

    private void SaveCallsignLists() =>
        TrySave(ref _callsignListsSaveFailed, "callsign lists", () => _configStore.SaveClassification(_classification));
}
