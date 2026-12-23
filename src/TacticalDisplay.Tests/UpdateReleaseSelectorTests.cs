using System.Text.Json;
using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Models;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class UpdateReleaseSelectorTests
{
    [Theory]
    [InlineData("0.16.4-rc.2", "v0.16.4-rc.10")]
    [InlineData("0.16.4-rc.10", null)]
    [InlineData("0.16.5-rc.1", null)]
    public void PrereleaseBuildIsOfferedNewestPrerelease(string current, string? expected) =>
        Assert.Equal(expected, Select(current, List(Release("v0.16.2"), Release("v0.16.4-rc.9"), Release("v0.16.4-rc.10"), Release("v0.16.4-rc.2"))));

    [Theory]
    [InlineData(null, "0.16.4-rc.1", true)]
    [InlineData(null, "0.16.4", false)]
    [InlineData(null, null, false)]
    [InlineData(true, "0.16.4", true)]
    [InlineData(false, "0.16.4-rc.1", false)]
    public void UserChoiceOverridesTheDefaultOfTheBuild(bool? choice, string? current, bool expected) =>
        Assert.Equal(expected, UpdateReleaseSelector.IncludesPrereleases(choice, SemanticVersion.Parse(current)));

    [Fact]
    public void FinalBuildWithBetaVersionsOnIsOfferedACandidate() =>
        Assert.Equal("v0.16.5-rc.1", Select("0.16.4", List(Release("v0.16.5-rc.1"), Release("v0.16.4"), Release("v0.16.4-rc.3"))));

    [Fact]
    public void FinalReleaseWinsOverItsCandidates() =>
        Assert.Equal("v0.16.4", Select("0.16.4-rc.2", List(Release("v0.16.4-rc.3"), Release("v0.16.4"))));

    [Fact]
    public void DraftsAndIncompleteOrUnreadableReleasesAreSkipped() =>
        Assert.Equal("v0.16.4-rc.3", Select("0.16.4-rc.2", List(
            Release("v0.16.4-rc.3"), Release("v0.16.4-rc.4", assets: "[]"), Release("v0.16.4-rc.5", draft: true), Release("nightly"), "null")));

    [Fact]
    public void FinalBuildUsesTheSingleLatestRelease()
    {
        Assert.EndsWith("/releases/latest", UpdateReleaseSelector.GetApiUri(includePrereleases: false).ToString());
        Assert.DoesNotContain("latest", UpdateReleaseSelector.GetApiUri(includePrereleases: true).ToString());
        // Without the file the user is still told and sent to the release page.
        Assert.Equal("v0.16.5", Select("0.16.4", Release("v0.16.5", assets: "[]")));
        Assert.Null(Select("0.16.5", Release("v0.16.5")));
    }

    [Theory]
    [InlineData("v0.16.2", "0.16.2")]
    [InlineData("v0.16.0-alpha.4", null)]
    [InlineData("nightly", null)]
    public void FinalReleaseIsFoundEvenWhenOlderButNeverAPrerelease(string tag, string? expected)
    {
        using var document = JsonDocument.Parse(Release(tag));
        Assert.Equal(expected, UpdateReleaseSelector.SelectFinal(document.RootElement)?.Version.ToString());
    }

    private static string? Select(string current, string json)
    {
        using var document = JsonDocument.Parse(json);
        return UpdateReleaseSelector.SelectNewer(document.RootElement, SemanticVersion.Parse(current)!)?.Release.GetProperty("tag_name").GetString();
    }

    private static string List(params string[] releases) => $"[{string.Join(',', releases)}]";

    private static string Release(string tag, bool draft = false,
        string assets = """[{"name":"TacticalDisplay.App.exe"},{"name":"TacticalDisplay.App.exe.sha256"}]""") =>
        $$"""{"tag_name":"{{tag}}","draft":{{(draft ? "true" : "false")}},"assets":{{assets}}}""";
}
