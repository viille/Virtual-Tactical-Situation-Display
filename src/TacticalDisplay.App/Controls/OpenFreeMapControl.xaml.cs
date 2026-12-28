using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App.Controls;

public partial class OpenFreeMapControl : UserControl
{
    private const string WebView2RuntimeDownloadUrl = "https://developer.microsoft.com/en-us/microsoft-edge/webview2/";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private bool _webViewReady;
    private bool _initializing;
    private bool _browserReleased;
    private string? _pendingMapStateJson;
    private bool _mapStateInFlight;
    private bool _webMessageHandlerAttached;
    private bool _processFailedHandlerAttached;
    private DateTimeOffset _mapStateSentAt;
    private DateTimeOffset _lastMapRecoveryAt;
    private DateTimeOffset _mapHeartbeatWatchStartedAt;
    private DateTimeOffset _lastMapHeartbeatAt;
    private bool _mapShouldRender;
    private bool _paused;
    private bool _recreateBrowserPending;
    private static readonly TimeSpan MapRecoveryInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan BrowserStartTimeout = TimeSpan.FromSeconds(60);
    private readonly DispatcherTimer _mapWatchdogTimer;

    private static readonly DependencyPropertyKey DisplayedBearingDegPropertyKey =
        DependencyProperty.RegisterReadOnly(nameof(DisplayedBearingDeg), typeof(double?),
            typeof(OpenFreeMapControl), new PropertyMetadata(null));

    public static readonly DependencyProperty DisplayedBearingDegProperty =
        DisplayedBearingDegPropertyKey.DependencyProperty;

    public double? DisplayedBearingDeg => (double?)GetValue(DisplayedBearingDegProperty);

    public static readonly DependencyProperty PictureProperty = DependencyProperty.Register(
        nameof(Picture),
        typeof(TacticalPicture),
        typeof(OpenFreeMapControl),
        new PropertyMetadata(null, OnPictureChanged));

    public static readonly DependencyProperty SettingsProperty = DependencyProperty.Register(
        nameof(Settings),
        typeof(TacticalDisplaySettings),
        typeof(OpenFreeMapControl),
        new PropertyMetadata(null, OnMapStateChanged));

