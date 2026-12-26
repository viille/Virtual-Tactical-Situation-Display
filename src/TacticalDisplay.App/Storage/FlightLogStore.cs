using System.IO;
using System.Text.Json;
using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App.Storage;

/// <summary>The last flights of the user, newest first.</summary>
public sealed class FlightLogStore(string path)
{
    private const int KeptFlights = 30;
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, IgnoreReadOnlyProperties = true };

    public List<FlightRecord> Load()
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<List<FlightRecord>>(File.ReadAllText(path), Options) ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            DataSourceDebugLog.Warn("Flights", $"The saved flights cannot be read | {ex.Message}");
            return [];
        }
    }

    public void Save(List<FlightRecord> flights)
    {
        if (flights.Count > KeptFlights) flights.RemoveRange(KeptFlights, flights.Count - KeptFlights);
        try
        {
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
