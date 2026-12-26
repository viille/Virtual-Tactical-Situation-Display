using TacticalDisplay.App.ViewModels;
using TacticalDisplay.Core.Config;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class TargetMarksTests
{
    [Fact]
    public void Clicking_GoesThroughEverySymbolAndStartsAgain()
    {
        var shown = TargetCategory.Unknown;
        var seen = new List<TargetCategory>();
        for (var click = 0; click < 5; click++)
        {
            shown = TargetMarks.Apply(TargetCategory.Unknown, TargetMarks.Next(shown));
            seen.Add(shown);
        }

        Assert.Equal([TargetCategory.Friend, TargetCategory.Enemy, TargetCategory.Package, TargetCategory.Support, TargetCategory.Unknown], seen);
    }

    [Theory]
    [InlineData(TargetCategory.Friend, ManualAffiliation.Neutral, TargetCategory.Friend)]
    [InlineData(TargetCategory.Friend, ManualAffiliation.Unknown, TargetCategory.Unknown)]
    [InlineData(TargetCategory.Stale, ManualAffiliation.Unknown, TargetCategory.Stale)]
    [InlineData(TargetCategory.Package, ManualAffiliation.Enemy, TargetCategory.Enemy)]
    public void Mark_WinsOverTheCallsignListsOnlyWhenTheUserMadeOne(TargetCategory automatic, ManualAffiliation mark, TargetCategory expected) =>
        Assert.Equal(expected, TargetMarks.Apply(automatic, mark));

    [Fact]
    public void Callsigns_AreSavedAndReadBack()
    {
        var directory = Directory.CreateTempSubdirectory("vtsd-marks").FullName;
        try
        {
            var classification = new ClassificationConfig();
            classification.PackageCallsigns.UnionWith(TargetMarks.ParseCallsigns(" hawk11, HAWK12;hawk11\n"));
            new JsonConfigStore(directory).SaveClassification(classification);

            var read = new JsonConfigStore(directory).LoadClassification();

            Assert.Equal(["HAWK11", "HAWK12"], read.PackageCallsigns.Order());
            Assert.Empty(read.FriendCallsigns);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Hotkeys_TellWhenTwoActionsShareAKeyThatIsOn()
    {
        var first = new HotkeyBindingViewModel("Map", new HotkeyBinding { Keyboard = "Ctrl+M", IsEnabled = true }, () => { });
        var second = new HotkeyBindingViewModel("Trails", new HotkeyBinding { Keyboard = "ctrl+m", IsEnabled = true }, () => { });
        var third = new HotkeyBindingViewModel("Labels", new HotkeyBinding { IsEnabled = true }, () => { });

        HotkeyBindingViewModel.FindConflicts([first, second, third]);
        Assert.Equal(("Also used for: Trails", "Also used for: Map", ""), (first.ConflictText, second.ConflictText, third.ConflictText));

        second.IsEnabled = false;
        HotkeyBindingViewModel.FindConflicts([first, second, third]);
        Assert.Equal("", first.ConflictText);
    }

    [Fact]
    public void ForgetMsfsTargets_KeepsTargetsWhoseIdStaysTheSame()
    {
        var targets = new Dictionary<string, ManualTargetMetadata> { ["1234"] = new(), ["tactical:hawk"] = new(), ["46A1F2"] = new() };
        TargetMarks.ForgetMsfsTargets(targets);
        Assert.Equal(["46A1F2", "tactical:hawk"], targets.Keys.Order(StringComparer.Ordinal));
    }
}
