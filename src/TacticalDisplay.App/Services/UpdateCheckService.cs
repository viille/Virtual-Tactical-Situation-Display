using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App.Services;

public sealed class UpdateCheckService
{
    private const string AppAssetName = UpdateReleaseSelector.AppAssetName;
    private const string AppAssetSha256Name = UpdateReleaseSelector.AppAssetSha256Name;
    /// <summary>Tells the updater that the installed version may be too old to confirm its start.</summary>
    private const string NoConfirmationArgument = "--no-start-confirmation";
    private const string EmbeddedUpdaterResourceName = "tacticaldisplay.updater.exe";
    private static readonly Uri ReleasesPageUri = new("https://github.com/viille/Virtual-Tactical-Situation-Display/releases/latest");

    /// <summary>Returns null when there is no newer release, and throws when the releases cannot be read.</summary>
    public Task<UpdateCheckResult?> CheckForUpdateAsync(bool includePrereleases, CancellationToken cancellationToken) =>
        FindReleaseAsync(includePrereleases, UpdateReleaseSelector.SelectNewer, cancellationToken);

    /// <summary>Finds the latest final release even when it is older than this build, so that a beta user can return to it.</summary>
    public Task<UpdateCheckResult?> FindFinalReleaseAsync(CancellationToken cancellationToken) =>
        FindReleaseAsync(includePrereleases: false, static (response, _) => UpdateReleaseSelector.SelectFinal(response), cancellationToken);

    private static async Task<UpdateCheckResult?> FindReleaseAsync(
        bool includePrereleases,
        Func<JsonElement, SemanticVersion, (JsonElement Release, SemanticVersion Version)?> select,
        CancellationToken cancellationToken)
    {
        var currentVersion = GetCurrentVersion()
            ?? throw new InvalidOperationException("The version of this program is unknown.");

        using var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(BuildUserAgent(currentVersion));
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        using var response = await client.GetAsync(UpdateReleaseSelector.GetApiUri(includePrereleases), cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (select(document.RootElement, currentVersion) is not { } selected)
        {
            return null;
        }

        var (root, latestVersion) = selected;
        var tagName = root.GetProperty("tag_name").GetString();

        var htmlUrl = root.TryGetProperty("html_url", out var htmlUrlProperty)
            ? htmlUrlProperty.GetString()
            : null;
        var assetDownloadUrl = ResolveAppAssetDownloadUrl(root);
        var assetSha256DownloadUrl = ResolveAssetDownloadUrl(root, AppAssetSha256Name);
        using var allReleases = latestVersion.CompareTo(currentVersion) > 0
            ? await ReadReleasesForNotesAsync(client, cancellationToken)
            : null;
        var releaseNotes = UpdateReleaseSelector.SelectNotes(allReleases?.RootElement, selected, currentVersion, includePrereleases);

        return new UpdateCheckResult(
            currentVersion,
            latestVersion,
            tagName ?? latestVersion.ToString(),
            string.IsNullOrWhiteSpace(htmlUrl) ? ReleasesPageUri : new Uri(htmlUrl),
            assetDownloadUrl,
            assetSha256DownloadUrl,
            releaseNotes);
    }

    /// <summary>Returns null when the list cannot be read; the update is then offered with its own notes only.</summary>
    private static async Task<JsonDocument?> ReadReleasesForNotesAsync(HttpClient client, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetAsync(UpdateReleaseSelector.NotesApiUri, cancellationToken);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            DataSourceDebugLog.Warn("Update", $"Notes of earlier versions could not be read | {ex.Message}");
            return null;
        }
    }

