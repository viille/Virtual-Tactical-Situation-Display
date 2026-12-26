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
    public void Mark_WinsOverTheAutomaticSymbolOnlyWhenTheUserMadeOne(TargetCategory automatic, ManualAffiliation mark, TargetCategory expected) =>
        Assert.Equal(expected, TargetMarks.Apply(automatic, mark));

    [Fact]
    public void ForgetMsfsTargets_KeepsTargetsWhoseIdStaysTheSame()
    {
        var targets = new Dictionary<string, ManualTargetMetadata> { ["1234"] = new(), ["tactical:hawk"] = new(), ["46A1F2"] = new() };
        TargetMarks.ForgetMsfsTargets(targets);
        Assert.Equal(["46A1F2", "tactical:hawk"], targets.Keys.Order(StringComparer.Ordinal));
    }
}
