using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using TacticalDisplay.App.Services;

namespace TacticalDisplay.App.Data;

/// <summary>
/// Reads the order in which an aircraft fills its tanks from its flight_model.cfg. MSFS has no variable for it, and the bridge
/// can only open files of its own package. Aircraft that MSFS streams or encrypts have no readable file; they have no known order.
/// </summary>
public sealed partial class MsfsTankPriorityReader(Func<string?> aircraftFile, Func<string?> community2024Folder)
{
    private static readonly string[] PackageFolders = ["Community2024", "Community", "Official2024", "Official2020"];
    private static readonly Dictionary<string, string> LegacyTankIds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Center1"] = "center",
        ["Center2"] = "center2",
        ["Center3"] = "center3",
        ["External1"] = "external1",
        ["External2"] = "external2",
        ["LeftMain"] = "left-main",
        ["LeftAux"] = "left-aux",
        ["LeftTip"] = "left-tip",
        ["RightMain"] = "right-main",
        ["RightAux"] = "right-aux",
        ["RightTip"] = "right-tip"
    };
    private string? _key;
    private IReadOnlyDictionary<string, int>? _priorities;

    /// <summary>A higher value is filled first and emptied last. Null when the order is unknown or does not fit these tanks.</summary>
    public IReadOnlyDictionary<string, int>? Read(AarBridgeFuelState fuel)
    {
        if (fuel.Tanks.Length < 2 || aircraftFile() is not { Length: > 0 } file) return null;
        var key = file + "|" + string.Join("|", fuel.Tanks.Select(tank => FormattableString.Invariant($"{tank.TankId}:{tank.CapacityKg:0}")));
        if (key == _key) return _priorities;
        try { _priorities = Find(file, fuel); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _priorities = null;
            DataSourceDebugLog.Warn("MSFS-AAR", $"Tank order could not be read | aircraft={file} error={ex.Message}");
        }
        _key = key;
        DataSourceDebugLog.Info("MSFS-AAR", $"Tank order | aircraft={file} priorities={(_priorities is null ? "unknown" : string.Join(",", _priorities.Select(item => $"{item.Key}:{item.Value}")))}");
        return _priorities;
    }

    private Dictionary<string, int>? Find(string file, AarBridgeFuelState fuel)
    {
        // MSFS names the aircraft as SimObjects\Airplanes\<aircraft>\..., with or without the folder of the package before it.
        var match = AircraftFolder().Match(file.Replace('/', '\\'));
        if (!match.Success || match.Groups["name"].Value is "." or ".." || Path.GetDirectoryName(community2024Folder()) is not { Length: > 0 } root) return null;
        Dictionary<string, int>? result = null;
        foreach (var package in PackageFolders.Select(folder => Path.Combine(root, folder)).Where(Directory.Exists).SelectMany(Directory.EnumerateDirectories))
        {
            var aircraft = Path.Combine(package, "SimObjects", match.Groups["kind"].Value, match.Groups["name"].Value);
            if (!Directory.Exists(aircraft)) continue;
            // An MSFS 2024 aircraft has common values and variants that replace some of them.
            var common = Path.Combine(aircraft, "common", "config", "flight_model.cfg");
            var shared = File.Exists(common) ? File.ReadAllLines(common) : [];
            foreach (var config in Directory.EnumerateFiles(aircraft, "flight_model.cfg", SearchOption.AllDirectories))
            {
                if (Parse(shared.Concat(File.ReadLines(config)), fuel) is not { } found) continue;
                // Variants that fit equally well but disagree leave the order unknown.
                if (result is not null && !found.All(item => result[item.Key] == item.Value)) return null;
                result = found;
            }
        }
        return result;
    }

    /// <summary>Returns the order only if the file describes exactly the tanks of the running aircraft.</summary>
    internal static Dictionary<string, int>? Parse(IEnumerable<string> lines, AarBridgeFuelState fuel)
    {
        var tanks = new Dictionary<string, (int? Priority, double Capacity, double Unusable)>(StringComparer.Ordinal);
        var legacy = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var raw in lines)
        {
            var line = raw.Split(';')[0].Trim();
            if (ModernTank().Match(line) is { Success: true } modern)
            {
                var values = modern.Groups["values"].Value.Split('#').Select(part => part.Split(':', 2)).Where(part => part.Length == 2)
                    .GroupBy(part => part[0].Trim(), StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.Last()[1].Trim(), StringComparer.OrdinalIgnoreCase);
                double Number(string name) => values.TryGetValue(name, out var text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : 0;
                tanks["tank-" + int.Parse(modern.Groups["index"].Value, CultureInfo.InvariantCulture)] =
                    (values.ContainsKey("Priority") ? (int)Number("Priority") : null, Number("Capacity"), Number("UnusableCapacity"));
            }
            else if (LegacyOrder().Match(line) is { Success: true } order)
            {
                legacy.Clear();
                var groups = order.Groups["values"].Value.Split(',');
                for (var index = 0; index < groups.Length; index++)
                    foreach (var name in groups[index].Split('-', StringSplitOptions.TrimEntries))
                        if (LegacyTankIds.TryGetValue(name, out var id)) legacy[id] = index + 1;
            }
        }

        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var tank in fuel.Tanks)
        {
            if (legacy.TryGetValue(tank.TankId, out var legacyPriority)) result[tank.TankId] = legacyPriority;
            else if (tanks.TryGetValue(tank.TankId, out var entry) && entry.Priority is { } priority)
            {
                var gallons = tank.CapacityKg / (fuel.FuelWeightPerGallonLb * 0.45359237);
                var tolerance = Math.Max(1, gallons * 0.02);
                if (!(Math.Abs(entry.Capacity - gallons) <= tolerance || Math.Abs(entry.Capacity - entry.Unusable - gallons) <= tolerance)) return null;
                result[tank.TankId] = priority;
            }
            else return null;
        }
        return result;
    }

    [GeneratedRegex(@"(?:^|\\)SimObjects\\(?<kind>[^\\]+)\\(?<name>[^\\]+)\\", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AircraftFolder();
    [GeneratedRegex(@"^Tank\.(?<index>\d{1,3})\s*=(?<values>.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ModernTank();
    [GeneratedRegex(@"^fuel_tank_priority\s*=(?<values>.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LegacyOrder();
}
