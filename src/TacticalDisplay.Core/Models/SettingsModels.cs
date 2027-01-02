using TacticalDisplay.Core.Services;

namespace TacticalDisplay.Core.Models;

public sealed class TacticalDisplaySettings
{
    public string DataSourceMode { get; set; } = "Demo";
    public string? MsfsExePath { get; set; }
    public string? PreferredSimConnectDllPath { get; set; }
    public string? Msfs2024CommunityFolder { get; set; }
    public string XPlane12ApiBaseUrl { get; set; } = "http://localhost:8086/";
    public bool EnableWebServer { get; set; } = true;
    public bool EnableWebServerLanAccess { get; set; } = true;
    public bool EnableVatsimCallsignLookup { get; set; } = true;
    public string VatsimDataFeedUrl { get; set; } = "https://data.vatsim.net/v3/vatsim-data.json";
    public double VatsimCallsignRefreshSeconds { get; set; } = 15;
    public string OwnCallsign { get; set; } = string.Empty;
    public bool TacticalLinkAutoReconnect { get; set; } = true;
    public int TacticalLinkTelemetryRateHz { get; set; } = 10;
    public string AarFuelUnit { get; set; } = "KG";
    /// <summary>The last tanker track, to start from the next time.</summary>
    public string AarTrack { get; set; } = string.Empty;
    public double TacticalLinkInterestRadiusNm { get; set; } = 200;
    public bool TacticalLinkDebugDiagnostics { get; set; }
    /// <summary>Null until the user chooses; release candidate builds then receive candidates and final builds do not.</summary>
    public bool? ReceivePrereleaseUpdates { get; set; }
    public bool EnableDiagnosticTelemetry { get; set; }
    public bool DiagnosticTelemetryConsentAsked { get; set; }
    public bool EnableDataSourceDebugLogging { get; set; }
    public double WindowWidth { get; set; } = 1280;
    public double WindowHeight { get; set; } = 840;
    public double SettingsWindowWidth { get; set; } = 760;
    public double SettingsWindowHeight { get; set; } = 680;
    /// <summary>Null until the settings have been open once.</summary>
    public double? SettingsWindowLeft { get; set; }
    public double? SettingsWindowTop { get; set; }
    public double MinTrackedAltitudeFt { get; set; }

    public bool IncludesTrafficAltitude(double altitudeFt) =>
        double.IsFinite(altitudeFt) &&
        (MinTrackedAltitudeFt == 0 || altitudeFt >= MinTrackedAltitudeFt) &&
        altitudeFt <= MaxTrackedAltitudeFt;

