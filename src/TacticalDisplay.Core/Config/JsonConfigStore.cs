using System.Text.Json;
using System.Text.Json.Nodes;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.Core.Config;

public sealed class JsonConfigStore
{
    private const string TrafficMinimumMigrated = "TrafficMinimum200FtMigrated";
    private const string CorruptTimestampFormat = "yyyyMMddHHmmss";
    private const string LastGoodSuffix = ".last-good";
    // Reads happen once at startup and may wait longer than saves, which run on the UI thread.
    private const int ReadAttempts = 25;
    private const int WriteAttempts = 5;
    private static readonly TimeSpan FileRetryDelay = TimeSpan.FromMilliseconds(40);
    private static readonly System.Reflection.PropertyInfo[] SettingProperties =
        typeof(TacticalDisplaySettings).GetProperties().Where(static property => property.CanWrite).ToArray();
    private readonly HashSet<string> _unreadPaths = new(StringComparer.OrdinalIgnoreCase);

    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string ConfigDirectory { get; }

    public JsonConfigStore(string configDirectory)
    {
        ConfigDirectory = configDirectory;
        Directory.CreateDirectory(ConfigDirectory);
    }

    /// <summary>What went wrong during loading, for the log; null when every file loaded cleanly.</summary>
    public string? LoadWarning { get; private set; }

