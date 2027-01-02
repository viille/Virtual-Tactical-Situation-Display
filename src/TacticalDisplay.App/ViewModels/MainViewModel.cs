using System.Windows.Media.Imaging;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using TacticalDisplay.App.Commands;
using TacticalDisplay.App.Cloud;
using TacticalDisplay.App.Data;
using TacticalDisplay.App.Services;
using TacticalDisplay.App.TacticalLink;
using TacticalDisplay.Core.Config;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using KneepadPage = TacticalDisplay.Core.Models.KneepadPage;

namespace TacticalDisplay.App.ViewModels;

public sealed partial class MainViewModel : ViewModelBase, IAsyncDisposable
{
    private static readonly TimeSpan CommandRefreshThreshold = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan CommandRefreshThrottle = TimeSpan.FromSeconds(1);
    private readonly JsonConfigStore _configStore;
    private readonly ClassificationConfig _classification;
    private readonly AirspaceDataService _airspaceDataService = new();
    private TrafficRepository _repository = new();
    private ITrafficDataFeed _feed;
    private readonly TacticalLinkClient _tacticalLink;
    private readonly AarClient _aarClient;
    private readonly CallsignSharingClient _callsignSharing;
    private readonly PushNumberClient _pushNumbers;
    private readonly AarFuelTransferCoordinator _aarFuelTransferCoordinator;
    private AarViewModel? _aarViewModel;
    public AarViewModel Aar => _aarViewModel!;
    private readonly AuthService _auth;
    private bool _showTacticalLinkMenu;
    private string _tacticalLinkMessage = "TacticalLink is disconnected.";
    private string _msfsAarBridgeStatusText = "Checking MSFS 2024 package folder…";
    private readonly Msfs2024PackagePathResolver _msfsPackagePathResolver = new();
    private readonly MsfsAarBridgeInstaller _msfsAarBridgeInstaller = new();
    private readonly string? _bundledAarBridgeVersion = MsfsAarBridgeInstaller.ReadBundledVersion(typeof(MainViewModel).Assembly);
    private string _msfsAarBridgeNoticeText = string.Empty;
    private bool _msfsAarBridgeNeededAction;
    private readonly DispatcherTimer _tacticalTelemetryTimer;
    private OwnshipState? _latestOwnship;
    private readonly DispatcherTimer _renderTimer;
    private static readonly TimeSpan CalculationInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan TurnEndDelay = TimeSpan.FromMilliseconds(500);
    private const double VisibleHeadingChangeDeg = 0.02;
    private readonly HeadingSmoother _headingSmoother = new();
    private bool _hasNewData;
    private long _calculatedAt;
    private long _headingMovedAt;
    private static readonly TimeSpan SteadyFrameInterval = TimeSpan.FromMilliseconds(1000.0 / 24);
    private readonly DispatcherTimer _airspaceTimer;
    private static readonly TimeSpan AtcRefreshInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan QnhRefreshInterval = TimeSpan.FromMinutes(5);
    private readonly VatsimAtcService _atcService = new();
    private readonly DispatcherTimer _atcTimer;
    private IReadOnlyList<AtcSector> _loadedAtcSectors = [];
    private IReadOnlyList<AtcSector> _openAtcSectors = [];
    private IReadOnlyList<AirspaceArea> _loadedAirspaces = [];
    private IReadOnlyList<AtcSector> _atcSectors = [];
    private (IReadOnlyList<AtcSector> Source, double LatitudeDeg, double LongitudeDeg, int RangeNm)? _atcLayout;
    private IReadOnlyList<AtcListGroup> _atcList = [];
    private string _atcListNote = string.Empty;
    private string _atcText = "ATC: off";
    private DateTimeOffset _atcRequestedAt = DateTimeOffset.MinValue;
    private bool _atcLoading;
    private bool _atcFailed;
    private IReadOnlyList<QnhReport> _qnhReports = [];
    private DateTimeOffset _qnhRequestedAt = DateTimeOffset.MinValue;
    private bool _qnhFailed;
    private AtcListGroup? _qnh;
    private readonly CancellationTokenSource _runCts = new();
    private TacticalPicture? _picture;
    private IReadOnlyList<AirspaceArea> _airspaces = [];
    // MSFS needs minutes to load, so failing to connect before this is normal and needs no diagnostics.
    private static readonly TimeSpan MsfsConnectionPatience = TimeSpan.FromSeconds(90);
    private string _connectionText = "Waiting for simulator";
    private string _connectionGuidance = string.Empty;
    private readonly AdizMonitor _adizMonitor = new();
    private readonly AreaMonitor _areaMonitor = new();
    private readonly AlertSoundPolicy _alertSoundPolicy = new();
    private readonly AlertSoundPlayer _alertSoundPlayer = new();
    private readonly AlertSoundQueue _alertSoundQueue = new();
    private static readonly TimeSpan AckGuard = TimeSpan.FromSeconds(3);
    private readonly AarSoundTracker _aarSoundTracker = new();
    private long? _ackNeededAt;
    private bool _aarPanelOpen;
    private bool _wasAarPanelShown;
    private bool _wasTankerJoined;
    private bool _wasRefueling;
    private (string Unit, string Track) _savedAarOptions;
    private bool _atcListOpenWithAar;
    private readonly PdfBriefing _pdfBriefing = new(WindowsPdf.OpenAsync);
    private (string Path, int Number)? _pdfRequest;
    private string? _pdfShownPath;
    private CancellationTokenSource? _pdfCancellation;
    private bool _hasAdizClearance;
    private string _alertText = string.Empty;
    private bool _isAlertUrgent;
    private bool _canClearAdiz;
    private bool _showsAck;
    private bool _needsAck;
    private long _adizClearanceChangedAt;
    private bool _msfsRunning;
    private bool _retryAarBridgeUpdate;
    private DateTimeOffset _msfsCheckedAt = DateTimeOffset.MinValue;
    private string _simConnectText = "N/A";
    private string _trafficText = "0 contacts";
    private string _sourceText = string.Empty;
    private string _webDisplayPairingText = string.Empty;
    private string _webDisplayText = "Web: starting";
    private string _airspaceText = "Airspace: loading";
    private string _bullseyeLatitudeText = string.Empty;
    private string _bullseyeLongitudeText = string.Empty;
    private string _bullseyeText = "Bullseye: off";
    private string _xPlane12ApiBaseUrlText = string.Empty;
    private string _minTrackedAltitudeFtText = string.Empty;
    private bool _simConnected;
    private int _refreshCounter;
    private DateTimeOffset _rateWindowStart = DateTimeOffset.UtcNow;
    private string _refreshRateText = "0.0 Hz";
    private string _selectedDataSource = DataSourceModes.Demo;
    private bool _showSettings;
    private bool _isAlwaysOnTop;
    private bool _showKneepad;
    private bool _showBullseyePopup;
    private bool _bullseyeSelectionArmed;
    private bool _interceptSelectionArmed;
    private string? _interceptTargetId;
    private bool _hasActiveCloudCollections;
    private Uri? _cloudDashboardUri;
    private CloudKneepadPageViewModel? _selectedCloudKneepadPage;
    private Dictionary<string, ManualTargetMetadata> _manualTargetMetadata;
    private bool _showSimConnectDebugOnFailure;
    private DateTimeOffset? _simConnectCheckingStartedAt;
    private DateTimeOffset _lastCommandRefreshAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastUpkeepAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastSaveRetryAt = DateTimeOffset.MinValue;
    private bool _airspacesLoaded;
    private bool _settingsSaveFailed;
    private bool _manualTargetsSaveFailed;