    public async Task<bool> DownloadAndStartUpdateAsync(
        UpdateCheckResult result,
        IProgress<UpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (result.AssetDownloadUri is null)
        {
            return false;
        }

        progress?.Report(new UpdateProgress("Preparing update...", null));
        var currentExePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
        if (string.IsNullOrWhiteSpace(currentExePath) || !File.Exists(currentExePath))
        {
            DataSourceDebugLog.Warn("Update", "Update failed before download; current executable path could not be resolved");
            return false;
        }

        var updateDirectory = Path.Combine(
            Path.GetTempPath(),
            "VirtualTacticalSituationDisplay",
            "updates",
            result.LatestTag,
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(updateDirectory);

        var newExePath = Path.Combine(updateDirectory, AppAssetName);
        var updaterExePath = Path.Combine(updateDirectory, "TacticalDisplay.Updater.exe");
        DataSourceDebugLog.Info(
            "Update",
            $"Starting automatic update | currentExe={currentExePath} stagingExe={newExePath} updater={updaterExePath}");

        await DownloadFileAsync(result.AssetDownloadUri, newExePath, progress, cancellationToken);
        if (result.AssetSha256DownloadUri is null)
        {
            progress?.Report(new UpdateProgress("Update checksum is missing.", null));
            DataSourceDebugLog.Warn("Update", $"Automatic update failed; checksum asset missing | release={result.LatestTag}");
            return false;
        }

        progress?.Report(new UpdateProgress("Verifying update...", null));
        var expectedSha256 = await DownloadSha256Async(result.AssetSha256DownloadUri, cancellationToken);
        if (string.IsNullOrWhiteSpace(expectedSha256) ||
            !VerifySha256(newExePath, expectedSha256))
        {
            progress?.Report(new UpdateProgress("Update verification failed.", null));
            DataSourceDebugLog.Warn("Update", $"Automatic update failed; checksum verification failed | release={result.LatestTag} downloadedExe={newExePath}");
            return false;
        }

        progress?.Report(new UpdateProgress("Preparing installer...", null));
        if (!TryExtractUpdater(updaterExePath))
        {
            DataSourceDebugLog.Warn("Update", $"Automatic update failed; embedded updater extraction failed | updater={updaterExePath}");
            return false;
        }

        progress?.Report(new UpdateProgress("Installing update and restarting...", null));
        DataSourceDebugLog.Info("Update", $"Launching updater | updater={updaterExePath} sourceExe={newExePath} targetExe={currentExePath}");
        List<string> arguments = [Environment.ProcessId.ToString(), newExePath, currentExePath];
        if (result.IsDowngrade) arguments.Add(NoConfirmationArgument);
        Process.Start(new ProcessStartInfo
        {
            FileName = updaterExePath,
            WorkingDirectory = updateDirectory,
            UseShellExecute = true
        }
        .WithArguments([.. arguments]));

        return true;
    }

    public Task<bool> DownloadAndStartUpdateAsync(UpdateCheckResult result, CancellationToken cancellationToken) =>
        DownloadAndStartUpdateAsync(result, null, cancellationToken);

    public static void OpenReleasesPage(Uri releaseUri)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = releaseUri.ToString(),
            UseShellExecute = true
        });
    }

    internal static SemanticVersion? GetCurrentVersion()
    {
        var assembly = Assembly.GetExecutingAssembly();
        return SemanticVersion.Parse(assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion)
            ?? SemanticVersion.Parse(assembly.GetName().Version?.ToString());
    }

    private static Uri? ResolveAppAssetDownloadUrl(JsonElement releaseRoot) =>
        ResolveAssetDownloadUrl(releaseRoot, AppAssetName);

    private static Uri? ResolveAssetDownloadUrl(JsonElement releaseRoot, string assetName)
    {
        if (!releaseRoot.TryGetProperty("assets", out var assets) ||
            assets.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.TryGetProperty("name", out var nameProperty)
                ? nameProperty.GetString()
                : null;
            if (!string.Equals(name, assetName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var downloadUrl = asset.TryGetProperty("browser_download_url", out var downloadUrlProperty)
                ? downloadUrlProperty.GetString()
                : null;
            return string.IsNullOrWhiteSpace(downloadUrl) ? null : new Uri(downloadUrl);
        }

        return null;
    }

    private static string BuildUserAgent(SemanticVersion? version) =>
        $"Tactical-Situation-Display/{version?.ToString() ?? "0.0"}";

    private static async Task DownloadFileAsync(
        Uri uri,
        string targetPath,
        IProgress<UpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var client = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(2)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(BuildUserAgent(GetCurrentVersion()));
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        var contentLength = response.Content.Headers.ContentLength;
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var target = File.Create(targetPath);
        var buffer = new byte[128 * 1024];
        long totalRead = 0;
        int read;
        progress?.Report(new UpdateProgress("Downloading update...", contentLength.HasValue ? 0 : null));
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            totalRead += read;
            var percent = contentLength.HasValue && contentLength.Value > 0
                ? Math.Clamp(totalRead * 100.0 / contentLength.Value, 0, 100)
                : (double?)null;
            progress?.Report(new UpdateProgress("Downloading update...", percent));
        }
    }

    private static async Task<string?> DownloadSha256Async(Uri uri, CancellationToken cancellationToken)
    {
        using var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(BuildUserAgent(GetCurrentVersion()));
        var text = await client.GetStringAsync(uri, cancellationToken);
        return ParseSha256(text);
    }

    private static string? ParseSha256(string text)
    {
        foreach (var token in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = token.Trim();
            if (trimmed.Length == 64 && trimmed.All(Uri.IsHexDigit))
            {
                return trimmed;
            }
        }

        return null;
    }

    private static bool VerifySha256(string path, string expectedSha256)
    {
        using var stream = File.OpenRead(path);
        var actualSha256 = Convert.ToHexString(SHA256.HashData(stream));
        return string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryExtractUpdater(string targetPath)
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream(EmbeddedUpdaterResourceName);
        if (stream is not null)
        {
            using var manifestTarget = File.Create(targetPath);
            stream.CopyTo(manifestTarget);
            return true;
        }

        var resource = Application.GetResourceStream(new Uri(EmbeddedUpdaterResourceName, UriKind.Relative));
        if (resource is null)
        {
            return false;
        }

        using var target = File.Create(targetPath);
        resource.Stream.CopyTo(target);
        return true;
    }
}

public sealed record UpdateCheckResult(
    SemanticVersion CurrentVersion,
    SemanticVersion LatestVersion,
    string LatestTag,
    Uri ReleaseUri,
    Uri? AssetDownloadUri,
    Uri? AssetSha256DownloadUri,
    IReadOnlyList<VersionNotes> ReleaseNotes)
{
    public bool IsDowngrade => LatestVersion.CompareTo(CurrentVersion) < 0;
}

public sealed record UpdateProgress(string Message, double? Percent);

internal static class ProcessStartInfoExtensions
{
    public static ProcessStartInfo WithArguments(this ProcessStartInfo startInfo, params string[] arguments)
    {
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }
}
