using System.IO;
using System.Text.Json;
using TacticalDisplay.App.Cloud;

namespace TacticalDisplay.App.Storage;

public sealed class CloudOverlaySettingsStore
{
    private readonly string _path;
    public CloudOverlaySettingsStore(string path) => _path = path;
    public void Apply(IEnumerable<Collection> collections)
    {
        var entries = Load();
        foreach (var collection in collections)
        {
            if (!entries.TryGetValue(collection.Slug, out var entry)) continue;
            collection.ShowKneepadPages = entry.ShowKneepadPages; collection.ShowMapFeaturesOnRadar = entry.ShowMapFeaturesOnRadar; collection.CacheOffline = entry.CacheOffline; collection.IsActive = entry.IsActive;
        }
    }
    public void Save(IEnumerable<Collection> collections)
    {
        // The list can be incomplete while it loads or offline, so the choices for the other collections stay.
        var entries = Load();
        foreach (var x in collections)
            entries[x.Slug] = new Entry
            {
                ShowKneepadPages = x.ShowKneepadPages,
                ShowMapFeaturesOnRadar = x.ShowMapFeaturesOnRadar,
                CacheOffline = x.CacheOffline,
                IsActive = x.IsActive
            };
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!); var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(entries, JsonOptions.Options)); File.Move(temp, _path, true);
    }
    private Dictionary<string, Entry> Load()
    {
        try { return File.Exists(_path) ? JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(_path), JsonOptions.Options) ?? [] : []; }
        catch (Exception ex) when (ex is IOException or JsonException) { return []; }
    }
    private sealed class Entry
    {
        public bool ShowKneepadPages { get; set; } = true;
        public bool ShowMapFeaturesOnRadar { get; set; }
        public bool CacheOffline { get; set; } = true;
        public bool IsActive { get; set; }
    }
}
