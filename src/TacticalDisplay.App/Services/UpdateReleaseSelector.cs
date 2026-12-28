using System.Text.Json;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App.Services;

/// <summary>
/// Picks the release to offer. With prereleases included, the newest of all releases is offered;
/// otherwise only what GitHub marks as the latest final release.
/// </summary>
internal static class UpdateReleaseSelector
{
    internal const string AppAssetName = "TacticalDisplay.App.exe";
    internal const string AppAssetSha256Name = "TacticalDisplay.App.exe.sha256";
    private const string ReleasesApi = "https://api.github.com/repos/viille/Virtual-Tactical-Situation-Display/releases";

    public static bool IncludesPrereleases(bool? userChoice, SemanticVersion? current) => userChoice ?? current?.IsPrerelease == true;

    public static Uri GetApiUri(bool includePrereleases) =>
        new(includePrereleases ? $"{ReleasesApi}?per_page=30" : $"{ReleasesApi}/latest");

    /// <summary>All releases, for the notes of the versions between the installed and the offered one.</summary>
    public static Uri NotesApiUri { get; } = new($"{ReleasesApi}?per_page=100");

    /// <summary>
    /// Returns the notes of the offered release, followed by those of every version between it and the current one, newest first.
    /// Beta versions are left out unless they are included, because the notes of a final version cover its betas.
    /// </summary>
    public static IReadOnlyList<VersionNotes> SelectNotes(
        JsonElement? releases,
        (JsonElement Release, SemanticVersion Version) offered,
        SemanticVersion current,
        bool includePrereleases)
    {
        var skipped = new List<(SemanticVersion Version, VersionNotes Notes)>();
        foreach (var release in releases is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray().ToArray() : [])
        {
            if (ReadVersion(release) is not { } version ||
                version.CompareTo(current) <= 0 || version.CompareTo(offered.Version) >= 0 ||
                version.IsPrerelease && !includePrereleases ||
                ReadNotes(release) is var notes && string.IsNullOrWhiteSpace(notes.Markdown))
            {
                continue;
            }

            skipped.Add((version, notes));
        }

        return [ReadNotes(offered.Release), .. skipped.OrderByDescending(item => item.Version).Select(item => item.Notes)];
    }

    /// <summary>Accepts either one release or a list, and returns the newest one that is newer than the current version.</summary>
    public static (JsonElement Release, SemanticVersion Version)? SelectNewer(JsonElement response, SemanticVersion current)
    {
        (JsonElement Release, SemanticVersion Version)? newest = null;
        var isList = response.ValueKind == JsonValueKind.Array;
        foreach (var release in isList ? response.EnumerateArray().ToArray() : [response])
        {
            if (ReadVersion(release) is not { } version ||
                version.CompareTo(newest?.Version ?? current) <= 0)
            {
                continue;
            }

            // A release appears in the list before its build has uploaded the files; an older complete one is then the better offer.
            if (isList && !(HasAsset(release, AppAssetName) && HasAsset(release, AppAssetSha256Name))) continue;
            newest = (release, version);
        }

        return newest;
    }

    /// <summary>Reads the latest final release, whether it is newer or older than the current version.</summary>
    public static (JsonElement Release, SemanticVersion Version)? SelectFinal(JsonElement latestRelease) =>
        SelectNewer(latestRelease, SemanticVersion.Parse("0.0.0")!) is { } selected && !selected.Version.IsPrerelease ? selected : null;

    /// <summary>Returns null for a draft and for a release without a readable version.</summary>
    private static SemanticVersion? ReadVersion(JsonElement release) =>
        release.ValueKind != JsonValueKind.Object ||
        release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True ||
        !release.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String
            ? null
            : SemanticVersion.Parse(tag.GetString());

    private static VersionNotes ReadNotes(JsonElement release) => new(
        release.GetProperty("tag_name").GetString()!,
        release.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String ? body.GetString() : null);

    private static bool HasAsset(JsonElement release, string name) =>
        release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array &&
        assets.EnumerateArray().Any(asset => asset.TryGetProperty("name", out var value) &&
            string.Equals(value.GetString(), name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>The release notes of one version, in Markdown.</summary>
public sealed record VersionNotes(string Tag, string? Markdown);