    public TacticalDisplaySettings LoadDisplaySettings()
    {
        var path = Path.Combine(ConfigDirectory, "display.json");
        if (!File.Exists(path))
        {
            var defaults = new TacticalDisplaySettings();
            TryWrite("display.json", () => SaveDisplaySettings(defaults));
            return defaults;
        }

        string json;
        try { json = ReadAllTextWithRetry(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The content is unknown but probably fine: leave the file alone, and keep a copy before anything overwrites it.
            _unreadPaths.Add(path);
            AddWarning($"display.json could not be read ({ex.Message}); using the last working copy or defaults for this session");
            return TryLoadLastGoodSettings(path) ?? new TacticalDisplaySettings();
        }

        if (!TryParseSettings(json, out var settings, out var repaired))
        {
            TryWrite("display.json", () => BackupCorruptFile(path));
            var restored = TryLoadLastGoodSettings(path);
            AddWarning(restored is null
                ? "display.json was corrupt; using defaults"
                : "display.json was corrupt; restored the last working copy");
            settings = restored ?? new TacticalDisplaySettings();
            TryWrite("display.json", () => SaveDisplaySettings(settings));
            return settings;
        }

        if (repaired.Count > 0)
        {
            AddWarning($"display.json had invalid values, which were reset: {string.Join(", ", repaired)}");
            TryWrite("display.json", () => CopyCorruptFile(path));
            MigrateTrafficMinimum(path, json, settings, save: false);
            TryWrite("display.json", () => SaveDisplaySettings(settings));
            return settings;
        }

        MigrateTrafficMinimum(path, json, settings, save: true);
        KeepLastGoodCopy(path);
        return settings;
    }

    public void SaveDisplaySettings(TacticalDisplaySettings settings)
    {
        var path = Path.Combine(ConfigDirectory, "display.json");
        var document = JsonSerializer.SerializeToNode(settings, _jsonOptions)!.AsObject();
        document[TrafficMinimumMigrated] = true;
        PreserveUnreadFile(path);
        WriteAllTextAtomic(path, document.ToJsonString(_jsonOptions));
    }

    private TacticalDisplaySettings? TryLoadLastGoodSettings(string path)
    {
        try
        {
            var backupPath = path + LastGoodSuffix;
            if (!File.Exists(backupPath)) return null;
            var json = ReadAllTextWithRetry(backupPath);
            if (!TryParseSettings(json, out var settings, out _)) return null;
            MigrateTrafficMinimum(path, json, settings, save: false);
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Reads settings one by one when needed, so that a single bad value costs only that value.</summary>
    private bool TryParseSettings(string json, out TacticalDisplaySettings settings, out List<string> repaired)
    {
        settings = new TacticalDisplaySettings();
        repaired = [];
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            try { settings = document.RootElement.Deserialize<TacticalDisplaySettings>(_jsonOptions)!; }
            catch (JsonException) { settings = ReadPropertiesSeparately(document.RootElement, repaired); }

            RepairInvalidValues(settings, repaired);
            ApplyDisplaySettingMigrations(settings);
            RepairRangeScale(settings, repaired);
            ValidateDisplaySettings(settings);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private TacticalDisplaySettings ReadPropertiesSeparately(JsonElement root, List<string> repaired)
    {
        var settings = new TacticalDisplaySettings();
        foreach (var property in root.EnumerateObject())
        {
            var target = SettingProperties.FirstOrDefault(candidate => string.Equals(candidate.Name, property.Name, StringComparison.OrdinalIgnoreCase));
            if (target is null) continue;
            try { target.SetValue(settings, property.Value.Deserialize(target.PropertyType, _jsonOptions)); }
            catch (Exception ex) when (ex is JsonException or ArgumentException or System.Reflection.TargetException) { repaired.Add(target.Name); }
        }
        return settings;
    }

    private static void RepairInvalidValues(TacticalDisplaySettings settings, List<string> repaired)
    {
        var defaults = new TacticalDisplaySettings();
        foreach (var property in SettingProperties)
        {
            // These two are derived from their older single-value settings when missing.
            if (property.Name is nameof(settings.AirspaceFirCodes) or nameof(settings.AirspaceActivationUrls)) continue;
            var value = property.GetValue(settings);
            var defaultValue = property.GetValue(defaults);
            var valid = value switch
            {
                null => defaultValue is null,
                double number => double.IsFinite(number),
                Enum option => Enum.IsDefined(option.GetType(), option),
                _ => true
            };
            if (!valid) Reset(property.Name);
        }

        ResetUnless(settings.PollRateHz > 0, nameof(settings.PollRateHz));
        ResetUnless(settings.RenderRateFps > 0, nameof(settings.RenderRateFps));
        ResetUnless(settings.StaleSeconds > 0, nameof(settings.StaleSeconds));
        ResetUnless(settings.RemoveAfterSeconds > 0, nameof(settings.RemoveAfterSeconds));
        ResetUnless(settings.TrailLengthSeconds > 0, nameof(settings.TrailLengthSeconds));
        ResetUnless(settings.MinTrackedAltitudeFt >= 0, nameof(settings.MinTrackedAltitudeFt));
        ResetUnless(settings.MaxTrackedAltitudeFt > 0, nameof(settings.MaxTrackedAltitudeFt));
        if (settings.MaxTrackedAltitudeFt < settings.MinTrackedAltitudeFt)
        {
            Reset(nameof(settings.MinTrackedAltitudeFt));
            Reset(nameof(settings.MaxTrackedAltitudeFt));
        }
        ResetUnless(!string.IsNullOrWhiteSpace(settings.XPlane12ApiBaseUrl), nameof(settings.XPlane12ApiBaseUrl));
        ResetUnless(!string.IsNullOrWhiteSpace(settings.VatsimDataFeedUrl), nameof(settings.VatsimDataFeedUrl));
        ResetUnless(!string.IsNullOrWhiteSpace(settings.AirspaceFirCode), nameof(settings.AirspaceFirCode));
        ResetUnless(!string.IsNullOrWhiteSpace(settings.AirspaceDataBaseUrl), nameof(settings.AirspaceDataBaseUrl));
        if (settings.KneepadPages.RemoveAll(static page => page is null) > 0) repaired.Add(nameof(settings.KneepadPages));
        if (settings.Hotkeys.RemoveAll(static binding => binding is null) > 0) repaired.Add(nameof(settings.Hotkeys));

        void ResetUnless(bool valid, string name) { if (!valid) Reset(name); }
        void Reset(string name)
        {
            var property = SettingProperties.First(candidate => candidate.Name == name);
            property.SetValue(settings, property.GetValue(defaults));
            if (!repaired.Contains(name)) repaired.Add(name);
        }
    }

    private static void RepairRangeScale(TacticalDisplaySettings settings, List<string> repaired)
    {
        if (settings.RangeScaleOptionsNm.Any(static range => range <= 0))
        {
            settings.RangeScaleOptionsNm = settings.RangeScaleOptionsNm.Where(static range => range > 0).ToArray();
            repaired.Add(nameof(settings.RangeScaleOptionsNm));
        }
        if (settings.RangeScaleOptionsNm.Contains(settings.SelectedRangeNm)) return;
        var fallback = new TacticalDisplaySettings().SelectedRangeNm;
        settings.SelectedRangeNm = settings.RangeScaleOptionsNm.MinBy(range => System.Math.Abs((long)range - fallback));
        repaired.Add(nameof(settings.SelectedRangeNm));
    }

    private void MigrateTrafficMinimum(string path, string json, TacticalDisplaySettings settings, bool save)
    {
        if (settings.MinTrackedAltitudeFt != 200)
        {
            return;
        }

        using var source = JsonDocument.Parse(json);
        // Later duplicates win, as in deserialization; JsonNode would throw on them.
        var document = new JsonObject();
        foreach (var property in source.RootElement.EnumerateObject())
            document[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        if (document[TrafficMinimumMigrated] is JsonValue marker &&
            marker.TryGetValue<bool>(out var migrated) && migrated)
        {
            return;
        }

        settings.MinTrackedAltitudeFt = 0;
        if (!save) return;
        foreach (var key in document.Select(property => property.Key)
                     .Where(key => string.Equals(key, nameof(settings.MinTrackedAltitudeFt), StringComparison.OrdinalIgnoreCase))
                     .ToArray())
        {
            document[key] = 0;
        }
        document[TrafficMinimumMigrated] = true;

        try
        {
            WriteAllTextAtomic(path, document.ToJsonString(_jsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not save the VTSD traffic altitude migration: {0}", ex.Message);
        }
    }

    public ClassificationConfig LoadClassification()
    {
        return new ClassificationConfig
        {
            FriendCallsigns = LoadCallsignSet("friends.json"),
            PackageCallsigns = LoadCallsignSet("package.json"),
            SupportCallsigns = LoadCallsignSet("support.json")
        };
    }

    public void SaveClassification(ClassificationConfig classification)
    {
        SaveCallsignSet("friends.json", classification.FriendCallsigns);
        SaveCallsignSet("package.json", classification.PackageCallsigns);
        SaveCallsignSet("support.json", classification.SupportCallsigns);
    }

    private void SaveCallsignSet(string fileName, IEnumerable<string> callsigns)
    {
        var path = Path.Combine(ConfigDirectory, fileName);
        PreserveUnreadFile(path);
        WriteAllTextAtomic(path, JsonSerializer.Serialize(callsigns.Order(StringComparer.Ordinal), _jsonOptions));
    }

    public Dictionary<string, ManualTargetMetadata> LoadManualTargetMetadata()
    {
        var path = Path.Combine(ConfigDirectory, "manual-targets.json");
        if (!File.Exists(path))
        {
            TryWrite("manual-targets.json", () => WriteAllTextAtomic(path, "{}"));
            return new Dictionary<string, ManualTargetMetadata>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var metadata = ReadManualTargetMetadata(path);
            KeepLastGoodCopy(path);
            return metadata;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _unreadPaths.Add(path);
            AddWarning($"manual-targets.json could not be read ({ex.Message}); using the last working copy for this session");
            return TryLoadLastGoodMetadata(path) ?? new Dictionary<string, ManualTargetMetadata>(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            TryWrite("manual-targets.json", () => BackupCorruptFile(path));
            var restored = TryLoadLastGoodMetadata(path);
            AddWarning(restored is null
                ? "manual-targets.json was corrupt and was emptied"
                : "manual-targets.json was corrupt; restored the last working copy");
            restored ??= new Dictionary<string, ManualTargetMetadata>(StringComparer.OrdinalIgnoreCase);
            TryWrite("manual-targets.json", () => SaveManualTargetMetadata(restored));
            return restored;
        }
    }

    private Dictionary<string, ManualTargetMetadata>? TryLoadLastGoodMetadata(string path)
    {
        try { return File.Exists(path + LastGoodSuffix) ? ReadManualTargetMetadata(path + LastGoodSuffix) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private Dictionary<string, ManualTargetMetadata> ReadManualTargetMetadata(string path)
    {
        var map = JsonSerializer.Deserialize<Dictionary<string, ManualTargetMetadata>>(ReadAllTextWithRetry(path), _jsonOptions) ?? [];
        var metadata = new Dictionary<string, ManualTargetMetadata>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, value) in map)
            if (value is not null) metadata[id] = value;
        return metadata;
    }

    public void SaveManualTargetMetadata(Dictionary<string, ManualTargetMetadata> metadata)
    {
        var path = Path.Combine(ConfigDirectory, "manual-targets.json");
        PreserveUnreadFile(path);
        WriteAllTextAtomic(path, JsonSerializer.Serialize(metadata, _jsonOptions));
    }

    private HashSet<string> LoadCallsignSet(string fileName)
    {
        var path = Path.Combine(ConfigDirectory, fileName);
        if (!File.Exists(path))
        {
            TryWrite(fileName, () => WriteAllTextAtomic(path, "[]"));
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        List<string> list;
        try
        {
            list = JsonSerializer.Deserialize<List<string>>(ReadAllTextWithRetry(path), _jsonOptions) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _unreadPaths.Add(path);
            AddWarning($"{fileName} could not be read ({ex.Message})");
            list = [];
        }
        catch (Exception)
        {
            AddWarning($"{fileName} was corrupt and was emptied");
            TryWrite(fileName, () =>
            {
                BackupCorruptFile(path);
                WriteAllTextAtomic(path, "[]");
            });
            list = [];
        }

        return list
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v.Trim().ToUpperInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static void ApplyDisplaySettingMigrations(TacticalDisplaySettings settings)
    {
        settings.AirspaceOpacity = System.Math.Clamp(settings.AirspaceOpacity, 0.1, 1.0);
        settings.AlertVolume = System.Math.Clamp(settings.AlertVolume, 0.0, 1.0);
        settings.AlertOutputDevice ??= string.Empty;
        settings.HiddenButtons ??= [];
        settings.MapOpacity = System.Math.Clamp(settings.MapOpacity, 0.0, 1.0);
        settings.MapLabelBackgroundOpacity = System.Math.Clamp(settings.MapLabelBackgroundOpacity, 0.0, 1.0);
        settings.TargetSymbolScale = System.Math.Clamp(settings.TargetSymbolScale, 0.6, 1.8);
        settings.WindowWidth = System.Math.Clamp(settings.WindowWidth, 640, 3840);
        settings.WindowHeight = System.Math.Clamp(settings.WindowHeight, 480, 2160);
        settings.SettingsWindowWidth = System.Math.Clamp(settings.SettingsWindowWidth, 620, 3840);
        settings.SettingsWindowHeight = System.Math.Clamp(settings.SettingsWindowHeight, 420, 2160);
        settings.VatsimCallsignRefreshSeconds = System.Math.Clamp(settings.VatsimCallsignRefreshSeconds, 15, 300);
        settings.TacticalLinkTelemetryRateHz = settings.TacticalLinkTelemetryRateHz >= 20 ? 20 : 10;
        settings.TacticalLinkInterestRadiusNm = System.Math.Clamp(settings.TacticalLinkInterestRadiusNm, 10, 500);

        // SimConnect traffic queries are limited to 200 km, which is just
        // under 108 NM. Migrate the old 120 NM option to the safe 100 NM max
        // and add the new 5 NM option to existing settings files.
        settings.RangeScaleOptionsNm = (settings.RangeScaleOptionsNm ?? [])
            .Select(range => range == 120 ? 100 : range)
            .Append(5)
            .Distinct()
            .OrderBy(range => range)
            .ToArray();

        if (settings.SelectedRangeNm == 120)
        {
            settings.SelectedRangeNm = 100;
        }

        settings.QnhRangeNm = System.Math.Clamp(settings.QnhRangeNm, QnhList.MinimumRangeNm, QnhList.MaximumRangeNm);
        settings.RenderRateFps = System.Math.Clamp(settings.RenderRateFps, 10, 120);

        settings.TrailLengthSeconds = System.Math.Clamp(settings.TrailLengthSeconds,
            TacticalDisplaySettings.MinimumTrailLengthSeconds, TacticalDisplaySettings.MaximumTrailLengthSeconds);

        if (string.Equals(settings.AirspaceActivationUrl, "https://lara-backend.lusep.fi/topsky/lara.txt", StringComparison.OrdinalIgnoreCase))
        {
            settings.AirspaceActivationUrl = "https://lara-backend.lusep.fi/data/reservations/efin.json";
        }

        settings.AirspaceFirCodes = NormalizeAirspaceFirCodes(settings.AirspaceFirCode, settings.AirspaceFirCodes);
        settings.AirspaceActivationUrls = NormalizeAirspaceActivationUrls(settings.AirspaceActivationUrl, settings.AirspaceActivationUrls);

        settings.KneepadContentMode = NormalizeKneepadContentMode(settings.KneepadContentMode);
        settings.KneepadMissionInformation ??= string.Empty;
        settings.KneepadImagePath ??= string.Empty;
        settings.KneepadUrl ??= string.Empty;
        if (settings.KneepadPages.Count == 0)
        {
            settings.KneepadPages.Add(new KneepadPage
            {
                ContentMode = string.IsNullOrWhiteSpace(settings.KneepadMissionInformation) &&
                    string.IsNullOrWhiteSpace(settings.KneepadImagePath) &&
                    string.IsNullOrWhiteSpace(settings.KneepadUrl)
                        ? "Empty"
                        : settings.KneepadContentMode,
                MissionInformation = settings.KneepadMissionInformation,
                ImagePath = settings.KneepadImagePath,
                Url = settings.KneepadUrl
            });
        }

        foreach (var page in settings.KneepadPages)
        {
            page.ContentMode = NormalizeKneepadContentMode(page.ContentMode);
            page.MissionInformation ??= string.Empty;
            page.ImagePath ??= string.Empty;
            page.Url ??= string.Empty;
            page.PdfPath ??= string.Empty;
            page.PdfPageNumber = System.Math.Max(1, page.PdfPageNumber);
        }

        settings.SelectedKneepadPageIndex = System.Math.Clamp(settings.SelectedKneepadPageIndex, 0, settings.KneepadPages.Count - 1);

        settings.Hotkeys ??= [];
        foreach (var defaultBinding in HotkeyDefaults.CreateDefaultBindings())
        {
            var existing = settings.Hotkeys.FirstOrDefault(binding =>
                string.Equals(binding.Action, defaultBinding.Action, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                settings.Hotkeys.Add(defaultBinding);
                continue;
            }

            existing.Action = defaultBinding.Action;
            existing.Keyboard ??= string.Empty;
            existing.Gamepad ??= string.Empty;
        }

        settings.Hotkeys = settings.Hotkeys
            .Where(static binding => HotkeyDefaults.Actions.Any(action =>
                string.Equals(action.Action, binding.Action, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    private static void ValidateDisplaySettings(TacticalDisplaySettings settings)
    {
        if (settings.RangeScaleOptionsNm.Length == 0 ||
            settings.RangeScaleOptionsNm.Any(range => range <= 0) ||
            !settings.RangeScaleOptionsNm.Contains(settings.SelectedRangeNm))
        {
            throw new InvalidDataException("Display settings contain an invalid range scale.");
        }

        if (!Enum.IsDefined(settings.OrientationMode) ||
            !Enum.IsDefined(settings.DirectionReferenceMode) ||
            !Enum.IsDefined(settings.LabelMode) ||
            !Enum.IsDefined(settings.AlertSounds) ||
            !Enum.IsDefined(settings.CategoryFilter))
        {
            throw new InvalidDataException("Display settings contain an invalid enum value.");
        }

        if (!IsPositive(settings.PollRateHz) ||
            settings.TacticalLinkTelemetryRateHz is not (10 or 20) ||
            !IsPositive(settings.TacticalLinkInterestRadiusNm) ||
            !IsPositive(settings.RenderRateFps) ||
            !IsPositive(settings.StaleSeconds) ||
            !IsPositive(settings.RemoveAfterSeconds) ||
            !IsFiniteNonNegative(settings.MinTrackedAltitudeFt) ||
            !IsPositive(settings.MaxTrackedAltitudeFt) ||
            settings.MaxTrackedAltitudeFt < settings.MinTrackedAltitudeFt ||
            !IsPositive(settings.WindowWidth) ||
            !IsPositive(settings.WindowHeight) ||
            !IsPositive(settings.TargetSymbolScale) ||
            !IsPositive(settings.VatsimCallsignRefreshSeconds) ||
            !IsPositive(settings.TrailLengthSeconds))
        {
            throw new InvalidDataException("Display settings contain invalid timing or filter values.");
        }

        if (string.IsNullOrWhiteSpace(settings.XPlane12ApiBaseUrl) ||
            string.IsNullOrWhiteSpace(settings.VatsimDataFeedUrl) ||
            string.IsNullOrWhiteSpace(settings.AirspaceFirCode) ||
            settings.AirspaceFirCodes.Length == 0 ||
            settings.AirspaceFirCodes.Any(string.IsNullOrWhiteSpace) ||
            string.IsNullOrWhiteSpace(settings.AirspaceDataBaseUrl) ||
            settings.AirspaceActivationUrls.Any(string.IsNullOrWhiteSpace) ||
            !settings.KneepadPages.All(static page => IsValidKneepadContentMode(page.ContentMode)) ||
            !settings.Hotkeys.All(static binding => !string.IsNullOrWhiteSpace(binding.Action)))
        {
            throw new InvalidDataException("Display settings contain invalid URL or FIR values.");
        }
    }

    private static bool IsPositive(double value) => double.IsFinite(value) && value > 0;

    private static bool IsFiniteNonNegative(double value) => double.IsFinite(value) && value >= 0;

    private static bool IsValidKneepadContentMode(string mode) =>
        string.Equals(mode, "Empty", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(mode, "Mission", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(mode, "Image", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(mode, "Url", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(mode, "Pdf", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeKneepadContentMode(string? mode) =>
        string.Equals(mode, "Image", StringComparison.OrdinalIgnoreCase) ? "Image" :
        string.Equals(mode, "Url", StringComparison.OrdinalIgnoreCase) ? "Url" :
        string.Equals(mode, "Pdf", StringComparison.OrdinalIgnoreCase) ? "Pdf" :
        string.Equals(mode, "Mission", StringComparison.OrdinalIgnoreCase) ? "Mission" :
        string.Equals(mode, "Empty", StringComparison.OrdinalIgnoreCase) ? "Empty" :
        "Mission";

    private static string[] NormalizeAirspaceFirCodes(string legacyFirCode, IEnumerable<string>? firCodes)
    {
        var normalized = (firCodes ?? [])
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (normalized.Length > 0)
        {
            return normalized;
        }

        return string.IsNullOrWhiteSpace(legacyFirCode)
            ? ["efin", "eett"]
            : [legacyFirCode.Trim().ToLowerInvariant()];
    }

    private static string[] NormalizeAirspaceActivationUrls(string legacyActivationUrl, IEnumerable<string>? activationUrls)
    {
        const string EfinActivationUrl = "https://lara-backend.lusep.fi/data/reservations/efin.json";
        const string EettActivationUrl = "https://lara-backend.lusep.fi/data/reservations/eett.json";

        var normalized = (activationUrls ?? [])
            .Append(legacyActivationUrl)
            .Append(EfinActivationUrl)
            .Append(EettActivationUrl)
            .Select(static value => string.Equals(value, "https://lara-backend.lusep.fi/topsky/lara.txt", StringComparison.OrdinalIgnoreCase)
                ? EfinActivationUrl
                : value)
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return normalized.Length == 0 ? [EfinActivationUrl, EettActivationUrl] : normalized;
    }

    /// <summary>Copies the saved settings aside before an older version, which can discard them, takes over.</summary>
    public void BackUpBeforeDowngrade(string currentVersion)
    {
        foreach (var fileName in new[] { "display.json", "manual-targets.json" })
        {
            var path = Path.Combine(ConfigDirectory, fileName);
            if (File.Exists(path)) File.Copy(path, $"{path}.from-{currentVersion}", overwrite: true);
        }
    }

    private void AddWarning(string message) => LoadWarning = LoadWarning is null ? message : $"{LoadWarning}; {message}";

    /// <summary>Loading must succeed even where the folder is read-only or a file is locked.</summary>
    private void TryWrite(string fileName, Action write)
    {
        try { write(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AddWarning($"{fileName} could not be written ({ex.Message})");
        }
    }

    private void PreserveUnreadFile(string path)
    {
        if (!_unreadPaths.Contains(path)) return;
        CopyCorruptFile(path);
        _unreadPaths.Remove(path);
    }

    private static void KeepLastGoodCopy(string path)
    {
        try { WriteAllTextAtomic(path + LastGoodSuffix, ReadAllTextWithRetry(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not keep a copy of {0}: {1}", Path.GetFileName(path), ex.Message);
        }
    }

    private static void BackupCorruptFile(string path)
    {
        if (File.Exists(path)) File.Move(path, CreateCorruptPath(path));
    }

    private static void CopyCorruptFile(string path)
    {
        if (File.Exists(path)) File.Copy(path, CreateCorruptPath(path));
    }

    private static string CreateCorruptPath(string path)
    {
        var timestamp = DateTimeOffset.UtcNow.ToString(CorruptTimestampFormat, System.Globalization.CultureInfo.InvariantCulture);
        var backupPath = $"{path}.corrupt-{timestamp}";
        for (var attempt = 1; File.Exists(backupPath); attempt++) backupPath = $"{path}.corrupt-{timestamp}-{attempt}";
        return backupPath;
    }

    private static string ReadAllTextWithRetry(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return File.ReadAllText(path); }
            catch (Exception ex) when (attempt < ReadAttempts && ex is (IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(FileRetryDelay);
            }
        }
    }

    private static void WriteAllTextAtomic(string path, string contents)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write))
            {
                stream.Write(System.Text.Encoding.UTF8.GetBytes(contents));
                // Without this a power loss can leave a renamed but empty file.
                stream.Flush(flushToDisk: true);
            }

            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(tempPath, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (attempt < WriteAttempts && ex is (IOException or UnauthorizedAccessException))
                {
                    // Virus scanners and backup tools hold files open for a moment.
                    Thread.Sleep(FileRetryDelay);
                }
            }
        }
        catch
        {
            try { File.Delete(tempPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