    public OpenFreeMapControl()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += (_, _) => UpdateMapState();
        MapWebView.NavigationCompleted += OnNavigationCompleted;
        _mapWatchdogTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _mapWatchdogTimer.Tick += OnMapWatchdogTick;
    }

    public TacticalPicture? Picture
    {
        get => (TacticalPicture?)GetValue(PictureProperty);
        set => SetValue(PictureProperty, value);
    }

    public TacticalDisplaySettings? Settings
    {
        get => (TacticalDisplaySettings?)GetValue(SettingsProperty);
        set => SetValue(SettingsProperty, value);
    }

    public void RefreshMapState() => UpdateMapState();

    /// <summary>Hides the map without touching the setting, for the time that the display is off.</summary>
    internal void SetPaused(bool paused)
    {
        _paused = paused;
        UpdateMapState();
    }

    /// <summary>With north up, a picture with only a new heading does not change the map.</summary>
    private static void OnPictureChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var map = (OpenFreeMapControl)d;
        if (map.Settings?.OrientationMode == ScopeOrientationMode.NorthUp &&
            e.OldValue is TacticalPicture previous && e.NewValue is TacticalPicture picture &&
            ReferenceEquals(previous.Targets, picture.Targets)) return;
        map.UpdateMapState();
    }

    private static void OnMapStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((OpenFreeMapControl)d).UpdateMapState();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_browserReleased)
            return;

        _mapWatchdogTimer.Start();
        AttachWebViewHandlers();
        if (_webViewReady || _initializing)
        {
            UpdateMapState();
            return;
        }

        _ = InitializeBrowserAsync();
    }

    private async Task InitializeBrowserAsync()
    {
        _initializing = true;
        // A recovery can replace the control; work on the one this call started with.
        var webView = MapWebView;
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(
                userDataFolder: ResolveWebViewUserDataFolder()).WaitAsync(BrowserStartTimeout);
            if (_browserReleased)
                return;

            await webView.EnsureCoreWebView2Async(environment).WaitAsync(BrowserStartTimeout);
            if (_browserReleased)
                return;
            webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
            AttachWebViewHandlers();
            webView.NavigateToString(CreateMapHtml());
        }
        catch (WebView2RuntimeNotFoundException ex) when (!_browserReleased)
        {
            StatusText.Text = $"Map unavailable: WebView2 Runtime is not installed ({ex.HResult:X8})";
            StatusText.Visibility = Visibility.Visible;
            ShowWebViewRuntimeMissingDialog();
        }
        catch (Exception ex)
        {
            if (_browserReleased)
                return;

            DataSourceDebugLog.Warn("Map", $"WebView2 map could not start; retrying | {ex.Message} ({ex.HResult:X8})");
            StatusText.Text = $"Map unavailable: {ex.Message} ({ex.HResult:X8})";
            StatusText.Visibility = Visibility.Visible;
            _lastMapRecoveryAt = DateTimeOffset.UtcNow;
            _recreateBrowserPending = true;
        }
        finally
        {
            _initializing = false;
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => StopBrowserUpdates();

    private void StopBrowserUpdates()
    {
        DetachWebViewHandlers();
        SetValue(DisplayedBearingDegPropertyKey, null);

        _pendingMapStateJson = null;
        _mapStateInFlight = false;
        _mapWatchdogTimer.Stop();
    }

    internal void ReleaseBrowser()
    {
        if (_browserReleased)
            return;

        _browserReleased = true;
        _webViewReady = false;
        StopBrowserUpdates();
        MapWebView.NavigationCompleted -= OnNavigationCompleted;
        MapWebView.Dispose();
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        SetValue(DisplayedBearingDegPropertyKey, null);
        _webViewReady = e.IsSuccess;
        _mapHeartbeatWatchStartedAt = e.IsSuccess ? DateTimeOffset.UtcNow : DateTimeOffset.MinValue;
        _lastMapHeartbeatAt = DateTimeOffset.MinValue;
        StatusText.Visibility = e.IsSuccess ? Visibility.Collapsed : Visibility.Visible;
        if (!e.IsSuccess)
        {
            StatusText.Text = $"Map unavailable: {e.WebErrorStatus}";
            _recreateBrowserPending = true;
            return;
        }

        UpdateMapState();
        SendPendingMapState();
    }

    private void UpdateMapState()
    {
        if (_browserReleased)
            return;

        var settings = Settings;
        var picture = Picture;
        var showMap = !_paused && settings?.ShowMapLayer == true && picture is not null;
        _mapShouldRender = showMap;
        Opacity = showMap ? Math.Clamp(settings!.MapOpacity, 0.0, 1.0) : 0.0;
        Visibility = showMap ? Visibility.Visible : Visibility.Collapsed;

        if (!showMap || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var ownship = picture!.Ownship;
        var headingUp = settings!.OrientationMode == ScopeOrientationMode.HeadingUp;
        var state = new MapState(
            ownship.LatitudeDeg,
            ownship.LongitudeDeg,
            settings.SelectedRangeNm,
            headingUp ? ownship.HeadingDeg : 0.0,
            settings.EffectiveTurnRateHz,
            Stopwatch.GetElapsedTime(0).TotalMilliseconds,
            MapboxDefaults.ResolveAccessToken(),
            MapboxDefaults.ResolveDisplayStyleUrl(settings.ShowControlledAirspaceLayer));

        var json = JsonSerializer.Serialize(state, JsonOptions);
        QueueMapState(json);
    }

    private void QueueMapState(string json)
    {
        _pendingMapStateJson = json;
        if (_webViewReady && !_mapStateInFlight)
        {
            SendPendingMapState();
        }
    }

    private void SendPendingMapState()
    {
        if (!_webViewReady ||
            _mapStateInFlight ||
            TryGetCore() is not { } core ||
            _pendingMapStateJson is null)
        {
            return;
        }

        var json = _pendingMapStateJson;
        _pendingMapStateJson = null;
        _mapStateInFlight = true;
        _mapStateSentAt = DateTimeOffset.UtcNow;
        try
        {
            core.PostWebMessageAsJson(json);
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException)
        {
            _pendingMapStateJson ??= json;
            _mapStateInFlight = false;
        }
        catch (ArgumentException)
        {
            _pendingMapStateJson ??= json;
            _mapStateInFlight = false;
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var message = e.TryGetWebMessageAsString();
        if (string.Equals(message, "map-heartbeat", StringComparison.Ordinal))
        {
            _lastMapHeartbeatAt = DateTimeOffset.UtcNow;
            return;
        }

        if (string.Equals(message, "map-webgl-context-lost", StringComparison.Ordinal))
        {
            DataSourceDebugLog.Warn("Map", "Mapbox WebGL context lost; reloading map renderer");
            RecoverMapRenderer("WebGL context lost");
            return;
        }

        if (message?.StartsWith("map-error:", StringComparison.Ordinal) == true)
        {
            DataSourceDebugLog.Warn("Map", $"Mapbox renderer error | {message[10..]}");
            return;
        }

        if (string.Equals(message, "map-state-received", StringComparison.Ordinal))
        {
            _mapStateInFlight = false;
            _mapStateSentAt = DateTimeOffset.MinValue;
            SendPendingMapState();
            return;
        }

        const string appliedPrefix = "map-state-applied:";
        if (message?.StartsWith(appliedPrefix, StringComparison.Ordinal) != true)
        {
            return;
        }

        double? bearing = double.TryParse(message.AsSpan(appliedPrefix.Length), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var appliedBearing) && double.IsFinite(appliedBearing)
            ? appliedBearing
            : null;
        if (_webViewReady && DisplayedBearingDeg != bearing)
            SetValue(DisplayedBearingDegPropertyKey, bearing);
    }

    /// <summary>The property throws once the browser process has exited or the control is disposed.</summary>
    private CoreWebView2? TryGetCore()
    {
        try { return MapWebView.CoreWebView2; }
        catch (Exception ex) when (ex is InvalidOperationException or COMException) { return null; }
    }

    private void AttachWebViewHandlers()
    {
        var core = TryGetCore();
        if (core is null)
        {
            return;
        }

        if (!_webMessageHandlerAttached)
        {
            core.WebMessageReceived += OnWebMessageReceived;
            _webMessageHandlerAttached = true;
        }

        if (!_processFailedHandlerAttached)
        {
            core.ProcessFailed += OnWebViewProcessFailed;
            _processFailedHandlerAttached = true;
        }
    }

    private void DetachWebViewHandlers()
    {
        try
        {
            if (TryGetCore() is { } core)
            {
                if (_webMessageHandlerAttached) core.WebMessageReceived -= OnWebMessageReceived;
                if (_processFailedHandlerAttached) core.ProcessFailed -= OnWebViewProcessFailed;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException)
        {
            // The browser process is gone, and its event registrations with it.
        }

        _webMessageHandlerAttached = false;
        _processFailedHandlerAttached = false;
    }

    private void OnWebViewProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        DataSourceDebugLog.Warn("Map", $"WebView2 process failed | kind={e.ProcessFailedKind}");
        var kind = e.ProcessFailedKind;
        if (kind is CoreWebView2ProcessFailedKind.BrowserProcessExited)
        {
            _webViewReady = false;
            _recreateBrowserPending = true;
        }

        // The control must not be disposed or reloaded inside its own event handler.
        Dispatcher.BeginInvoke(() => RecoverMapRenderer($"WebView2 process failed ({kind})"));
    }

    private void OnMapWatchdogTick(object? sender, EventArgs e)
    {
        if (_recreateBrowserPending)
        {
            RecoverMapRenderer("map browser is not running");
            return;
        }

        if (_mapShouldRender && _webViewReady && _mapHeartbeatWatchStartedAt != DateTimeOffset.MinValue)
        {
            var lastHeartbeat = _lastMapHeartbeatAt == DateTimeOffset.MinValue
                ? _mapHeartbeatWatchStartedAt
                : _lastMapHeartbeatAt;
            if (DateTimeOffset.UtcNow - lastHeartbeat >= TimeSpan.FromSeconds(12))
            {
                DataSourceDebugLog.Warn("Map", "Mapbox WebView2 stopped sending renderer heartbeats");
                RecoverMapRenderer("renderer heartbeat timeout");
                return;
            }
        }

        if (!_mapStateInFlight || _mapStateSentAt == DateTimeOffset.MinValue ||
            DateTimeOffset.UtcNow - _mapStateSentAt < TimeSpan.FromSeconds(5))
        {
            return;
        }

        DataSourceDebugLog.Warn("Map", "Mapbox renderer stopped acknowledging map updates");
        RecoverMapRenderer("map update acknowledgement timeout");
    }

    private void RecoverMapRenderer(string reason)
    {
        var now = DateTimeOffset.UtcNow;
        if (_browserReleased || _initializing || (!_webViewReady && !_recreateBrowserPending) ||
            now - _lastMapRecoveryAt < MapRecoveryInterval)
        {
            return;
        }

        _lastMapRecoveryAt = now;
        _webViewReady = false;
        SetValue(DisplayedBearingDegPropertyKey, null);
        _mapStateInFlight = false;
        _mapStateSentAt = DateTimeOffset.MinValue;
        StatusText.Text = "Map restarting...";
        StatusText.Visibility = Visibility.Visible;
        if (!_recreateBrowserPending && TryGetCore() is not null)
        {
            try
            {
                DataSourceDebugLog.Warn("Map", $"Reloading WebView2 map | reason={reason}");
                MapWebView.NavigateToString(CreateMapHtml());
                return;
            }
            catch (Exception ex)
            {
                DataSourceDebugLog.Warn("Map", $"WebView2 map reload failed; recreating the browser | {ex.Message}");
            }
        }

        RecreateBrowser(reason);
    }

    private void RecreateBrowser(string reason)
    {
        DataSourceDebugLog.Warn("Map", $"Recreating WebView2 map | reason={reason}");
        _recreateBrowserPending = false;
        try
        {
            DetachWebViewHandlers();
            var old = MapWebView;
            old.NavigationCompleted -= OnNavigationCompleted;
            RootGrid.Children.Remove(old);
            try { old.Dispose(); }
            catch (Exception ex) { DataSourceDebugLog.Warn("Map", $"Failed WebView2 control could not be disposed | {ex.Message}"); }

            var replacement = new WebView2CompositionControl { DefaultBackgroundColor = System.Drawing.Color.Transparent };
            replacement.NavigationCompleted += OnNavigationCompleted;
            MapWebView = replacement;
            RootGrid.Children.Insert(0, replacement);
            UpdateMapState();
            _ = InitializeBrowserAsync();
        }
        catch (Exception ex)
        {
            DataSourceDebugLog.Warn("Map", $"WebView2 map could not be recreated; retrying | {ex.Message}");
            _recreateBrowserPending = true;
        }
    }

    private static string CreateMapHtml() =>
        """
        <!doctype html>
        <html>
        <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width, initial-scale=1">
          <link href="https://api.mapbox.com/mapbox-gl-js/v3.9.4/mapbox-gl.css" rel="stylesheet">
          <style>
            html, body, #map {
              width: 100%;
              height: 100%;
              margin: 0;
              overflow: hidden;
              background: #071015;
            }

            .mapboxgl-control-container {
              font-family: Consolas, monospace;
              font-size: 10px;
            }

            #status {
              position: absolute;
              left: 8px;
              bottom: 8px;
              padding: 4px 6px;
              background: rgba(7, 16, 21, 0.78);
              color: #F7C873;
              font-family: Consolas, monospace;
              font-size: 11px;
              display: none;
            }
          </style>
        </head>
        <body>
          <div id="map"></div>
          <div id="status"></div>
          <script src="https://api.mapbox.com/mapbox-gl-js/v3.9.4/mapbox-gl.js"></script>
          <script>
            const metersPerNauticalMile = 1852.0;
            const webMercatorMetersPerPixelAtEquator = 78271.516964;
            const statusEl = document.getElementById('status');
            let map = null;
            let currentToken = '';
            let currentStyle = '';
            const steadyMapUpdateIntervalMs = 500;
            const bearingUpdateThresholdDeg = 0.04;
            const zoomUpdateThreshold = 0.003;
            // Whole pixels are seen as jumps when the map does not turn: with north up and in straight flight.
            const shiftUpdateThresholdPixels = 0.25;
            let lastAppliedBearingDeg = null;
            let lastMapUpdateAt = -Infinity;
            let pendingState = null;
            let frameRequest = null;
            let hiddenTimer = null;
            let heartbeatTimer = null;

            const setStatus = text => {
              statusEl.textContent = text || '';
              statusEl.style.display = text ? 'block' : 'none';
            };

            const calculateZoom = state => {
              const rect = map.getContainer().getBoundingClientRect();
              const radiusPixels = Math.max(12, Math.min(rect.width, rect.height) / 2 - 8);
              const rangeMeters = Math.max(1, state.selectedRangeNm) * metersPerNauticalMile;
              const metersPerPixel = rangeMeters / radiusPixels;
              const latitudeScale = Math.max(Math.cos(state.latitudeDeg * Math.PI / 180.0), 0.05);
              const zoom = Math.log2(webMercatorMetersPerPixelAtEquator * latitudeScale / metersPerPixel);
              return Math.max(0, Math.min(18, zoom));
            };

            const ensureMap = state => {
              const token = (state.mapboxAccessToken || '').trim();
              const style = (state.mapboxStyleUrl || '').trim() || 'mapbox://styles/mapbox/outdoors-v12';
              if (!token) {
                setStatus('Map unavailable');
                return false;
              }

              if (map && token === currentToken && style === currentStyle) {
                return true;
              }

              if (map) {
                map.remove();
                map = null;
              }
              lastAppliedBearingDeg = null;

              currentToken = token;
              currentStyle = style;
              mapboxgl.accessToken = token;
              map = new mapboxgl.Map({
                container: 'map',
                style,
                center: [state.longitudeDeg, state.latitudeDeg],
                zoom: 7,
                bearing: 0,
                pitch: 0,
                fadeDuration: 0,
                renderWorldCopies: false,
                attributionControl: true,
                interactive: false,
              });

              map.dragPan.disable();
              map.scrollZoom.disable();
              map.boxZoom.disable();
              map.dragRotate.disable();
              map.keyboard.disable();
              map.doubleClickZoom.disable();
              map.touchZoomRotate.disable();
              map.on('error', event => {
                const message = event?.error?.message || 'Mapbox error';
                setStatus(`Map unavailable: ${message}`);
                window.chrome?.webview?.postMessage(`map-error:${message}`);
              });
              map.on('webglcontextlost', event => {
                event.originalEvent?.preventDefault?.();
                setStatus('Map restarting...');
                window.chrome?.webview?.postMessage('map-webgl-context-lost');
              });
              map.on('load', () => {
                setStatus('');
              });
              return true;
            };

            // The scope turns to the bearing that the map shows, so that they always match.
            const reportShownBearing = () => {
              window.chrome?.webview?.postMessage('map-state-applied:' + (lastAppliedBearingDeg ?? ''));
            };

            const mapShiftPixels = state =>
              map.project([state.longitudeDeg, state.latitudeDeg]).dist(map.project(map.getCenter()));

            const bearingDelta = (a, b) => Math.abs((((a - b) % 360 + 540) % 360) - 180);

            const applyMapState = state => {
              lastMapUpdateAt = performance.now();
              if (!ensureMap(state)) {
                lastAppliedBearingDeg = null;
                reportShownBearing();
                return;
              }

              setStatus('');
              const center = [state.longitudeDeg, state.latitudeDeg];
              const zoom = calculateZoom(state);
              if (lastAppliedBearingDeg !== null &&
                  bearingDelta(state.bearingDeg, lastAppliedBearingDeg) < bearingUpdateThresholdDeg &&
                  Math.abs(zoom - map.getZoom()) < zoomUpdateThreshold &&
                  mapShiftPixels(state) < shiftUpdateThresholdPixels) {
                return;
              }

              map.jumpTo({
                center,
                zoom,
                bearing: state.bearingDeg,
                pitch: 0,
              });
              lastAppliedBearingDeg = map.getBearing();
              reportShownBearing();
            };

            // VTSD sends headings about 24 times a second and not quite evenly. The page shows them a moment later,
            // so that it can fill in the bearing of each of its own, even frames.
            const playbackDelayMs = 75;
            let samples = [];
            let clockOffsetMs = null;

            const addSample = state => {
              const now = performance.now();
              const offset = now - state.sentAtMs;
              // The quickest message tells best how the two clocks compare.
              clockOffsetMs = clockOffsetMs === null || Math.abs(offset - clockOffsetMs) > 1000
                ? offset
                : Math.min(clockOffsetMs + 0.05, offset);
              samples.push({ at: state.sentAtMs, bearingDeg: state.bearingDeg });
              while (samples.length > 2 && samples[1].at + clockOffsetMs < now - playbackDelayMs) samples.shift();
              if (samples.length > 60) samples.shift();
            };

            const bearingAt = now => {
              const time = now - playbackDelayMs - clockOffsetMs;
              const next = samples.findIndex(sample => sample.at > time);
              if (next < 0) return samples[samples.length - 1].bearingDeg;
              const to = samples[next];
              const from = samples[next - 1] ?? to;
              const share = to.at - from.at > 250 || to === from ? 1 : (time - from.at) / (to.at - from.at);
              const turn = ((to.bearingDeg - from.bearingDeg) % 360 + 540) % 360 - 180;
              return from.bearingDeg + turn * share;
            };

            // Mapbox keeps native render resources alive while jumpTo calls are queued. The map is therefore moved
            // at most once per frame of the screen, and only when the change can be seen: in a turn, or when
            // the aircraft has flown at least a quarter of a pixel. New positions come about ten times a second.
            const isMoving = state => lastAppliedBearingDeg === null || !map ||
              bearingDelta(state.bearingDeg, lastAppliedBearingDeg) >= bearingUpdateThresholdDeg ||
              Math.abs(calculateZoom(state) - map.getZoom()) >= zoomUpdateThreshold ||
              mapShiftPixels(state) >= shiftUpdateThresholdPixels;

            const requestMapFrame = () => {
              if (frameRequest === null) frameRequest = requestAnimationFrame(onMapFrame);
              // A hidden window draws no frames.
              if (hiddenTimer === null) hiddenTimer = setTimeout(onMapFrame, 250);
            };

            const onMapFrame = () => {
              cancelAnimationFrame(frameRequest);
              clearTimeout(hiddenTimer);
              frameRequest = null;
              hiddenTimer = null;
              if (!pendingState) return;
              const now = performance.now();
              const state = { ...pendingState, bearingDeg: bearingAt(now) };
              // Whole frames, and at least about this many of them a second on any screen.
              const interval = isMoving(state) ? 800 / state.turnRefreshRateHz - 0.3 : steadyMapUpdateIntervalMs;
              if (now - lastMapUpdateAt >= interval) {
                applyMapState(state);
                if (lastAppliedBearingDeg === null) return;
              }
              if (isMoving(pendingState)) requestMapFrame();
            };

            window.updateTacticalMap = state => {
              pendingState = state;
              addSample(state);
              // VTSD sends the next state only after this, so that they do not pile up when the page is busy.
              window.chrome?.webview?.postMessage('map-state-received');
              requestMapFrame();
            };

            if (window.chrome?.webview) {
              window.chrome.webview.addEventListener('message', event => {
                window.updateTacticalMap(event.data);
              });
              heartbeatTimer = setInterval(() => window.chrome.webview.postMessage('map-heartbeat'), 3000);
            }
            window.addEventListener('pagehide', () => {
              cancelAnimationFrame(frameRequest);
              clearTimeout(hiddenTimer);
              clearInterval(heartbeatTimer);
              pendingState = null;
              map?.remove();
              map = null;
            }, { once: true });
          </script>
        </body>
        </html>
        """;

    private static string ResolveWebViewUserDataFolder()
    {
        return AppDataPaths.MapWebViewUserDataDirectory;
    }

    private static void ShowWebViewRuntimeMissingDialog()
    {
        var result = MessageBox.Show(
            "Microsoft Edge WebView2 Runtime is required for the map layer, but it is not installed.\n\nOpen the Microsoft download page now?",
            "WebView2 Runtime Required",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes)
        {
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = WebView2RuntimeDownloadUrl,
            UseShellExecute = true
        });
    }

    private sealed record MapState(
        double LatitudeDeg,
        double LongitudeDeg,
        double SelectedRangeNm,
        double BearingDeg,
        double TurnRefreshRateHz,
        double SentAtMs,
        string MapboxAccessToken,
        string MapboxStyleUrl);
}
