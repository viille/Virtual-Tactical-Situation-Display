using System.Text.Json.Nodes;
using TacticalDisplay.Core.Config;
using Xunit;

namespace TacticalDisplay.Tests;

/// <summary>The files in TestData were written by 0.16.4-rc.10, with values other than the defaults.</summary>
public sealed class SettingsUpgradeTests
{
    [Fact]
    public void EverySettingOf0164IsKept()
    {
        var folder = Directory.CreateTempSubdirectory("vtsd-upgrade").FullName;
        try
        {
            var source = Path.Combine(AppContext.BaseDirectory, "TestData", "settings-0.16.4");
            var files = Directory.GetFiles(source).Select(path => Path.GetFileName(path)).ToArray();
            Assert.Equal(5, files.Length);
            foreach (var file in files) File.Copy(Path.Combine(source, file), Path.Combine(folder, file));

            var store = new JsonConfigStore(folder);
            var settings = store.LoadDisplaySettings();
            store.SaveDisplaySettings(settings);
            store.SaveClassification(store.LoadClassification());
            store.SaveManualTargetMetadata(store.LoadManualTargetMetadata());

            Assert.Null(store.LoadWarning);
            var lost = new List<string>();
            foreach (var file in files) Compare(file, Read(source, file), Read(folder, file), lost);
            Assert.Empty(lost);
            // What is new starts with its default.
            Assert.True(settings.AdizWarnings && settings.PushNumbers && settings.HiddenButtons.Length == 0);
            Assert.Contains(settings.Hotkeys, hotkey => hotkey is { Action: "ack", Keyboard: "" });
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    private static JsonNode? Read(string folder, string file) => JsonNode.Parse(File.ReadAllText(Path.Combine(folder, file)));

    /// <summary>A list may only become longer.</summary>
    private static void Compare(string path, JsonNode? before, JsonNode? after, List<string> lost)
    {
        if (before is JsonObject values)
            foreach (var (name, value) in values)
                if (after is JsonObject others && others.ContainsKey(name)) Compare($"{path}.{name}", value, others[name], lost);
                else lost.Add($"{path}.{name}");
        else if (before is JsonArray items && after is JsonArray kept && kept.Count >= items.Count)
            for (var i = 0; i < items.Count; i++) Compare($"{path}[{i}]", items[i], kept[i], lost);
        else if (!JsonNode.DeepEquals(before, after)) lost.Add($"{path}: {before} -> {after}");
    }
}
