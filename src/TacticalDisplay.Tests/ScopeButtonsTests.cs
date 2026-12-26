using TacticalDisplay.App.ViewModels;
using TacticalDisplay.Core.Models;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class ScopeButtonsTests
{
    private readonly TacticalDisplaySettings _settings = new();
    private readonly HashSet<string> _inUse = [];
    private int _saves;

    private ScopeButtons Create() => new(_settings, _inUse.Contains, () => _saves++);

    [Fact]
    public void EverythingIsShownAtFirst()
    {
        var buttons = Create();
        Assert.True(buttons.ShowsAll);
        Assert.Empty(buttons.Hidden);
        Assert.Equal(0, _saves);
    }

    [Fact]
    public void EssentialHidesTheRestAndIsRemembered()
    {
        Create().ShowEssentialCommand.Execute(null);
        var buttons = Create();
        Assert.True(buttons.ShowsEssential);
        Assert.Equal(["TGT", "LBL", "TRAIL", "DCLR", "INT", "BE", "MAPLIGHT", "LBLLIGHT", "WEB", "REPORT"], buttons.Hidden);
        Assert.True(buttons["LARA"] && buttons["TAC"] && buttons["KNEE-"]);
        Assert.False(buttons["TAC-"]);
        buttons.ShowAllCommand.Execute(null);
        Assert.Empty(_settings.HiddenButtons);
        Assert.True(buttons["TGT"] && buttons["TAC-"]);
    }

    [Fact]
    public void HiddenButtonComesBackWhileItsFunctionIsOn()
    {
        var buttons = Create();
        buttons.All.Single(button => button.Id == "DCLR").IsShown = false;
        Assert.False(buttons["DCLR"]);
        var changes = new List<string?>();
        buttons.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        _inUse.Add("DCLR");
        buttons.Refresh();
        Assert.True(buttons["DCLR"]);
        Assert.Contains("Item[]", changes);
        // The choice itself does not change.
        Assert.Equal(["DCLR"], _settings.HiddenButtons);
        _inUse.Clear();
        buttons.Refresh();
        Assert.False(buttons["DCLR"]);
    }

    [Fact]
    public void UnknownNamesInTheFileAreIgnored()
    {
        _settings.HiddenButtons = ["be", "OLD"];
        Assert.Equal(["BE"], Create().Hidden);
    }
}