    public MainViewModel()
    {
        AppDataPaths.MigrateLegacyConfigIfNeeded();
        var configPath = ResolveConfigDirectory();
        DataSourceDebugLog.Info("App", $"Application startup | version={UpdateCheckService.GetCurrentVersion()} runtime={Environment.Version} os={Environment.OSVersion.Version} configDir={configPath} logFile={DataSourceDebugLog.CurrentLogFilePath}");
        _configStore = new JsonConfigStore(configPath);
        Settings = _configStore.LoadDisplaySettings();
        // High-volume diagnostics must always start disabled, regardless of the saved setting.
        Settings.EnableDataSourceDebugLogging = false;
        DataSourceDebugLog.SetEnabled(false);
        DataSourceDebugLog.DisabledByTimeLimit += () =>
        {
            Settings.EnableDataSourceDebugLogging = false;
            Raise(nameof(DataSourceDebugLoggingEnabled));
        };
        Settings.AarFuelUnit = string.Equals(Settings.AarFuelUnit, "LB", StringComparison.OrdinalIgnoreCase) ? "LB" : "KG";
        _savedAarOptions = (Settings.AarFuelUnit, Settings.AarTrack);
        Settings.Msfs2024CommunityFolder = _msfsPackagePathResolver.ResolveCommunity2024(Settings.Msfs2024CommunityFolder) ?? Settings.Msfs2024CommunityFolder;
        RefreshMsfsAarBridgeStatus();
        _classification = _configStore.LoadClassification();
        _manualTargetMetadata = _configStore.LoadManualTargetMetadata();
        if (_configStore.LoadWarning is { } loadWarning) DataSourceDebugLog.Important("Config", loadWarning);
        Settings.DataSourceMode = DataSourceModes.Normalize(Settings.DataSourceMode);
        // After a crash the same flight goes on, and its targets keep their numbers. The watchdog sets the variable.
        if (DataSourceModes.IsMsfs(Settings.DataSourceMode) && Environment.GetEnvironmentVariable("TACTICALDISPLAY_RESTARTED_AFTER_CRASH") != "1") TargetMarks.ForgetMsfsTargets(_manualTargetMetadata);
        _auth = CloudBootstrapper.Provider.GetRequiredService<AuthService>();
        _auth.StateChanged += OnCloudAuthStateChanged;
        _tacticalLink = new TacticalLinkClient(CloudBootstrapper.Provider.GetRequiredService<VtsdCloudClient>());
        _aarClient = new AarClient(_tacticalLink, _runCts.Token);
        _callsignSharing = new CallsignSharingClient(_tacticalLink, _runCts.Token);
        _pushNumbers = new PushNumberClient(_tacticalLink, _runCts.Token);
        _tacticalLink.StateChanged += OnTacticalLinkStateChanged;
        _feed = TrafficFeedFactory.Create(Settings, () => _tacticalLink.NearbyPeers, _callsignSharing);
        _aarFuelTransferCoordinator = new AarFuelTransferCoordinator(_aarClient, () => _feed as IAarFuelAdapter,
            () => _aarViewModel?.ProtectedReserveKg ?? 0, _runCts.Token);
        _aarViewModel = new AarViewModel(_aarClient, _aarFuelTransferCoordinator, _tacticalLink, Settings,
            () => _feed as IAarFuelAdapter, () => TacticalLinkPeers, () => LiveOwnship, () => _tacticalLink.LocalCapabilities.Contains("aar.tanker"),
            () => _tacticalLink.LocalCapabilities.Contains("aar.receiver"), () => IsTacticalLinkConnected,
            UpdateAarSampling, _runCts.Token);
        _aarViewModel.PropertyChanged += OnAarViewModelPropertyChanged;
        Buttons = new ScopeButtons(Settings, id => id switch
        {
            "DCLR" => Settings.Declutter,
            "INT" => InterceptModeActive,
            "KNEE" => ShowKneepad,
            "TAC" => ShowTacticalLinkMenu,
            "QRA" => Qra is { IsOn: true },
            _ => false
        }, SaveSettings);
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(Settings) or nameof(InterceptModeActive) or nameof(ShowKneepad) or nameof(ShowTacticalLinkMenu)) Buttons.Refresh();
        };
        Bingo = new BingoViewModel(Settings, () => LiveOwnship, () => (_feed as IOwnFuelSource)?.ReadOwnFuel(), _aarViewModel,
            _atcService.GetCatalogAsync, SaveSettings, _runCts.Token);
        Qra = CreateQra();
        Qra.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(QraViewModel.IsOn)) Buttons.Refresh();
        };
        Flights = CreateFlightLog();
        Replay = CreateReplay();
        _aarClient.EventReceived += OnAarEventReceived;
        _feed.ConnectionChanged += OnConnectionChanged;
        _feed.SnapshotReceived += OnSnapshotReceived;
        if (_feed is IAarPoseSource initialPoseSource) initialPoseSource.AarPoseSampled += OnAarPoseSampled;
        if (_feed is IAarFuelAdapter initialFuelAdapter) initialFuelAdapter.FuelSampled += OnAarFuelSampled;
        if (_feed is IAarBridgeRuntimeStatusSource initialBridgeStatus)
        {
            initialBridgeStatus.BridgeRuntimeStateChanged += OnAarBridgeRuntimeStateChanged;
            RefreshMsfsAarBridgeStatus();
        }

        ToggleOrientationCommand = CreateUiCommand(nameof(ToggleOrientationCommand), ToggleOrientation);
        IncreaseRangeCommand = CreateUiCommand(nameof(IncreaseRangeCommand), IncreaseRange);
        DecreaseRangeCommand = CreateUiCommand(nameof(DecreaseRangeCommand), DecreaseRange);
        IncreaseMapOpacityCommand = CreateUiCommand(nameof(IncreaseMapOpacityCommand), () => AdjustMapOpacity(0.05));
        DecreaseMapOpacityCommand = CreateUiCommand(nameof(DecreaseMapOpacityCommand), () => AdjustMapOpacity(-0.05));
        IncreaseMapOverlayOpacityCommand = CreateUiCommand(nameof(IncreaseMapOverlayOpacityCommand), () => AdjustMapOverlayOpacity(0.05));
        DecreaseMapOverlayOpacityCommand = CreateUiCommand(nameof(DecreaseMapOverlayOpacityCommand), () => AdjustMapOverlayOpacity(-0.05));
        IncreaseTargetSymbolScaleCommand = CreateUiCommand(nameof(IncreaseTargetSymbolScaleCommand), () => AdjustTargetSymbolScale(0.1));
        DecreaseTargetSymbolScaleCommand = CreateUiCommand(nameof(DecreaseTargetSymbolScaleCommand), () => AdjustTargetSymbolScale(-0.1));
        ToggleDeclutterCommand = CreateUiCommand(nameof(ToggleDeclutterCommand), ToggleDeclutter);
        ToggleMapCommand = CreateUiCommand(nameof(ToggleMapCommand), ToggleMap);
        SwitchMapCommand = CreateUiCommand(nameof(SwitchMapCommand), SwitchMap);
        ToggleAirspaceCommand = CreateUiCommand(nameof(ToggleAirspaceCommand), ToggleAirspace);
        ToggleControlledAirspaceCommand = CreateUiCommand(nameof(ToggleControlledAirspaceCommand), ToggleControlledAirspace);
        AcknowledgeAlertCommand = CreateUiCommand(nameof(AcknowledgeAlertCommand), () => AcknowledgeAlert());
        TestAlertSoundCommand = CreateUiCommand(nameof(TestAlertSoundCommand), TestAlertSound);
        ToggleAdizClearanceCommand = CreateUiCommand(nameof(ToggleAdizClearanceCommand), ToggleAdizClearance);
        ToggleAarPanelCommand = CreateUiCommand(nameof(ToggleAarPanelCommand), () => SetAarPanelOpen(!ShowAarPanel));
        ToggleAtcSectorsCommand = CreateUiCommand(nameof(ToggleAtcSectorsCommand), ToggleAtcSectors);
        ToggleQnhUnitCommand = CreateUiCommand(nameof(ToggleQnhUnitCommand), ToggleQnhUnit);
        ToggleLabelsCommand = CreateUiCommand(nameof(ToggleLabelsCommand), ToggleLabels);
        ToggleTrailsCommand = CreateUiCommand(nameof(ToggleTrailsCommand), ToggleTrails);
        ToggleBullseyeCommand = CreateUiCommand(nameof(ToggleBullseyeCommand), ToggleBullseye);
        ToggleInterceptCommand = CreateUiCommand(nameof(ToggleInterceptCommand), ToggleIntercept);
        ApplyBullseyeCommand = CreateUiCommand(nameof(ApplyBullseyeCommand), ApplyBullseye);
        ClearBullseyeCommand = CreateUiCommand(nameof(ClearBullseyeCommand), ClearBullseye);
        PickBullseyeCommand = CreateUiCommand(nameof(PickBullseyeCommand), PickBullseye);
        CancelBullseyeCommand = CreateUiCommand(nameof(CancelBullseyeCommand), CancelBullseye);
        ApplyDataSourceCommand = CreateUiCommand(nameof(ApplyDataSourceCommand), ApplyDataSource);
        ToggleSettingsCommand = CreateUiCommand(nameof(ToggleSettingsCommand), ToggleSettingsPanel);
        ToggleTacticalLinkMenuCommand = CreateUiCommand(nameof(ToggleTacticalLinkMenuCommand), ToggleTacticalLinkMenu);
        ConnectTacticalLinkCommand = CreateUiCommand(nameof(ConnectTacticalLinkCommand), () => _ = ConnectTacticalLinkAsync());
        DisconnectTacticalLinkCommand = CreateUiCommand(nameof(DisconnectTacticalLinkCommand), () => _ = DisconnectTacticalLinkAsync());
        SelectMsfs2024CommunityFolderCommand = CreateUiCommand(nameof(SelectMsfs2024CommunityFolderCommand), SelectMsfs2024CommunityFolder);
        InstallMsfsAarBridgeCommand = CreateUiCommand(nameof(InstallMsfsAarBridgeCommand), () => _ = InstallMsfsAarBridgeAsync());
        UninstallMsfsAarBridgeCommand = CreateUiCommand(nameof(UninstallMsfsAarBridgeCommand), UninstallMsfsAarBridge);
        ToggleAlwaysOnTopCommand = CreateUiCommand(nameof(ToggleAlwaysOnTopCommand), ToggleAlwaysOnTop);
        ToggleKneepadCommand = CreateUiCommand(nameof(ToggleKneepadCommand), ToggleKneepad);
        PreviousKneepadPageCommand = CreateUiCommand(nameof(PreviousKneepadPageCommand), PreviousKneepadPage);
        NextKneepadPageCommand = CreateUiCommand(nameof(NextKneepadPageCommand), NextKneepadPage);
        PreviousCloudKneepadPageCommand = CreateUiCommand(nameof(PreviousCloudKneepadPageCommand), PreviousCloudKneepadPage);
        NextCloudKneepadPageCommand = CreateUiCommand(nameof(NextCloudKneepadPageCommand), NextCloudKneepadPage);
        AddKneepadPageCommand = CreateUiCommand(nameof(AddKneepadPageCommand), AddKneepadPage);
        DeleteKneepadPageCommand = CreateUiCommand(nameof(DeleteKneepadPageCommand), DeleteKneepadPage);
        SetKneepadMissionPageCommand = CreateUiCommand(nameof(SetKneepadMissionPageCommand), SetKneepadMissionPage);
        SetKneepadImagePageCommand = CreateUiCommand(nameof(SetKneepadImagePageCommand), SetKneepadImagePage);
        SetKneepadPdfPageCommand = CreateUiCommand(nameof(SetKneepadPdfPageCommand), SetKneepadPdfPage);
        ImportKneepadPdfCommand = CreateUiCommand(nameof(ImportKneepadPdfCommand), ImportKneepadPdf);
        PreviousPdfPageCommand = CreateUiCommand(nameof(PreviousPdfPageCommand), () => TurnPdfPage(-1));
        NextPdfPageCommand = CreateUiCommand(nameof(NextPdfPageCommand), () => TurnPdfPage(1));
        SetKneepadUrlPageCommand = CreateUiCommand(nameof(SetKneepadUrlPageCommand), SetKneepadUrlPage);
        ImportKneepadImageCommand = CreateUiCommand(nameof(ImportKneepadImageCommand), ImportKneepadImage);
        ClearKneepadImageCommand = CreateUiCommand(nameof(ClearKneepadImageCommand), ClearKneepadImage);
        OpenDebugLogFolderCommand = CreateUiCommand(nameof(OpenDebugLogFolderCommand), OpenDebugLogFolder);
        ClearWebViewCookiesCommand = CreateUiCommand(nameof(ClearWebViewCookiesCommand), () => _ = SignOutOfKneepadPagesAsync());
        ResetHotkeysCommand = CreateUiCommand(nameof(ResetHotkeysCommand), ResetHotkeys);
        HotkeyRows = new ObservableCollection<HotkeyBindingViewModel>(
            HotkeyDefaults.Actions.Select(action => new HotkeyBindingViewModel(
                action.DisplayName,
                EnsureHotkeyBinding(action.Action),
                NotifyHotkeyBindingsChanged)));
        AirspaceRegionOptions = new ObservableCollection<AirspaceRegionOptionViewModel>(
            CreateAirspaceRegionOptions());
        HotkeyBindingViewModel.FindConflicts(HotkeyRows);

        // At a lower priority, frames come unevenly and a turn looks jerky.
        _renderTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = SteadyFrameInterval };
        _renderTimer.Tick += (_, _) =>
        {
            RefreshFrame();
            UpdateSimConnectCheckingTimeout();
            RunPeriodicUpkeep();
        };
        _renderTimer.Start();
        _tacticalTelemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000.0 / Settings.TacticalLinkTelemetryRateHz) };
        _tacticalTelemetryTimer.Tick += (_, _) => PublishLatestTacticalTelemetry();
        _tacticalTelemetryTimer.Start();
        _ = _feed.StartAsync(_runCts.Token);
        _airspaceTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        _airspaceTimer.Tick += (_, _) => _ = LoadAirspacesAsync();
        _airspaceTimer.Start();
        _ = LoadAirspacesAsync();
        _atcTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _atcTimer.Tick += (_, _) =>
        {
            UpdateAtcSectors();
            UpdateConnectionGuidance();
        };
        _atcTimer.Start();
        UpdateAtcSectors();
        InitializeBullseyeText();
        XPlane12ApiBaseUrlText = Settings.XPlane12ApiBaseUrl;
        MinTrackedAltitudeFtText = Settings.MinTrackedAltitudeFt.ToString("0.##", CultureInfo.InvariantCulture);

        UpdateSourceState(Settings.DataSourceMode);
    }

    public TacticalDisplaySettings Settings { get; }
    public bool SuppressModalDialogs { get; set; }
    public event EventHandler? HotkeyBindingsChanged;
    /// <summary>Opens the settings window or brings it to the front.</summary>
    public event EventHandler? SettingsRequested;

    public TacticalPicture? Picture
    {
        get => _picture;
        private set => SetField(ref _picture, value);
    }

    public IReadOnlyList<AirspaceArea> Airspaces
    {
        get => _airspaces;
        private set => SetField(ref _airspaces, value);
    }

    public string ConnectionText
    {
        get => _connectionText;
        private set => SetField(ref _connectionText, value);
    }

    /// <summary>What the pilot has to do next to see live traffic. Empty when nothing needs doing.</summary>
    public string ConnectionGuidanceText
    {
        get => _connectionGuidance;
        private set
        {
            SetField(ref _connectionGuidance, value);
            Raise(nameof(HasConnectionGuidance));
        }
    }
    public bool HasConnectionGuidance => ConnectionGuidanceText.Length > 0;
    public bool IsDemo => !IsReplay && !DataSourceModes.UsesSimulatorConnection(Settings.DataSourceMode);
    public string DemoBannerText => IsReplay ? ReplayBanner : ConnectionGuidance.DemoBanner;

    public BingoViewModel Bingo { get; }
    public ScopeButtons Buttons { get; }

    /// <summary>Not saved: the pilot has to ask for a clearance on every flight.</summary>
    public bool HasAdizClearance
    {
        get => _hasAdizClearance;
        private set => SetField(ref _hasAdizClearance, value);
    }

    public string AlertText
    {
        get => _alertText;
        private set => SetField(ref _alertText, value);
    }
    public bool IsAlertUrgent
    {
        get => _isAlertUrgent;
        private set => SetField(ref _isAlertUrgent, value);
    }
    /// <summary>The ACK button in the warning. After a press it stays in its place, so that a double click cannot press the button beside it.</summary>
    public bool ShowsAck
    {
        get => _showsAck;
        private set => SetField(ref _showsAck, value);
    }
    public bool NeedsAck
    {
        get => _needsAck;
        private set => SetField(ref _needsAck, value);
    }

    /// <summary>An alert can sound until it is acknowledged, but there is no key for that.</summary>
    public bool HasAckHotkeyNotice => Settings.AckHotkeyReminder && Settings.AlertSounds != AlertSoundMode.Off && (Settings.AdizWarnings || Settings.BingoFuel) &&
        !EnsureHotkeyBinding("ack").IsUsable();

    public bool AckContinuesRefueling
    {
        get => Settings.AckContinuesRefueling;
        set
        {
            if (Settings.AckContinuesRefueling == value) return;
            Settings.AckContinuesRefueling = value;
            SaveSettings();
            Raise();
        }
    }

    public bool AckHotkeyReminder
    {
        get => Settings.AckHotkeyReminder;
        set
        {
            if (Settings.AckHotkeyReminder == value) return;
            Settings.AckHotkeyReminder = value;
            SaveSettings();
            Raise();
            Raise(nameof(HasAckHotkeyNotice));
        }
    }

    public bool CanClearAdiz
    {
        get => _canClearAdiz;
        private set => SetField(ref _canClearAdiz, value);
    }

    public string TrafficText
    {
        get => _trafficText;
        private set => SetField(ref _trafficText, value);
    }

    public string SimConnectText
    {
        get => _simConnectText;
        private set
        {
            SetField(ref _simConnectText, value);
            Raise(nameof(SimulatorFooterText));
        }
    }

    public string SourceText
    {
        get => _sourceText;
        private set => SetField(ref _sourceText, value);
    }

    public string WebDisplayText
    {
        get => _webDisplayText;
        private set => SetField(ref _webDisplayText, value);
    }

    /// <summary>Open VATSIM sectors near the ownship, cut to the area around the scope.</summary>
    public IReadOnlyList<AtcSector> AtcSectors
    {
        get => _atcSectors;
        private set => SetField(ref _atcSectors, value);
    }

    /// <summary>The open frequencies nearby, in the panel beside the scope.</summary>
    public IReadOnlyList<AtcListGroup> AtcList
    {
        get => _atcList;
        private set
        {
            SetField(ref _atcList, value);
            Raise(nameof(HasPushNumbers));
        }
    }

    /// <summary>Then ATIS, which has no number, keeps the column empty.</summary>
    public bool HasPushNumbers => AtcList.Any(group => group.Positions.Any(position => position.PushNumber is not null));

    /// <summary>Tells why the list is empty. Without it, a failed download would look like no open ATC.</summary>
    public string AtcListNote
    {
        get => _atcListNote;
        private set => SetField(ref _atcListNote, value);
    }

    /// <summary>The airports nearby with their QNH, below the frequencies.</summary>
    public AtcListGroup? Qnh
    {
        get => _qnh;
        private set => SetField(ref _qnh, value);
    }

    public string UnicomText => VatsimAtcService.Unicom;
    public bool ShowAtcPanel => Settings.ShowAtcSectors;
    public bool AtcListExpanded
    {
        get => ShowAarPanel ? _atcListOpenWithAar : !Settings.AtcListCollapsed;
        set
        {
            if (ShowAarPanel)
            {
                SetField(ref _atcListOpenWithAar, value);
                return;
            }

            if (Settings.AtcListCollapsed == !value) return;
            Settings.AtcListCollapsed = !value;
            SaveSettings();
            Raise(nameof(AtcListExpanded));
        }
    }

    /// <summary>The panel stays while a refueling goes on, also without a connection.</summary>
    public bool ShowAarPanel => _aarPanelOpen && CanShowAarPanel;
    public bool CanShowAarPanel => _aarViewModel is { } aar && (Settings.AirRefueling && aar.CanUseAar || aar.HasShownOperation);
    /// <summary>Without the panel, the breakaway button is beside the radar.</summary>
    public bool ShowBreakawayButton => !ShowAarPanel && _aarViewModel?.HasAarOperation == true;

    /// <summary>Only with the panel open: a single tanker is selected without being asked for.</summary>

    /// <summary>The own track always, the others only with the panel open.</summary>
    public IReadOnlyList<AarTrackLine> AarTracks => _aarViewModel is not { } aar || IsReplay ? [] : ShowAarPanel ? aar.Tracks : [.. aar.Tracks.Where(track => track.IsOwn)];
    public IReadOnlyList<AarStationMark> AarMarks => _aarViewModel is not { } aar || IsReplay ? [] : aar.Marks;

    public void SetAarPanelOpen(bool isOpen)
    {
        _aarPanelOpen = isOpen;
        UpdateAarPanel();
    }

    public void OpenTacticalLinkMenu()
    {
        if (!ShowTacticalLinkMenu) ToggleTacticalLinkMenu();
    }

    public void CloseUtilityPanel()
    {
        ShowTacticalLinkMenu = false;
        Raise(nameof(ShowUtilityPanel));
    }

    private void UpdateAarPanel()
    {
        if (_aarViewModel is not { } aar) return;
        var isRefueling = aar.HasShownOperation;
        // Joining as tanker and a new refueling open the panel. Leaving the tanker role closes it.
        if ((aar.IsLocalTankerJoined && !_wasTankerJoined) || (isRefueling && !_wasRefueling)) _aarPanelOpen = true;
        else if (!aar.IsLocalTankerJoined && _wasTankerJoined && !isRefueling) _aarPanelOpen = false;
        _wasTankerJoined = aar.IsLocalTankerJoined;
        _wasRefueling = isRefueling;
        Raise(nameof(CanShowAarPanel));
        Raise(nameof(CanSwitchAirRefueling));
        Raise(nameof(ShowBreakawayButton));
        Raise(nameof(AarTracks));
        Raise(nameof(AarMarks));
        if (ShowAarPanel == _wasAarPanelShown) return;
        _wasAarPanelShown = ShowAarPanel;
        // The frequency list needs the same space, so it folds until the panel closes.
        _atcListOpenWithAar = false;
        Raise(nameof(ShowAarPanel));
        Raise(nameof(AtcListExpanded));
    }

    public string AtcToolTipText => $"Open VATSIM ATC positions and their frequencies\n{AtcText}";

    public string AtcText
    {
        get => _atcText;
        private set
        {
            SetField(ref _atcText, value);
            Raise(nameof(AtcToolTipText));
        }
    }

    public string AirspaceText
    {
        get => _airspaceText;
        private set => SetField(ref _airspaceText, value);
    }

    // The switches of the Functions tab.
    public bool AdizWarnings
    {
        get => Settings.AdizWarnings;
        set
        {
            Settings.AdizWarnings = value;
            _adizMonitor.Reset();
            HasAdizClearance = false;
            OnFunctionSwitched();
        }
    }

    public bool AreaAlerts
    {
        get => Settings.AreaAlerts;
        set
        {
            Settings.AreaAlerts = value;
            _areaMonitor.Reset();
            OnFunctionSwitched();
        }
    }

    public bool BingoFuel
    {
        get => Settings.BingoFuel;
        set
        {
            Settings.BingoFuel = value;
            if (!value) Bingo.TurnOff();
            OnFunctionSwitched();
        }
    }

    public bool PushNumbers
    {
        get => Settings.PushNumbers;
        set
        {
            Settings.PushNumbers = value;
            OnFunctionSwitched();
            UpdateAtcSectors();
        }
    }

    public double QnhRangeNm
    {
        get => Settings.QnhRangeNm;
        set
        {
            var range = Math.Round(Math.Clamp(value, QnhList.MinimumRangeNm, QnhList.MaximumRangeNm));
            if (Settings.QnhRangeNm == range) return;
            Settings.QnhRangeNm = range;
            Raise();
            UpdateAtcSectors();
        }
    }

    public bool AirRefueling
    {
        get => Settings.AirRefueling;
        set
        {
            if (!CanSwitchAirRefueling) return;
            Settings.AirRefueling = value;
            Raise(nameof(HasMsfsAarBridgeNotice));
            Raise(nameof(ShowAarBridgeSettings));
            OnFunctionSwitched();
        }
    }

    /// <summary>Other crews count on a tanker and on a refueling that goes on, so these end in the panel first.</summary>
    public bool CanSwitchAirRefueling => _aarViewModel is not { } aar || !aar.IsLocalTankerJoined && !aar.HasShownOperation;

    public bool TankerGuidance { get => Settings.TankerGuidance; set { Settings.TankerGuidance = value; OnFunctionSwitched(); } }
    public bool TankerTracks { get => Settings.TankerTracks; set { Settings.TankerTracks = value; OnFunctionSwitched(); } }
    public bool SeveralReceivers { get => Settings.SeveralReceivers; set { Settings.SeveralReceivers = value; OnFunctionSwitched(); } }
    public bool RefuelingSounds { get => Settings.RefuelingSounds; set { Settings.RefuelingSounds = value; OnFunctionSwitched(); } }

    public bool FlightReports { get => Settings.FlightReports; set { Settings.FlightReports = value; Flights.OnSwitched(); OnFunctionSwitched(); } }
    public bool RecordFlights { get => Settings.RecordFlights; set { Settings.RecordFlights = value; Flights.OnSwitched(); OnFunctionSwitched(); } }

    private void OnFunctionSwitched([System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        SaveSettings();
        Raise(name);
        Raise(nameof(HasAckHotkeyNotice));
        _aarViewModel?.NotifyContextChanged();
        UpdateAarPanel();
        UpdateAlerts();
    }

    public IReadOnlyList<string> AlertSoundOptions { get; } = ["Off", "Tone only", "Tone and voice"];

    /// <summary>The place in <see cref="AlertSoundOptions"/>, in the order of <see cref="AlertSoundMode"/>.</summary>
    public int AlertSoundIndex
    {
        get => (int)Settings.AlertSounds;
        set
        {
            if (value < 0 || Settings.AlertSounds == (AlertSoundMode)value) return;
            Settings.AlertSounds = (AlertSoundMode)value;
            if (Settings.AlertSounds == AlertSoundMode.Off) _alertSoundPlayer.Stop();
            SaveSettings();
            Raise();
            Raise(nameof(HasAckHotkeyNotice));
        }
    }

    public double AlertVolumePercent
    {
        get => Math.Round(Settings.AlertVolume * 100);
        set
        {
            var volume = Math.Clamp(value / 100, 0, 1);
            if (Math.Abs(Settings.AlertVolume - volume) < 0.001) return;
            Settings.AlertVolume = volume;
            SaveSettings();
            Raise();
            Raise(nameof(AlertVolumeText));
        }
    }
    public string AlertVolumeText => $"Volume {AlertVolumePercent:0}%";

    private const string DefaultAlertDevice = "Windows default";

    /// <summary>A chosen device stays in the list while it is unplugged. Until it is back, the Windows default is used.</summary>
    public IReadOnlyList<string> AlertDevices =>
        new[] { DefaultAlertDevice }.Concat(AlertSoundPlayer.GetDevices()).Append(SelectedAlertDevice!).Distinct().ToArray();

    public string? SelectedAlertDevice
    {
        get => Settings.AlertOutputDevice.Length == 0 ? DefaultAlertDevice : Settings.AlertOutputDevice;
        set
        {
            // The list box clears its selection while the list is read again.
            if (value is null || value == SelectedAlertDevice) return;
            Settings.AlertOutputDevice = value == DefaultAlertDevice ? string.Empty : value;
            SaveSettings();
            Raise();
        }
    }

    public bool ShowUpcomingAirspaceBookings
    {
        get => Settings.ShowUpcomingAirspaceBookings;
        set
        {
            if (Settings.ShowUpcomingAirspaceBookings == value) return;
            Settings.ShowUpcomingAirspaceBookings = value;
            SaveSettings();
            Raise();
            Raise(nameof(Airspaces));
        }
    }

    public double AirspaceOpacityPercent
    {
        get => Math.Round(Settings.AirspaceOpacity * 100);
        set
        {
            var opacity = Math.Clamp(value / 100.0, 0.1, 1.0);
            if (Math.Abs(Settings.AirspaceOpacity - opacity) < 0.001)
            {
                return;
            }

            Settings.AirspaceOpacity = opacity;
            Raise();
            Raise(nameof(AirspaceOpacityText));
            Raise(nameof(ColorPreviewSettings));
            Raise(nameof(Settings));
        }
    }

    public string AirspaceOpacityText => $"Area opacity: {AirspaceOpacityPercent:0}%";

    public ObservableCollection<AirspaceRegionOptionViewModel> AirspaceRegionOptions { get; }

    public double DisplayRefreshRateHz
    {
        get => Settings.EffectiveTurnRateHz;
        set
        {
            var rate = Math.Clamp(value, 10, 120);
            if (Settings.EffectiveTurnRateHz == rate)
                return;

            Settings.TurnRateHz = rate;
            Raise();
            Raise(nameof(Settings));
        }
    }

    public double TrailLengthSeconds
    {
        get => Settings.TrailLengthSeconds;
        set
        {
            var seconds = Math.Round(Math.Clamp(value, TacticalDisplaySettings.MinimumTrailLengthSeconds, TacticalDisplaySettings.MaximumTrailLengthSeconds));
            if (Settings.TrailLengthSeconds == seconds)
                return;

            Settings.TrailLengthSeconds = seconds;
            Raise();
            Raise(nameof(TrailLengthText));
        }
    }

    public string TrailLengthText => Settings.TrailLengthSeconds < 60
        ? $"Trail length: {Settings.TrailLengthSeconds:0} s"
        : $"Trail length: {TimeSpan.FromSeconds(Settings.TrailLengthSeconds):m\\:ss} min";

    public double MapOpacityPercent
    {
        get => Math.Round(Settings.MapOpacity * 100);
        set
        {
            var opacity = Math.Clamp(value / 100.0, 0.0, 1.0);
            if (Math.Abs(Settings.MapOpacity - opacity) < 0.001)
            {
                return;
            }

            Settings.MapOpacity = opacity;
            Raise();
            Raise(nameof(MapOpacityText));
            Raise(nameof(Settings));
        }
    }

    public string MapOpacityText => $"Map opacity: {MapOpacityPercent:0}%";

    public double MapLabelBackgroundOpacityPercent
    {
        get => Math.Round(Settings.MapLabelBackgroundOpacity * 100);
        set
        {
            var opacity = Math.Clamp(value / 100.0, 0.0, 1.0);
            if (Math.Abs(Settings.MapLabelBackgroundOpacity - opacity) < 0.001)
            {
                return;
            }

            Settings.MapLabelBackgroundOpacity = opacity;
            Raise();
            Raise(nameof(MapLabelBackgroundOpacityText));
            Raise(nameof(Settings));
        }
    }

    public string MapLabelBackgroundOpacityText => $"Label background: {MapLabelBackgroundOpacityPercent:0}%";

    public string BullseyeLatitudeText
    {
        get => _bullseyeLatitudeText;
        set => SetField(ref _bullseyeLatitudeText, value);
    }

    public string BullseyeLongitudeText
    {
        get => _bullseyeLongitudeText;
        set => SetField(ref _bullseyeLongitudeText, value);
    }

    public string BullseyeText
    {
        get => _bullseyeText;
        private set => SetField(ref _bullseyeText, value);
    }

    public string XPlane12ApiBaseUrlText
    {
        get => _xPlane12ApiBaseUrlText;
        set => SetField(ref _xPlane12ApiBaseUrlText, value);
    }

    public string MinTrackedAltitudeFtText
    {
        get => _minTrackedAltitudeFtText;
        set
        {
            SetField(ref _minTrackedAltitudeFtText, value);

            var normalized = value.Trim().Replace(',', '.');
            if (!double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var altitudeFt) ||
                altitudeFt < 0)
            {
                return;
            }

            Settings.MinTrackedAltitudeFt = altitudeFt;
            Raise(nameof(Settings));
        }
    }

    public string RefreshRateText
    {
        get => _refreshRateText;
        private set => SetField(ref _refreshRateText, value);
    }

    public bool SimConnected
    {
        get => _simConnected;
        private set => SetField(ref _simConnected, value);
    }

    public string SelectedDataSource
    {
        get => _selectedDataSource;
        set
        {
            SetField(ref _selectedDataSource, value);
            Raise(nameof(ShowMsfsSettings));
            Raise(nameof(ShowAarBridgeSettings));
            Raise(nameof(ShowXPlane12Settings));
            Raise(nameof(ShowXPlaneLegacySettings));
        }
    }

    public bool DataSourceDebugLoggingEnabled
    {
        get => Settings.EnableDataSourceDebugLogging;
        set
        {
            if (Settings.EnableDataSourceDebugLogging == value)
            {
                return;
            }

            Settings.EnableDataSourceDebugLogging = value;
            DataSourceDebugLog.SetEnabled(value);
            DataSourceDebugLog.Info("App", $"Debug logging toggled | enabled={value}");
            Raise();
        }
    }

    public bool ReceivePrereleaseUpdates
    {
        get => UpdateReleaseSelector.IncludesPrereleases(Settings.ReceivePrereleaseUpdates, UpdateCheckService.GetCurrentVersion());
        set
        {
            if (ReceivePrereleaseUpdates == value)
            {
                return;
            }

            Settings.ReceivePrereleaseUpdates = value;
            SaveSettings();
            Raise();
            Raise(nameof(CanReturnToFinalVersion));
        }
    }

    public bool CanReturnToFinalVersion => !ReceivePrereleaseUpdates && UpdateCheckService.GetCurrentVersion()?.IsPrerelease == true;

    public void BackUpSettingsBeforeDowngrade(string currentVersion)
    {
        SaveSettings();
        SaveManualTargets();
        _configStore.BackUpBeforeDowngrade(currentVersion);
    }

    public bool DiagnosticTelemetryEnabled
    {
        get => Settings.EnableDiagnosticTelemetry;
        set
        {
            if (Settings.EnableDiagnosticTelemetry == value)
            {
                return;
            }

            Settings.EnableDiagnosticTelemetry = value;
            SaveSettings();
            DataSourceDebugLog.Info("App", $"Diagnostic telemetry toggled | enabled={value}");
            Raise();
        }
    }

    public void SetDiagnosticTelemetryConsent(bool enabled)
    {
        Settings.EnableDiagnosticTelemetry = enabled;
        Settings.DiagnosticTelemetryConsentAsked = true;
        SaveSettings();
        DataSourceDebugLog.Info("App", $"Diagnostic telemetry consent answered | enabled={enabled}");
        Raise(nameof(DiagnosticTelemetryEnabled));
    }

    public bool WebServerEnabled
    {
        get => Settings.EnableWebServer;
        set
        {
            if (Settings.EnableWebServer == value)
            {
                return;
            }

            Settings.EnableWebServer = value;
            SaveSettings();
            Raise();
        }
    }

    public bool VatsimCallsignLookupEnabled
    {
        get => Settings.EnableVatsimCallsignLookup;
        set
        {
            if (Settings.EnableVatsimCallsignLookup == value)
            {
                return;
            }

            Settings.EnableVatsimCallsignLookup = value;
            SaveSettings();
            DataSourceDebugLog.Info("VATSIM", $"VATSIM callsign lookup toggled | enabled={value}");
            Raise();

            if (DataSourceModes.UsesSimulatorConnection(SourceMode))
            {
                _ = SwitchDataSourceAsync(Settings.DataSourceMode, forceRestart: true);
            }
        }
    }

    public string OwnCallsign
    {
        get => Settings.OwnCallsign;
        set
        {
            var normalized = new string((value ?? string.Empty).Trim().ToUpperInvariant()
                .Where(character => char.IsLetterOrDigit(character) || character is '-' or ' ')
                .Take(32)
                .ToArray());
            if (string.Equals(Settings.OwnCallsign, normalized, StringComparison.Ordinal)) return;
            Settings.OwnCallsign = normalized;
            SaveSettings();
            Raise();
        }
    }

    public bool TacticalLinkAutoReconnect
    {
        get => Settings.TacticalLinkAutoReconnect;
        set
        {
            if (Settings.TacticalLinkAutoReconnect == value) return;
            Settings.TacticalLinkAutoReconnect = value;
            _tacticalLink.SetAutoReconnect(value);
            SaveSettings();
            Raise();
        }
    }

    public int TacticalLinkTelemetryRateHz
    {
        get => Settings.TacticalLinkTelemetryRateHz;
        set
        {
            var normalized = value >= 20 ? 20 : 10;
            if (Settings.TacticalLinkTelemetryRateHz == normalized) return;
            Settings.TacticalLinkTelemetryRateHz = normalized;
            _tacticalTelemetryTimer.Interval = TimeSpan.FromMilliseconds(1000.0 / normalized);
            SaveSettings();
            Raise();
        }
    }

    public IReadOnlyList<int> TacticalLinkTelemetryRateOptions { get; } = [10, 20];

    public double TacticalLinkInterestRadiusNm
    {
        get => Settings.TacticalLinkInterestRadiusNm;
        set
        {
            if (!double.IsFinite(value)) return;
            var normalized = Math.Clamp(value, 10, 500);
            if (Math.Abs(Settings.TacticalLinkInterestRadiusNm - normalized) < 0.001) return;
            Settings.TacticalLinkInterestRadiusNm = normalized;
            SaveSettings();
            _ = _tacticalLink.SetInterestRadiusAsync(normalized, _runCts.Token);
            Raise();
        }
    }

    public bool TacticalLinkDebugDiagnostics
    {
        get => Settings.TacticalLinkDebugDiagnostics;
        set { if (Settings.TacticalLinkDebugDiagnostics == value) return; Settings.TacticalLinkDebugDiagnostics = value; SaveSettings(); Raise(); }
    }

    public bool ShowSettings
    {
        get => _showSettings;
        private set => SetField(ref _showSettings, value);
    }

    public bool ShowTacticalLinkMenu
    {
        get => _showTacticalLinkMenu;
        private set => SetField(ref _showTacticalLinkMenu, value);
    }
    public bool ShowUtilityPanel => ShowTacticalLinkMenu;
    public string TacticalLinkStatusText => _tacticalLink.ConnectionState switch
    {
        TacticalLinkConnectionState.Connected => "TL CONNECTED",
        TacticalLinkConnectionState.Connecting => "TL CONNECTING",
        TacticalLinkConnectionState.Degraded => "TL RECONNECTING",
        _ => "TL OFF"
    };
    public string TacticalLinkIdentityText => _tacticalLink.LocalCallsign is { Length: > 0 } callsign
        ? $"VATSIM identity: {callsign}"
        : !IsVatsimSessionExpired && _auth.State.User is { } user
            ? $"VATSIM CID: {user.VatsimCid}"
            : "VATSIM sign-in required.";
    public string TacticalLinkAircraftTypeText => $"Aircraft: {_tacticalLink.LocalAircraftType ?? "UNKNOWN"}";
    /// <summary>Not after a sign-out or while offline.</summary>
    public bool IsVatsimSessionExpired => _auth.State.Status == AuthStatus.SessionExpired;
    public bool IsCloudSignedIn => _auth.State.Status == AuthStatus.SignedIn;
    public TacticalLinkState TacticalLinkState => _tacticalLink.Snapshot();
    public string TacticalLinkMessage { get => _tacticalLinkMessage; private set => SetField(ref _tacticalLinkMessage, value); }
    public string TacticalLinkPeerCountText => $"Nearby TacticalLink traffic: {_tacticalLink.NearbyPeers.Count}";
    public IReadOnlyList<TacticalLinkPeerDisplay> TacticalLinkPeers => _tacticalLink.NearbyPeers.Select(peer =>
    {
        var range = LiveOwnship is { } ownship && peer.LatestTelemetry is { } state
            ? GeoMath.DistanceNm(ownship.LatitudeDeg, ownship.LongitudeDeg, state.LatitudeDeg, state.LongitudeDeg)
            : (double?)null;
        return new TacticalLinkPeerDisplay(peer.ParticipantId, peer.Callsign, peer.AircraftType ?? "Aircraft", range is { } nm ? $"{nm:0} NM" : "--- NM", peer.StatusText);
    }).ToArray();
    /// <summary>Asks the user to update an outdated bridge. Empty when there is nothing to do.</summary>
    public string MsfsAarBridgeNoticeText
    {
        get => _msfsAarBridgeNoticeText;
        private set
        {
            SetField(ref _msfsAarBridgeNoticeText, value);
            _msfsAarBridgeNeededAction |= value.Length > 0;
            Raise(nameof(HasMsfsAarBridgeNotice));
            Raise(nameof(NeedsAarBridgeInstall));
            Raise(nameof(ShowAarBridgeSettings));
        }
    }
    /// <summary>Without it, UPDATE BRIDGE would do nothing, because only MSFS has to be restarted.</summary>
    public bool NeedsAarBridgeInstall { get; private set; }
    public bool HasMsfsAarBridgeNotice => Settings.AirRefueling && MsfsAarBridgeNoticeText.Length > 0;
    public string MsfsAarBridgeStatusText { get => _msfsAarBridgeStatusText; private set => SetField(ref _msfsAarBridgeStatusText, value); }
    public bool IsTacticalLinkConnected => _tacticalLink.ConnectionState == TacticalLinkConnectionState.Connected;

    public bool IsAlwaysOnTop
    {
        get => _isAlwaysOnTop;
        private set
        {
            SetField(ref _isAlwaysOnTop, value);
            Raise(nameof(TopMostToggleText));
        }
    }

    public bool ShowBullseyePopup
    {
        get => _showBullseyePopup;
        private set => SetField(ref _showBullseyePopup, value);
    }

    public bool ShowKneepad
    {
        get => _showKneepad;
        private set
        {
            SetField(ref _showKneepad, value);
            Raise(nameof(KneepadToggleText));
            Raise(nameof(ShowCloudKneepad));
            Raise(nameof(ShowLocalKneepad));
            RaiseKneepadState();
        }
    }

    /// <summary>The next click on the map sets the bullseye.</summary>
    public bool BullseyeSelectionArmed
    {
        get => _bullseyeSelectionArmed;
        private set
        {
            SetField(ref _bullseyeSelectionArmed, value);
            Raise(nameof(BullseyeToggleText));
            Raise(nameof(BullseyeButtonActive));
        }
    }

    public string BullseyeToggleText => BullseyeSelectionArmed ? "BE SEL" : "BE";
    public bool BullseyeButtonActive =>
        BullseyeSelectionArmed ||
        Settings.ShowBullseye &&
        Settings.BullseyeLatitudeDeg.HasValue &&
        Settings.BullseyeLongitudeDeg.HasValue;

    public string TopMostToggleText => IsAlwaysOnTop ? "Unpin Window" : "Pin On Top";
    public string KneepadToggleText => ShowKneepad ? "KNEE ON" : "KNEE";
    public string AppVersionText { get; set; } = "ver unknown";
    public bool InterceptSelectionArmed
    {
        get => _interceptSelectionArmed;
        private set
        {
            SetField(ref _interceptSelectionArmed, value);
            Raise(nameof(InterceptToggleText));
            Raise(nameof(InterceptModeActive));
        }
    }

    public string? InterceptTargetId
    {
        get => _interceptTargetId;
        private set
        {
            SetField(ref _interceptTargetId, value);
            Raise(nameof(InterceptToggleText));
            Raise(nameof(InterceptModeActive));
        }
    }

    public bool InterceptModeActive => InterceptSelectionArmed || !string.IsNullOrWhiteSpace(InterceptTargetId);
    public string InterceptToggleText => InterceptSelectionArmed
        ? "INT SEL"
        : string.IsNullOrWhiteSpace(InterceptTargetId) ? "INT" : "INT ON";
    public bool ShowMsfsSettings => DataSourceModes.IsMsfs(SelectedDataSource);
    /// <summary>The bridge is updated on disk, without a connection. After the update the box stays, so that its result can be read.</summary>
    public bool ShowAarBridgeSettings => ShowMsfsSettings || Settings.AirRefueling && _msfsAarBridgeNeededAction;
    public bool ShowXPlane12Settings => DataSourceModes.IsXPlane12(SelectedDataSource);
    public string XPlane12AarStatusText
    {
        get
        {
            var connected = _feed?.IsConnected == true;
            var pose = connected && _feed is IAarPoseSource ? "Ready (10 Hz during operations)" : "Unavailable";
            var fuel = _feed as IAarFuelAdapter;
            var read = connected && fuel?.CanReadFuel == true ? "Ready" : "Unavailable";
            var write = connected && fuel?.CanWriteFuel == true ? "Ready" : "Unavailable";
            return $"Web API {(connected ? "Connected" : "Disconnected")} · Pose {pose} · Fuel read {read} · write {write}";
        }
    }
    public bool ShowXPlaneLegacySettings => DataSourceModes.IsXPlaneLegacy(SelectedDataSource);
    public string SimulatorStatusLabel =>
        DataSourceModes.IsXPlane12(SourceMode) ? "X-Plane 12:" :
        DataSourceModes.IsXPlaneLegacy(SourceMode) ? "XPUIPC:" :
        "Simulator:";
    public string SimulatorFooterText => $"{SimulatorStatusLabel} {SimConnectText}{(HasUnsavedSettings ? " | SETTINGS NOT SAVED" : string.Empty)}";

    public IReadOnlyDictionary<string, ManualTargetMetadata> ManualTargetMetadata => _manualTargetMetadata;
    public ObservableCollection<string> AvailableDataSources { get; } =
    [
        DataSourceModes.Demo,
        DataSourceModes.Msfs,
        DataSourceModes.XPlane12,
        DataSourceModes.XPlaneLegacy
    ];
    public ObservableCollection<string> AvailableDirectionReferences { get; } =
    [
        "TRUE",
        "MAG"
    ];
    public ObservableCollection<CloudKneepadPageViewModel> CloudKneepadPages { get; } = [];

    public CloudKneepadPageViewModel? SelectedCloudKneepadPage
    {
        get => _selectedCloudKneepadPage;
        set
        {
            SetField(ref _selectedCloudKneepadPage, value);
            Raise(nameof(CloudKneepadTitle));
            Raise(nameof(CloudKneepadContent));
            Raise(nameof(CloudKneepadPageText));
            Raise(nameof(CloudDashboardUri));
        }
    }

    public bool HasActiveCloudKneepad => _hasActiveCloudCollections;
    public bool ShowCloudKneepad => ShowKneepad && HasActiveCloudKneepad;
    public bool ShowLocalKneepad => ShowKneepad && !HasActiveCloudKneepad;
    public string CloudKneepadTitle => SelectedCloudKneepadPage is { } page
        ? $"{page.CollectionName} - {page.Title}"
        : "Cloud Kneepad";
    public string CloudKneepadContent => SelectedCloudKneepadPage?.ContentMarkdown ?? "No synced kneepad pages for the active collections.";
    public string CloudKneepadPageText => SelectedCloudKneepadPage is { } page
        ? $"Cloud {CloudKneepadPages.IndexOf(page) + 1}/{CloudKneepadPages.Count}"
        : "Cloud 0/0";
    public Uri? CloudDashboardUri => SelectedCloudKneepadPage?.DashboardUri ?? _cloudDashboardUri;

    public string SelectedKneepadContentMode
    {
        get => CurrentKneepadPage.ContentMode;
        set
        {
            var mode = NormalizeKneepadContentMode(value);
            if (string.Equals(CurrentKneepadPage.ContentMode, mode, StringComparison.Ordinal))
            {
                return;
            }

            CurrentKneepadPage.ContentMode = mode;
            SyncLegacyKneepadSettings();
            Raise();
            RaiseKneepadState();
        }
    }

    public string KneepadMissionInformationText
    {
        get => CurrentKneepadPage.MissionInformation;
        set
        {
            if (CurrentKneepadPage.MissionInformation == value)
            {
                return;
            }

            CurrentKneepadPage.MissionInformation = value;
            SyncLegacyKneepadSettings();
            Raise();
            RaiseKneepadState();
        }
    }

    public string KneepadUrlText
    {
        get => CurrentKneepadPage.Url;
        set
        {
            if (CurrentKneepadPage.Url == value)
            {
                return;
            }

            CurrentKneepadPage.Url = value.Trim();
            SyncLegacyKneepadSettings();
            Raise();
            RaiseKneepadState();
        }
    }

    public string KneepadImagePathText => string.IsNullOrWhiteSpace(CurrentKneepadPage.ImagePath)
        ? "No image selected"
        : CurrentKneepadPage.ImagePath;

    public Uri? KneepadUrl
    {
        get
        {
            var url = NormalizeKneepadUrl(CurrentKneepadPage.Url);
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : null;
        }
    }

    public bool ShowKneepadMission => ShowKneepad &&
        string.Equals(SelectedKneepadContentMode, "Mission", StringComparison.Ordinal);

    public bool ShowKneepadImage => ShowKneepad &&
        string.Equals(SelectedKneepadContentMode, "Image", StringComparison.Ordinal) &&
        !string.IsNullOrWhiteSpace(CurrentKneepadPage.ImagePath) &&
        File.Exists(CurrentKneepadPage.ImagePath);

    public bool ShowKneepadUrl => ShowKneepad &&
        string.Equals(SelectedKneepadContentMode, "Url", StringComparison.Ordinal) &&
        KneepadUrl is not null;

    public bool ShowKneepadPageChooser => ShowKneepad &&
        string.Equals(SelectedKneepadContentMode, "Empty", StringComparison.Ordinal);

    public bool ShowKneepadPlaceholder => ShowKneepad &&
        !ShowKneepadPageChooser &&
        !ShowKneepadMission &&
        !string.Equals(SelectedKneepadContentMode, "Image", StringComparison.Ordinal) &&
        !string.Equals(SelectedKneepadContentMode, "Url", StringComparison.Ordinal) &&
        !string.Equals(SelectedKneepadContentMode, "Pdf", StringComparison.Ordinal);

    public string KneepadPlaceholderText =>
        SelectedKneepadContentMode switch
        {
            "Image" => "No kneepad image selected",
            "Url" => "No valid kneepad URL",
            _ => "No mission information"
        };

    public string KneepadPageText => $"Page {Settings.SelectedKneepadPageIndex + 1}/{Settings.KneepadPages.Count}";
    public string KneepadImagePath => CurrentKneepadPage.ImagePath;

    /// <summary>The PDF page on the kneepad, or null while there is none. The tablet gets the same image.</summary>
    public PdfPageImage? KneepadPdf { get; private set; }
    public BitmapSource? KneepadPdfImage { get; private set; }
    /// <summary>Why there is no page, or empty.</summary>
    public string KneepadPdfMessage { get; private set; } = string.Empty;
    public string KneepadPdfPageText => KneepadPdf is { } pdf ? $"{pdf.PageNumber}/{pdf.PageCount}" : "-";

    public string SelectedDirectionReference
    {
        get => DirectionReferenceLabel;
        set
        {
            var mode = string.Equals(value, "MAG", StringComparison.OrdinalIgnoreCase)
                ? DirectionReferenceMode.Magnetic
                : DirectionReferenceMode.True;
            if (Settings.DirectionReferenceMode == mode)
            {
                return;
            }

            Settings.DirectionReferenceMode = mode;
            Raise();
            Raise(nameof(HeaderText));
            Raise(nameof(Settings));
        }
    }

    public RelayCommand ToggleOrientationCommand { get; }
    public RelayCommand IncreaseRangeCommand { get; }
    public RelayCommand DecreaseRangeCommand { get; }
    public RelayCommand IncreaseMapOpacityCommand { get; }
    public RelayCommand DecreaseMapOpacityCommand { get; }
    public RelayCommand IncreaseMapOverlayOpacityCommand { get; }
    public RelayCommand DecreaseMapOverlayOpacityCommand { get; }
    public RelayCommand IncreaseTargetSymbolScaleCommand { get; }
    public RelayCommand DecreaseTargetSymbolScaleCommand { get; }
    public RelayCommand ToggleDeclutterCommand { get; }
    public RelayCommand ToggleMapCommand { get; }
    public RelayCommand SwitchMapCommand { get; }
    public RelayCommand ToggleAirspaceCommand { get; }
    public RelayCommand ToggleControlledAirspaceCommand { get; }
    public RelayCommand AcknowledgeAlertCommand { get; }
    public RelayCommand TestAlertSoundCommand { get; }
    public RelayCommand ToggleAdizClearanceCommand { get; }
    public RelayCommand ToggleAtcSectorsCommand { get; }
    public RelayCommand ToggleQnhUnitCommand { get; }
    public RelayCommand ToggleAarPanelCommand { get; }
    public RelayCommand ToggleLabelsCommand { get; }
    public RelayCommand ToggleTrailsCommand { get; }
    public RelayCommand ToggleBullseyeCommand { get; }
    public RelayCommand ToggleInterceptCommand { get; }
    public RelayCommand ApplyBullseyeCommand { get; }
    public RelayCommand ClearBullseyeCommand { get; }
    public RelayCommand PickBullseyeCommand { get; }
    public RelayCommand CancelBullseyeCommand { get; }
    public RelayCommand ApplyDataSourceCommand { get; }
    public RelayCommand ToggleSettingsCommand { get; }
    public RelayCommand ToggleTacticalLinkMenuCommand { get; }
    public RelayCommand ConnectTacticalLinkCommand { get; }
    public RelayCommand DisconnectTacticalLinkCommand { get; }
    public RelayCommand SelectMsfs2024CommunityFolderCommand { get; }
    public RelayCommand InstallMsfsAarBridgeCommand { get; }
    public RelayCommand UninstallMsfsAarBridgeCommand { get; }
    public RelayCommand ToggleAlwaysOnTopCommand { get; }
    public RelayCommand ToggleKneepadCommand { get; }
    public RelayCommand PreviousKneepadPageCommand { get; }
    public RelayCommand NextKneepadPageCommand { get; }
    public RelayCommand PreviousCloudKneepadPageCommand { get; }
    public RelayCommand NextCloudKneepadPageCommand { get; }
    public RelayCommand AddKneepadPageCommand { get; }
    public RelayCommand DeleteKneepadPageCommand { get; }
    public RelayCommand SetKneepadMissionPageCommand { get; }
    public RelayCommand SetKneepadImagePageCommand { get; }
    public RelayCommand SetKneepadUrlPageCommand { get; }
    public RelayCommand SetKneepadPdfPageCommand { get; }
    public RelayCommand ImportKneepadPdfCommand { get; }
    public RelayCommand PreviousPdfPageCommand { get; }
    public RelayCommand NextPdfPageCommand { get; }
    public RelayCommand ImportKneepadImageCommand { get; }
    public RelayCommand ClearKneepadImageCommand { get; }
    public RelayCommand OpenDebugLogFolderCommand { get; }
    public RelayCommand ClearWebViewCookiesCommand { get; }
    public RelayCommand ResetHotkeysCommand { get; }
    public ObservableCollection<HotkeyBindingViewModel> HotkeyRows { get; }

    public string HeaderText =>
        $"RANGE {Settings.SelectedRangeNm} NM";

    private string DirectionReferenceLabel => Settings.DirectionReferenceMode == DirectionReferenceMode.Magnetic ? "MAG" : "TRUE";

    public void RequestCommandRefresh(string reason, TimeSpan elapsed)
    {
        if (!Application.Current.Dispatcher.CheckAccess())
        {
            Application.Current.Dispatcher.BeginInvoke(() => RequestCommandRefresh(reason, elapsed));
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (now - _lastCommandRefreshAt < CommandRefreshThrottle)
        {
            return;
        }

        _lastCommandRefreshAt = now;
        DataSourceDebugLog.Warn("App", $"Command response was slow; refreshing display state | reason={reason} elapsedMs={elapsed.TotalMilliseconds:0}");
        RefreshPicture();
        RaiseCommandStateProperties();
    }

    public async ValueTask DisposeAsync()
    {
        DataSourceDebugLog.Info("App", "Application shutdown");
        // First, because the caller stops waiting if a connection below does not close in time.
        SaveSettings();
        SaveManualTargets();
        try
        {
            _renderTimer.Stop();
            _tacticalTelemetryTimer.Stop();
            _airspaceTimer.Stop();
            _atcTimer.Stop();
            _runCts.Cancel();
            _alertSoundPlayer.Dispose();
            Flights.Close();
            _flightPlans.Dispose();
            _qraService.Dispose();
            Aar.Dispose();
            _aarFuelTransferCoordinator.Dispose();
            _aarClient.Dispose();
            _callsignSharing.Dispose();
            _pushNumbers.Dispose();
            await _tacticalLink.DisposeAsync();
            await _feed.StopAsync();
            if (_feed is IAarBridgeRuntimeStatusSource bridgeStatus) bridgeStatus.BridgeRuntimeStateChanged -= OnAarBridgeRuntimeStateChanged;
            await _feed.DisposeAsync();
        }
        finally
        {
            _airspaceDataService.Dispose();
            _atcService.Dispose();
            _runCts.Dispose();
        }
    }

    public bool ExecuteHotkeyAction(string action)
    {
        switch (action.Trim().ToLowerInvariant())
        {
            case "range-up":
                IncreaseRangeCommand.Execute(null);
                return true;
            case "range-down":
                DecreaseRangeCommand.Execute(null);
                return true;
            case "orientation":
                ToggleOrientationCommand.Execute(null);
                return true;
            case "map":
                ToggleMapCommand.Execute(null);
                return true;
            case "declutter":
                ToggleDeclutterCommand.Execute(null);
                return true;
            case "trails":
                ToggleTrailsCommand.Execute(null);
                return true;
            case "bullseye":
                ToggleBullseyeCommand.Execute(null);
                return true;
            case "intercept":
                ToggleInterceptCommand.Execute(null);
                return true;
            case "labels":
                ToggleLabelsCommand.Execute(null);
                return true;
            case "airspace":
            case "lara":
                ToggleAirspaceCommand.Execute(null);
                return true;
            case "area":
                ToggleControlledAirspaceCommand.Execute(null);
                return true;
            case "atc":
                ToggleAtcSectorsCommand.Execute(null);
                return true;
            case "ack":
                AcknowledgeOrContinue();
                return true;
            case "pin":
                ToggleAlwaysOnTopCommand.Execute(null);
                return true;
            case "fullscreen":
                // Fullscreen is owned by MainWindow because it changes native window bounds.
                return false;
            case "settings":
                ToggleSettingsCommand.Execute(null);
                return true;
            case "kneepad":
                ToggleKneepadCommand.Execute(null);
                return true;
            case "kneepad-prev":
                StepKneepad(-1);
                return true;
            case "kneepad-next":
                StepKneepad(1);
                return true;
            default:
                DataSourceDebugLog.Warn("Input", $"Unknown hotkey action | action={action}");
                return false;
        }
    }

    private HotkeyBinding EnsureHotkeyBinding(string action)
    {
        var binding = Settings.Hotkeys.FirstOrDefault(binding =>
            string.Equals(binding.Action, action, StringComparison.OrdinalIgnoreCase));
        if (binding is not null)
        {
            return binding;
        }

        var defaultBinding = HotkeyDefaults.CreateDefaultBindings().First(binding =>
            string.Equals(binding.Action, action, StringComparison.OrdinalIgnoreCase));
        Settings.Hotkeys.Add(defaultBinding);
        return defaultBinding;
    }

    private void ResetHotkeys()
    {
        Settings.Hotkeys = HotkeyDefaults.CreateDefaultBindings();
        HotkeyRows.Clear();
        foreach (var action in HotkeyDefaults.Actions)
        {
            HotkeyRows.Add(new HotkeyBindingViewModel(
                action.DisplayName,
                EnsureHotkeyBinding(action.Action),
                NotifyHotkeyBindingsChanged));
        }

        NotifyHotkeyBindingsChanged();
    }

    private void NotifyHotkeyBindingsChanged()
    {
        HotkeyBindingViewModel.FindConflicts(HotkeyRows);
        Raise(nameof(HasAckHotkeyNotice));
        SaveSettings();
        HotkeyBindingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ToggleOrientation()
    {
        Settings.OrientationMode = Settings.OrientationMode == ScopeOrientationMode.HeadingUp
            ? ScopeOrientationMode.NorthUp
            : ScopeOrientationMode.HeadingUp;
        Raise(nameof(HeaderText));
        Raise(nameof(Settings));
    }

    private void IncreaseRange()
    {
        var current = Array.IndexOf(Settings.RangeScaleOptionsNm, Settings.SelectedRangeNm);
        if (current >= 0 && current < Settings.RangeScaleOptionsNm.Length - 1)
        {
            Settings.SelectedRangeNm = Settings.RangeScaleOptionsNm[current + 1];
        }
        Raise(nameof(HeaderText));
        Raise(nameof(Settings));
    }

    private void DecreaseRange()
    {
        var current = Array.IndexOf(Settings.RangeScaleOptionsNm, Settings.SelectedRangeNm);
        if (current > 0)
        {
            Settings.SelectedRangeNm = Settings.RangeScaleOptionsNm[current - 1];
        }
        Raise(nameof(HeaderText));
        Raise(nameof(Settings));
    }

    private void AdjustMapOpacity(double delta)
    {
        MapOpacityPercent = Math.Round((Math.Clamp(Settings.MapOpacity + delta, 0.0, 1.0)) * 100);
    }

    private void AdjustMapOverlayOpacity(double delta)
    {
        MapLabelBackgroundOpacityPercent = Math.Round((Math.Clamp(Settings.MapLabelBackgroundOpacity + delta, 0.0, 1.0)) * 100);
    }

    private void AdjustTargetSymbolScale(double delta)
    {
        var scale = Math.Clamp(Settings.TargetSymbolScale + delta, 0.6, 1.8);
        if (Math.Abs(Settings.TargetSymbolScale - scale) < 0.001)
        {
            return;
        }

        Settings.TargetSymbolScale = scale;
        Raise(nameof(Settings));
    }

    private void ToggleDeclutter()
    {
        Settings.Declutter = !Settings.Declutter;
        Raise(nameof(Settings));
    }

    private void ToggleMap()
    {
        Settings.ShowMapLayer = !Settings.ShowMapLayer;
        Raise(nameof(MapButtonText));
        Raise(nameof(Settings));
    }

    public string MapButtonText => !Settings.ShowMapLayer ? "MAP OFF" : Settings.ShowControlledAirspaceLayer ? "MAP TAC" : "MAP STD";

    // The MAP button goes around standard, tactical, and off.
    private void SwitchMap()
    {
        if (!Settings.ShowMapLayer)
        {
            Settings.ShowControlledAirspaceLayer = false;
            Settings.ShowMapLayer = true;
        }
        else if (!Settings.ShowControlledAirspaceLayer)
        {
            Settings.ShowControlledAirspaceLayer = true;
        }
        else
        {
            Settings.ShowMapLayer = false;
        }

        Raise(nameof(MapButtonText));
        Raise(nameof(Settings));
    }

    private void ToggleAirspace()
    {
        Settings.ShowAirspaceBoundaries = !Settings.ShowAirspaceBoundaries;
        Raise(nameof(Settings));
    }

    private bool HasUnsavedSettings => _settingsSaveFailed || _manualTargetsSaveFailed || _callsignListsSaveFailed;

    private void SaveSettings() => TrySave(ref _settingsSaveFailed, "display.json", () => _configStore.SaveDisplaySettings(Settings));

    private void SaveManualTargets()
    {
        // The marks of a replay are not kept.
        if (IsReplay) return;
        TrySave(ref _manualTargetsSaveFailed, "manual-targets.json", () => _configStore.SaveManualTargetMetadata(_manualTargetMetadata));
    }

    /// <summary>A locked file or a full disk must not end the session; the footer warns and the save is retried.</summary>
    private void TrySave(ref bool failed, string fileName, Action save)
    {
        var failedBefore = failed;
        try
        {
            save();
            failed = false;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            failed = true;
            if (!failedBefore) DataSourceDebugLog.Important("Config", $"{fileName} could not be saved; retrying | {ex.Message}");
        }

        if (failed != failedBefore) Raise(nameof(SimulatorFooterText));
    }

    private void RunPeriodicUpkeep()
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastUpkeepAt < TimeSpan.FromSeconds(1)) return;
        _lastUpkeepAt = now;
        UpdateAirspaceText();
        Qra.Update(isLive: !IsReplay, now);
        RetryFailedSaves();
    }

    private void RetryFailedSaves()
    {
        if (!HasUnsavedSettings || DateTimeOffset.UtcNow - _lastSaveRetryAt < TimeSpan.FromSeconds(10)) return;
        _lastSaveRetryAt = DateTimeOffset.UtcNow;
        if (_settingsSaveFailed) SaveSettings();
        if (_manualTargetsSaveFailed) SaveManualTargets();
        if (_callsignListsSaveFailed) SaveCallsignLists();
    }

    private RelayCommand CreateUiCommand(string name, Action execute) =>
        new(() =>
        {
            var startedAt = DateTimeOffset.UtcNow;
            execute();
            var elapsed = DateTimeOffset.UtcNow - startedAt;
            if (elapsed > CommandRefreshThreshold)
            {
                RequestCommandRefresh(name, elapsed);
            }
        });

    private void RaiseCommandStateProperties()
    {
        Raise(nameof(HeaderText));
        Raise(nameof(Settings));
        Raise(nameof(SimulatorFooterText));
        Raise(nameof(TopMostToggleText));
        RaiseKneepadState();
    }

    private void ToggleControlledAirspace()
    {
        Settings.ShowControlledAirspaceLayer = !Settings.ShowControlledAirspaceLayer;
        Raise(nameof(MapButtonText));
        Raise(nameof(Settings));
    }

    private void ToggleAdizClearance()
    {
        // The mark that turns the clearance off appears where the button was, so a double click must not press both.
        if (_adizClearanceChangedAt != 0 && Stopwatch.GetElapsedTime(_adizClearanceChangedAt) < TimeSpan.FromMilliseconds(700)) return;
        _adizClearanceChangedAt = Stopwatch.GetTimestamp();
        HasAdizClearance = !HasAdizClearance;
        _adizMonitor.Reset();
        if (_alertSoundQueue.Silence(sound => sound is AlertSound.AdizAhead or AlertSound.AdizTurnAway, DateTimeOffset.UtcNow)) _alertSoundPlayer.Stop();
        UpdateAlerts();
    }

    /// <summary>One warning at a time: the ADIZ and the border come before the training areas.</summary>
    private void UpdateAlerts()
    {
        var now = DateTimeOffset.UtcNow;
        PlayNextSound(now);
        var ownship = _repository.Ownship;
        var warning = ownship is null || !Settings.AdizWarnings ? null : _adizMonitor.Update(ownship, Airspaces, HasAdizClearance, IsReplay ? ownship.Timestamp : now);
        AreaWarning? areaWarning = null;
        var areaSounds = false;
        if (warning is null && ownship is not null && Settings.AreaAlerts && !IsReplay)
            areaWarning = _areaMonitor.Update(ownship, Airspaces, now, out areaSounds);
        var bingoSound = Bingo.Update(now);
        var bingoText = Bingo.AlertText;
        IsAlertUrgent = warning?.IsUrgent == true || warning is null && bingoText.Length > 0 && Bingo.IsWarning;
        CanClearAdiz = warning?.CanBeCleared == true;
        AlertText = warning?.Text ?? (bingoText.Length > 0 ? bingoText : areaWarning?.Text ?? string.Empty);
        // Without new data the position is old, and nobody can turn the aircraft away.
        if ((warning is not null || areaWarning is not null || bingoSound is not null) && (Picture?.OutdatedText is not null || IsReplay && !Replay.PlaysSound))
        {
            ShowsAck = false;
            return;
        }

        if (bingoSound is { } bingo) PlayAlert(bingo);
        if (_alertSoundPolicy.Update(warning?.Level, now) is { } level)
        {
            PlayAlert(level switch
            {
                AdizWarningLevel.ApproachingAdiz => AlertSound.AdizAhead,
                AdizWarningLevel.InsideAdiz => AlertSound.AdizTurnAway,
                AdizWarningLevel.ApproachingBorder => AlertSound.BorderTurnAway,
                _ => AlertSound.TurnAway
            });
        }
        else if (areaSounds && areaWarning is not null)
        {
            PlayAlert(areaWarning.Kind switch
            {
                AreaWarningKind.Entering => AlertSound.AreaAhead,
                AreaWarningKind.LeavingSide => AlertSound.AreaLimit,
                AreaWarningKind.LeavingLevel => AlertSound.Altitude,
                _ => areaWarning.IsLastClosingCall ? AlertSound.AreaClosing5 : AlertSound.AreaClosing15
            });
        }

        // The calls for training areas sound only once. Without sound, only the bingo message has something to acknowledge.
        Flights.NoteWarning(warning?.Level.ToString() ?? (bingoText.Length > 0 ? "Bingo" : areaWarning is null ? string.Empty : $"{areaWarning.Kind}{areaWarning.Area}"), AlertText);
        var hasSound = warning is not null && Settings.AlertSounds != AlertSoundMode.Off;
        var isBingo = warning is null && bingoText.Length > 0;
        NeedsAck = isBingo || hasSound && (_alertSoundPolicy.NeedsAcknowledgement || bingoText.Length > 0);
        ShowsAck = isBingo || hasSound;
        if (NeedsAck) _ackNeededAt = Stopwatch.GetTimestamp();
    }

    private void PlayAlert(AlertCall alert)
    {
        var now = DateTimeOffset.UtcNow;
        _alertSoundQueue.Offer(alert, now);
        PlayNextSound(now);
    }

    private void PlayNextSound(DateTimeOffset now)
    {
        if (_alertSoundQueue.Next(now, sound => AlertSoundPlayer.GetLength(sound, Settings.AlertSounds == AlertSoundMode.ToneOnly ? AlertSoundMode.ToneOnly : AlertSoundMode.ToneAndVoice)) is { } next)
            _alertSoundPlayer.Play(next, Settings.AlertSounds, Settings.AlertVolume, Settings.AlertOutputDevice);
    }

    // Events come one at a time from the connection, in their order.
    private void OnAarEventReceived(object? sender, TacticalLinkModuleEvent message)
    {
        if (_aarSoundTracker.Update(_aarClient.State, message, _tacticalLink.LocalParticipantId) is not { } sound) return;
        _ = Application.Current?.Dispatcher.BeginInvoke(() => PlayRefuelingSound(sound));
    }

    private void PlayRefuelingSound(AlertCall sound)
    {
        if (Settings.RefuelingSounds) PlayAlert(sound);
    }

    /// <summary>The ACK hotkey. Without an alert it presses the large button of the refueling panel, when that is a step forward.</summary>
    private void AcknowledgeOrContinue()
    {
        if (NeedsAck) _ackNeededAt = Stopwatch.GetTimestamp();
        // An alert can end just before the press, and the pilot meant that alert.
        var isForAlert = _ackNeededAt is { } at && Stopwatch.GetElapsedTime(at) < AckGuard;
        if (AcknowledgeAlert() || isForAlert || !Settings.AckContinuesRefueling || !ShowAarPanel || IsReplay || !Aar.IsPanelStepForward) return;
        Aar.PanelStepCommand.Execute(null);
    }

    /// <returns>True when a sound was stopped.</returns>
    private bool AcknowledgeAlert()
    {
        var now = DateTimeOffset.UtcNow;
        _alertSoundPolicy.Acknowledge(now);
        Bingo.Acknowledge();
        // The refueling calls that wait have not been heard yet.
        var isStopped = _alertSoundQueue.Silence(sound => !AlertSoundQueue.IsRefueling(sound), now);
        if (isStopped) _alertSoundPlayer.Stop();
        UpdateAlerts();
        return isStopped;
    }

    private void TestAlertSound() => _alertSoundPlayer.Play(AlertSound.AdizTurnAway,
        Settings.AlertSounds == AlertSoundMode.Off ? AlertSoundMode.ToneAndVoice : Settings.AlertSounds, Settings.AlertVolume, Settings.AlertOutputDevice);

    private void ToggleAtcSectors()
    {
        Settings.ShowAtcSectors = !Settings.ShowAtcSectors;
        Raise(nameof(ShowAtcPanel));
        Raise(nameof(Settings));
        UpdateAtcSectors();
    }

    private void ToggleQnhUnit()
    {
        Settings.QnhInInches = !Settings.QnhInInches;
        SaveSettings();
        UpdateAtcSectors();
    }

    private void UpdateAtcSectors()
    {
        if (!Settings.ShowAtcSectors)
        {
            // Nothing is downloaded while the overlay is hidden, so do not bring back old frequencies later.
            _loadedAtcSectors = _openAtcSectors = [];
            _atcLayout = null;
            _atcRequestedAt = DateTimeOffset.MinValue;
            if (AtcSectors.Count > 0) AtcSectors = [];
            SetAtcList([]);
            SetQnh(null);
            AtcText = "ATC: off";
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (!_atcLoading && now - _atcRequestedAt >= AtcRefreshInterval)
        {
            _atcRequestedAt = now;
            _ = LoadAtcAsync();
        }
        if (now - _qnhRequestedAt >= QnhRefreshInterval)
        {
            _qnhRequestedAt = now;
            _ = LoadQnhAsync();
        }

        if (Picture?.Ownship is not { } ownship)
        {
            if (AtcSectors.Count > 0) AtcSectors = [];
            _atcLayout = null;
            SetAtcList([]);
            SetQnh(null);
            AtcListNote = "Waiting for own position";
            return;
        }

        // The airport of the demo is not real, so it is not sent to the others.
        var usesPushNumbers = Settings.PushNumbers && !IsDemo && !IsReplay;
        var list = AtcSectorLayout.List(_openAtcSectors, ownship.LatitudeDeg, ownship.LongitudeDeg,
            usesPushNumbers && _pushNumbers.HasNumbers ? Math.Max(PushNumberClient.ListRangeNm, Settings.SelectedRangeNm) : Settings.SelectedRangeNm);
        if (usesPushNumbers)
        {
            _pushNumbers.Ask(list);
            list = _pushNumbers.AddNumbers(list);
        }
        // The weather of today does not belong to a recorded flight.
        SetQnh(IsReplay ? null :
            QnhList.List(_qnhReports, ownship.LatitudeDeg, ownship.LongitudeDeg, Settings.QnhRangeNm, Settings.QnhInInches, now) ??
            (_qnhFailed ? new("QNH UNAVAILABLE", []) : null));
        SetAtcList(list);
        AtcListNote = AtcList.Count > 0 ? string.Empty :
            IsReplay ? "Not shown in a replay" :
            _atcFailed ? "VATSIM data unavailable" :
            _atcLoading && _openAtcSectors.Count == 0 ? "Loading" : "No open ATC in range";
        // The cut sectors reach well past the scope, so a new cut is needed only after flying a part of the range.
        if (_atcLayout is { } layout && ReferenceEquals(layout.Source, _openAtcSectors) && layout.RangeNm == Settings.SelectedRangeNm &&
            GeoMath.DistanceNm(layout.LatitudeDeg, layout.LongitudeDeg, ownship.LatitudeDeg, ownship.LongitudeDeg) < layout.RangeNm * 0.1)
            return;
        _atcLayout = (_openAtcSectors, ownship.LatitudeDeg, ownship.LongitudeDeg, Settings.SelectedRangeNm);
        AtcSectors = AtcSectorLayout.Arrange(_openAtcSectors, ownship.LatitudeDeg, ownship.LongitudeDeg, Settings.SelectedRangeNm);
    }

    private void SetAtcList(IReadOnlyList<AtcListGroup> list)
    {
        // Replacing an equal list every two seconds would rebuild the panel for nothing.
        if (Describe(list) != Describe(AtcList)) AtcList = list;
    }

    private void SetQnh(AtcListGroup? qnh)
    {
        if (Describe(qnh is null ? [] : [qnh]) != Describe(Qnh is null ? [] : [Qnh])) Qnh = qnh;
    }

    private static string Describe(IReadOnlyList<AtcListGroup> groups) =>
        string.Join("\n", groups.Select(group => $"{group.Title}|{string.Join("|", group.Positions.Select(position => $"{position.PushNumber} {position.Label}"))}"));

    private async Task LoadAtcAsync()
    {
        _atcLoading = true;
        if (_openAtcSectors.Count == 0) AtcText = "ATC: loading";
        var failed = false;
        var overview = new AtcOverview([], []);
        try
        {
            overview = await Task.Run(() => _atcService.LoadAsync(Settings.VatsimDataFeedUrl, _runCts.Token), _runCts.Token);
        }
        catch (OperationCanceledException) when (_runCts.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            failed = true;
            DataSourceDebugLog.Info("ATC", $"ATC load failed | {ex.Message}");
        }
        finally
        {
            _atcLoading = false;
        }

        if (!Settings.ShowAtcSectors) return;
        _loadedAtcSectors = overview.Sectors;
        _openAtcSectors = SelectAtc(_loadedAtcSectors);
        _atcFailed = failed;
        var placed = overview.Sectors.SelectMany(sector => sector.Positions).DistinctBy(position => position.Callsign).Count();
        AtcText = failed ? "ATC: unavailable, trying again" :
            $"ATC: {placed} open positions" + (overview.Unplaced.Count == 0 ? string.Empty :
                $"\nNot on the map: {string.Join(", ", overview.Unplaced.Select(position => position.Label))}");
        UpdateAtcSectors();
    }

    private async Task LoadQnhAsync()
    {
        try
        {
            _qnhReports = await Task.Run(() => _atcService.LoadQnhAsync(_runCts.Token), _runCts.Token);
            _qnhFailed = false;
        }
        catch (OperationCanceledException) when (_runCts.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            // The last reports stay until they are too old.
            _qnhFailed = true;
            DataSourceDebugLog.Info("ATC", $"QNH load failed | {ex.Message}");
        }
        UpdateAtcSectors();
    }

    private void ToggleLabels()
    {
        Settings.LabelMode = Settings.LabelMode switch
        {
            LabelMode.Minimal => LabelMode.Full,
            LabelMode.Full => LabelMode.Off,
            _ => LabelMode.Minimal
        };
    }

    private void ToggleTrails()
    {
        Settings.TrailsEnabled = !Settings.TrailsEnabled;
        Raise(nameof(Settings));
    }

    private void ToggleBullseye()
    {
        if (BullseyeSelectionArmed)
        {
            BullseyeSelectionArmed = false;
            return;
        }

        if (Settings.ShowBullseye &&
            Settings.BullseyeLatitudeDeg.HasValue &&
            Settings.BullseyeLongitudeDeg.HasValue)
        {
            ClearBullseye();
            return;
        }

        if (Settings.BullseyeLatitudeDeg.HasValue && Settings.BullseyeLongitudeDeg.HasValue)
        {
            BullseyeLatitudeText = Settings.BullseyeLatitudeDeg.Value.ToString("0.######", CultureInfo.InvariantCulture);
            BullseyeLongitudeText = Settings.BullseyeLongitudeDeg.Value.ToString("0.######", CultureInfo.InvariantCulture);
        }

        ShowBullseyePopup = true;
        Raise(nameof(BullseyeButtonActive));
    }

    private void ToggleIntercept()
    {
        if (!InterceptSelectionArmed && !string.IsNullOrWhiteSpace(InterceptTargetId))
        {
            InterceptTargetId = null;
            RefreshPicture();
            return;
        }

        InterceptSelectionArmed = !InterceptSelectionArmed;
        BullseyeSelectionArmed = false;
    }

    private void ToggleSettingsPanel()
    {
        // A headset may have been plugged in since the last time.
        if (!ShowSettings) Raise(nameof(AlertDevices));
        ShowSettings = true;
        // The gear button turns itself off when it is pressed again.
        Raise(nameof(ShowSettings));
        SettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    public void OnSettingsClosed()
    {
        ShowSettings = false;
        SaveSettings();
    }

    private void ToggleAlwaysOnTop() => IsAlwaysOnTop = !IsAlwaysOnTop;

    private void ToggleKneepad() => ShowKneepad = !ShowKneepad;

    private void PreviousKneepadPage()
    {
        if (HasActiveCloudKneepad)
        {
            PreviousCloudKneepadPage();
            return;
        }

        EnsureKneepadPage();
        if (Settings.KneepadPages.Count <= 1)
        {
            return;
        }

        Settings.SelectedKneepadPageIndex = Settings.SelectedKneepadPageIndex <= 0
            ? Settings.KneepadPages.Count - 1
            : Settings.SelectedKneepadPageIndex - 1;
        SyncLegacyKneepadSettings();
        RaiseKneepadState();
    }

    private void NextKneepadPage()
    {
        if (HasActiveCloudKneepad)
        {
            NextCloudKneepadPage();
            return;
        }

        EnsureKneepadPage();
        if (Settings.KneepadPages.Count <= 1)
        {
            return;
        }

        Settings.SelectedKneepadPageIndex = (Settings.SelectedKneepadPageIndex + 1) % Settings.KneepadPages.Count;
        SyncLegacyKneepadSettings();
        RaiseKneepadState();
    }

    private void PreviousCloudKneepadPage()
    {
        if (CloudKneepadPages.Count <= 1)
        {
            return;
        }

        var index = SelectedCloudKneepadPage is null ? 0 : CloudKneepadPages.IndexOf(SelectedCloudKneepadPage);
        SelectedCloudKneepadPage = CloudKneepadPages[index <= 0 ? CloudKneepadPages.Count - 1 : index - 1];
    }

    private void NextCloudKneepadPage()
    {
        if (CloudKneepadPages.Count <= 1)
        {
            return;
        }

        var index = SelectedCloudKneepadPage is null ? -1 : CloudKneepadPages.IndexOf(SelectedCloudKneepadPage);
        SelectedCloudKneepadPage = CloudKneepadPages[(index + 1) % CloudKneepadPages.Count];
    }

    public void SetCloudKneepadPages(IEnumerable<CloudKneepadPageViewModel> pages, bool hasActiveCloudCollections, Uri dashboardUri)
    {
        var selectedKey = SelectedCloudKneepadPage?.Key;
        var materialized = pages.ToList();
        _hasActiveCloudCollections = hasActiveCloudCollections;
        _cloudDashboardUri = dashboardUri;
        CloudKneepadPages.Clear();
        foreach (var page in materialized) CloudKneepadPages.Add(page);
        SelectedCloudKneepadPage = CloudKneepadPages.FirstOrDefault(x => x.Key == selectedKey) ?? CloudKneepadPages.FirstOrDefault();
        Raise(nameof(HasActiveCloudKneepad));
        Raise(nameof(ShowCloudKneepad));
        Raise(nameof(ShowLocalKneepad));
        RaiseKneepadState();
    }

    private void AddKneepadPage()
    {
        Settings.KneepadPages.Add(new KneepadPage());
        Settings.SelectedKneepadPageIndex = Settings.KneepadPages.Count - 1;
        SyncLegacyKneepadSettings();
        RaiseKneepadState();
    }

    private void DeleteKneepadPage()
    {
        EnsureKneepadPage();
        if (Settings.KneepadPages.Count == 1)
        {
            Settings.KneepadPages[0] = new KneepadPage();
            Settings.SelectedKneepadPageIndex = 0;
        }
        else
        {
            Settings.KneepadPages.RemoveAt(Settings.SelectedKneepadPageIndex);
            Settings.SelectedKneepadPageIndex = Math.Clamp(Settings.SelectedKneepadPageIndex, 0, Settings.KneepadPages.Count - 1);
        }

        SyncLegacyKneepadSettings();
        RaiseKneepadState();
    }

    private void SetKneepadMissionPage()
    {
        CurrentKneepadPage.ContentMode = "Mission";
        SyncLegacyKneepadSettings();
        Raise(nameof(SelectedKneepadContentMode));
        RaiseKneepadState();
    }

    private void SetKneepadImagePage()
    {
        CurrentKneepadPage.ContentMode = "Image";
        SyncLegacyKneepadSettings();
        Raise(nameof(SelectedKneepadContentMode));
        RaiseKneepadState();
    }

    private void SetKneepadUrlPage()
    {
        CurrentKneepadPage.ContentMode = "Url";
        SyncLegacyKneepadSettings();
        Raise(nameof(SelectedKneepadContentMode));
        RaiseKneepadState();
    }

    private void ImportKneepadImage()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select kneepad image",
            Filter = "Image files|*.png;*.jpg;*.jpeg;*.bmp;*.gif|All files|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        CurrentKneepadPage.ImagePath = dialog.FileName;
        CurrentKneepadPage.ContentMode = "Image";
        SyncLegacyKneepadSettings();
        SaveSettings();
        Raise(nameof(SelectedKneepadContentMode));
        Raise(nameof(KneepadImagePathText));
        RaiseKneepadState();
    }

    private void ClearKneepadImage()
    {
        CurrentKneepadPage.ImagePath = string.Empty;
        SyncLegacyKneepadSettings();
        SaveSettings();
        Raise(nameof(KneepadImagePathText));
        RaiseKneepadState();
    }

    private void RaiseKneepadState()
    {
        Raise(nameof(KneepadUrl));
        Raise(nameof(KneepadPageText));
        Raise(nameof(KneepadImagePath));
        Raise(nameof(SelectedKneepadContentMode));
        Raise(nameof(KneepadMissionInformationText));
        Raise(nameof(KneepadUrlText));
        Raise(nameof(KneepadImagePathText));
        Raise(nameof(ShowKneepadMission));
        Raise(nameof(ShowKneepadImage));
        Raise(nameof(ShowKneepadUrl));
        Raise(nameof(ShowKneepadPageChooser));
        Raise(nameof(ShowKneepadPlaceholder));
        Raise(nameof(KneepadPlaceholderText));
        Raise(nameof(ShowCloudKneepad));
        Raise(nameof(ShowLocalKneepad));
        _ = UpdateKneepadPdfAsync();
    }

    /// <summary>The hotkeys turn the pages of a PDF first, and go on to the next kneepad page after its last one.</summary>
    public void StepKneepad(int step)
    {
        if (!HasActiveCloudKneepad && CurrentKneepadPage.ContentMode == "Pdf" && TurnPdfPage(step)) return;
        (step < 0 ? PreviousKneepadPageCommand : NextKneepadPageCommand).Execute(null);
    }

    private bool TurnPdfPage(int step)
    {
        var page = CurrentKneepadPage;
        if (!ShowKneepad || page.ContentMode != "Pdf" || KneepadPdf is not { } pdf) return false;
        var target = page.PdfPageNumber + step;
        if (target < 1 || target > pdf.PageCount) return false;
        page.PdfPageNumber = target;
        _ = UpdateKneepadPdfAsync();
        return true;
    }

    private void SetKneepadPdfPage()
    {
        CurrentKneepadPage.ContentMode = "Pdf";
        SyncLegacyKneepadSettings();
        Raise(nameof(SelectedKneepadContentMode));
        RaiseKneepadState();
    }

    private void ImportKneepadPdf()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select briefing PDF",
            Filter = "PDF files|*.pdf|All files|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog() != true) return;

        var page = CurrentKneepadPage;
        page.PdfPath = dialog.FileName;
        page.PdfPageNumber = 1;
        page.ContentMode = "Pdf";
        _pdfRequest = null;
        SyncLegacyKneepadSettings();
        SaveSettings();
        RaiseKneepadState();
    }

    /// <summary>Draws the page that the kneepad should show, if it is not there already.</summary>
    private async Task UpdateKneepadPdfAsync()
    {
        var page = CurrentKneepadPage;
        // Opening the kneepad again looks at the file again, since the briefing may have changed.
        if (!ShowKneepad) _pdfRequest = null;
        if (!ShowKneepad || page.ContentMode != "Pdf") return;
        var request = (Path: page.PdfPath, Number: page.PdfPageNumber);
        if (_pdfRequest == request) return;

        var isSameFile = _pdfShownPath == request.Path;
        _pdfRequest = request;
        _pdfCancellation?.Cancel();
        if (string.IsNullOrWhiteSpace(request.Path))
        {
            ShowPdf(null, null, "No PDF selected");
            return;
        }

        var cancellation = _pdfCancellation = new CancellationTokenSource();
        // The page before stays until the next one is ready.
        if (!isSameFile || KneepadPdf is null) ShowPdf(null, null, "Opening the PDF");
        _pdfShownPath = request.Path;
        try
        {
            var (pdf, image) = await Task.Run(async () =>
            {
                var result = await _pdfBriefing.GetPageAsync(request.Path, request.Number, cancellation.Token);
                return (result, DecodeImage(result.Png));
            }, cancellation.Token);
            if (cancellation.IsCancellationRequested) return;
            // A newer briefing can be shorter.
            if (pdf.PageNumber != request.Number)
            {
                page.PdfPageNumber = pdf.PageNumber;
                _pdfRequest = (request.Path, pdf.PageNumber);
            }

            ShowPdf(pdf, image, string.Empty);
        }
        catch (Exception ex)
        {
            if (cancellation.IsCancellationRequested) return;
            DataSourceDebugLog.Warn("App", $"Kneepad PDF could not be shown | {ex.GetType().Name} 0x{ex.HResult:X8}");
            ShowPdf(null, null, PdfBriefing.Describe(ex));
        }
    }

    private void ShowPdf(PdfPageImage? pdf, BitmapSource? image, string message)
    {
        (KneepadPdf, KneepadPdfImage, KneepadPdfMessage) = (pdf, image, message);
        Raise(nameof(KneepadPdfImage));
        Raise(nameof(KneepadPdfMessage));
        Raise(nameof(KneepadPdfPageText));
    }

    private static BitmapSource DecodeImage(byte[] png)
    {
        using var stream = new MemoryStream(png);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static string NormalizeKneepadContentMode(string? mode) =>
        string.Equals(mode, "Image", StringComparison.OrdinalIgnoreCase) ? "Image" :
        string.Equals(mode, "Url", StringComparison.OrdinalIgnoreCase) ? "Url" :
        string.Equals(mode, "Pdf", StringComparison.OrdinalIgnoreCase) ? "Pdf" :
        string.Equals(mode, "Empty", StringComparison.OrdinalIgnoreCase) ? "Empty" :
        "Mission";

    private KneepadPage CurrentKneepadPage
    {
        get
        {
            EnsureKneepadPage();
            Settings.SelectedKneepadPageIndex = Math.Clamp(Settings.SelectedKneepadPageIndex, 0, Settings.KneepadPages.Count - 1);
            return Settings.KneepadPages[Settings.SelectedKneepadPageIndex];
        }
    }

    private void EnsureKneepadPage()
    {
        if (Settings.KneepadPages.Count == 0)
        {
            Settings.KneepadPages.Add(new KneepadPage());
            Settings.SelectedKneepadPageIndex = 0;
        }
    }

    private void SyncLegacyKneepadSettings()
    {
        var page = CurrentKneepadPage;
        Settings.KneepadContentMode = page.ContentMode;
        Settings.KneepadMissionInformation = page.MissionInformation;
        Settings.KneepadImagePath = page.ImagePath;
        Settings.KneepadUrl = page.Url;
    }

    private static string NormalizeKneepadUrl(string? value)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return string.Empty;
        }

        return trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? trimmed
                : $"https://{trimmed}";
    }

    private void ApplyDataSource()
    {
        Settings.XPlane12ApiBaseUrl = NormalizeXPlane12ApiBaseUrl(XPlane12ApiBaseUrlText);
        XPlane12ApiBaseUrlText = Settings.XPlane12ApiBaseUrl;
        SaveSettings();
        _ = SwitchDataSourceAsync(SelectedDataSource, forceRestart: true);
    }

    public Task UseSimulatorAsync(string mode)
    {
        SelectedDataSource = mode;
        return SwitchDataSourceAsync(mode, forceRestart: false);
    }

    private static string NormalizeXPlane12ApiBaseUrl(string value)
    {
        var trimmed = value.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return "http://localhost:8086/";
        }

        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = $"http://{trimmed}";
        }

        return trimmed.EndsWith("/", StringComparison.Ordinal) ? trimmed : $"{trimmed}/";
    }

    private void InitializeBullseyeText()
    {
        if (!Settings.BullseyeLatitudeDeg.HasValue || !Settings.BullseyeLongitudeDeg.HasValue)
        {
            BullseyeLatitudeText = string.Empty;
            BullseyeLongitudeText = string.Empty;
            UpdateBullseyeText();
            return;
        }

        BullseyeLatitudeText = Settings.BullseyeLatitudeDeg.Value.ToString("0.######", CultureInfo.InvariantCulture);
        BullseyeLongitudeText = Settings.BullseyeLongitudeDeg.Value.ToString("0.######", CultureInfo.InvariantCulture);
        UpdateBullseyeText();
    }

    private void ApplyBullseye()
    {
        if (ApplyBullseyeCoordinates(BullseyeLatitudeText, BullseyeLongitudeText))
        {
            ShowBullseyePopup = false;
        }
    }

    private void PickBullseye()
    {
        ShowBullseyePopup = false;
        InterceptSelectionArmed = false;
        BullseyeSelectionArmed = true;
    }

    public void SetBullseye(double latitudeDeg, double longitudeDeg) => TryApplyBullseye(
        latitudeDeg.ToString("0.######", CultureInfo.InvariantCulture),
        longitudeDeg.ToString("0.######", CultureInfo.InvariantCulture));

    public bool TryApplyBullseye(string latitudeText, string longitudeText)
    {
        BullseyeLatitudeText = latitudeText;
        BullseyeLongitudeText = longitudeText;
        return ApplyBullseyeCoordinates(latitudeText, longitudeText);
    }

    private bool ApplyBullseyeCoordinates(string latitudeText, string longitudeText)
    {
        if (!TryParseCoordinate(latitudeText, -90, 90, "NS", out var latitude) ||
            !TryParseCoordinate(longitudeText, -180, 180, "EW", out var longitude))
        {
            BullseyeText = "Bullseye: invalid coordinate";
            return false;
        }

        Settings.BullseyeLatitudeDeg = latitude;
        Settings.BullseyeLongitudeDeg = longitude;
        Settings.ShowBullseye = true;
        SaveSettings();
        UpdateBullseyeText();
        BullseyeSelectionArmed = false;
        Raise(nameof(Settings));
        return true;
    }

    private void ClearBullseye()
    {
        Settings.ShowBullseye = false;
        ShowBullseyePopup = false;
        SaveSettings();
        InitializeBullseyeText();
        Raise(nameof(BullseyeButtonActive));
        Raise(nameof(Settings));
    }

    private void CancelBullseye()
    {
        ShowBullseyePopup = false;
        InitializeBullseyeText();
        Raise(nameof(BullseyeButtonActive));
        Raise(nameof(Settings));
    }

    private void UpdateBullseyeText()
    {
        BullseyeText = Settings.ShowBullseye &&
            Settings.BullseyeLatitudeDeg.HasValue &&
            Settings.BullseyeLongitudeDeg.HasValue
                ? $"Bullseye: {Settings.BullseyeLatitudeDeg.Value:0.####}, {Settings.BullseyeLongitudeDeg.Value:0.####}"
                : "Bullseye: off";
    }

    private static bool TryParseCoordinate(string text, double min, double max, string allowedHemisphereLetters, out double value)
    {
        value = 0;
        var normalized = text.Trim().ToUpperInvariant().Replace(',', '.');
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return false;
        }

        double sign = 1;
        foreach (var hemisphere in allowedHemisphereLetters)
        {
            var index = normalized.IndexOf(hemisphere);
            if (index < 0)
            {
                continue;
            }

            if (normalized.LastIndexOf(hemisphere) != index)
            {
                return false;
            }

            sign = hemisphere is 'S' or 'W' ? -1 : 1;
            normalized = normalized.Remove(index, 1).Trim();
        }

        if (normalized.Any(char.IsLetter))
        {
            return false;
        }

        if (!double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return false;
        }

        value *= sign;
        return value >= min &&
            value <= max;
    }

    private void OpenDebugLogFolder()
    {
        try
        {
            DataSourceDebugLog.EnsureLogDirectoryExists();
            DataSourceDebugLog.Flush();
            var logPath = DataSourceDebugLog.CurrentLogFilePath;
            var targetPath = File.Exists(logPath)
                ? $"/select,\"{logPath}\""
                : $"\"{DataSourceDebugLog.CurrentLogDirectoryPath}\"";

            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = targetPath,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Could not open debug log folder.\n\n{ex.Message}",
                "Open Debug Log Folder",
                MessageBoxButton.OK,
            MessageBoxImage.Error);
        }
    }

    /// <summary>The main window has the browser of the kneepad.</summary>
    internal Func<Task>? ClearKneepadBrowserData { get; set; }

    private async Task SignOutOfKneepadPagesAsync()
    {
        const string title = "Sign Out of Kneepad Pages";
        try
        {
            if (ClearKneepadBrowserData is not { } clear) return;
            await clear();
            MessageBox.Show("You are signed out of the web pages in the kneepad.", title, MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            DataSourceDebugLog.Warn("App", $"Kneepad browser data cannot be cleared | {ex}");
            MessageBox.Show($"You may still be signed in. Restart VTSD and try again.\n\n{ex.Message}", title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnConnectionChanged(object? _, bool connected)
    {
        if (!Application.Current.Dispatcher.CheckAccess())
        {
            Application.Current.Dispatcher.Invoke(() => OnConnectionChanged(_, connected));
            return;
        }

        if (IsReplay)
        {
            ConnectionText = ConnectionGuidance.DescribeStatus(SourceMode, connected);
            return;
        }

        SimConnected = connected;
        if (!connected) Flights.OnDisconnected();
        Raise(nameof(XPlane12AarStatusText));
        Aar.NotifyContextChanged();
        ConnectionText = ConnectionGuidance.DescribeStatus(SourceMode, connected);
        UpdateConnectionGuidance();
        var simMode = DataSourceModes.UsesSimulatorConnection(SourceMode);
        SimConnectText = simMode ? (connected ? "Connected" : "Not connected") : "Not used in Demo";
        if (IsTacticalLinkConnected)
            TacticalLinkMessage = connected
                ? "Connected. Ownship sharing is active."
                : "Connected. Waiting for simulator telemetry.";
        if (!simMode)
        {
            return;
        }

        if (connected)
        {
            _showSimConnectDebugOnFailure = false;
            _simConnectCheckingStartedAt = null;
            return;
        }

        if (DataSourceModes.IsAnyXPlane(SourceMode))
        {
            return;
        }

        if (_showSimConnectDebugOnFailure && _msfsRunning &&
            DateTimeOffset.UtcNow - (_simConnectCheckingStartedAt ?? DateTimeOffset.UtcNow) >= MsfsConnectionPatience)
        {
            if (SuppressModalDialogs)
            {
                _showSimConnectDebugOnFailure = false;
                return;
            }

            _showSimConnectDebugOnFailure = false;
            if (!SimConnectTrafficFeed.CanUseDll(Settings.PreferredSimConnectDllPath))
            {
                Settings.PreferredSimConnectDllPath = null;
                SaveSettings();
            }

            var dialog = new SimConnectDebugDialog(
                "SimConnect connection could not be established.\n\n" +
                SimConnectTrafficFeed.BuildDiagnosticReport(Settings))
            {
                Owner = Application.Current.MainWindow
            };

            dialog.ShowDialog();

            if (dialog.Choice == SimConnectDebugChoice.SelectMsfs)
            {
                _ = SelectMsfsExeAndReconnectAsync();
            }
            else if (dialog.Choice == SimConnectDebugChoice.SelectDll)
            {
                _ = SelectSimConnectDllAndReconnectAsync();
            }
        }
    }

    private async Task SwitchDataSourceAsync(string source, bool forceRestart, ReplayFeed? replay = null)
    {
        source = DataSourceModes.Normalize(source);
        if (!forceRestart && !IsReplay && string.Equals(Settings.DataSourceMode, source, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        DataSourceDebugLog.Info("App", $"Switching data source | from={Settings.DataSourceMode} to={source} forceRestart={forceRestart} replay={replay is not null}");

        _feed.ConnectionChanged -= OnConnectionChanged;
        _feed.SnapshotReceived -= OnSnapshotReceived;
        if (_feed is IAarPoseSource oldPoseSource) oldPoseSource.AarPoseSampled -= OnAarPoseSampled;
        if (_feed is IAarFuelAdapter oldFuelAdapter) oldFuelAdapter.FuelSampled -= OnAarFuelSampled;
        if (_feed is IAarBridgeRuntimeStatusSource oldBridgeStatus) oldBridgeStatus.BridgeRuntimeStateChanged -= OnAarBridgeRuntimeStateChanged;
        await _feed.StopAsync();
        await _feed.DisposeAsync();
        // The new source reports only when it connects, so the state of the old one would stay.
        SimConnected = false;

        // A new connection to the same simulator, for example after a setting was changed in flight. The flight goes on.
        var isSameFlight = replay is null && !IsReplay && string.Equals(Settings.DataSourceMode, source, StringComparison.OrdinalIgnoreCase);
        SetReplay(replay);
        if (DataSourceModes.IsMsfs(source) && !DataSourceModes.IsMsfs(Settings.DataSourceMode)) TargetMarks.ForgetMsfsTargets(_manualTargetMetadata);
        Settings.DataSourceMode = source;
        _repository = new TrafficRepository();
        _latestOwnship = null;
        Picture = null;
        _adizMonitor.Reset();
        _areaMonitor.Reset();
        if (!isSameFlight)
        {
            Bingo.Reset();
            Flights.Stop();
            _flightState.Stop();
            HasAdizClearance = false;
        }
        UpdateAlerts();
        TrafficText = "0 contacts";
        _refreshCounter = 0;
        _rateWindowStart = DateTimeOffset.UtcNow;
        RefreshRateText = "0.0 Hz";

        _feed = replay ?? TrafficFeedFactory.Create(Settings, () => _tacticalLink.NearbyPeers, _callsignSharing);
        _feed.ConnectionChanged += OnConnectionChanged;
        _feed.SnapshotReceived += OnSnapshotReceived;
        if (_feed is IAarPoseSource newPoseSource) newPoseSource.AarPoseSampled += OnAarPoseSampled;
        if (_feed is IAarFuelAdapter newFuelAdapter) newFuelAdapter.FuelSampled += OnAarFuelSampled;
        if (_feed is IAarBridgeRuntimeStatusSource newBridgeStatus) newBridgeStatus.BridgeRuntimeStateChanged += OnAarBridgeRuntimeStateChanged;
        RefreshMsfsAarBridgeStatus();
        Aar.NotifyContextChanged();
        UpdateAarSampling();
        await _feed.StartAsync(_runCts.Token);

        UpdateSourceState(Settings.DataSourceMode);
        SaveSettings();
    }

    private async Task SelectMsfsExeAndReconnectAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select MSFS executable",
            Filter = "MSFS executable|FlightSimulator2024.exe;FlightSimulator.exe;*.exe",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        Settings.MsfsExePath = dialog.FileName;
        Settings.PreferredSimConnectDllPath = SimConnectTrafficFeed.TryResolveDllFromMsfsExe(dialog.FileName);
        if (string.IsNullOrWhiteSpace(Settings.PreferredSimConnectDllPath))
        {
            var dllDialog = new OpenFileDialog
            {
                Title = "Select SimConnect DLL",
                Filter = "SimConnect DLL|SimConnect.dll|DLL files|*.dll",
                CheckFileExists = true,
                Multiselect = false
            };

            if (dllDialog.ShowDialog() == true)
            {
                Settings.PreferredSimConnectDllPath = dllDialog.FileName;
            }
        }

        SaveSettings();
        await SwitchDataSourceAsync(DataSourceModes.Msfs, forceRestart: true);
    }

    private async Task SelectSimConnectDllAndReconnectAsync()
    {
        var dllDialog = new OpenFileDialog
        {
            Title = "Select SimConnect DLL",
            Filter = "SimConnect DLL|SimConnect.dll|DLL files|*.dll",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dllDialog.ShowDialog() != true)
        {
            return;
        }

        if (!SimConnectTrafficFeed.CanUseDll(dllDialog.FileName))
        {
            MessageBox.Show(
                "Selected DLL cannot be loaded by this x64 app.\nUse a compatible SimConnect DLL (SDK or sim runtime).",
                "Invalid SimConnect DLL",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        Settings.PreferredSimConnectDllPath = dllDialog.FileName;
        SaveSettings();
        await SwitchDataSourceAsync(DataSourceModes.Msfs, forceRestart: true);
    }

    private void UpdateSimConnectCheckingTimeout()
    {
        if (!DataSourceModes.IsMsfs(SourceMode))
        {
            return;
        }

        if (!string.Equals(SimConnectText, "Checking...", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // A simulator that is not running is not a fault: the display tells to start it.
        if (_simConnectCheckingStartedAt is null || !_msfsRunning)
        {
            _simConnectCheckingStartedAt = DateTimeOffset.UtcNow;
            return;
        }

        if ((DateTimeOffset.UtcNow - _simConnectCheckingStartedAt.Value) < MsfsConnectionPatience)
        {
            return;
        }

        SimConnectText = "No answer";
        if (_showSimConnectDebugOnFailure)
        {
            _showSimConnectDebugOnFailure = false;
            MessageBox.Show(
                "MSFS is running, but VTSD could not connect to it. VTSD keeps trying.\n\nIf this does not help, restart MSFS and VTSD. The details below are for support.\n\n" +
                SimConnectTrafficFeed.BuildDiagnosticReport(Settings),
                "No Connection to MSFS",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void UpdateConnectionGuidance()
    {
        if (DataSourceModes.IsMsfs(SourceMode) && !SimConnected && DateTimeOffset.UtcNow - _msfsCheckedAt >= TimeSpan.FromSeconds(5))
        {
            _msfsCheckedAt = DateTimeOffset.UtcNow;
            _msfsRunning = IsProcessRunning("FlightSimulator2024") || IsProcessRunning("FlightSimulator");
            // Starting MSFS later must not count the time before it against the connection.
            if (!_msfsRunning) _simConnectCheckingStartedAt = DateTimeOffset.UtcNow;
            // MSFS can hold the files of the bridge, so the update is tried once more after it has closed.
            if (!_msfsRunning && _retryAarBridgeUpdate)
            {
                _retryAarBridgeUpdate = false;
                _ = UpdateInstalledAarBridgeAsync(retryAfterMsfs: false);
            }
        }

        var text = ConnectionGuidance.Describe(SourceMode, SimConnected, Picture is not null, _msfsRunning) ?? string.Empty;
        if (text != ConnectionGuidanceText) ConnectionGuidanceText = text;
    }

    internal static bool IsProcessRunning(string name)
    {
        try
        {
            var processes = System.Diagnostics.Process.GetProcessesByName(name);
            foreach (var process in processes) process.Dispose();
            return processes.Length > 0;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private void OnSnapshotReceived(object? _, TrafficSnapshot snapshot)
    {
        if (!Application.Current.Dispatcher.CheckAccess())
        {
            Application.Current.Dispatcher.Invoke(() => OnSnapshotReceived(_, snapshot));
            return;
        }

        _repository.ApplySnapshot(snapshot, _classification, Settings);
        _hasNewData = true;
        _latestOwnship = snapshot.Ownship;
        if (DataSourceModes.IsMsfs(SourceMode))
        {
            LogMsfsClosureDiagnostics();
        }
        TrafficText = $"{_repository.Count} contacts";
        _refreshCounter++;
        if (IsReplay) Replay.Refresh();
        UpdateFlightLog(snapshot.Ownship);
        Aar.OnOwnship(IsReplay ? null : snapshot.Ownship);
    }

    private void OnTacticalLinkStateChanged(object? sender, EventArgs e)
    {
        if (!Application.Current.Dispatcher.CheckAccess())
        {
            Application.Current.Dispatcher.BeginInvoke(() => OnTacticalLinkStateChanged(sender, e));
            return;
        }
        if (_tacticalLink.DisconnectReason is { } disconnectReason) TacticalLinkMessage = disconnectReason;
        if (!IsTacticalLinkConnected && _aarSoundTracker.NoteConnectionLost() is { } lost) PlayRefuelingSound(lost);
        UpdateAarSampling();
        Aar.NotifyContextChanged();
        Raise(nameof(TacticalLinkStatusText));
        Raise(nameof(TacticalLinkIdentityText));
        Raise(nameof(TacticalLinkAircraftTypeText));
        Raise(nameof(IsCloudSignedIn));
        Raise(nameof(TacticalLinkPeerCountText));
        Raise(nameof(TacticalLinkPeers));
        Raise(nameof(TacticalLinkState));
        Raise(nameof(IsTacticalLinkConnected));
        Raise(nameof(XPlane12AarStatusText));
        UpdateTacticalLinkTraffic();
    }

    private void UpdateTacticalLinkTraffic()
    {
        if (IsTacticalLinkConnected && DataSourceModes.UsesSimulatorConnection(SourceMode) && _latestOwnship is not null)
        {
            _repository.UpdateTacticalLinkPeers(_tacticalLink.NearbyPeers, DateTimeOffset.UtcNow, _classification, Settings);
        }
        else
        {
            _repository.RemoveTacticalLinkContacts();
        }
        TrafficText = $"{_repository.Count} contacts";
    }

    private void OnCloudAuthStateChanged(object? sender, AuthState state)
    {
        if (!Application.Current.Dispatcher.CheckAccess())
        {
            Application.Current.Dispatcher.BeginInvoke(() => OnCloudAuthStateChanged(sender, state));
            return;
        }
        Raise(nameof(TacticalLinkIdentityText));
        Raise(nameof(TacticalLinkAircraftTypeText));
        Raise(nameof(IsCloudSignedIn));
        Raise(nameof(IsVatsimSessionExpired));
        if (state.Status is AuthStatus.SignedOut or AuthStatus.SessionExpired && _tacticalLink.ConnectionState != TacticalLinkConnectionState.Disconnected)
            _ = DisconnectTacticalLinkAsync();
    }

    private void ToggleTacticalLinkMenu()
    {
        ShowTacticalLinkMenu = !ShowTacticalLinkMenu;
        Raise(nameof(ShowUtilityPanel));
        Raise(nameof(TacticalLinkIdentityText));
        Raise(nameof(TacticalLinkAircraftTypeText));
    }

    private const string VatsimSessionExpiredMessage = "Your VATSIM sign-in has expired. Sign in again to use TacticalLink.";

    private async Task ConnectTacticalLinkAsync()
    {
        TacticalLinkMessage = "Connecting to TacticalLink...";
        try
        {
            await _tacticalLink.ConnectAsync(_runCts.Token, TacticalLinkAutoReconnect, TacticalLinkInterestRadiusNm, TacticalLinkDebugDiagnostics);
            TacticalLinkMessage = DataSourceModes.UsesSimulatorConnection(SourceMode) && _feed.IsConnected
                ? "Connected. Ownship sharing is active."
                : "Connected. Ownship sharing starts when a simulator feed is connected.";
        }
        catch (CloudApiException ex)
        {
            _tacticalLink.MarkConnectionFailed();
            TacticalLinkMessage = IsVatsimSessionExpired ? VatsimSessionExpiredMessage : ex.Message;
            DataSourceDebugLog.Warn("TacticalLink", $"Connection could not be established | {ex.Message}");
        }
        catch (Exception ex)
        {
            _tacticalLink.MarkConnectionFailed();
            TacticalLinkMessage = "TacticalLink is unavailable. VTSD will continue normally.";
            DataSourceDebugLog.Warn("TacticalLink", $"Connection failed | {ex.Message}");
        }
        Raise(nameof(TacticalLinkIdentityText));
        Raise(nameof(TacticalLinkAircraftTypeText));
    }

    private async Task DisconnectTacticalLinkAsync()
    {
        await _tacticalLink.DisconnectAsync();
        TacticalLinkMessage = IsVatsimSessionExpired ? VatsimSessionExpiredMessage : "Disconnected. Ownship sharing has stopped.";
        _repository.RemoveTacticalLinkContacts();
    }

    private void OnAarViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AarViewModel.AarFuelUnit) or nameof(AarViewModel.HasOwnTrack) && _savedAarOptions != (Settings.AarFuelUnit, Settings.AarTrack))
        {
            _savedAarOptions = (Settings.AarFuelUnit, Settings.AarTrack);
            SaveSettings();
        }
        if (e.PropertyName is nameof(AarViewModel.PanelStepText) or nameof(AarViewModel.CanUseAar)) UpdateAarPanel();
        Raise($"Aar.{e.PropertyName}");
    }
    private void SelectMsfs2024CommunityFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select the MSFS 2024 Community2024 folder",
            InitialDirectory = Directory.Exists(Settings.Msfs2024CommunityFolder) ? Settings.Msfs2024CommunityFolder : string.Empty,
            Multiselect = false
        };
        if (dialog.ShowDialog() != true) return;
        var resolved = _msfsPackagePathResolver.ResolveCommunity2024(dialog.FolderName, []);
        if (resolved is null)
        {
            MsfsAarBridgeStatusText = "Select the existing Community2024 folder inside the MSFS 2024 package directory.";
            return;
        }
        Settings.Msfs2024CommunityFolder = resolved;
        SaveSettings();
        RefreshMsfsAarBridgeStatus();
    }

    /// <summary>Updates an installed bridge that is older than the one in this VTSD. A missing bridge is never installed.</summary>
    internal async Task UpdateInstalledAarBridgeAsync(bool retryAfterMsfs = true)
    {
        var community = _msfsPackagePathResolver.ResolveCommunity2024(Settings.Msfs2024CommunityFolder);
        if (community is null) return;
        var installed = _msfsAarBridgeInstaller.InspectInstalled(community)?.Version;
        if (AarBridgeUpdateNotice.Describe(_bundledAarBridgeVersion, installed, null) is null) return;
        DataSourceDebugLog.Important("MSFS-AAR", $"Updating the installed bridge | installed={installed} bundled={_bundledAarBridgeVersion}");
        _retryAarBridgeUpdate = !await InstallMsfsAarBridgeAsync() && retryAfterMsfs;
    }

    private async Task<bool> InstallMsfsAarBridgeAsync()
    {
        var community = _msfsPackagePathResolver.ResolveCommunity2024(Settings.Msfs2024CommunityFolder);
        if (community is null)
        {
            MsfsAarBridgeStatusText = "MSFS 2024 Community2024 folder could not be located. Select it first.";
            if (HasMsfsAarBridgeNotice) MsfsAarBridgeNoticeText = "The bridge cannot be updated before you select the Community2024 folder under Settings, Simulator.";
            return false;
        }
        try
        {
            var package = await _msfsAarBridgeInstaller.InstallBundledAsync(typeof(MainViewModel).Assembly, community, _runCts.Token);
            Settings.Msfs2024CommunityFolder = community;
            SaveSettings();
            UpdateMsfsAarBridgeNotice(package.Version);
            MsfsAarBridgeStatusText = $"Bridge {package.Version} installed. Restart Microsoft Flight Simulator 2024 to load it.";
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            DataSourceDebugLog.Important("MSFS-AAR", $"Bridge installation failed | {ex.GetType().Name}: {ex.Message}");
            MsfsAarBridgeStatusText = $"Bridge installation failed: {ex.Message}";
            if (HasMsfsAarBridgeNotice) MsfsAarBridgeNoticeText = MsfsAarBridgeStatusText;
            return false;
        }
    }

    private void UninstallMsfsAarBridge()
    {
        var community = _msfsPackagePathResolver.ResolveCommunity2024(Settings.Msfs2024CommunityFolder);
        if (community is null)
        {
            MsfsAarBridgeStatusText = "MSFS 2024 Community2024 folder could not be located.";
            return;
        }
        try
        {
            MsfsAarBridgeStatusText = _msfsAarBridgeInstaller.Uninstall(community)
                ? "MSFS AAR Bridge removed. Restart Microsoft Flight Simulator 2024 if it is running."
                : "MSFS AAR Bridge is not installed.";
            MsfsAarBridgeNoticeText = string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            MsfsAarBridgeStatusText = $"Bridge uninstall failed: {ex.Message}";
        }
    }

    private void UpdateMsfsAarBridgeNotice(string? installedVersion)
    {
        var running = (_feed as IAarBridgeRuntimeStatusSource)?.BridgeVersion;
        NeedsAarBridgeInstall = AarBridgeUpdateNotice.NeedsInstall(_bundledAarBridgeVersion, installedVersion, running);
        MsfsAarBridgeNoticeText = AarBridgeUpdateNotice.Describe(_bundledAarBridgeVersion, installedVersion, running) ?? string.Empty;
    }

    internal void RefreshMsfsAarBridgeStatus()
    {
        var community = _msfsPackagePathResolver.ResolveCommunity2024(Settings.Msfs2024CommunityFolder);
        if (community is null)
        {
            UpdateMsfsAarBridgeNotice(null);
            MsfsAarBridgeStatusText = "MSFS 2024 Community2024 folder not found. Select the folder to manage the bridge.";
            return;
        }
        Settings.Msfs2024CommunityFolder = community;
        var installation = _msfsAarBridgeInstaller.InspectInstallation(community);
        var installationState = installation.State;
        var installed = installation.Package;
        UpdateMsfsAarBridgeNotice(installed?.Version);
        var bridgeStatus = _feed as IAarBridgeRuntimeStatusSource;
        var runtimeState = bridgeStatus?.BridgeRuntimeState;
        var installedVersion = installed?.Version;
        var runningVersion = bridgeStatus?.BridgeVersion;
        var version = runningVersion ?? installedVersion;
        var name = version is null ? "MSFS AAR Bridge" : $"MSFS AAR Bridge {version}";
        if (installationState == AarBridgeInstallationState.Invalid && runtimeState is not (AarBridgeRuntimeState.ConnectedReadOnly or AarBridgeRuntimeState.ConnectedWritable))
        {
            MsfsAarBridgeStatusText = "An invalid MSFS AAR Bridge package is present. Use INSTALL / UPDATE to repair it; live fuel transfer is unavailable. Dry Hookup remains available.";
            return;
        }
        if (installationState == AarBridgeInstallationState.NotInstalled && runtimeState is not (AarBridgeRuntimeState.ConnectedReadOnly or AarBridgeRuntimeState.ConnectedWritable))
        {
            MsfsAarBridgeStatusText = "AAR Bridge not installed. Live fuel transfer requires the bridge; Dry Hookup does not.";
            return;
        }
        if (runtimeState is { } state)
        {
            var adapter = _feed as IAarFuelAdapter;
            var fuelRead = adapter?.CanReadFuel == true ? "ready" : "unavailable";
            var fuelWrite = adapter?.CanWriteFuel == true ? "ready" : "unavailable";
            var versionMismatch = installedVersion is not null && runningVersion is not null &&
                !string.Equals(installedVersion, runningVersion, StringComparison.OrdinalIgnoreCase);
            var restartNotice = versionMismatch ? $" Installed {installedVersion}, running {runningVersion}; restart MSFS 2024 to activate the installed version." : string.Empty;
            var invalidPackageNotice = installationState == AarBridgeInstallationState.Invalid
                ? " The package on disk is invalid; live fuel transfer will stop after an MSFS restart. Repair it with INSTALL / UPDATE."
                : string.Empty;
            MsfsAarBridgeStatusText = state switch
            {
                AarBridgeRuntimeState.NotInstalled => "AAR Bridge not installed. Live fuel transfer requires the bridge; Dry Hookup does not." + invalidPackageNotice,
                AarBridgeRuntimeState.InstalledNotRunning => $"{name} installed. Restart MSFS 2024 to activate it.{invalidPackageNotice}",
                AarBridgeRuntimeState.Connecting => $"{name} connecting to MSFS 2024.{invalidPackageNotice}",
                AarBridgeRuntimeState.ConnectedReadOnly => $"{name} connected. Fuel read {fuelRead}; fuel write unavailable.{restartNotice} {bridgeStatus?.BridgeDiagnostic ?? "Dry Hookup remains available."}{invalidPackageNotice}",
                AarBridgeRuntimeState.ConnectedWritable => $"{name} connected. Fuel read {fuelRead}; fuel write {fuelWrite}.{restartNotice}{invalidPackageNotice}",
                AarBridgeRuntimeState.ProtocolMismatch => $"{name} cannot be used. Update the bridge.{restartNotice} {bridgeStatus?.BridgeDiagnostic}{invalidPackageNotice}",
                _ => $"{name} error. {bridgeStatus?.BridgeDiagnostic ?? "Fuel transfer is stopped; Dry Hookup remains available."}{invalidPackageNotice}"
            };
            return;
        }
        MsfsAarBridgeStatusText = installationState switch
        {
            AarBridgeInstallationState.NotInstalled => "AAR Bridge not installed. Live fuel transfer requires the bridge; Dry Hookup does not.",
            AarBridgeInstallationState.Invalid => "An invalid MSFS AAR Bridge package is present. Use INSTALL / UPDATE to repair it; live fuel transfer is unavailable. Dry Hookup remains available.",
            _ => $"{name} installed. Start MSFS 2024 to connect the runtime bridge."
        };
    }

    private void OnAarBridgeRuntimeStateChanged(object? sender, AarBridgeRuntimeState state)
    {
        if (!Application.Current.Dispatcher.CheckAccess())
        {
            Application.Current.Dispatcher.BeginInvoke(() => OnAarBridgeRuntimeStateChanged(sender, state));
            return;
        }
        RefreshMsfsAarBridgeStatus();
        Aar.NotifyContextChanged();
    }

    private void OnAarPoseSampled(object? sender, OwnshipState sample) => Aar.OnPose(sample);

    private void OnAarFuelSampled(object? sender, AarFuelReading reading)
    {
        if (!Application.Current.Dispatcher.CheckAccess())
        {
            Application.Current.Dispatcher.BeginInvoke(() => OnAarFuelSampled(sender, reading));
            return;
        }
        Aar.OnFuel(reading);
        Aar.NotifyContextChanged();
        Raise(nameof(XPlane12AarStatusText));
    }

    private void UpdateAarSampling()
    {
        if (_aarViewModel is { } aar)
        {
            aar.SetConnectedOperationSampling(IsTacticalLinkConnected, _feed as IAarPoseSource);
        }
    }

    private void PublishLatestTacticalTelemetry()
    {
        if (!IsTacticalLinkConnected || !DataSourceModes.UsesSimulatorConnection(SourceMode) || !_feed.IsConnected || _latestOwnship is not { } ownship) return;
        _ = _tacticalLink.PublishTelemetryAsync(ownship, _runCts.Token);
    }

    private void LogMsfsClosureDiagnostics()
    {
        // The picture is calculated only for the log.
        if (!DataSourceDebugLog.IsEnabled) return;
        var picture = _repository.BuildPicture(Settings);
        foreach (var target in picture.Targets)
        {
            var tracked = _repository.GetTrackedContact(target.Id);
            if (tracked is null)
            {
                continue;
            }

            DataSourceDebugLog.ThrottledDebug(
                "MSFS",
                $"closure-{target.Id}",
                TimeSpan.FromSeconds(3),
                () => $"MSFS closure | objectId={target.Id}@{tracked.Generation} callsign={target.DisplayName} targetAgeSec={tracked.TargetSampleAgeSeconds:0.000} ownshipAgeSec={tracked.OwnshipSampleAgeSeconds:0.000} timestampSkewSec={tracked.TimestampSkewSeconds:0.000} displayGeometry={tracked.DisplayGeometryMode} closureAlignment={tracked.AlignmentMethod} rangeSample={tracked.RangeSampleDecision} regressionSamples={tracked.RegressionSampleCount} regressionWindowSec={tracked.RegressionWindowSeconds:0.00} dataSpanSec={tracked.RegressionDataSpanSeconds:0.00} largestGapSec={tracked.LargestSampleGapSeconds:0.00} residualRmsNm={tracked.RegressionResidualRmsNm:0.0000} outliersRemoved={tracked.RegressionOutliersRemoved} rangeNm={target.RangeNm:0.00} vectorClosureKt={tracked.VectorClosureKt?.ToString("0", System.Globalization.CultureInfo.InvariantCulture) ?? "---"} vectorQuality={tracked.VectorQualityScore:0.00} positionClosureKt={tracked.PositionClosureKt?.ToString("0", System.Globalization.CultureInfo.InvariantCulture) ?? "---"} positionQuality={tracked.PositionQualityScore:0.00} disagreementKt={tracked.ClosureDisagreementKt?.ToString("0", System.Globalization.CultureInfo.InvariantCulture) ?? "---"} selectedClosureKt={target.ClosureKt?.ToString("0", System.Globalization.CultureInfo.InvariantCulture) ?? "---"} qualityScore={tracked.ClosureQualityScore:0.00} source={tracked.ClosureSource}");
        }
    }

    /// <summary>Calculates the picture only for new data. Between them only the heading changes, which costs next to nothing.</summary>
    private void RefreshFrame()
    {
        if (_picture is not { } picture || _repository.Ownship is not { } ownship || _hasNewData ||
            Stopwatch.GetElapsedTime(_calculatedAt) >= CalculationInterval)
        {
            RefreshPicture();
            return;
        }

        var heading = GetShownHeading(ownship);
        if (Math.Abs(GeoMath.SignedRelativeBearingDeg(picture.Ownship.HeadingDeg, heading)) < VisibleHeadingChangeDeg) return;
        FollowTurn(heading);
        Picture = picture with { Ownship = picture.Ownship with { HeadingDeg = heading } };
    }

    private double GetShownHeading(OwnshipState ownship) =>
        _headingSmoother.GetHeading(ownship.HeadingDeg, ownship.Timestamp, ownship.SessionGeneration, DateTimeOffset.UtcNow);

    /// <summary>
    /// The timer draws the frames of a turn: of the whole scope, or with north up of the ownship symbol. With heading up the map
    /// fills in the frames of a turn itself and the scope follows it, so then, and in straight flight, a slower pace is enough.
    /// CompositionTarget.Rendering is no use for this: on some computers it comes only 25 times a second.
    /// </summary>
    private void FollowTurn(double heading)
    {
        if (_picture is { } shown && Math.Abs(GeoMath.SignedRelativeBearingDeg(shown.Ownship.HeadingDeg, heading)) >= VisibleHeadingChangeDeg)
            _headingMovedAt = Stopwatch.GetTimestamp();
        var drawsTurn = Settings is not { OrientationMode: ScopeOrientationMode.HeadingUp, ShowMapLayer: true } && _headingMovedAt != 0 &&
            Stopwatch.GetElapsedTime(_headingMovedAt) < TurnEndDelay;
        // The timer comes at most once in 15.6 ms and always a little late.
        var interval = drawsTurn ? TimeSpan.FromMilliseconds(900 / Settings.EffectiveTurnRateHz) : SteadyFrameInterval;
        if (_renderTimer.Interval != interval) _renderTimer.Interval = interval;
    }

    private void RefreshPicture()
    {
        if (_repository.Ownship is null)
        {
            return;
        }

        var basePicture = _repository.BuildPicture(Settings);
        var mappedTargets = basePicture.Targets.Select(ApplyManualOverride).ToList();
        var ownship = basePicture.Ownship;
        var heading = GetShownHeading(ownship);
        FollowTurn(heading);
        Picture = basePicture with { Targets = mappedTargets, Ownship = ownship with { HeadingDeg = heading } };
        _hasNewData = false;
        _calculatedAt = Stopwatch.GetTimestamp();
        UpdateAlerts();
        Raise(nameof(HeaderText));
        UpdateRefreshRate();
    }

    private async Task LoadAirspacesAsync()
    {
        try
        {
            if (Airspaces.Count == 0)
            {
                // The reservations can take a while to download; the ADIZ must not wait for them.
                var adiz = await AirspaceDataService.LoadLocalAdizAsync();
                if (Airspaces.Count == 0) Airspaces = _loadedAirspaces = adiz;
            }

            var airspaces = await _airspaceDataService.LoadAsync(Settings, _runCts.Token);
            if (!Application.Current.Dispatcher.CheckAccess())
            {
                Application.Current.Dispatcher.Invoke(() => ApplyLoadedAirspaces(airspaces));
                return;
            }

            ApplyLoadedAirspaces(airspaces);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _airspacesLoaded = false;
            AirspaceText = $"Airspace: unavailable ({ex.Message})";
            DataSourceDebugLog.Info("Airspace", $"Airspace load failed | {ex}");
        }
    }

    private void ApplyLoadedAirspaces(IReadOnlyList<AirspaceArea> airspaces)
    {
        _loadedAirspaces = airspaces;
        Airspaces = SelectAirspaces(airspaces);
        _airspacesLoaded = true;
        UpdateAirspaceText();
    }

    private void UpdateAirspaceText()
    {
        // Bookings start and end between downloads, so the count depends on the current time.
        if (!_airspacesLoaded) return;
        var activeCount = AirspaceBookingVisibility.CountActive(Airspaces, DateTimeOffset.UtcNow);
        var warning = _airspaceDataService.ReservationWarning is { } text ? $" ({text})" : string.Empty;
        AirspaceText = $"Airspace: {FormatAirspaceRegion(Settings.AirspaceFirCodes)} {activeCount} active{warning}";
    }

    private void UpdateRefreshRate()
    {
        var now = DateTimeOffset.UtcNow;
        var seconds = (now - _rateWindowStart).TotalSeconds;
        if (seconds < 1)
        {
            return;
        }

        var hz = _refreshCounter / seconds;
        RefreshRateText = $"{hz:0.0} Hz";
        _refreshCounter = 0;
        _rateWindowStart = now;
    }

    private static string ResolveConfigDirectory()
    {
        return AppDataPaths.ApplicationDataDirectory;
    }

    private static string FormatAirspaceRegion(IReadOnlyCollection<string> firCodes)
    {
        var values = firCodes
            .Where(static fir => !string.IsNullOrWhiteSpace(fir))
            .Select(static fir => fir.Trim().ToUpperInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (values.SetEquals(["EFIN", "EETT"]))
        {
            return "EFIN + EETT";
        }

        if (values.SetEquals(["EETT"]))
        {
            return "EETT";
        }

        return "EFIN";
    }

    private IEnumerable<AirspaceRegionOptionViewModel> CreateAirspaceRegionOptions()
    {
        var selected = Settings.AirspaceFirCodes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var firCode in new[] { "efin", "eett" })
        {
            yield return new AirspaceRegionOptionViewModel(
                firCode,
                firCode == "efin" ? "Finland" : "Estonia",
                selected.Contains(firCode),
                SetAirspaceRegionEnabled);
        }
    }

    private bool SetAirspaceRegionEnabled(string firCode, bool enabled)
    {
        var selected = Settings.AirspaceFirCodes
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value.Trim().ToLowerInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (enabled)
        {
            selected.Add(firCode);
        }
        else if (selected.Count > 1)
        {
            selected.Remove(firCode);
        }
        else
        {
            return false;
        }

        Settings.AirspaceFirCodes = selected
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Raise(nameof(Settings));
        _ = LoadAirspacesAsync();
        return true;
    }

    public bool TrySelectInterceptTarget(string targetId)
    {
        if (!InterceptSelectionArmed)
        {
            return false;
        }

        ToggleInterceptTarget(targetId);
        InterceptSelectionArmed = false;
        return true;
    }

    public void ToggleInterceptTarget(string targetId)
    {
        InterceptTargetId = string.Equals(InterceptTargetId, targetId, StringComparison.OrdinalIgnoreCase)
            ? null
            : targetId;
        RefreshPicture();
    }

    public IReadOnlyList<CallsignChoice> GetCallsignChoices(string targetId) =>
        (_feed as ICallsignCorrection)?.GetCallsignChoices(targetId) ?? [];

    public string? GetCorrectedCallsign(string targetId) => (_feed as ICallsignCorrection)?.GetCorrectedCallsign(targetId);

    public void CorrectCallsign(string targetId, string? callsign) => (_feed as ICallsignCorrection)?.CorrectCallsign(targetId, callsign);

    public string? GetManualName(string targetId) =>
        _manualTargetMetadata.TryGetValue(targetId, out var metadata) ? metadata.DisplayName : null;

    public void SetManualName(string targetId, string? name)
    {
        if (!_manualTargetMetadata.TryGetValue(targetId, out var metadata))
        {
            metadata = new ManualTargetMetadata { Id = targetId };
            _manualTargetMetadata[targetId] = metadata;
        }

        metadata.DisplayName = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        SaveManualTargets();
        Raise(nameof(ManualTargetMetadata));
        RefreshPicture();
    }

    public void SetTargetLabelOffset(string targetId, double offsetX, double offsetY)
    {
        if (!_manualTargetMetadata.TryGetValue(targetId, out var metadata))
        {
            metadata = new ManualTargetMetadata { Id = targetId };
            _manualTargetMetadata[targetId] = metadata;
        }

        metadata.LabelOffsetX = Math.Abs(offsetX) < 0.5 ? 0 : offsetX;
        metadata.LabelOffsetY = Math.Abs(offsetY) < 0.5 ? 0 : offsetY;
        SaveManualTargets();
        Raise(nameof(ManualTargetMetadata));
        RefreshPicture();
    }

    /// <summary>Shown only in the settings, because the code must not end up in a stream or a screenshot of the scope.</summary>
    public string WebDisplayPairingText
    {
        get => _webDisplayPairingText;
        private set => SetField(ref _webDisplayPairingText, value);
    }

    public void SetWebDisplayStatus(string status, string pairingText = "")
    {
        WebDisplayPairingText = pairingText;
        WebDisplayText = status;
    }

    public void ToggleTargetLabelVisibility(string targetId)
    {
        if (!_manualTargetMetadata.TryGetValue(targetId, out var metadata))
        {
            metadata = new ManualTargetMetadata { Id = targetId };
            _manualTargetMetadata[targetId] = metadata;
        }

        metadata.LabelHidden = !metadata.LabelHidden;
        SaveManualTargets();
        Raise(nameof(ManualTargetMetadata));
        RefreshPicture();
    }

    /// <summary>The made-up area and airport of the demo must be gone as soon as a simulator is chosen.</summary>
    private void UpdateDemoAreas()
    {
        if (_airspacesLoaded) ApplyLoadedAirspaces(_loadedAirspaces);
        if (!Settings.ShowAtcSectors) return;
        _openAtcSectors = SelectAtc(_loadedAtcSectors);
        UpdateAtcSectors();
    }

    private void UpdateSourceState(string sourceMode)
    {
        Settings.DataSourceMode = DataSourceModes.Normalize(sourceMode);
        SelectedDataSource = Settings.DataSourceMode;
        SourceText = $"In use: {SourceMode}";
        ConnectionText = ConnectionGuidance.DescribeStatus(SourceMode, connected: false);
        Raise(nameof(IsDemo));
        Raise(nameof(ShowsBanner));
        Raise(nameof(DemoBannerText));
        UpdateDemoAreas();
        _msfsCheckedAt = DateTimeOffset.MinValue;
        UpdateConnectionGuidance();
        Raise(nameof(SimulatorStatusLabel));
        Raise(nameof(SimulatorFooterText));
        Raise(nameof(DataSourceDebugLoggingEnabled));
        Raise(nameof(DiagnosticTelemetryEnabled));
        Raise(nameof(WebServerEnabled));
        Raise(nameof(VatsimCallsignLookupEnabled));

        if (!DataSourceModes.UsesSimulatorConnection(SourceMode))
        {
            SimConnectText = IsReplay ? "Not used in a replay" : "Not used in Demo";
            _showSimConnectDebugOnFailure = false;
            _simConnectCheckingStartedAt = null;
            return;
        }

        SimConnectText = "Checking...";
        _showSimConnectDebugOnFailure = DataSourceModes.IsMsfs(SourceMode);
        _simConnectCheckingStartedAt = DateTimeOffset.UtcNow;
    }

    private ComputedTarget ApplyManualOverride(ComputedTarget target)
    {
        if (!_manualTargetMetadata.TryGetValue(target.Id, out var metadata))
        {
            return target;
        }

        var displayName = string.IsNullOrWhiteSpace(metadata.DisplayName) ? target.DisplayName : metadata.DisplayName!;
        return target with { DisplayName = displayName, Category = TargetMarks.Apply(target.Category, metadata.Affiliation) };
    }
}

public sealed record TacticalLinkPeerDisplay(string ParticipantId, string Callsign, string AircraftType, string RangeText, string StatusText);

public sealed class AirspaceRegionOptionViewModel : ViewModelBase
{
    private readonly Func<string, bool, bool> _setEnabled;
    private bool _isEnabled;

    public AirspaceRegionOptionViewModel(
        string firCode,
        string displayName,
        bool isEnabled,
        Func<string, bool, bool> setEnabled)
    {
        FirCode = firCode;
        DisplayName = displayName;
        _isEnabled = isEnabled;
        _setEnabled = setEnabled;
    }

    public string FirCode { get; }
    public string DisplayName { get; }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value)
            {
                return;
            }

            if (!_setEnabled(FirCode, value))
            {
                Raise();
                return;
            }

            _isEnabled = value;
            Raise();
        }
    }
}

public sealed record CloudKneepadPageViewModel(
    string Key,
    string CollectionSlug,
    string CollectionName,
    string Title,
    string? Category,
    string ContentMarkdown,
    Uri DashboardUri);
