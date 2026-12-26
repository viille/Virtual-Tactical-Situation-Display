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
}