    public double MaxTrackedAltitudeFt { get; set; } = 80000;
    public int[] RangeScaleOptionsNm { get; set; } = [5, 10, 20, 40, 80, 100];
    public int SelectedRangeNm { get; set; } = 40;
    public ScopeOrientationMode OrientationMode { get; set; } = ScopeOrientationMode.HeadingUp;
    public DirectionReferenceMode DirectionReferenceMode { get; set; } = DirectionReferenceMode.True;
    public bool ShowMapLayer { get; set; } = true;
    public double MapOpacity { get; set; } = 0.65;
    public double MapLabelBackgroundOpacity { get; set; } = 0.75;
    public bool ShowRangeRings { get; set; } = true;
    public double TargetSymbolScale { get; set; } = 1.0;
    public bool ShowAirspaceBoundaries { get; set; } = true;
    public bool ShowControlledAirspaceLayer { get; set; }
    public bool ShowAtcSectors { get; set; }
    /// <summary>Buttons beside the radar that the user does not want.</summary>
    public string[] HiddenButtons { get; set; } = [];
    /// <summary>The ADIZ and the Russian border.</summary>
    public bool AdizWarnings { get; set; } = true;
    public bool AreaAlerts { get; set; } = true;
    public bool BingoFuel { get; set; } = true;
    public bool PushNumbers { get; set; } = true;
    public double QnhRangeNm { get; set; } = QnhList.DefaultRangeNm;
    /// <summary>Show the QNH in inHg instead of hPa.</summary>
    public bool QnhInInches { get; set; }
    public bool AirRefueling { get; set; } = true;
    /// <summary>The receiver's TACAN to the tanker.</summary>
    public bool TankerGuidance { get; set; } = true;
    public bool TankerTracks { get; set; } = true;
    /// <summary>Off until it has been flown with three aircraft. It applies when joining as tanker.</summary>
    public bool SeveralReceivers { get; set; }
    public bool RefuelingSounds { get; set; } = true;
    public bool FlightReports { get; set; } = true;
    public bool FlightReportsInUtc { get; set; }
    /// <summary>Off at first: a recording has the callsigns and positions of other pilots.</summary>
    public bool RecordFlights { get; set; }
    /// <summary>Fuel to have left on arrival. Null means a tenth of the tanks.</summary>
    public double? BingoReserveKg { get; set; }
    /// <summary>The tanks of the aircraft that the reserve was set for.</summary>
    public double? BingoReserveCapacityKg { get; set; }
    public AlertSoundMode AlertSounds { get; set; } = AlertSoundMode.ToneAndVoice;
    /// <summary>Tell the pilot when the ACK hotkey has no key or button.</summary>
    public bool AckHotkeyReminder { get; set; } = true;
    public bool AckContinuesRefueling { get; set; } = true;
    public double AlertVolume { get; set; } = 0.8;
    /// <summary>Empty for the default device of Windows.</summary>
    public string AlertOutputDevice { get; set; } = string.Empty;
    public bool AtcListCollapsed { get; set; }
    public bool ShowOnlyActiveAirspaceBoundaries { get; set; } = true;
    public bool ShowUpcomingAirspaceBookings { get; set; }
    public double AirspaceOpacity { get; set; } = 1.0;
    /// <summary>Names from MapColors. An unknown name gives the default color.</summary>
    public string ActiveAirspaceColor { get; set; } = "Yellow";
    public string UpcomingAirspaceColor { get; set; } = "Yellow";
    public string AtcColor { get; set; } = "Blue";
    public string AirspaceFirCode { get; set; } = "efin";
    public string[] AirspaceFirCodes { get; set; } = ["efin", "eett"];
    public string AirspaceDataBaseUrl { get; set; } = "https://raw.githubusercontent.com/ottotuhkunen/virtual-lara-airspace-data/main/data";
    public string AirspaceActivationUrl { get; set; } = "https://lara-backend.lusep.fi/data/reservations/efin.json";
    public string[] AirspaceActivationUrls { get; set; } =
    [
        "https://lara-backend.lusep.fi/data/reservations/efin.json",
        "https://lara-backend.lusep.fi/data/reservations/eett.json"
    ];
    public bool ShowBullseye { get; set; }
    public double? BullseyeLatitudeDeg { get; set; }
    public double? BullseyeLongitudeDeg { get; set; }
    public string KneepadContentMode { get; set; } = "Mission";
    public string KneepadMissionInformation { get; set; } = string.Empty;
    public string KneepadImagePath { get; set; } = string.Empty;
    public string KneepadUrl { get; set; } = string.Empty;
    public List<KneepadPage> KneepadPages { get; set; } = [];
    public int SelectedKneepadPageIndex { get; set; }
    public bool Declutter { get; set; }
    public bool TrailsEnabled { get; set; } = true;
    public LabelMode LabelMode { get; set; } = LabelMode.Minimal;
    public CategoryFilterMode CategoryFilter { get; set; } = CategoryFilterMode.All;
    public const double MinimumTrailLengthSeconds = 10;
    public const double MaximumTrailLengthSeconds = 600;
    public double TrailLengthSeconds { get; set; } = 90;
    public double PollRateHz { get; set; } = 10;
    /// <summary>The refresh rate of versions before 0.16.4-rc.5. Only read when no turn rate has been chosen.</summary>
    public double RenderRateFps { get; set; } = 24;
    /// <summary>How often the desktop display is drawn in a turn; null until the user chooses.</summary>
    public double? TurnRateHz { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public double EffectiveTurnRateHz
    {
        get
        {
            var rate = TurnRateHz ?? (RenderRateFps == 24 ? 60 : RenderRateFps);
            return double.IsFinite(rate) ? System.Math.Clamp(rate, 10, 120) : 60;
        }
    }
    public double StaleSeconds { get; set; } = 4;
    public double RemoveAfterSeconds { get; set; } = 12;
    public List<HotkeyBinding> Hotkeys { get; set; } = HotkeyDefaults.CreateDefaultBindings();
}

public sealed class HotkeyBinding
{
    public string Action { get; set; } = string.Empty;
    public string Keyboard { get; set; } = string.Empty;
    public string Gamepad { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;

    /// <summary>The action can be started with a key or a button.</summary>
    public bool IsUsable() => IsEnabled && !(string.IsNullOrWhiteSpace(Keyboard) && string.IsNullOrWhiteSpace(Gamepad));
}

public enum AlertSoundMode
{
    Off,
    ToneOnly,
    ToneAndVoice
}

public static class HotkeyDefaults
{
    public static readonly IReadOnlyList<HotkeyActionDefinition> Actions =
    [
        // First, because it is needed in a hurry and has no key at first.
        new("ack", "Acknowledge alert (ACK)", string.Empty, string.Empty),
        new("range-up", "Range: see farther", string.Empty, "DPadUp"),
        new("range-down", "Range: see closer", string.Empty, "DPadDown"),
        new("orientation", "North up or heading up", string.Empty, "Y"),
        new("map", "Map on or off", string.Empty, string.Empty),
        new("declutter", "Declutter on or off", "Ctrl+D", "X"),
        new("trails", "Trails on or off", string.Empty, string.Empty),
        new("bullseye", "Bullseye: set or clear", string.Empty, string.Empty),
        new("intercept", "Intercept: choose a target", string.Empty, "A"),
        new("labels", "Labels: more or less", string.Empty, "B"),
        new("airspace", "V-LARA areas on or off", string.Empty, string.Empty),
        new("area", "Standard or tactical map", string.Empty, string.Empty),
        new("atc", "Open ATC on or off", string.Empty, string.Empty),
        new("pin", "Pin on top", "Ctrl+T", string.Empty),
        new("fullscreen", "Fullscreen on or off", "Ctrl+Shift+F", string.Empty),
        new("settings", "Settings: open or close", "Ctrl+H", "Start"),
        new("kneepad", "Kneepad: open or close", "Ctrl+K", "Back"),
        new("kneepad-prev", "Previous kneepad page", "Ctrl+PageUp", "LeftShoulder"),
        new("kneepad-next", "Next kneepad page", "Ctrl+PageDown", "RightShoulder"),
    ];

    public static List<HotkeyBinding> CreateDefaultBindings() =>
        Actions
            .Select(static action => new HotkeyBinding
            {
                Action = action.Action,
                Keyboard = action.Keyboard,
                Gamepad = action.Gamepad,
                IsEnabled = true
            })
            .ToList();
}

public sealed record HotkeyActionDefinition(string Action, string DisplayName, string Keyboard, string Gamepad);

public sealed class KneepadPage
{
    public string ContentMode { get; set; } = "Empty";
    public string MissionInformation { get; set; } = string.Empty;
    public string ImagePath { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string PdfPath { get; set; } = string.Empty;
    /// <summary>The page that was open last, from 1.</summary>
    public int PdfPageNumber { get; set; } = 1;
}

public sealed class ClassificationConfig
{
    public HashSet<string> FriendCallsigns { get; init; } = [];
    public HashSet<string> PackageCallsigns { get; init; } = [];
    public HashSet<string> SupportCallsigns { get; init; } = [];
}
