using System.IO;
using System.Text.Json;
using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App.Storage;

/// <summary>The last flights of the user, newest first.</summary>
public sealed class FlightLogStore(string path)
{
    private const int KeptFlights = 30;
    private bool _hasUnreadFlights;
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, IgnoreReadOnlyProperties = true };

    public List<FlightRecord> Load()
    {
        try
        {
            return Read();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            DataSourceDebugLog.Warn("Flights", $"The saved flights cannot be read | {ex.Message}");
            _hasUnreadFlights = true;
            return [];
        }
    }

    private List<FlightRecord> Read() =>
        File.Exists(path) ? JsonSerializer.Deserialize<List<FlightRecord>>(File.ReadAllText(path), Options) ?? [] : [];

    /// <summary>
    /// The file could not be read at the start. Another program may have held it for a moment, so its flights are added now.
    /// A damaged file is kept under another name. When it still cannot be read, this throws, so that nothing is written over it.
    /// </summary>
    private void KeepUnreadFlights(List<FlightRecord> flights)
    {
        if (!_hasUnreadFlights) return;
        try
        {
            flights.AddRange(Read());
        }
        catch (JsonException)
        {
            File.Move(path, $"{path}.unread-{DateTime.Now:yyyyMMdd-HHmmss-fff}");
        }
        _hasUnreadFlights = false;
    }

    public void Save(List<FlightRecord> flights)
    {
        try
        {
            KeepUnreadFlights(flights);
            if (flights.Count > KeptFlights) flights.RemoveRange(KeptFlights, flights.Count - KeptFlights);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(flights, Options));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DataSourceDebugLog.Warn("Flights", $"The flights cannot be saved | {ex.Message}");
        }
    }
}
