using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class ReleaseNotesTextTests
{
    [Fact]
    public void ReadsHeadingsBulletsAndMarkedText()
    {
        var lines = ReleaseNotesText.Parse("<!-- hidden\nnote -->\r\n### New\r\n\r\n- **Fuel:** press `UPDATE`, see [the guide](https://example.com/a).\r\nPlain #1 text");

        Assert.Equal([ReleaseNotesLineKind.Heading, ReleaseNotesLineKind.Bullet, ReleaseNotesLineKind.Text], lines.Select(line => line.Kind));
        Assert.Equal(["New", "Fuel: press UPDATE, see the guide.", "Plain #1 text"], lines.Select(line => line.PlainText));
        Assert.Equal([new("Fuel:", true, false), new(" press ", false, false), new("UPDATE", false, true), new(", see the guide.", false, false)], lines[1].Runs);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" \n ")]
    [InlineData("<!-- only a comment -->")]
    public void EmptyNotesGiveNoLines(string? notes) => Assert.Empty(ReleaseNotesText.Parse(notes));

    [Theory]
    [InlineData("-")]
    [InlineData("#")]
    [InlineData("**open `mark")]
    [InlineData("#tag")]
    public void UnknownMarkupStaysAsText(string notes)
    {
        var line = Assert.Single(ReleaseNotesText.Parse(notes));
        Assert.Equal(ReleaseNotesLineKind.Text, line.Kind);
        Assert.Equal(notes, line.PlainText);
    }
}
