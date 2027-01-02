using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using TacticalDisplay.App.ViewModels;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.Services;

public sealed class WebDisplayServer : IAsyncDisposable
{
    public const int DefaultPort = 8787;
    private const int MaxConcurrentClients = 16;
    private const int MaxRequestBodyBytes = 16 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    // A large kneepad image takes a while over a weak Wi-Fi connection.
    private static readonly TimeSpan ImageTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CommandDispatchRefreshThreshold = TimeSpan.FromMilliseconds(1500);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    private readonly MainViewModel _viewModel;
    private readonly Dispatcher _dispatcher;
    private readonly int _port;
    private readonly WebDisplayAccess _access;
    private readonly object _airspaceLock = new();
    private (AirspaceRequest Request, long CreatedAt, IReadOnlyList<WebAirspace> Airspaces, string Version)? _airspaceCache;
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private Task? _serverTask;
    private int _activeClients;

    public WebDisplayServer(MainViewModel viewModel, Dispatcher dispatcher, int port = DefaultPort)
    {
        _viewModel = viewModel;
        _dispatcher = dispatcher;
        _port = port;
        _access = WebDisplayAccess.LoadOrCreate(Path.Combine(AppDataPaths.ApplicationDataDirectory, "tablet-code.txt"));
    }

    public string PairingCode => _access.DisplayCode;

    public IReadOnlyList<string> LocalUrls { get; private set; } = [];

    public bool Start()
    {
        if (_listener is not null)
        {
            return true;
        }

        try
        {
            var bindAddress = _viewModel.Settings.EnableWebServerLanAccess
                ? IPAddress.Any
                : IPAddress.Loopback;
            _listener = new TcpListener(bindAddress, _port);
            _listener.Start();
            LocalUrls = ResolveLocalUrls(_port, _viewModel.Settings.EnableWebServerLanAccess);
            _serverTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
            DataSourceDebugLog.Info("Web", $"Tablet web display started | port={_port} lanAccess={_viewModel.Settings.EnableWebServerLanAccess}");
            return true;
        }
        catch (Exception ex)
        {
            _listener = null;
            LocalUrls = [];
            DataSourceDebugLog.Info("Web", $"Tablet web display failed to start | port={_port} error={ex}");
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            _listener?.Stop();
        }
        catch
        {
        }

        if (_serverTask is not null)
        {
            try
            {
                await _serverTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        _cts.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                DataSourceDebugLog.Info("Web", $"Accept failed | {ex}");
                // A lasting error would otherwise repeat as fast as the processor allows.
                try { await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            if (Interlocked.Increment(ref _activeClients) > MaxConcurrentClients)
            {
                Interlocked.Decrement(ref _activeClients);
                client.Dispose();
                continue;
            }

            _ = HandleClientAsync(client, cancellationToken);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverCancellationToken)
    {
        using var _ = client;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(serverCancellationToken);
            timeout.CancelAfter(RequestTimeout);
            var cancellationToken = timeout.Token;
            using var stream = client.GetStream();
            var request = await ReadRequestAsync(stream, cancellationToken).ConfigureAwait(false);
            if (request is null)
            {
                return;
            }

            var (method, path, body) = (request.Method, request.Path, request.Body);
            if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
            {
                await WriteResponseAsync(stream, 405, "Method Not Allowed", "text/plain; charset=utf-8", "Only GET and POST are supported.", cancellationToken).ConfigureAwait(false);
                return;
            }

            if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && path == "/api/health")
            {
                await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", "{\"ok\":true}", cancellationToken).ConfigureAwait(false);
                return;
            }

            var isPage = request.IsPage;
            if (!_access.IsAllowed((client.Client.RemoteEndPoint as IPEndPoint)?.Address, request, out var usedCode))
            {
                if (isPage)
                {
                    // Slows down guessing; a person typing the code does not notice it.
                    var wrongCode = request.Query("code") is not null;
                    if (wrongCode) await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                    await WriteResponseAsync(stream, 401, "Unauthorized", "text/html; charset=utf-8",
                        PairingHtml.Replace("{{MESSAGE}}", wrongCode ? "That code is not correct." : string.Empty, StringComparison.Ordinal), cancellationToken).ConfigureAwait(false);
                    return;
                }

                await WriteResponseAsync(stream, 401, "Unauthorized", "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"Pairing required\"}", cancellationToken).ConfigureAwait(false);
                return;
            }

            if (isPage)
            {
                await WriteResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", BuildIndexHtml(), cancellationToken,
                    usedCode ? $"Set-Cookie: {_access.CookieHeader}\r\n" : string.Empty).ConfigureAwait(false);
                return;
            }

            if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && path == "/api/snapshot")
            {
                if (!IsCurrentPage(request))
                {
                    // A page from before an update runs its old script until it is loaded again. Pages without a version know this answer too.
                    await WriteResponseAsync(stream, 401, "Unauthorized", "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"Page is out of date\"}", cancellationToken).ConfigureAwait(false);
                    return;
                }

                var snapshot = await CaptureSnapshotAsync(request.Query("airspaces"), request.Query("mission"), request.Query("atc"), cancellationToken).ConfigureAwait(false);
                var json = JsonSerializer.Serialize(snapshot, JsonOptions);
                await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", json, cancellationToken, compress: request.AcceptsGzip).ConfigureAwait(false);
                return;
            }

            if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && path == "/api/kneepad-image")
            {
                timeout.CancelAfter(ImageTimeout);
                await WriteKneepadImageResponseAsync(stream, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && path == "/api/kneepad-pdf")
            {
                timeout.CancelAfter(ImageTimeout);
                if (_viewModel.KneepadPdf is { } pdf)
                    await WriteImageAsync(stream, "image/png", pdf.Png, cancellationToken).ConfigureAwait(false);
                else
                    await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "Kneepad PDF not found.", cancellationToken).ConfigureAwait(false);
                return;
            }

            if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) && path == "/api/command")
            {
                var commandRequest = ParseCommand(body);
                if (commandRequest is null || string.IsNullOrWhiteSpace(commandRequest.Command))
                {
                    await WriteResponseAsync(stream, 400, "Bad Request", "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"Missing command\"}", cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (!_access.IsValidCommandToken(commandRequest.Token))
                {
                    await WriteResponseAsync(stream, 403, "Forbidden", "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"Invalid command token\"}", cancellationToken).ConfigureAwait(false);
                    return;
                }

                var result = await ExecuteCommandAsync(commandRequest.Command, cancellationToken).ConfigureAwait(false);
                if (!result.Ok)
                {
                    var error = JsonSerializer.Serialize(new CommandResponse(false, result.Error ?? "Command failed"), JsonOptions);
                    await WriteResponseAsync(stream, 400, "Bad Request", "application/json; charset=utf-8", error, cancellationToken).ConfigureAwait(false);
                    return;
                }

                await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", "{\"ok\":true}", cancellationToken).ConfigureAwait(false);
                return;
            }

            await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "Not found.", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            DataSourceDebugLog.Info("Web", $"Request failed | {ex}");
        }
        finally
        {
            Interlocked.Decrement(ref _activeClients);
        }
    }

    private static async Task<WebDisplayRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var memory = new MemoryStream();
        var headerEnd = -1;
        while (memory.Length < 64 * 1024)
        {
            var length = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (length <= 0)
            {
                break;
            }

            memory.Write(buffer, 0, length);
            var textSoFar = Encoding.ASCII.GetString(memory.GetBuffer(), 0, (int)memory.Length);
            headerEnd = textSoFar.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (headerEnd >= 0)
            {
                var contentLength = ParseContentLength(textSoFar[..headerEnd]);
                if (headerEnd >= 64 * 1024 || contentLength > MaxRequestBodyBytes)
                    return null;

                var expectedLength = headerEnd + 4 + contentLength;
                while (memory.Length < expectedLength)
                {
                    length = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (length <= 0)
                    {
                        break;
                    }

                    memory.Write(buffer, 0, length);
                }

                break;
            }
        }

        if (memory.Length <= 0 || headerEnd < 0)
        {
            return null;
        }

        var bytes = memory.ToArray();
        var text = Encoding.ASCII.GetString(bytes, 0, headerEnd);
        var bodyStart = headerEnd + 4;
        var body = bodyStart < bytes.Length ? Encoding.UTF8.GetString(bytes, bodyStart, bytes.Length - bodyStart) : string.Empty;
        return WebDisplayRequest.Parse(text, body);
    }

    private static int ParseContentLength(string headers)
    {
        foreach (var line in headers.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = line.IndexOf(':', StringComparison.Ordinal);
            if (separator <= 0)
            {
                continue;
            }

            if (line[..separator].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(line[(separator + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var length))
            {
                return Math.Clamp(length, 0, 64 * 1024);
            }
        }

        return 0;
    }

    private string BuildIndexHtml() => BuildIndexHtml(_access.CommandToken);

    internal static string BuildIndexHtml(string commandToken) => IndexHtml
        .Replace("{{COMMAND_TOKEN}}", commandToken, StringComparison.Ordinal)
        .Replace("{{PAGE_VERSION}}", PageVersion, StringComparison.Ordinal);

    /// <summary>The pairing outlives an update, so an open page must be told to load the new one.</summary>
    internal static bool IsCurrentPage(WebDisplayRequest request) => request.Query("page") == PageVersion;

    private static CommandRequest? ParseCommand(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("command", out var commandElement) ||
                commandElement.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var token = document.RootElement.TryGetProperty("token", out var tokenElement) &&
                tokenElement.ValueKind == JsonValueKind.String
                    ? tokenElement.GetString()
                    : null;

            return new CommandRequest(commandElement.GetString(), token);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string contentType,
        string body,
        CancellationToken cancellationToken,
        string extraHeaders = "",
        bool compress = false)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        if (compress)
        {
            using var compressed = new MemoryStream();
            using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(bodyBytes);
            bodyBytes = compressed.ToArray();
            extraHeaders += "Content-Encoding: gzip\r\n";
        }

        var header =
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            extraHeaders +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {bodyBytes.Length.ToString(CultureInfo.InvariantCulture)}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n" +
            "\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteKneepadImageResponseAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var pages = _viewModel.Settings.KneepadPages;
        var pageIndex = pages.Count == 0 ? -1 : Math.Clamp(_viewModel.Settings.SelectedKneepadPageIndex, 0, pages.Count - 1);
        var path = pageIndex >= 0 ? pages[pageIndex].ImagePath : _viewModel.Settings.KneepadImagePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "Kneepad image not found.", cancellationToken).ConfigureAwait(false);
            return;
        }

        var contentType = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".bmp" => "image/bmp",
            ".gif" => "image/gif",
            _ => "image/png"
        };

        await WriteImageAsync(stream, contentType, await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteImageAsync(NetworkStream stream, string contentType, byte[] bodyBytes, CancellationToken cancellationToken)
    {
        var header =
            "HTTP/1.1 200 OK\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {bodyBytes.Length.ToString(CultureInfo.InvariantCulture)}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n" +
            "\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, cancellationToken).ConfigureAwait(false);
    }

    /// <param name="knownAirspaces">Airspace version the tablet already has; unchanged airspaces are not sent again.</param>
    /// <param name="knownMission">Kneepad text version the tablet already has.</param>
    /// <param name="knownAtc">Version of the open sectors the tablet already has.</param>
    private async Task<WebSnapshot> CaptureSnapshotAsync(string? knownAirspaces, string? knownMission, string? knownAtc, CancellationToken cancellationToken)
    {
        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return WebSnapshot.Unavailable("Application is shutting down");
        }

        try
        {
            // Only reading the live state needs the user interface thread; the rest runs on this one.
            var (snapshot, airspaceRequest, imagePath) = _dispatcher.CheckAccess()
                ? BuildSnapshot()
                : await _dispatcher.InvokeAsync(BuildSnapshot, DispatcherPriority.Normal, cancellationToken).Task.ConfigureAwait(false);
            var (airspaces, airspacesVersion) = GetWebAirspaces(airspaceRequest);
            var missionVersion = HashText(snapshot.Kneepad.MissionInformation ?? string.Empty);
            var atcVersion = HashText(JsonSerializer.Serialize(snapshot.AtcSectors, JsonOptions));
            return snapshot with
            {
                AtcSectors = atcVersion == knownAtc ? null : snapshot.AtcSectors,
                AtcVersion = atcVersion,
                Airspaces = airspacesVersion == knownAirspaces ? null : airspaces,
                AirspacesVersion = airspacesVersion,
                Kneepad = snapshot.Kneepad with
                {
                    MissionInformation = missionVersion == knownMission ? null : snapshot.Kneepad.MissionInformation,
                    MissionVersion = missionVersion,
                    HasImage = imagePath is not null && File.Exists(imagePath),
                    ImageVersion = imagePath is null ? null : HashText($"{imagePath}|{File.GetLastWriteTimeUtc(imagePath).Ticks}")
                }
            };
        }
        catch (Exception ex)
        {
            return WebSnapshot.Unavailable(ex.Message);
        }
    }

    /// <summary>One or two pixels on a tablet.</summary>
    private WebAarPanel? BuildAarPanel() => _viewModel.CanShowAarPanel ? WebAarPanel.Create(_viewModel.Aar) : null;

    private const double TrailStepInRanges = 1.0 / 300;

    private (WebSnapshot Snapshot, AirspaceRequest Airspaces, string? ImagePath) BuildSnapshot()
    {
        var picture = _viewModel.Picture;
        var settings = _viewModel.Settings;
        var kneepad = BuildWebKneepad(settings, out var imagePath);
        var airspaceRequest = new AirspaceRequest(_viewModel.Airspaces, picture is not null && settings.ShowAirspaceBoundaries,
            settings.ShowUpcomingAirspaceBookings, settings.ShowOnlyActiveAirspaceBoundaries);
        if (picture is null)
        {
            return (new WebSnapshot(
                false,
                _viewModel.HasConnectionGuidance ? _viewModel.ConnectionGuidanceText : "Waiting for ownship data",
                _viewModel.ConnectionText,
                _viewModel.SourceText,
                _viewModel.TrafficText,
                _viewModel.RefreshRateText,
                settings.SelectedRangeNm,
                settings.ShowRangeRings,
                settings.OrientationMode.ToString(),
                settings.DirectionReferenceMode.ToString(),
                settings.LabelMode.ToString(),
                settings.MapOpacity,
                settings.MapLabelBackgroundOpacity,
                MapboxDefaults.ResolveAccessToken(),
                MapboxDefaults.ResolveDisplayStyleUrl(settings.ShowControlledAirspaceLayer),
                settings.Declutter,
                settings.ShowMapLayer,
                settings.ShowAirspaceBoundaries,
                settings.AirspaceOpacity,
                settings.ShowOnlyActiveAirspaceBoundaries,
                settings.ShowUpcomingAirspaceBookings,
                settings.ShowControlledAirspaceLayer,
                settings.TrailsEnabled,
                settings.ShowBullseye,
                settings.BullseyeLatitudeDeg,
                settings.BullseyeLongitudeDeg,
                _viewModel.InterceptModeActive,
                _viewModel.InterceptSelectionArmed,
                _viewModel.InterceptTargetId,
                settings.TargetSymbolScale,
                kneepad,
                null,
                null,
                [])
            {
                Aar = BuildAarPanel()
            }, airspaceRequest, imagePath);
        }

        var ownship = picture.Ownship;
        return (new WebSnapshot(
            true,
            "OK",
            _viewModel.ConnectionText,
            _viewModel.SourceText,
            _viewModel.TrafficText,
            _viewModel.RefreshRateText,
            settings.SelectedRangeNm,
            settings.ShowRangeRings,
            settings.OrientationMode.ToString(),
            settings.DirectionReferenceMode.ToString(),
            settings.LabelMode.ToString(),
            settings.MapOpacity,
            settings.MapLabelBackgroundOpacity,
            MapboxDefaults.ResolveAccessToken(),
            MapboxDefaults.ResolveDisplayStyleUrl(settings.ShowControlledAirspaceLayer),
            settings.Declutter,
            settings.ShowMapLayer,
            settings.ShowAirspaceBoundaries,
            settings.AirspaceOpacity,
            settings.ShowOnlyActiveAirspaceBoundaries,
            settings.ShowUpcomingAirspaceBookings,
            settings.ShowControlledAirspaceLayer,
            settings.TrailsEnabled,
            settings.ShowBullseye,
            settings.BullseyeLatitudeDeg,
            settings.BullseyeLongitudeDeg,
            _viewModel.InterceptModeActive,
            _viewModel.InterceptSelectionArmed,
            _viewModel.InterceptTargetId,
            settings.TargetSymbolScale,
            kneepad,
            null,
            new WebOwnship(
                picture.Ownship.Id,
                picture.Ownship.LatitudeDeg,
                picture.Ownship.LongitudeDeg,
                picture.Ownship.AltitudeFt,
                picture.Ownship.HeadingDeg,
                picture.Ownship.MagneticVariationDeg,
                picture.Ownship.SpeedKt,
                picture.Ownship.Timestamp),
            picture.Targets.Select(target => new WebTarget(
                target.Id,
                target.DisplayName,
                target.Category.ToString(),
                target.IsStale,
                target.RangeNm,
                target.BearingDegTrue,
                target.RelativeBearingDeg,
                target.RelativeAltitudeFt,
                target.HeadingDeg,
                target.SpeedKt,
                target.ClosureKt,
                target.Timestamp,
                TrailThinner.Thin(target.History, settings.SelectedRangeNm * TrailStepInRanges)
                    .Select(static point => new WebHistoryPoint(
                        Math.Round(point.LatitudeDeg, 5),
                        Math.Round(point.LongitudeDeg, 5)))
                    .ToArray()))
                .ToArray(),
            picture.OutdatedText,
            settings.BullseyeLatitudeDeg is { } bullLat && settings.BullseyeLongitudeDeg is { } bullLon
                ? new WebBullseye(
                    GeoMath.DistanceNm(ownship.LatitudeDeg, ownship.LongitudeDeg, bullLat, bullLon),
                    GeoMath.InitialBearingDeg(ownship.LatitudeDeg, ownship.LongitudeDeg, bullLat, bullLon))
                : null)
        {
            Aar = BuildAarPanel(),
            DemoBanner = _viewModel.ShowsBanner ? _viewModel.DemoBannerText : "",
            HasAdizClearance = _viewModel.HasAdizClearance,
            AlertText = _viewModel.AlertText,
            CanClearAdiz = _viewModel.CanClearAdiz,
            ShowsAck = _viewModel.ShowsAck,
            NeedsAck = _viewModel.NeedsAck,
            IsAlertUrgent = _viewModel.IsAlertUrgent,
            BingoText = _viewModel.Bingo.Readout,
            QraText = _viewModel.Qra.Text,
            IsQraCaution = _viewModel.Qra.IsCaution,
            HiddenButtons = _viewModel.Buttons.Hidden,
            BingoLevel = _viewModel.Bingo.IsWarning ? "warning" : _viewModel.Bingo.IsCaution ? "caution" : "",
            ShowAtcSectors = settings.ShowAtcSectors,
            ActiveColor = MapColors.Active(settings).Rgb,
            UpcomingColor = MapColors.Upcoming(settings).Rgb,
            AtcColor = MapColors.Atc(settings).Rgb,
            AtcSectors = _viewModel.AtcSectors,
            AtcList = _viewModel.AtcList,
            AtcListNote = _viewModel.AtcListNote,
            Qnh = _viewModel.Qnh,
            Unicom = _viewModel.UnicomText
        }, airspaceRequest, imagePath);
    }

    private static readonly string PageVersion = HashText(IndexHtml);

    private static string HashText(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 8);

    private WebKneepad BuildWebKneepad(TacticalDisplaySettings settings, out string? imagePath)
    {
        var pages = settings.KneepadPages.Count == 0 ? [new KneepadPage()] : settings.KneepadPages;
        var pageIndex = Math.Clamp(settings.SelectedKneepadPageIndex, 0, pages.Count - 1);
        var page = pages[pageIndex];
        var mode = string.Equals(page.ContentMode, "Image", StringComparison.OrdinalIgnoreCase) ? "Image" :
            string.Equals(page.ContentMode, "Url", StringComparison.OrdinalIgnoreCase) ? "Url" :
            string.Equals(page.ContentMode, "Pdf", StringComparison.OrdinalIgnoreCase) ? "Pdf" :
            string.Equals(page.ContentMode, "Mission", StringComparison.OrdinalIgnoreCase) ? "Mission" :
            "Empty";
        var url = NormalizeKneepadUrl(page.Url);
        // The file is looked for later: a sleeping network drive must not stop the user interface.
        imagePath = mode == "Image" && !string.IsNullOrWhiteSpace(page.ImagePath) ? page.ImagePath : null;
        return new WebKneepad(
            _viewModel.ShowKneepad,
            pageIndex + 1,
            pages.Count,
            mode,
            page.MissionInformation,
            false,
            mode == "Url" && Uri.TryCreate(url, UriKind.Absolute, out _) ? url : string.Empty,
            PdfPageText: mode == "Pdf" ? _viewModel.KneepadPdfPageText : null,
            PdfVersion: mode == "Pdf" ? _viewModel.KneepadPdf?.Version : null,
            PdfMessage: mode == "Pdf" ? _viewModel.KneepadPdfMessage : null);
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

    private (IReadOnlyList<WebAirspace> Airspaces, string Version) GetWebAirspaces(AirspaceRequest request)
    {
        lock (_airspaceLock)
        {
            // Bookings start and end with the clock, so the result is checked again every few seconds.
            if (_airspaceCache is { } cache && cache.Request == request && Stopwatch.GetElapsedTime(cache.CreatedAt) < TimeSpan.FromSeconds(5))
                return (cache.Airspaces, cache.Version);
            var airspaces = BuildWebAirspaces(request);
            var version = HashText(JsonSerializer.Serialize(airspaces, JsonOptions));
            _airspaceCache = (request, Stopwatch.GetTimestamp(), airspaces, version);
            return (airspaces, version);
        }
    }

    private static IReadOnlyList<WebAirspace> BuildWebAirspaces(AirspaceRequest request)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        return request.Areas
            .Where(area => request.Show || AdizAirspace.IsAlwaysShown(area))
            .Select(area => AirspaceBookingVisibility.Resolve(area, nowUtc, request.ShowUpcoming))
            .Where(area => !request.OnlyActive || area.IsActive || area.IsUpcoming || AdizAirspace.IsAlwaysShown(area))
            .Select(area =>
            {
                var isAdiz = AdizAirspace.IsAlwaysShown(area);
                var activeNow = area.IsActive || area.IsUpcoming && area.ReservationStartUtc <= DateTimeOffset.UtcNow && area.ReservationEndUtc > DateTimeOffset.UtcNow;
                var upcoming = area.IsUpcoming && !activeNow;
                return new WebAirspace(
                    area.Name,
                    area.Type,
                    activeNow,
                    isAdiz,
                    AdizAirspace.IsForbidden(area),
                    upcoming ? AirspaceLabel.UpcomingTitles(area) : [area.Name],
                    AirspaceLabel.Block(area),
                    upcoming && area.ReservationEndUtc.HasValue,
                    upcoming ? AirspaceLabel.SmallestExtentNm(area) : 0,
                    upcoming ? area.ReservationStartUtc?.ToUnixTimeSeconds() ?? 0 : 0,
                    upcoming,
                    area.Polygons
                        .Select(static polygon => new WebAirspacePolygon(
                            polygon.Exterior
                                .Select(static coordinate => new WebAirspaceCoordinate(
                                    coordinate.LatitudeDeg,
                                    coordinate.LongitudeDeg))
                                .ToArray()))
                        .ToArray());
            })
            .ToArray();
    }

    private async Task<CommandResult> ExecuteCommandAsync(string command, CancellationToken cancellationToken)
    {
        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return new CommandResult(false, "Application is shutting down");
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var result = _dispatcher.CheckAccess()
                ? ExecuteCommandOnUi(command)
                : await _dispatcher.InvokeAsync(() => ExecuteCommandOnUi(command), DispatcherPriority.Send, cancellationToken)
                    .Task.ConfigureAwait(false);

            stopwatch.Stop();
            if (result.Ok && stopwatch.Elapsed > CommandDispatchRefreshThreshold)
            {
                _viewModel.RequestCommandRefresh($"web-command:{command}", stopwatch.Elapsed);
            }

            return result;
        }
        catch (Exception ex)
        {
            DataSourceDebugLog.Info("Web", $"Command failed | command={command} error={ex}");
            return new CommandResult(false, ex.Message);
        }
    }

    private CommandResult ExecuteCommandOnUi(string command)
    {
        var normalized = command.Trim().ToLowerInvariant();
        switch (normalized)
        {
            case "range-up":
                _viewModel.IncreaseRangeCommand.Execute(null);
                break;
            case "range-down":
                _viewModel.DecreaseRangeCommand.Execute(null);
                break;
            case "orientation":
                _viewModel.ToggleOrientationCommand.Execute(null);
                break;
            case "map-opacity-up":
                _viewModel.IncreaseMapOpacityCommand.Execute(null);
                break;
            case "map-opacity-down":
                _viewModel.DecreaseMapOpacityCommand.Execute(null);
                break;
            case "map-overlay-opacity-up":
            case "label-opacity-up":
                _viewModel.IncreaseMapOverlayOpacityCommand.Execute(null);
                break;
            case "map-overlay-opacity-down":
            case "label-opacity-down":
                _viewModel.DecreaseMapOverlayOpacityCommand.Execute(null);
                break;
            case "map-switch":
                _viewModel.SwitchMapCommand.Execute(null);
                break;
            case "map":
                _viewModel.ToggleMapCommand.Execute(null);
                break;
            case "declutter":
                _viewModel.ToggleDeclutterCommand.Execute(null);
                break;
            case "trails":
                _viewModel.ToggleTrailsCommand.Execute(null);
                break;
            case "bullseye":
                _viewModel.ToggleBullseyeCommand.Execute(null);
                break;
            case "intercept":
                _viewModel.ToggleInterceptCommand.Execute(null);
                break;
            case "labels":
                _viewModel.ToggleLabelsCommand.Execute(null);
                break;
            case "lara":
            case "airspace":
                _viewModel.ToggleAirspaceCommand.Execute(null);
                break;
            case "area":
                _viewModel.ToggleControlledAirspaceCommand.Execute(null);
                break;
            case "ack":
                _viewModel.AcknowledgeAlertCommand.Execute(null);
                break;
            case "adiz-clearance":
                _viewModel.ToggleAdizClearanceCommand.Execute(null);
                break;
            case "atc":
                _viewModel.ToggleAtcSectorsCommand.Execute(null);
                break;
            case "qnh-unit":
                _viewModel.ToggleQnhUnitCommand.Execute(null);
                break;
            case "target-up":
                _viewModel.IncreaseTargetSymbolScaleCommand.Execute(null);
                break;
            case "target-down":
                _viewModel.DecreaseTargetSymbolScaleCommand.Execute(null);
                break;
            case "kneepad":
                _viewModel.ToggleKneepadCommand.Execute(null);
                break;
            case "kneepad-prev":
                _viewModel.StepKneepad(-1);
                break;
            case "kneepad-next":
                _viewModel.StepKneepad(1);
                break;
            case "kneepad-page-prev":
                _viewModel.PreviousKneepadPageCommand.Execute(null);
                break;
            case "kneepad-page-next":
                _viewModel.NextKneepadPageCommand.Execute(null);
                break;
            case "kneepad-pdf-prev":
                _viewModel.PreviousPdfPageCommand.Execute(null);
                break;
            case "kneepad-pdf-next":
                _viewModel.NextPdfPageCommand.Execute(null);
                break;
            case "kneepad-pdf":
                _viewModel.SetKneepadPdfPageCommand.Execute(null);
                break;
            case "kneepad-new":
                _viewModel.AddKneepadPageCommand.Execute(null);
                break;
            case "kneepad-delete":
                _viewModel.DeleteKneepadPageCommand.Execute(null);
                break;
            case "kneepad-mission":
                _viewModel.SetKneepadMissionPageCommand.Execute(null);
                break;
            case "kneepad-image":
                _viewModel.SetKneepadImagePageCommand.Execute(null);
                break;
            case "kneepad-url":
                _viewModel.SetKneepadUrlPageCommand.Execute(null);
                break;
            default:
                if (normalized.StartsWith(WebAarPanel.CommandPrefix, StringComparison.Ordinal))
                {
                    // Ids and button texts keep their case.
                    var error = WebAarPanel.Execute(_viewModel.Aar, command.Trim()[WebAarPanel.CommandPrefix.Length..]);
                    return new CommandResult(error is null, error);
                }

                if (normalized.StartsWith("bullseye-set:", StringComparison.Ordinal))
                {
                    var parts = command["bullseye-set:".Length..].Split(',', 2, StringSplitOptions.TrimEntries);
                    if (parts.Length == 2 && _viewModel.TryApplyBullseye(parts[0], parts[1]))
                    {
                        break;
                    }

                    return new CommandResult(false, "Invalid bullseye coordinates");
                }

                if (normalized.StartsWith("intercept-target:", StringComparison.Ordinal))
                {
                    var targetId = command["intercept-target:".Length..].Trim();
                    if (!string.IsNullOrWhiteSpace(targetId))
                    {
                        if (!_viewModel.TrySelectInterceptTarget(targetId))
                        {
                            _viewModel.ToggleInterceptTarget(targetId);
                        }

                        break;
                    }
                }

                return new CommandResult(false, $"Unknown command: {command}");
        }

        return new CommandResult(true, null);
    }

    private static IReadOnlyList<string> ResolveLocalUrls(int port, bool includeLanUrls)
    {
        var urls = new List<string> { $"http://localhost:{port.ToString(CultureInfo.InvariantCulture)}/" };
        if (!includeLanUrls)
        {
            return urls;
        }

        try
        {
            var addresses = NetworkInterface.GetAllNetworkInterfaces()
                .Where(static adapter =>
                    adapter.OperationalStatus == OperationalStatus.Up &&
                    adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                    adapter.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                .SelectMany(static adapter => adapter.GetIPProperties().UnicastAddresses)
                .Select(static address => address.Address)
                .Where(static address =>
                    address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(address))
                .Select(address => address.ToString())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static address => address, StringComparer.Ordinal)
                .Select(address => $"http://{address}:{port.ToString(CultureInfo.InvariantCulture)}/");

            urls.AddRange(addresses);
        }
        catch
        {
        }

        return urls;
    }

    private sealed record WebSnapshot(
        bool Available,
        string Status,
        string Connection,
        string Source,
        string Traffic,
        string RefreshRate,
        int RangeNm,
        bool ShowRangeRings,
        string Orientation,
        string DirectionReferenceMode,
        string LabelMode,
        double MapOpacity,
        double MapLabelBackgroundOpacity,
        string MapboxAccessToken,
        string MapboxStyleUrl,
        bool Declutter,
        bool ShowMapLayer,
        bool ShowAirspaceBoundaries,
        double AirspaceOpacity,
        bool ShowOnlyActiveAirspaceBoundaries,
        bool ShowUpcomingAirspaceBookings,
        bool ShowControlledAirspaceLayer,
        bool TrailsEnabled,
        bool ShowBullseye,
        double? BullseyeLatitudeDeg,
        double? BullseyeLongitudeDeg,
        bool InterceptModeActive,
        bool InterceptSelectionArmed,
        string? InterceptTargetId,
        double TargetSymbolScale,
        WebKneepad Kneepad,
        IReadOnlyList<WebAirspace>? Airspaces,
        WebOwnship? Ownship,
        IReadOnlyList<WebTarget> Targets,
        string? Outdated = null,
        WebBullseye? Bullseye = null,
        string AirspacesVersion = "")
    {
        public WebAarPanel? Aar { get; init; }
        public string DemoBanner { get; init; } = "";
        public bool HasAdizClearance { get; init; }
        public string AlertText { get; init; } = "";
        public bool CanClearAdiz { get; init; }
        public bool ShowsAck { get; init; }
        public bool NeedsAck { get; init; }
        public bool IsAlertUrgent { get; init; }
        public string QraText { get; init; } = "";
        public bool IsQraCaution { get; init; }
        public string BingoText { get; init; } = "";
        public IReadOnlyList<string> HiddenButtons { get; init; } = [];
        public string BingoLevel { get; init; } = "";
        public bool ShowAtcSectors { get; init; }
        public string ActiveColor { get; init; } = "";
        public string UpcomingColor { get; init; } = "";
        public string AtcColor { get; init; } = "";
        public IReadOnlyList<AtcSector>? AtcSectors { get; init; } = [];
        public string AtcVersion { get; init; } = "";
        public IReadOnlyList<AtcListGroup> AtcList { get; init; } = [];
        public string AtcListNote { get; init; } = "";
        public AtcListGroup? Qnh { get; init; }
        public string Unicom { get; init; } = "";

        public static WebSnapshot Unavailable(string status) =>
            new(
                false,
                status,
                "Disconnected",
                string.Empty,
                "0 contacts",
                "0.0 Hz",
                40,
                true,
                ScopeOrientationMode.HeadingUp.ToString(),
                global::TacticalDisplay.Core.Models.DirectionReferenceMode.True.ToString(),
                global::TacticalDisplay.Core.Models.LabelMode.Minimal.ToString(),
                0.65,
                0.75,
                string.Empty,
                "mapbox://styles/mapbox/outdoors-v12",
                false,
                true,
                false,
                1.0,
                true,
                false,
                true,
                true,
                false,
                null,
                null,
                false,
                false,
                null,
                1,
                new WebKneepad(false, 1, 1, "Empty", string.Empty, false, string.Empty),
                [],
                null,
                []);
    }

    private sealed record AirspaceRequest(IReadOnlyList<AirspaceArea> Areas, bool Show, bool ShowUpcoming, bool OnlyActive);

    private sealed record WebBullseye(double RangeNm, double BearingDegTrue);

    private sealed record WebKneepad(
        bool Show,
        int PageNumber,
        int PageCount,
        string Mode,
        string? MissionInformation,
        bool HasImage,
        string Url,
        string MissionVersion = "",
        string? ImageVersion = null,
        string? PdfPageText = null,
        string? PdfVersion = null,
        string? PdfMessage = null);

    private sealed record WebOwnship(
        string Id,
        double LatitudeDeg,
        double LongitudeDeg,
        double AltitudeFt,
        double HeadingDeg,
        double? MagneticVariationDeg,
        double? SpeedKt,
        DateTimeOffset Timestamp);

    private sealed record WebTarget(
        string Id,
        string DisplayName,
        string Category,
        bool IsStale,
        double RangeNm,
        double BearingDegTrue,
        double RelativeBearingDeg,
        double RelativeAltitudeFt,
        double? HeadingDeg,
        double? SpeedKt,
        double? ClosureKt,
        DateTimeOffset Timestamp,
        IReadOnlyList<WebHistoryPoint> History);

    private sealed record WebHistoryPoint(
        double LatitudeDeg,
        double LongitudeDeg);

    private sealed record WebAirspace(
        string Name,
        string Type,
        bool IsActive,
        bool IsAdiz,
        bool IsForbidden,
        IReadOnlyList<string> Titles,
        string Block,
        bool FirstTitleHasEnd,
        double ExtentNm,
        long StartUnix,
        bool IsUpcoming,
        IReadOnlyList<WebAirspacePolygon> Polygons);

    private sealed record WebAirspacePolygon(
        IReadOnlyList<WebAirspaceCoordinate> Exterior);

    private sealed record WebAirspaceCoordinate(
        double LatitudeDeg,
        double LongitudeDeg);

    private sealed record CommandResult(bool Ok, string? Error);

    private sealed record CommandRequest(string? Command, string? Token);

    private sealed record CommandResponse(bool Ok, string Error);

    private const string PairingHtml = """
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>VTSD tablet pairing</title>
  <style>
    body { margin: 0; min-height: 100vh; display: flex; align-items: center; justify-content: center; background: #061017; color: #d9f2ec; font: 16px Consolas, monospace; }
    form { max-width: 320px; padding: 20px; text-align: center; }
    input { box-sizing: border-box; width: 100%; padding: 12px; font: 24px Consolas, monospace; text-align: center; text-transform: uppercase; background: #102028; color: #bfffea; border: 1px solid #355a56; }
    button { margin-top: 12px; width: 100%; padding: 12px; font: 16px Consolas, monospace; background: #283843; color: #d9f2ec; border: 1px solid #617480; }
    .error { color: #ff9090; min-height: 1.4em; }
  </style>
</head>
<body>
  <form method="get" action="/">
    <p>Enter the tablet code shown in VTSD in its settings under Online.</p>
    <input name="code" aria-label="Tablet code" autocomplete="off" autocapitalize="characters" autofocus required>
    <button type="submit">Connect</button>
    <p class="error" role="alert">{{MESSAGE}}</p>
  </form>
</body>
</html>
""";

    private const string IndexHtml = """
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
  <title>VTSD Tablet Display</title>
  <link href="https://api.mapbox.com/mapbox-gl-js/v3.9.4/mapbox-gl.css" rel="stylesheet">
  <script async src="https://api.mapbox.com/mapbox-gl-js/v3.9.4/mapbox-gl.js"></script>
  <style>
    :root { color-scheme: dark; }
    * { box-sizing: border-box; }
    html, body {
      width: 100%;
      height: 100%;
      margin: 0;
      overflow: hidden;
      background: #071015;
      color: #d9f2ec;
      font-family: Consolas, "SFMono-Regular", monospace;
    }
    body { padding: 4px; }
    .mfd-frame {
      width: 100%;
      height: 100%;
      display: grid;
      grid-template-columns: 68px minmax(0, 1fr) 68px auto;
      grid-template-rows: 54px minmax(0, 1fr) 78px;
      gap: 0;
      padding: 16px;
      border: 2px solid #3d5360;
      border-radius: 8px;
      background: transparent;
    }
    .top-controls, .bottom-controls, .fullscreen-controls {
      display: flex;
      align-items: center;
      justify-content: center;
    }
    .top-controls { grid-column: 2; grid-row: 1; }
    .fullscreen-controls {
      grid-column: 3 / -1;
      grid-row: 1;
      justify-content: flex-end;
    }
    .left-controls, .right-controls {
      display: flex;
      flex-direction: column;
      justify-content: center;
      align-items: stretch;
    }
    .left-controls { grid-column: 1; grid-row: 2; }
    .right-controls { grid-column: 3; grid-row: 2; }
    .display-surface {
      position: relative;
      grid-column: 2;
      grid-row: 2;
      min-width: 0;
      min-height: 0;
      overflow: hidden;
      border: 1px solid #355a56;
      border-radius: 2px;
      background: #071015;
    }
    .bottom {
      grid-column: 2;
      grid-row: 3;
      display: grid;
      grid-template-rows: 50px 1fr;
      min-width: 0;
    }
    .bottom-controls { grid-row: 1; align-items: flex-start; }
    .status {
      grid-row: 2;
      display: flex;
      gap: 16px;
      justify-content: center;
      align-items: flex-end;
      min-width: 0;
      padding: 0 4px 2px;
      color: #9afad7;
      font-size: 12px;
      }
    .status span {
      min-width: 0;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }
    .muted { color: #8ea5ad; }
    .warn { color: #f0c864; }
    #map {
      position: absolute;
      inset: 0;
      opacity: 0;
      transition: opacity 120ms linear;
    }
    #scope {
      position: absolute;
      inset: 0;
      width: 100%;
      height: 100%;
      display: block;
      touch-action: none;
      background: transparent;
    }
    .side-panels {
      grid-column: 4;
      grid-row: 2 / -1;
      display: flex;
      flex-direction: column;
      gap: 4px;
      min-height: 0;
    }
    .atc-panel {
      flex: 0 1 auto;
      margin-left: 8px;
      min-height: 34px;
      overflow-y: auto;
      border: 1px solid #4c7da8;
      background: #071015;
      color: #b5cbd3;
      font-size: 12px;
    }
    .atc-panel summary {
      position: sticky;
      top: 0;
      padding: 8px;
      background: #283843;
      color: var(--atc, #78beff);
      font-weight: 700;
      cursor: pointer;
    }
    #atcList { width: 190px; padding: 4px 8px 8px; }
    .has-aar #atcList { width: auto; }
    .has-aar .atc-panel { max-height: 45%; }
    .aar-panel {
      flex: 1 1 0;
      display: flex;
      flex-direction: column;
      gap: 6px;
      width: 268px;
      min-height: 0;
      margin-left: 8px;
      padding: 8px;
      border: 1px solid #355a56;
      background: #071015;
      font-size: 13px;
    }
    .aar-panel [hidden], .aar-panel[hidden] { display: none !important; }
    .aar-panel button { width: auto; min-width: 0; height: 40px; min-height: 40px; margin: 0; padding: 0 10px; font-size: 13px; }
    .aar-panel button:disabled { border-color: #2c3b44; background: #121d23; color: #6f828b; }
    .aar-panel .muted { font-size: 11px; }
    .aar-row { display: flex; flex-wrap: wrap; gap: 6px; }
    .aar-row > button { flex: 1 1 auto; }
    .aar-between { display: flex; justify-content: space-between; gap: 8px; }
    .aar-title { font-size: 18px; font-weight: 700; overflow-wrap: anywhere; }
    .aar-signal { display: flex; align-items: center; gap: 10px; padding: 6px 10px; border: 1px solid #3d5360; background: #0b171d; }
    .aar-lamp { width: 20px; height: 20px; margin: 4px 0; border-radius: 50%; opacity: 0.18; }
    .aar-lamp.on { opacity: 1; }
    .aar-lamp.on.flash { animation: aar-flash 0.8s steps(1) infinite; }
    @keyframes aar-flash { 50% { opacity: 0.18; } }
    .aar-dry { color: #f0c060; font-weight: 700; }
    .aar-call { color: #83f2d0; }
    .aar-panel .aar-main { flex: none; height: 50px; border-color: #83f2d0; background: #2f6b62; font-size: 17px; font-weight: 700; }
    .aar-panel .aar-breakaway { flex: none; height: 58px; font-size: 21px; font-weight: 700; }
    .aar-breakaway:not(:disabled) { border-color: #ff8a8a; background: #c42b2b; color: #fff; }
    .aar-scroll { flex: 1 1 0; display: flex; flex-direction: column; gap: 6px; min-height: 0; overflow-y: auto; }
    .aar-scroll > * { flex: none; }
    .aar-scroll > div:not(.aar-row):not(.aar-figures):not(.aar-bar):not(.aar-list), .aar-scroll details > div, .aar-group { display: flex; flex-direction: column; gap: 6px; }
    .aar-figures { display: grid; grid-template-columns: repeat(3, 1fr); }
    .aar-figures b { display: block; font-size: 20px; }
    .aar-tacan { flex-direction: column; flex-wrap: nowrap; align-items: center; }
    #tankerAltitude.wrong { color: #f0c060; }
    .aar-tacan-dial { flex: none; width: 220px; height: 196px; }
    .aar-tacan-dial text { fill: #f2f2ea; stroke: none; font-family: Consolas, monospace; font-weight: 700; text-anchor: middle; }
    .aar-lines { white-space: pre-line; }
    .aar-bar { height: 8px; background: #283843; }
    .aar-bar div { height: 100%; background: #3ccb7f; }
    .aar-list { border: 1px solid #3d5360; background: #0b171d; min-height: 26px; }
    .aar-panel .aar-list button { display: flex; justify-content: space-between; align-items: center; gap: 8px; width: 100%; border-color: transparent; background: none; text-align: left; font-weight: 400; }
    .aar-panel .aar-list button.active { border-color: #83f2d0; background: #283843; color: inherit; }
    .aar-list button > :last-child { flex: none; white-space: nowrap; font-size: 12px; }
    .aar-panel [data-list="stations"] { flex: none; display: grid; grid-auto-flow: column; grid-auto-columns: 1fr; }
    .aar-panel [data-list="stations"] button { flex-direction: column; justify-content: center; gap: 2px; height: auto; min-height: 62px; padding: 3px; font-size: 11px; text-align: center; white-space: normal; overflow-wrap: anywhere; }
    .aar-panel [data-list="stations"] button > :last-child { font-size: 11px; }
    /* On a small screen the panel scrolls, but BREAK AWAY never leaves it. */
    .aar-panel { overflow-y: auto; }
    .aar-panel > * { flex-shrink: 0; }
    .aar-panel > .aar-scroll { flex-shrink: 1; min-height: 110px; }
    .aar-panel > .aar-breakaway { position: sticky; bottom: 0; box-shadow: 0 -8px 0 #071015, 0 8px 0 #071015; }
    /* The tile has the callsign already, so the large button stays clear of BREAK AWAY. */
    @media (max-height: 800px) { .aar-panel [data-list="stations"]:not([hidden]) ~ .aar-partner { display: none; } }
    .aar-choice { display: flex; }
    .aar-choice button { flex: 1; }
    .aar-panel .aar-choice button.active { border-color: #83f2d0; background: #2f6b62; color: #fff; }
    .aar-track { color: #7dbeff; }
    .aar-pairs { display: grid; grid-template-columns: 1fr 1fr; gap: 6px; align-items: end; }
    .aar-amount { display: flex; gap: 6px; }
    .aar-amount input { flex: 1 1 0; width: 0; }
    .aar-pairs input, .aar-scroll input[data-amount="track-anchor"] { width: 100%; }
    .aar-scroll input { box-sizing: border-box; min-width: 0; height: 40px; padding: 0 8px; border: 1px solid #617480; border-radius: 0; background: #0b171d; color: #d9f2ec; font: 16px Consolas, monospace; }
    .aar-panel details summary { padding: 10px 0; color: #83f2d0; cursor: pointer; }
    .aar-lost { padding: 6px; background: #a01414; color: #fff; font-weight: 700; text-align: center; }
    #aarBreakBtn { border-color: #ff8a8a; background: #c42b2b; color: #fff; }
    [data-button][hidden], [data-button][hidden] + .side-tick { display: none; }
    #aarBreakBtn[hidden], #aarBtn[hidden], #aarBtn[hidden] + .side-tick, #aarBreakBtn[hidden] + .side-tick { display: none; }
    .atc-unicom, .atc-row span:last-child { color: #d9f2ec; font-weight: 600; }
    .atc-note { color: #8ea5ad; }
    .atc-title { margin-top: 6px; color: var(--atc, #78beff); font-weight: 700; }
    .atc-row { display: grid; grid-template-columns: minmax(0, 1fr) max-content max-content; gap: 6px; align-items: center; }
    .atc-row.plain { grid-template-columns: minmax(0, 1fr) max-content; }
    .atc-row span:first-child { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
    .atc-push { min-width: 3ch; text-align: center; color: #071015; background: #a7dbff; font-weight: 700; border-radius: 3px; }
    .atc-push:empty { background: transparent; }
    .readouts { position: absolute; top: 34px; left: 8px; right: 8px; z-index: 5; display: flex; flex-direction: column; align-items: flex-start; gap: 4px; pointer-events: none; }
    .bingo { padding: 3px 8px; border: 1px solid #355a56; background: rgba(7,16,21,0.7); color: #9afad7; font: 600 13px Consolas, monospace; white-space: pre-wrap; max-width: 100%; box-sizing: border-box; }
    .bingo[hidden] { display: none; }
    .bingo.caution { border-color: #f0c060; color: #f0c060; }
    .bingo.warning { border-color: #ff5f5f; color: #ff8a8a; }
    .adiz {
      position: absolute;
      bottom: 40px; /* never over the heading, which is at the top */
      left: 8px;
      right: 8px;
      z-index: 6;
      display: flex;
      flex-direction: column;
      align-items: center;
      gap: 4px;
      pointer-events: none;
    }
    .adiz [hidden] { display: none; }
    .adiz button { pointer-events: auto; width: auto; height: 40px; min-height: 40px; margin: 0; padding: 0 14px; }
    .adiz #ackBtn { width: 84px; background: #f0c060; color: #101010; font-weight: 700; }
    .adiz #ackBtn:disabled { background: #283843; color: #d9f2ec; opacity: 0.6; }
    .adiz .adiz-text { height: auto; padding: 0; border: 0; background: none; color: inherit; font: inherit; }
    .adiz-warning {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      justify-content: center;
      gap: 6px 14px;
      padding: 5px 14px;
      border: 2px solid #f0c060;
      background: rgba(72,50,8,0.92);
      color: #fff;
      font: 700 18px Consolas, monospace;
      text-align: center;
    }
    .adiz-warning.urgent { border-color: #fff; background: rgba(160,20,20,0.94); }
    .kneepad {
      position: absolute;
      inset: 0;
      z-index: 5;
      display: none;
      grid-template-rows: auto minmax(0, 1fr);
      padding: 14px;
      border: 1px solid #9afad7;
      background: rgba(7,16,21,0.94);
    }
    .kneepad.visible { display: grid; }
    .kneepad-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 12px;
      margin-bottom: 10px;
      color: #9afad7;
      font-size: 18px;
      font-weight: 700;
    }
    .kneepad-close {
      height: 30px;
      min-height: 30px;
      min-width: 62px;
      margin: 0;
      padding: 0 8px;
      font-size: 11px;
    }
    .kneepad-body {
      min-width: 0;
      min-height: 0;
      overflow: hidden;
      color: #d9f2ec;
    }
    .kneepad-text {
      width: 100%;
      height: 100%;
      overflow: auto;
      white-space: pre-wrap;
      overflow-wrap: anywhere;
      padding: 8px;
      border: 1px solid #355a56;
      background: rgba(7,16,21,0.38);
      font-size: 14px;
    }
    .kneepad-image {
      width: 100%;
      height: 100%;
      object-fit: contain;
      display: block;
    }
    /* The buttons are at the top, since alerts cover the bottom. */
    .pdf { width: 100%; height: 100%; display: grid; grid-template-rows: auto minmax(0, 1fr); grid-template-columns: minmax(0, 1fr); }
    /* The automatic margins center a small page and still let a large one be scrolled to its edges. */
    .pdf-scroller { display: flex; min-width: 0; min-height: 0; overflow: auto; touch-action: pan-x pan-y; scrollbar-width: none; }
    .pdf-scroller img { display: block; flex: none; margin: auto; }
    .pdf-bar { display: flex; align-items: center; justify-content: center; margin-bottom: 6px; }
    .pdf-bar button { height: 48px; min-width: 0; flex: 0 1 72px; margin: 0 3px; font-size: 18px; }
    .pdf-page { min-width: 40px; padding: 0 4px; white-space: nowrap; text-align: center; color: #9afad7; font-size: 18px; font-weight: 700; }
    .kneepad-frame {
      width: 100%;
      height: 100%;
      border: 0;
      background: #071015;
    }
    .kneepad-placeholder {
      height: 100%;
      display: grid;
      place-items: center;
      color: #8ea5ad;
      font-size: 14px;
    }
    button {
      height: 42px;
      min-height: 42px;
      min-width: 48px;
      margin: 4px 3px;
      padding: 4px 2px;
      border: 1px solid #617480;
      border-radius: 0;
      background: #283843;
      color: #d9f2ec;
      font: 600 11px Consolas, "SFMono-Regular", monospace;
      letter-spacing: 0;
      touch-action: manipulation;
    }
    .half-label { color: #8ea5ad; font-size: 11px; font-weight: 600; }
    .half-keys {
      display: flex;
      flex-direction: column;
      justify-content: center;
      margin: 0 4px;
    }
    .half-keys button {
      width: 30px;
      height: 19px;
      min-width: 30px;
      min-height: 19px;
      margin: 2px;
      padding: 0;
      font-size: 13px;
    }
    /* A rocker is one side key with two ends. The frame and the name belong to the whole key. */
    .rocker { position: relative; display: flex; height: 42px; margin: 4px 3px; border: 1px solid #617480; background: #283843; }
    .rocker span { position: absolute; top: 5px; left: 0; right: 0; text-align: center; color: #d9f2ec; font: 600 11px/1 Consolas, "SFMono-Regular", monospace; pointer-events: none; }
    .rocker::after { content: ""; position: absolute; left: 50%; bottom: 4px; width: 1px; height: 16px; background: #617480; pointer-events: none; }
    .rocker button { flex: 1; min-width: 0; height: 100%; min-height: 0; margin: 0; padding: 14px 0 0; border: 0; background: transparent; font-size: 15px; }
    .rocker button:active { transform: none; background: #34505b; }
    .fullscreen-controls button {
      width: 42px;
      min-width: 42px;
      height: 22px;
      min-height: 22px;
      margin: 1px;
      font-size: 10px;
    }
    .tick {
      width: 5px;
      height: 34px;
      margin: 0 9px;
      border: 1px solid #6f8792;
      border-radius: 2px;
      background: #0a1318;
    }
    .side-tick {
      flex: none;
      width: 44px;
      height: 5px;
      margin: 2px auto;
      border: 1px solid #6f8792;
      border-radius: 2px;
      background: #0a1318;
    }
    button.active {
      border-color: #9afad7;
      border-width: 2px;
      background: #294f48;
      color: #e9fff8;
    }
    button.selection-armed {
      border-color: #ffd25a;
      background: #4d4626;
      color: #ffd25a;
    }
    button:active {
      transform: translateY(1px);
      background: #34505b;
    }
    button.atc-qnh {
      display: block;
      width: 100%;
      height: auto;
      margin: 0;
      padding: 0;
      border: 0;
      background: none;
      color: inherit;
      font: inherit;
      text-align: left;
    }
    .mapboxgl-control-container {
      font-family: Consolas, monospace;
      font-size: 10px;
    }
    @media (max-height: 620px) {
      .left-controls > button, .right-controls > button { height: 32px; min-height: 32px; margin: 2px 3px; }
      .rocker { height: 32px; margin: 2px 3px; }
      .rocker span { top: 2px; }
      .rocker::after { height: 12px; bottom: 3px; }
      .rocker button { padding-top: 11px; }
      .side-tick { margin: 1px auto; }
    }
    @media (max-width: 720px) {
      body { padding: 2px; }
      .mfd-frame {
        grid-template-columns: 58px minmax(0, 1fr) 58px;
        grid-template-rows: 48px minmax(0, 1fr) 72px auto;
        padding: 8px;
      }
      .side-panels { grid-column: 1 / -1; grid-row: 4; max-height: 26vh; }
      .side-panels.has-aar { height: 50vh; max-height: none; }
      .aar-open .left-controls > button, .aar-open .right-controls > button, .aar-open .rocker { height: 30px; min-height: 30px; margin: 1px 2px; }
      .aar-open .rocker span { top: 1px; }
      .aar-open .rocker::after { height: 10px; bottom: 3px; }
      .aar-open .rocker button { padding-top: 10px; }
      .aar-open .side-tick { margin: 1px auto; }
      .aar-lamps { display: flex; gap: 6px; }
      .atc-panel { margin: 4px 0 0; }
      #atcList { width: auto; }
      .aar-panel { width: auto; margin: 4px 0 0; }
      button {
        min-width: 42px;
        height: 38px;
        min-height: 38px;
        margin: 3px 2px;
        font-size: 10px;
      }
      .tick { margin: 0 4px; }
      .side-tick { width: 40px; }
      .rocker { height: 38px; margin: 3px 2px; }
      .rocker button { height: 100%; min-height: 0; min-width: 0; margin: 0; font-size: 15px; }
      .fullscreen-controls button { width: 36px; min-width: 36px; }
      .status { gap: 8px; font-size: 10px; }
    }
  </style>
</head>
<body>
  <div class="mfd-frame">
    <div class="top-controls">
      <button type="button" data-command="orientation" id="orientationBtn">N/HDG</button>
      <div class="tick" data-button="MAPLIGHT"></div>
      <span class="half-label" data-button="MAPLIGHT">MAP</span>
      <div class="half-keys" data-button="MAPLIGHT">
        <button type="button" data-command="map-opacity-up">+</button>
        <button type="button" data-command="map-opacity-down">&#x2212;</button>
      </div>
      <div class="tick" data-button="LBLLIGHT"></div>
      <span class="half-label" data-button="LBLLIGHT">LBL</span>
      <div class="half-keys" data-button="LBLLIGHT">
        <button type="button" data-command="map-overlay-opacity-up">+</button>
        <button type="button" data-command="map-overlay-opacity-down">&#x2212;</button>
      </div>
    </div>
    <div class="fullscreen-controls">
      <button type="button" id="fullscreenBtn" title="Fullscreen" aria-label="Fullscreen"></button>
    </div>
    <div class="left-controls">
      <div class="side-tick"></div>
      <div class="rocker">
        <span>RNG</span>
        <button type="button" data-command="range-down">&#x2212;</button>
        <button type="button" data-command="range-up">+</button>
      </div>
      <div class="side-tick"></div>
      <div class="rocker" data-button="TGT">
        <span>TGT</span>
        <button type="button" data-command="target-down">&#x2212;</button>
        <button type="button" data-command="target-up">+</button>
      </div>
      <div class="side-tick"></div>
      <button type="button" data-command="labels" id="labelsBtn" data-button="LBL">LBL</button>
      <div class="side-tick"></div>
      <button type="button" data-command="trails" id="trailsBtn" data-button="TRAIL">TRAIL</button>
      <div class="side-tick"></div>
      <button type="button" data-command="declutter" id="declutterBtn" data-button="DCLR">DCLR</button>
      <div class="side-tick"></div>
      <button type="button" data-command="intercept" id="interceptBtn" data-button="INT">INT</button>
      <div class="side-tick"></div>
    </div>
    <div class="right-controls">
      <div class="side-tick"></div>
      <button type="button" data-command="map-switch" id="mapBtn">MAP</button>
      <div class="side-tick"></div>
      <button type="button" data-command="lara" id="laraBtn" data-button="LARA">LARA</button>
      <div class="side-tick"></div>
      <button type="button" data-command="atc" id="atcBtn" data-button="ATC">ATC</button>
      <div class="side-tick"></div>
      <button type="button" data-command="bullseye" id="bullseyeBtn" data-button="BE">BE</button>
      <div class="side-tick"></div>
      <button type="button" id="aarBtn" hidden>AAR</button>
      <div class="side-tick"></div>
      <button type="button" id="aarBreakBtn" data-aar="breakaway" hidden>BREAK<br>AWAY</button>
      <div class="side-tick"></div>
    </div>
    <div id="sidePanels" class="side-panels">
      <details id="atcPanel" class="atc-panel" open hidden><summary>ATC</summary><div id="atcList"></div></details>
      <section id="aarPanel" class="aar-panel" aria-label="Refueling" hidden>
        <div class="aar-lost" id="aarLost" role="alert" hidden>NO CONNECTION TO VTSD<br>Use the computer</div>
        <div class="aar-list" data-list="stations" data-show="stations" data-aar-select="select-station"></div>
        <div class="aar-between" data-show="isTanker"><span class="muted">TACAN <span data-text="tacanChannel"></span> &nbsp;GIVE LEFT</span><b data-text="giveLeft"></b></div>
        <div class="aar-partner" data-show="partnerTitle"><div class="aar-title" data-text="partnerTitle"></div><div class="muted" data-text="partnerDetail"></div><b class="aar-call" data-text="arrival"></b></div>
        <b class="aar-lines aar-track" data-show="trackText" data-text="trackText"></b>
        <div class="aar-signal">
          <div class="aar-lamps">
            <div class="aar-lamp" data-light="red" style="background:#ff4a4a"></div>
            <div class="aar-lamp" data-light="amber" style="background:#f5a623"></div>
            <div class="aar-lamp" data-light="green" style="background:#3ccb7f"></div>
          </div>
          <div aria-live="polite">
            <b class="aar-track" data-show="stationText" data-text="stationText"></b>
            <div class="aar-title" data-text="title"></div>
            <div class="muted aar-lines" data-text="detail"></div>
            <div class="aar-dry" data-show="isDry">DRY-HOOKUP - NO FUEL</div>
          </div>
        </div>
        <div data-show="call"><span class="muted">SAY</span> <span class="aar-call" data-text="call"></span></div>
        <button type="button" class="aar-main" data-aar="step" data-for="stepId" data-show="showStep" data-enable="canStep" data-text="stepText"></button>
        <div class="aar-scroll">
          <div class="aar-row aar-tacan" data-show="showTacan">
            <svg id="tacanInstrument" class="aar-tacan-dial" viewBox="0 0 220 196" aria-hidden="true">
              <rect x=".5" y=".5" width="219" height="195" rx="6" fill="#1e2326" stroke="#4c555a"/>
              <rect x="6" y="7" width="14" height="20" fill="#050708" stroke="#4c555a"/><text class="tacan-drum" x="13" y="22.5" font-size="16">-</text><rect x="20" y="7" width="14" height="20" fill="#050708" stroke="#4c555a"/><text class="tacan-drum" x="27" y="22.5" font-size="16">-</text><rect x="34" y="7" width="14" height="20" fill="#050708" stroke="#4c555a"/><text class="tacan-drum" x="41" y="22.5" font-size="16">-</text><rect x="48" y="7" width="14" height="20" fill="#f2f2ea" stroke="#4c555a"/><text class="tacan-drum" x="55" y="22.5" font-size="16" style="fill:#050708">-</text><rect id="tacanMilesFlag" x="6" y="14" width="56" height="6" fill="#d02a2a"/>
              <rect x="172" y="7" width="14" height="20" fill="#050708" stroke="#4c555a"/><text class="tacan-course" x="179" y="22.5" font-size="16">-</text><rect x="186" y="7" width="14" height="20" fill="#050708" stroke="#4c555a"/><text class="tacan-course" x="193" y="22.5" font-size="16">-</text><rect x="200" y="7" width="14" height="20" fill="#050708" stroke="#4c555a"/><text class="tacan-course" x="207" y="22.5" font-size="16">-</text>
              <text x="34" y="36" font-size="9">MILES</text><text x="193" y="36" font-size="9">COURSE</text><text x="24" y="174" font-size="9">CHAN</text><text x="24" y="189" font-size="14" data-text="tacanChannel"></text>
              <g transform="translate(110 106)"><circle r="75" fill="#050708" stroke="#4c555a"/>
              <g stroke="#f2f2ea" stroke-width="1.4"><line y1="-88" y2="-81" transform="rotate(45)"/><line y1="-88" y2="-81" transform="rotate(90)"/><line y1="-88" y2="-81" transform="rotate(135)"/><line y1="-88" y2="-81" transform="rotate(180)"/><line y1="-88" y2="-81" transform="rotate(225)"/><line y1="-88" y2="-81" transform="rotate(270)"/><line y1="-88" y2="-81" transform="rotate(315)"/></g>
              <g id="tacanCard" stroke="#f2f2ea"><g transform="rotate(0)"><line y1="-74" y2="-66" stroke-width="1.4"/><text y="-51.5" font-size="16">N</text></g><g transform="rotate(5)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(10)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(15)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(20)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(25)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(30)"><line y1="-74" y2="-66" stroke-width="1.4"/><text y="-52.5" font-size="13">3</text></g><g transform="rotate(35)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(40)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(45)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(50)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(55)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(60)"><line y1="-74" y2="-66" stroke-width="1.4"/><text y="-52.5" font-size="13">6</text></g><g transform="rotate(65)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(70)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(75)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(80)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(85)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(90)"><line y1="-74" y2="-66" stroke-width="1.4"/><text y="-51.5" font-size="16">E</text></g><g transform="rotate(95)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(100)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(105)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(110)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(115)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(120)"><line y1="-74" y2="-66" stroke-width="1.4"/><text y="-52.5" font-size="13">12</text></g><g transform="rotate(125)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(130)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(135)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(140)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(145)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(150)"><line y1="-74" y2="-66" stroke-width="1.4"/><text y="-52.5" font-size="13">15</text></g><g transform="rotate(155)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(160)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(165)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(170)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(175)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(180)"><line y1="-74" y2="-66" stroke-width="1.4"/><text y="-51.5" font-size="16">S</text></g><g transform="rotate(185)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(190)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(195)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(200)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(205)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(210)"><line y1="-74" y2="-66" stroke-width="1.4"/><text y="-52.5" font-size="13">21</text></g><g transform="rotate(215)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(220)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(225)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(230)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(235)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(240)"><line y1="-74" y2="-66" stroke-width="1.4"/><text y="-52.5" font-size="13">24</text></g><g transform="rotate(245)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(250)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(255)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(260)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(265)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(270)"><line y1="-74" y2="-66" stroke-width="1.4"/><text y="-51.5" font-size="16">W</text></g><g transform="rotate(275)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(280)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(285)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(290)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(295)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(300)"><line y1="-74" y2="-66" stroke-width="1.4"/><text y="-52.5" font-size="13">30</text></g><g transform="rotate(305)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(310)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(315)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(320)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(325)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(330)"><line y1="-74" y2="-66" stroke-width="1.4"/><text y="-52.5" font-size="13">33</text></g><g transform="rotate(335)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(340)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(345)"><line y1="-74" y2="-70" stroke-width="0.8"/></g><g transform="rotate(350)"><line y1="-74" y2="-66" stroke-width="1.4"/></g><g transform="rotate(355)"><line y1="-74" y2="-70" stroke-width="0.8"/></g></g>
              <g id="tacanCourseArrow" fill="#f2f2ea"><path d="M0-66L4.5-52H1.5V-41H-1.5V-52H-4.5ZM-1.5 41H1.5V62H-1.5Z"/><circle cx="-32" r="1.8"/><circle cx="-16" r="1.8"/><circle cx="16" r="1.8"/><circle cx="32" r="1.8"/><rect id="tacanBar" x="-1.5" y="-38" width="3" height="76"/><path id="tacanToFrom" d="M0-31L6-20H-6Z"/></g>
              <path id="tacanNeedle" d="M0-89L5-82V-76H-5V-82ZM-5 76H5V84H-5Z" fill="#f2f2ea"/>
              <g id="tacanOff"><rect x="13" y="-36" width="28" height="14" fill="#d02a2a"/><text x="27" y="-25" font-size="11">OFF</text></g>
              <path d="M0-12V13M-12-1H12M-4 11H4M0-90V-75" stroke="#f2f2ea" stroke-width="2"/></g>
            </svg>
            <b id="tankerAltitude" data-text="tankerAltitude"></b>
          </div>
          <div class="aar-figures" data-show="showFuel">
            <div><span class="muted" data-text="movedLabel"></span><b data-text="moved"></b><span class="muted" data-text="unit"></span></div>
            <div><span class="muted">RATE</span><b data-text="rate"></b><span class="muted" data-text="unit"></span><span class="muted">/MIN</span></div>
            <div><span class="muted" data-text="thirdLabel"></span><b data-text="third"></b><span class="muted" data-text="unit"></span></div>
          </div>
          <div class="aar-bar" data-show="showPlan"><div id="aarProgress"></div></div>
          <div data-show="isTanker">
            <div class="aar-row" data-show="hasOperation">
              <button type="button" data-aar="hold" data-for="operationId" data-enable="canHold" data-text="holdText"></button>
              <button type="button" data-aar="disconnect" data-for="operationId" data-enable="canDisconnect" data-text="disconnectText"></button>
              <button type="button" data-aar="breakaway-one" data-for="operationId" data-show="showBreakawayOne" data-text="breakawayOneText"></button>
              <button type="button" data-aar="move-station" data-for="operationId" data-show="moveStationText" data-text="moveStationText"></button>
              <button type="button" data-aar="operation-mode" data-for="operationId" data-show="canChangeMode" data-text="modeText"></button>
            </div>
            <span class="muted" data-text="queueTitle"></span>
            <div class="aar-list" data-list="queue" data-aar-select="select-request"></div>
            <div class="aar-row">
              <button type="button" data-aar="accept" data-item="queue" data-text="acceptText"></button>
              <button type="button" data-aar="reject" data-item="queue">REJECT</button>
              <button type="button" data-aar="return-next" data-for="nextOperationId" data-show="hasNext" data-text="backToQueueText"></button>
            </div>
            <details>
              <summary>MORE</summary>
              <div>
                <button type="button" data-aar="availability" data-text="availabilityText"></button>
                <span class="muted">Accept and add with</span>
                <div class="aar-choice"><button type="button" data-aar="mode:fuel">FUEL</button><button type="button" data-aar="mode:dry">DRY-HOOKUP</button></div>
                <span class="muted">Receivers nearby</span>
                <div class="aar-list" data-list="receivers" data-aar-select="select-receiver"></div>
                <button type="button" data-aar="add-receiver" data-item="receivers">ADD TO QUEUE</button>
                <span class="muted">Planned fuel; leave blank for the safe maximum</span>
                <div class="aar-amount"><input data-amount="planned" data-value="plannedAmount" inputmode="decimal" autocomplete="off" aria-label="Planned fuel"><button type="button" data-aar="unit:KG">KG</button><button type="button" data-aar="unit:LB">LB</button></div>
                <button type="button" data-aar="set-plan" data-for="operationId" data-show="showPlan">SET PLAN</button>
                <span class="muted">Protected reserve</span>
                <div class="aar-amount"><input data-amount="reserve" data-value="reserve" inputmode="decimal" autocomplete="off" aria-label="Protected reserve"><button type="button" data-aar="set-reserve">SET</button></div>
                <b class="aar-call">TRACK</b>
                <span class="muted">Anchor point: the inbound leg ends here</span>
                <input data-amount="track-anchor" data-value="trackAnchor" inputmode="text" autocomplete="off" aria-label="Anchor point">
                <button type="button" data-aar="track-fill">USE MY POSITION</button>
                <div class="aar-pairs">
                  <label><span class="muted" data-text="trackCourseLabel"></span><input data-amount="track-course" data-value="trackCourse" inputmode="decimal" autocomplete="off" aria-label="Inbound course"></label>
                  <label><span class="muted">Leg NM</span><input data-amount="track-leg" data-value="trackLeg" inputmode="decimal" autocomplete="off" aria-label="Leg length"></label>
                  <label><span class="muted">Between legs NM</span><input data-amount="track-width" data-value="trackWidth" inputmode="decimal" autocomplete="off" aria-label="Distance between the legs"></label>
                  <label><span class="muted">Flight level</span><input data-amount="track-level" data-value="trackLevel" inputmode="decimal" autocomplete="off" aria-label="Flight level"></label>
                  <label><span class="muted">Ground speed KT</span><input data-amount="track-speed" data-value="trackSpeed" inputmode="decimal" autocomplete="off" aria-label="Ground speed"></label>
                  <button type="button" data-aar="track-side" data-text="trackSideText"></button>
                </div>
                <div class="aar-row"><button type="button" data-aar="track-share">SHARE TRACK</button><button type="button" data-aar="track-remove" data-show="hasTrack">REMOVE TRACK</button></div>
                <span class="muted">Selected request in the queue</span>
                <div class="aar-row">
                  <button type="button" data-aar="up" data-item="queue">UP</button>
                  <button type="button" data-aar="down" data-item="queue">DOWN</button>
                  <button type="button" data-aar="top" data-item="queue">TOP</button>
                  <button type="button" data-aar="bottom" data-item="queue">BOTTOM</button>
                  <button type="button" data-aar="remove" data-item="queue">REMOVE</button>
                </div>
                <button type="button" data-aar="join" data-text="joinText"></button>
              </div>
            </details>
          </div>
          <button type="button" data-aar="reconcile" data-for="operationId" data-show="canReconcile">CONTINUE REFUELING</button>
          <div data-show="showRequestForm">
            <div class="aar-group" data-show="isReceiver">
              <span class="muted">AVAILABLE TANKERS</span>
              <div class="aar-list" data-list="tankers" data-aar-select="select-tanker"></div>
              <div class="aar-choice"><button type="button" data-aar="mode:fuel">FUEL</button><button type="button" data-aar="mode:dry">DRY-HOOKUP</button></div>
              <div class="aar-amount" data-hide="useDry"><input data-amount="requested" data-value="requestedAmount" inputmode="decimal" autocomplete="off" aria-label="Amount"><button type="button" data-aar="unit:KG">KG</button><button type="button" data-aar="unit:LB">LB</button></div>
              <button type="button" class="aar-main" data-aar="request" data-text="requestText"></button>
              <button type="button" data-aar="request-full" data-hide="useDry">FILL THE TANKS (FULL)</button>
            </div>
          </div>
          <button type="button" data-aar="join" data-show="showJoin" data-text="joinText"></button>
        </div>
        <div class="muted" id="aarStatus"></div>
        <button type="button" class="aar-breakaway" data-aar="breakaway" data-enable="canBreakaway" data-text="breakawayText"></button>
      </section>
    </div>
    <div class="display-surface">
      <div id="map"></div>
      <canvas id="scope"></canvas>
      <div class="readouts">
        <div id="bingo" class="bingo" hidden></div>
        <div id="qra" class="bingo" hidden></div>
      </div>
      <div class="adiz">
        <div id="adizWarning" class="adiz-warning" hidden>
          <button type="button" data-command="ack" class="adiz-text" title="Tap to acknowledge: the sound stops"><span id="adizText" role="alert"></span></button>
          <button type="button" data-command="adiz-clearance" id="adizClearBtn">CLEARANCE</button>
          <button type="button" data-command="ack" id="ackBtn">ACK</button>
        </div>
        <button type="button" data-command="adiz-clearance" id="adizClearedBtn" class="active" hidden>ADIZ CLEARED</button>
      </div>
      <div id="kneepad" class="kneepad">
        <div class="kneepad-header">
          <span id="kneepadPageLabel">Page 1/1</span>
          <div>
            <button type="button" class="kneepad-close" data-command="kneepad-page-prev">&lt;</button>
            <button type="button" class="kneepad-close" data-command="kneepad-page-next">&gt;</button>
            <button type="button" class="kneepad-close" data-command="kneepad-new">New</button>
            <button type="button" class="kneepad-close" data-command="kneepad-delete">Del</button>
          </div>
          <button type="button" class="kneepad-close" data-command="kneepad">Close</button>
        </div>
        <div id="kneepadBody" class="kneepad-body"></div>
      </div>
    </div>
    <div class="bottom">
      <div class="bottom-controls">
        <button type="button" data-command="kneepad" id="kneepadBtn" data-button="KNEE">KNEE</button>
      </div>
      <div class="status">
        <span id="range" class="muted">RANGE -- NM</span>
        <span id="connection">Disconnected</span>
        <span id="traffic">0 contacts</span>
        <span id="source" class="muted"></span>
        <span id="rate" class="muted">0.0 Hz</span>
        <span id="message" class="warn"></span>
      </div>
    </div>
  </div>
  <script>
    const canvas = document.getElementById('scope');
    const ctx = canvas.getContext('2d');
    const mapElement = document.getElementById('map');
    const metersPerNauticalMile = 1852.0;
    const webMercatorMetersPerPixelAtEquator = 78271.516964;
    let map = null;
    let mapReady = false;
    let currentMapboxToken = '';
    let currentMapboxStyle = '';
    let labelHitBoxes = [];
    const maxCachedKneepadFrames = 6;
    const kneepadFrameCache = new Map();
    const fields = {
      range: document.getElementById('range'),
      source: document.getElementById('source'),
      connection: document.getElementById('connection'),
      traffic: document.getElementById('traffic'),
      rate: document.getElementById('rate'),
      message: document.getElementById('message'),
      orientationBtn: document.getElementById('orientationBtn'),
      mapBtn: document.getElementById('mapBtn'),
      declutterBtn: document.getElementById('declutterBtn'),
      trailsBtn: document.getElementById('trailsBtn'),
      bullseyeBtn: document.getElementById('bullseyeBtn'),
      interceptBtn: document.getElementById('interceptBtn'),
      labelsBtn: document.getElementById('labelsBtn'),
      laraBtn: document.getElementById('laraBtn'),
      adizText: document.getElementById('adizText'),
      adizClearBtn: document.getElementById('adizClearBtn'),
      adizClearedBtn: document.getElementById('adizClearedBtn'),
      adizWarning: document.getElementById('adizWarning'),
      atcBtn: document.getElementById('atcBtn'),
      kneepadBtn: document.getElementById('kneepadBtn'),
      kneepad: document.getElementById('kneepad'),
      kneepadBody: document.getElementById('kneepadBody'),
      kneepadPageLabel: document.getElementById('kneepadPageLabel')
    };
    const fullscreenBtn = document.getElementById('fullscreenBtn');
    let snapshot = null;
    let lastOkAt = 0;
    let knownAtc = { version: '', items: [] };
    let knownAirspaces = { version: '', items: [] };
    let knownMission = { version: '', text: '' };
    let notice = { text: '', until: 0 };
    // The next tap on the map sets the bullseye.
    let bullseyeArmed = false;
    let mapError = '';
    let mapRetryAt = 0;

    // Stays visible for a few seconds although the status is refreshed twice a second.
    function showNotice(text) {
      notice = { text, until: Date.now() + 5000 };
      fields.message.textContent = text;
    }

    function resize() {
      const rect = canvas.getBoundingClientRect();
      const dpr = Math.max(window.devicePixelRatio || 1, 1);
      const width = Math.max(1, Math.floor(rect.width * dpr));
      const height = Math.max(1, Math.floor(rect.height * dpr));
      if (canvas.width !== width || canvas.height !== height) {
        canvas.width = width;
        canvas.height = height;
      }
      ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
      draw();
    }

    let pollInFlight = false;
    async function poll() {
      if (pollInFlight) return;
      pollInFlight = true;
      const controller = new AbortController();
      const timeout = setTimeout(() => controller.abort(), 5000);
      try {
        const query = `page={{PAGE_VERSION}}&airspaces=${knownAirspaces.version}&mission=${knownMission.version}&atc=${knownAtc.version}`;
        const response = await fetch(`/api/snapshot?${query}`, { cache: 'no-store', signal: controller.signal });
        if (response.status === 401) {
          // The pairing code has changed, and the page asks for the new one, or VTSD has been updated since this page was loaded.
          location.reload();
          return;
        }
        if (!response.ok) throw new Error(response.status + ' ' + response.statusText);
        const next = await response.json();
        if (next.airspaces) knownAirspaces = { version: next.airspacesVersion, items: next.airspaces };
        next.airspaces = knownAirspaces.items;
        if (next.atcSectors) knownAtc = { version: next.atcVersion, items: next.atcSectors };
        next.atcSectors = knownAtc.items;
        if (typeof next.kneepad?.missionInformation === 'string') {
          knownMission = { version: next.kneepad.missionVersion, text: next.kneepad.missionInformation };
        } else if (next.kneepad) {
          next.kneepad.missionInformation = knownMission.text;
        }
        const shownHeading = snapshot?.ownship?.headingDeg;
        snapshot = next;
        startTurn(shownHeading);
        lastOkAt = Date.now();
      } catch (error) {
        fields.message.textContent = 'Connection lost';
        return;
      } finally {
        clearTimeout(timeout);
        pollInFlight = false;
      }
      try {
        updateText();
      } finally {
        draw();
      }
    }

    // The display gets two headings a second. A turn is drawn evenly between them, on the frames of the screen.
    const turnMilliseconds = 550;
    const shortestTurnFrameMilliseconds = 11;
    let turn = null;
    let turnFrame = null;
    let turnDrawnAt = 0;

    function startTurn(fromDeg) {
      turn = null;
      const toDeg = snapshot.ownship?.headingDeg;
      if (fromDeg == null || toDeg == null) return;
      const delta = ((toDeg - fromDeg) % 360 + 540) % 360 - 180;
      if (Math.abs(delta) < 0.1 || Math.abs(delta) > 45) return;
      turn = { ownship: snapshot.ownship, fromDeg, delta, startedAt: performance.now() };
      snapshot.ownship.headingDeg = fromDeg;
      if (turnFrame === null) turnFrame = requestAnimationFrame(drawTurn);
    }

    function drawTurn() {
      turnFrame = null;
      if (!turn) return;
      const now = performance.now();
      if (now - turnDrawnAt >= shortestTurnFrameMilliseconds) {
        turnDrawnAt = now;
        const progress = Math.min(1, (now - turn.startedAt) / turnMilliseconds);
        turn.ownship.headingDeg = normalize(turn.fromDeg + turn.delta * progress);
        if (progress >= 1) turn = null;
        moveMap();
        draw();
      }
      if (turn) turnFrame = requestAnimationFrame(drawTurn);
    }

    function updateText() {
      if (!snapshot) return;
      fields.range.textContent = `RANGE ${snapshot.rangeNm} NM`;
      if (snapshot.atcColor) document.documentElement.style.setProperty('--atc', `rgb(${snapshot.atcColor})`);
      fields.source.textContent = snapshot.source || '';
      fields.connection.textContent = snapshot.connection || 'Disconnected';
      fields.traffic.textContent = snapshot.traffic || '0 contacts';
      fields.rate.textContent = snapshot.refreshRate || '0.0 Hz';
      fields.message.textContent = Date.now() < notice.until ? notice.text :
        !snapshot.available ? snapshot.status :
        snapshot.outdated || (snapshot.showMapLayer ? mapError : '');
      fields.orientationBtn.classList.toggle('active', snapshot.orientation === 'HeadingUp');
      fields.orientationBtn.textContent = snapshot.orientation === 'HeadingUp' ? 'HDG-UP' : 'N-UP';
      setToggle(fields.mapBtn, snapshot.showMapLayer,
        !snapshot.showMapLayer ? 'MAP OFF' : snapshot.showControlledAirspaceLayer ? 'MAP TAC' : 'MAP STD');
      setToggle(fields.declutterBtn, snapshot.declutter, 'DCLR');
      setToggle(fields.trailsBtn, snapshot.trailsEnabled, 'TRAIL');
      updateBullseyeButton();
      setToggle(fields.interceptBtn, snapshot.interceptModeActive, snapshot.interceptSelectionArmed ? 'INT SEL' : 'INT');
      fields.interceptBtn.classList.toggle('selection-armed', !!snapshot.interceptSelectionArmed);
      setToggle(fields.labelsBtn, snapshot.labelMode !== 'Off', `LBL ${snapshot.labelMode || ''}`.trim());
      setToggle(fields.laraBtn, snapshot.showAirspaceBoundaries, 'LARA');
      fields.adizClearedBtn.hidden = !snapshot.hasAdizClearance;
      fields.adizClearBtn.hidden = !snapshot.canClearAdiz;
      // It stays in its place after a tap, so that a double tap cannot press CLEARANCE.
      const ackBtn = document.getElementById('ackBtn');
      ackBtn.hidden = !snapshot.showsAck;
      ackBtn.disabled = !snapshot.needsAck;
      ackBtn.textContent = snapshot.needsAck ? 'ACK' : 'ACKED';
      fields.adizWarning.hidden = !snapshot.alertText;
      for (const item of document.querySelectorAll('[data-button]')) item.hidden = (snapshot.hiddenButtons || []).includes(item.dataset.button);
      const bingo = document.getElementById('bingo');
      bingo.hidden = !snapshot.bingoText;
      bingo.textContent = snapshot.bingoText || '';
      bingo.className = `bingo ${snapshot.bingoLevel || ''}`;
      const qra = document.getElementById('qra');
      qra.hidden = !snapshot.qraText;
      qra.textContent = snapshot.qraText || '';
      qra.classList.toggle('caution', !!snapshot.isQraCaution);
      if (fields.adizText.textContent !== (snapshot.alertText || '')) fields.adizText.textContent = snapshot.alertText || '';
      fields.adizWarning.classList.toggle('urgent', !!snapshot.isAlertUrgent);
      setToggle(fields.atcBtn, snapshot.showAtcSectors, 'ATC');
      updateAtcList();
      updateAar();
      setToggle(fields.kneepadBtn, snapshot.kneepad?.show, 'KNEE');
      updateKneepad();
      updateMap();
    }

    function setToggle(button, isActive, text) {
      button.classList.toggle('active', !!isActive);
      button.textContent = text;
    }

    function updateKneepad() {
      const kneepad = snapshot?.kneepad;
      fields.kneepad.classList.toggle('visible', !!kneepad?.show);
      fields.kneepadPageLabel.textContent = `Page ${kneepad?.pageNumber || 1}/${kneepad?.pageCount || 1}`;
      if (!kneepad?.show) {
        clearKneepadBodyPreservingFrames();
        fields.kneepadBody.dataset.signature = '';
        return;
      }

      const signature = JSON.stringify(kneepad);
      if (fields.kneepadBody.dataset.signature === signature) return;
      fields.kneepadBody.dataset.signature = signature;
      if (kneepad.mode === 'Pdf' && kneepad.pdfVersion) {
        showPdf(kneepad);
        return;
      }
      clearKneepadBodyPreservingFrames();

      if (kneepad.mode === 'Mission' && kneepad.missionInformation?.trim()) {
        const text = document.createElement('div');
        text.className = 'kneepad-text';
        text.textContent = kneepad.missionInformation;
        fields.kneepadBody.appendChild(text);
        return;
      }

      if (kneepad.mode === 'Empty') {
        const chooser = document.createElement('div');
        chooser.className = 'kneepad-placeholder';
        const inner = document.createElement('div');
        inner.textContent = 'Select kneepad page content';
        inner.style.marginBottom = '12px';
        chooser.appendChild(inner);
        for (const item of [
          ['Mission', 'kneepad-mission'],
          ['Image', 'kneepad-image'],
          ['PDF', 'kneepad-pdf'],
          ['URL', 'kneepad-url']
        ]) {
          const button = document.createElement('button');
          button.type = 'button';
          button.textContent = item[0];
          button.addEventListener('click', () => handleButtonCommand(item[1]));
          chooser.appendChild(button);
        }
        fields.kneepadBody.appendChild(chooser);
        return;
      }

      if (kneepad.mode === 'Image' && kneepad.hasImage) {
        const image = document.createElement('img');
        image.className = 'kneepad-image';
        image.alt = 'Kneepad image';
        image.src = `/api/kneepad-image?t=${Date.now()}`;
        fields.kneepadBody.appendChild(image);
        return;
      }

      if (kneepad.mode === 'Url' && kneepad.url) {
        const key = `${kneepad.pageNumber || 1}`;
        let frame = kneepadFrameCache.get(key);
        if (!frame) {
          frame = document.createElement('iframe');
          frame.className = 'kneepad-frame';
          kneepadFrameCache.set(key, frame);
        }
        trimKneepadFrameCache(key);
        // The browser normalizes frame.src, so comparing with it would reload the page on every update.
        if (frame.dataset.url !== kneepad.url) {
          frame.dataset.url = kneepad.url;
          frame.src = kneepad.url;
        }
        if (frame.parentElement !== fields.kneepadBody) fields.kneepadBody.appendChild(frame);
        frame.style.display = 'block';
        return;
      }

      const placeholder = document.createElement('div');
      placeholder.className = 'kneepad-placeholder';
      placeholder.textContent = kneepad.mode === 'Pdf'
        ? (kneepad.pdfMessage === 'No PDF selected' ? 'Choose the PDF on the computer: KNEE, OPEN' : kneepad.pdfMessage || 'Opening the PDF')
        : kneepad.mode === 'Image'
        ? 'No kneepad image selected'
        : kneepad.mode === 'Url'
          ? 'No valid kneepad URL'
          : 'No mission information';
      fields.kneepadBody.appendChild(placeholder);
    }

    // The enlargement stays when the page turns.
    let pdfZoom = 1;

    function showPdf(kneepad) {
      let view = fields.kneepadBody.querySelector('.pdf');
      if (!view) {
        clearKneepadBodyPreservingFrames();
        view = createPdfView();
        fields.kneepadBody.appendChild(view);
      }
      view.querySelector('.pdf-page').textContent = kneepad.pdfPageText || '';
      const image = view.querySelector('img');
      if (image.dataset.version === kneepad.pdfVersion) return;
      image.dataset.version = kneepad.pdfVersion;
      image.src = `/api/kneepad-pdf?v=${kneepad.pdfVersion}`;
    }

    function createPdfView() {
      const view = document.createElement('div');
      view.className = 'pdf';
      const scroller = document.createElement('div');
      scroller.className = 'pdf-scroller';
      const image = document.createElement('img');
      image.alt = 'Briefing page';
      image.draggable = false;
      image.addEventListener('load', () => {
        sizePdf(scroller, image);
        scroller.scrollTop = 0;
      });
      image.addEventListener('error', () => {
        // The next update asks for it again.
        image.dataset.version = '';
        fields.kneepadBody.dataset.signature = '';
      });
      scroller.appendChild(image);
      const middle = () => [scroller.clientWidth / 2, scroller.clientHeight / 2];
      const bar = document.createElement('div');
      bar.className = 'pdf-bar';
      const add = (text, label, action) => {
        const button = document.createElement('button');
        button.type = 'button';
        button.textContent = text;
        button.setAttribute('aria-label', label);
        button.addEventListener('click', action);
        bar.appendChild(button);
      };
      add('<', 'Previous page', () => handleButtonCommand('kneepad-pdf-prev'));
      const page = document.createElement('span');
      page.className = 'pdf-page';
      bar.appendChild(page);
      add('>', 'Next page', () => handleButtonCommand('kneepad-pdf-next'));
      add('-', 'Make smaller', () => zoomPdf(scroller, image, pdfZoom / 1.4, ...middle()));
      add('+', 'Enlarge', () => zoomPdf(scroller, image, pdfZoom * 1.4, ...middle()));
      add('FIT', 'Whole page', () => zoomPdf(scroller, image, 1, 0, 0));
      // One finger moves the page as usual, and two fingers enlarge it.
      let pinch = null;
      const measure = touches => {
        const rect = scroller.getBoundingClientRect();
        return {
          distance: Math.hypot(touches[0].clientX - touches[1].clientX, touches[0].clientY - touches[1].clientY),
          x: (touches[0].clientX + touches[1].clientX) / 2 - rect.left,
          y: (touches[0].clientY + touches[1].clientY) / 2 - rect.top
        };
      };
      scroller.addEventListener('touchstart', event => {
        pinch = event.touches.length === 2 ? { ...measure(event.touches), zoom: pdfZoom } : null;
      }, { passive: true });
      scroller.addEventListener('touchmove', event => {
        if (!pinch || event.touches.length !== 2 || pinch.distance <= 0) return;
        event.preventDefault();
        const now = measure(event.touches);
        zoomPdf(scroller, image, pinch.zoom * now.distance / pinch.distance, now.x, now.y);
      }, { passive: false });
      scroller.addEventListener('touchend', () => { pinch = null; }, { passive: true });
      scroller.addEventListener('wheel', event => {
        event.preventDefault();
        const rect = scroller.getBoundingClientRect();
        zoomPdf(scroller, image, pdfZoom * Math.pow(1.0015, -event.deltaY), event.clientX - rect.left, event.clientY - rect.top);
      }, { passive: false });
      new ResizeObserver(() => sizePdf(scroller, image)).observe(scroller);
      view.appendChild(bar);
      view.appendChild(scroller);
      return view;
    }

    function sizePdf(scroller, image) {
      if (!image.naturalWidth || !scroller.clientWidth) return;
      const scale = Math.min(scroller.clientWidth / image.naturalWidth, scroller.clientHeight / image.naturalHeight) * pdfZoom;
      image.style.width = `${image.naturalWidth * scale}px`;
      image.style.height = `${image.naturalHeight * scale}px`;
    }

    // The place at x, y stays where it is.
    function zoomPdf(scroller, image, zoom, x, y) {
      const area = scroller.getBoundingClientRect();
      const before = image.getBoundingClientRect();
      if (!before.width) return;
      const left = (area.left + x - before.left) / before.width;
      const top = (area.top + y - before.top) / before.height;
      pdfZoom = Math.min(8, Math.max(1, zoom));
      sizePdf(scroller, image);
      const after = image.getBoundingClientRect();
      scroller.scrollLeft += after.left + left * after.width - area.left - x;
      scroller.scrollTop += after.top + top * after.height - area.top - y;
    }

    function clearKneepadBodyPreservingFrames() {
      for (const child of Array.from(fields.kneepadBody.children)) {
        if (child.classList.contains('kneepad-frame')) {
          child.style.display = 'none';
        } else {
          child.remove();
        }
      }
    }

    function trimKneepadFrameCache(activeKey) {
      if (kneepadFrameCache.size <= maxCachedKneepadFrames) return;
      for (const key of Array.from(kneepadFrameCache.keys())) {
        if (key === activeKey) continue;
        const frame = kneepadFrameCache.get(key);
        if (frame?.parentElement) frame.remove();
        kneepadFrameCache.delete(key);
        if (kneepadFrameCache.size <= maxCachedKneepadFrames) break;
      }
    }

    async function toggleFullscreen() {
      try {
        if (document.fullscreenElement) {
          await document.exitFullscreen();
        } else {
          await document.documentElement.requestFullscreen();
        }
      } catch {
        showNotice('Fullscreen unavailable');
      }
    }

    function updateFullscreenButton() {
      fullscreenBtn.classList.toggle('active', !!document.fullscreenElement);
      // The same square and overlapping squares as on the desktop window buttons.
      fullscreenBtn.innerHTML = '<svg viewBox="0 0 12 12" width="13" height="13" fill="none" stroke="currentColor" aria-hidden="true">'
        + (document.fullscreenElement ? '<path d="M1.5 3.5h7v7h-7zM3.5 3.5v-2h7v7h-2"/>' : '<path d="M1.5 1.5h9v9h-9z"/>') + '</svg>';
      fullscreenBtn.title = document.fullscreenElement ? 'Leave fullscreen' : 'Fullscreen';
      fullscreenBtn.setAttribute('aria-label', fullscreenBtn.title);
    }

    async function sendCommand(command, showError = showNotice) {
      try {
        const response = await fetch('/api/command', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ command, token: '{{COMMAND_TOKEN}}' })
        });
        if (response.status === 401 || response.status === 403) {
          // VTSD has a new code or token since this page was loaded.
          location.reload();
          return false;
        }
        if (!response.ok) {
          const body = await response.json().catch(() => null);
          showError(body?.error || 'Command failed');
          return false;
        }
        notice.until = 0;
        await poll();
        return true;
      } catch (error) {
        showError('Command failed');
        return false;
      }
    }

    function draw() {
      const w = canvas.clientWidth;
      const h = canvas.clientHeight;
      ctx.clearRect(0, 0, w, h);
      const mapVisible = snapshot?.available && snapshot?.ownship && snapshot?.showMapLayer && mapReady;
      if (!mapVisible) {
        const gradient = ctx.createLinearGradient(0, 0, w, h);
        gradient.addColorStop(0, '#061017');
        gradient.addColorStop(1, '#0a2021');
        ctx.fillStyle = gradient;
        ctx.fillRect(0, 0, w, h);
      }

      const center = { x: w / 2, y: h / 2 };
      const radius = getScopeRadius(w, h);
      labelHitBoxes = [];

      if (!snapshot || !snapshot.available || !snapshot.ownship) {
        drawRings(center, radius);
        drawOwnship(center, radius);
        drawCenteredText(snapshot?.status || 'Waiting for data', center.x, center.y + 38, '#f0c864', 15);
        return;
      }

      drawAirspaces(center, radius);
      drawAtcSectors(center, radius);
      drawRings(center, radius);
      // Below the heading: a label must not cover it.
      drawTankerTracks(center, radius);
      drawHeadingReadout(center);
      drawFrameCompass(center);
      drawBullseye(center, radius);
      const targets = visibleTargets();
      if (snapshot.trailsEnabled && !snapshot.declutter) {
        for (const target of targets) drawTrail(target, center, radius);
      }
      drawIntercept(center, radius);
      drawOwnship(center, radius);
      for (const target of targets) drawTarget(target, center, radius);
      drawStationMarks(center, radius);
      if (snapshot.demoBanner) drawCenteredText(snapshot.demoBanner, center.x, h - 22, '#f0c060', 15, '700');
      if (snapshot.outdated) drawCenteredText(snapshot.outdated, center.x, center.y + 44, '#ff7878', 15, '700');
    }

    // Same selection as on the desktop scope.
    function visibleTargets() {
      const inRange = snapshot.targets.filter(target => target.rangeNm <= snapshot.rangeNm);
      return snapshot.declutter
        ? inRange.filter(target => !target.isStale).sort((a, b) => a.rangeNm - b.rangeNm).slice(0, 12)
        : inRange;
    }

    function drawBullseye(center, radius) {
      const bullseye = snapshot.bullseye;
      if (!snapshot.showBullseye || !bullseye || bullseye.rangeNm > snapshot.rangeNm) return;
      const p = projectGeo(snapshot.bullseyeLatitudeDeg, snapshot.bullseyeLongitudeDeg, center, radius, true);
      ctx.save();
      ctx.strokeStyle = '#f7c873';
      ctx.lineWidth = 1.4;
      circle(p.x, p.y, 8, false);
      ctx.beginPath();
      ctx.moveTo(p.x - 12, p.y);
      ctx.lineTo(p.x + 12, p.y);
      ctx.moveTo(p.x, p.y - 12);
      ctx.lineTo(p.x, p.y + 12);
      ctx.stroke();
      ctx.font = '600 11px Consolas, monospace';
      ctx.fillStyle = '#f7c873';
      ctx.fillText(`BULL ${formatDirection(bullseye.bearingDegTrue)}/${bullseye.rangeNm.toFixed(1)}`, p.x + 12, p.y + 18);
      ctx.restore();
    }

    function drawRings(center, radius) {
      if (!snapshot?.showRangeRings) return;
      ctx.save();
      let lastRingLabelNm = Number.NEGATIVE_INFINITY;
      for (let i = 1; i <= 4; i++) {
        const ring = radius * i / 4;
        ctx.strokeStyle = 'rgba(0,8,10,0.9)';
        ctx.lineWidth = 3.6;
        ctx.beginPath();
        ctx.arc(center.x, center.y, ring, 0, Math.PI * 2);
        ctx.stroke();
        ctx.strokeStyle = 'rgba(180,255,235,0.82)';
        ctx.lineWidth = 1.2;
        ctx.beginPath();
        ctx.arc(center.x, center.y, ring, 0, Math.PI * 2);
        ctx.stroke();
        const ringLabelNm = Math.round((snapshot?.rangeNm || 40) * i / 4);
        if (ringLabelNm > lastRingLabelNm) {
          lastRingLabelNm = ringLabelNm;
          drawCenteredText(`${ringLabelNm} NM`, center.x, center.y - ring - 13, '#afffdc', 10, '600');
        }
      }
      ctx.restore();
    }

    function drawHeadingReadout(center) {
      drawTopReadout(`HDG ${formatDirection(snapshot.ownship.headingDeg)}`, center.x, 10, '#afffe1');
    }

    function drawTopReadout(text, centerX, y, fillStyle) {
      ctx.save();
      ctx.font = '700 14px Consolas, monospace';
      const metrics = ctx.measureText(text);
      const width = metrics.width + 16;
      const height = 24;
      const x = Math.max(2, Math.min(centerX - width / 2, canvas.clientWidth - width - 2));
      ctx.fillStyle = 'rgba(3,10,16,0.7)';
      ctx.strokeStyle = 'rgba(110,180,170,0.45)';
      ctx.lineWidth = 1;
      ctx.fillRect(x, y, width, height);
      ctx.strokeRect(x, y, width, height);
      ctx.lineWidth = 3;
      ctx.strokeStyle = 'rgba(0,8,10,0.96)';
      ctx.strokeText(text, x + 8, y + 16);
      ctx.fillStyle = fillStyle;
      ctx.fillText(text, x + 8, y + 16);
      ctx.restore();
    }

    function drawFrameCompass(center) {
      const variation = displayDirectionVariation();
      const offset = snapshot.orientation === 'HeadingUp' ? snapshot.ownship.headingDeg : 0;
      const compassRadius = Math.max(12, Math.min(canvas.clientWidth, canvas.clientHeight) / 2 - 8);

      ctx.save();
      ctx.lineWidth = 3.2;
      ctx.strokeStyle = 'rgba(0,7,10,0.7)';
      ctx.beginPath();
      ctx.arc(center.x, center.y, compassRadius, 0, Math.PI * 2);
      ctx.stroke();
      ctx.lineWidth = 1;
      ctx.strokeStyle = 'rgba(170,205,210,0.55)';
      ctx.beginPath();
      ctx.arc(center.x, center.y, compassRadius, 0, Math.PI * 2);
      ctx.stroke();

      for (let bearing = 0; bearing < 360; bearing += 10) {
        const display = normalize(bearing + variation - offset);
        const major = bearing % 30 === 0;
        const length = major ? 12 : 7;
        const edge = pointOnCircle(center, compassRadius, display);
        const inner = pointOnCircle(center, compassRadius - length, display);
        ctx.lineWidth = 3.4;
        ctx.strokeStyle = 'rgba(0,7,10,0.86)';
        ctx.beginPath();
        ctx.moveTo(edge.x, edge.y);
        ctx.lineTo(inner.x, inner.y);
        ctx.stroke();
        ctx.lineWidth = major ? 1.7 : 1.1;
        ctx.strokeStyle = major ? 'rgba(215,245,240,0.82)' : 'rgba(170,205,210,0.62)';
        ctx.beginPath();
        ctx.moveTo(edge.x, edge.y);
        ctx.lineTo(inner.x, inner.y);
        ctx.stroke();
      }

      drawCompassCardinal('N', normalize(0 + variation), offset, center, compassRadius);
      drawCompassCardinal('E', normalize(90 + variation), offset, center, compassRadius);
      drawCompassCardinal('S', normalize(180 + variation), offset, center, compassRadius);
      drawCompassCardinal('W', normalize(270 + variation), offset, center, compassRadius);
      ctx.restore();
    }

    function drawCompassCardinal(label, bearing, offset, center, compassRadius) {
      const p = pointOnCircle(center, compassRadius - 27, normalize(bearing - offset));
      ctx.font = '700 18px Consolas, monospace';
      ctx.textAlign = 'center';
      ctx.textBaseline = 'middle';
      ctx.lineWidth = 3.2;
      ctx.strokeStyle = 'rgba(0,7,10,0.96)';
      ctx.strokeText(label, p.x, p.y);
      ctx.fillStyle = '#ecfaf6';
      ctx.fillText(label, p.x, p.y);
    }

    function pointOnCircle(center, radius, bearingDeg) {
      const rad = bearingDeg * Math.PI / 180;
      return {
        x: center.x + radius * Math.sin(rad),
        y: center.y - radius * Math.cos(rad)
      };
    }

    function drawOwnship(center, radius) {
      const heading = snapshot?.orientation === 'HeadingUp' || !snapshot?.ownship ? 0 : snapshot.ownship.headingDeg;
      ctx.save();
      ctx.translate(center.x, center.y);
      ctx.rotate(heading * Math.PI / 180);
      drawOwnshipCross('rgba(0,8,10,0.96)', 3.2);
      drawOwnshipCross('#dcfcf6', 1.5);
      ctx.restore();
    }

    function drawOwnshipCross(strokeStyle, lineWidth) {
      ctx.strokeStyle = strokeStyle;
      ctx.lineWidth = lineWidth;
      ctx.lineCap = 'square';
      ctx.beginPath();
      ctx.moveTo(0, -13);
      ctx.lineTo(0, 13);
      ctx.moveTo(-13, 0);
      ctx.lineTo(13, 0);
      ctx.moveTo(-4.5, 13);
      ctx.lineTo(4.5, 13);
      ctx.stroke();
    }

    function drawTrail(target, center, radius) {
      if (!snapshot?.ownship || !target.history || target.history.length < 2) return;
      ctx.save();
      ctx.strokeStyle = 'rgba(140,230,220,0.36)';
      ctx.lineWidth = 1;
      ctx.beginPath();
      let started = false;
      for (const point of target.history) {
        const p = projectGeo(point.latitudeDeg, point.longitudeDeg, center, radius, false);
        if (!started) {
          ctx.moveTo(p.x, p.y);
          started = true;
        } else {
          ctx.lineTo(p.x, p.y);
        }
      }
      ctx.stroke();
      ctx.restore();
    }

    function drawAirspaces(center, radius) {
      if (!snapshot?.airspaces?.length) return;
      const opacity = Math.max(0.1, Math.min(snapshot.airspaceOpacity ?? 1, 1));
      ctx.save();
      ctx.beginPath();
      ctx.rect(0, 0, canvas.clientWidth, canvas.clientHeight);
      ctx.clip();

      const activeColor = snapshot.activeColor || '247,200,115';
      const upcomingColor = snapshot.upcomingColor || '247,200,115';
      const upcoming = [];
      const usedLabelAreas = [];
      for (const airspace of snapshot.airspaces) {
        // The ADIZ stays visible also when the reservations are hidden or dimmed.
        if (!snapshot.showAirspaceBoundaries && !airspace.isAdiz) continue;
        if (airspace.isUpcoming && !snapshot.showUpcomingAirspaceBookings) continue;
        if (snapshot.showOnlyActiveAirspaceBoundaries && !airspace.isActive && !airspace.isUpcoming && !airspace.isAdiz) continue;
        // The ADIZ already has a line along the border, and the other sides of the forbidden area are not real borders.
        const style = airspace.isForbidden
          ? { stroke: 'transparent', fill: 'rgba(255,40,40,0.2)', width: 1, label: 'rgb(255,120,120)' }
          : airspace.isAdiz
          ? {
              stroke: 'rgba(255,80,80,0.86)',
              fill: 'rgba(255,80,80,0.11)',
              width: 1.4,
              label: 'rgb(255,120,120)'
            }
          : airspace.isUpcoming
            ? { stroke: `rgba(${upcomingColor},${0.74 * opacity})`, fill: 'transparent', width: 1, label: `rgba(${upcomingColor},${0.84 * opacity})` }
          : airspace.isActive
            ? {
                stroke: `rgba(${activeColor},${0.82 * opacity})`,
                fill: `rgba(${activeColor},${0.13 * opacity})`,
                width: 1.2,
                label: `rgba(${activeColor},${opacity})`
              }
            : {
                stroke: `rgba(110,180,170,${0.27 * opacity})`,
                fill: `rgba(110,180,170,${0.05 * opacity})`,
                width: 0.8,
                label: `rgba(110,180,170,${0.75 * opacity})`
              };

        for (const polygon of airspace.polygons || []) {
          const points = projectAirspacePolygon(polygon, center, radius);
          if (points.length < 2 || !intersectsViewport(points)) continue;
          ctx.beginPath();
          ctx.moveTo(points[0].x, points[0].y);
          for (let i = 1; i < points.length; i++) ctx.lineTo(points[i].x, points[i].y);
          ctx.closePath();
          ctx.fillStyle = style.fill;
          ctx.strokeStyle = style.stroke;
          ctx.lineWidth = style.width;
          ctx.setLineDash(airspace.isUpcoming ? [6, 4] : []);
          ctx.fill();
          ctx.stroke();
        }

        ctx.setLineDash([]);
        if ((airspace.isActive || airspace.isUpcoming || airspace.isAdiz) && airspace.titles?.length) {
          if (airspace.isUpcoming && !airspace.isAdiz) upcoming.push([airspace, style.label]);
          else drawAirspaceLabel(airspace, center, radius, style.label, usedLabelAreas);
        }
      }
      // Bookings that have not started give way to everything else, and the next one to start comes first.
      upcoming.sort((a, b) => a[0].startUnix - b[0].startUnix);
      for (const [airspace, color] of upcoming) drawAirspaceLabel(airspace, center, radius, color, usedLabelAreas);

      ctx.restore();
    }

    function drawAtcSectors(center, radius) {
      if (!snapshot.showAtcSectors) return;
      const color = snapshot.atcColor || '120,190,255';
      ctx.save();
      const airports = [];
      for (const sector of snapshot.atcSectors || []) {
        for (const polygon of sector.polygons || []) {
          const points = projectAirspacePolygon(polygon, center, radius);
          if (points.length < 3 || !intersectsViewport(points)) continue;
          ctx.beginPath();
          points.forEach((p, i) => i ? ctx.lineTo(p.x, p.y) : ctx.moveTo(p.x, p.y));
          ctx.closePath();
          // The same bands as on the desktop: wide for approach, narrow and dim for area control.
          ctx.save();
          ctx.clip();
          for (const [width, alpha] of sector.isApproach ? [[24, 0.1], [16, 0.1], [8, 0.12]] : [[8, 0.1]]) {
            ctx.lineWidth = width;
            ctx.strokeStyle = `rgba(${color},${alpha})`;
            ctx.stroke();
          }
          ctx.restore();
          ctx.lineWidth = sector.isApproach ? 1.1 : 1.8;
          ctx.strokeStyle = `rgba(${color},0.67)`;
          ctx.stroke();
        }
        if (!sector.location) continue;
        const point = projectGeo(sector.location.latitudeDeg, sector.location.longitudeDeg, center, radius, false);
        airports.push({ sector, point, distance: Math.hypot(point.x - center.x, point.y - center.y) });
      }

      // Same letters as on the desktop: where airports are close together, the nearest ones keep theirs.
      airports.sort((a, b) => a.distance - b.distance);
      ctx.fillStyle = `rgb(${color})`;
      ctx.strokeStyle = 'rgba(0,8,10,0.86)';
      ctx.lineWidth = 3;
      ctx.lineJoin = 'round';
      ctx.font = '700 11px Consolas, monospace';
      ctx.textAlign = 'center';
      ctx.textBaseline = 'top';
      const used = [];
      for (const { sector, point } of airports) {
        ctx.beginPath();
        ctx.arc(point.x, point.y, 4.5, 0, Math.PI * 2);
        ctx.fill();
        if (!sector.services) continue;
        const width = ctx.measureText(sector.services).width;
        const box = { left: point.x - width / 2, right: point.x + width / 2, top: point.y + 7, bottom: point.y + 20 };
        if (used.some(other => box.left < other.right && box.right > other.left && box.top < other.bottom && box.bottom > other.top)) continue;
        used.push(box);
        ctx.strokeText(sector.services, point.x, box.top);
        ctx.fillText(sector.services, point.x, box.top);
      }
      ctx.restore();
    }

    let atcListKey = '';
    function updateAtcList() {
      const panel = document.getElementById('atcPanel');
      panel.hidden = !snapshot.showAtcSectors;
      const key = JSON.stringify([snapshot.unicom, snapshot.atcListNote, snapshot.atcList, snapshot.qnh]);
      if (key === atcListKey) return;
      const list = document.getElementById('atcList');
      const rows = document.createDocumentFragment();
      const row = (className, ...texts) => {
        const element = document.createElement('div');
        element.className = className;
        for (const text of texts) element.appendChild(document.createElement('span')).textContent = text;
        rows.appendChild(element);
        return element;
      };
      row('atc-unicom', snapshot.unicom || '');
      if (snapshot.atcListNote) row('atc-note', snapshot.atcListNote);
      const numbered = (snapshot.atcList || []).some(group => group.positions.some(position => position.pushNumber != null));
      for (const group of snapshot.atcList || []) {
        row('atc-title', group.title);
        for (const { callsign, pushNumber, frequency } of group.positions) {
          if (!numbered) {
            row('atc-row plain', callsign, frequency);
            continue;
          }
          const badge = row('atc-row', callsign, pushNumber ?? '', frequency).children[1];
          badge.className = 'atc-push';
          if (pushNumber != null) badge.title = 'Push ' + pushNumber;
        }
      }
      if (snapshot.qnh) {
        const button = document.createElement('button');
        button.type = 'button';
        button.className = 'atc-qnh';
        button.title = 'Tap to change between hPa and inHg';
        button.addEventListener('click', () => handleButtonCommand('qnh-unit'));
        button.append(row('atc-title', snapshot.qnh.title));
        for (const { callsign, frequency } of snapshot.qnh.positions) button.append(row('atc-row plain', callsign, frequency));
        rows.append(button);
      }
      list.replaceChildren(rows);
      atcListKey = key;
    }

    // The refueling panel. The tablet opens and closes its own, so that it can be a second screen for the computer.
    const aarPanel = document.getElementById('aarPanel');
    const aarBtn = document.getElementById('aarBtn');
    const aarBreakBtn = document.getElementById('aarBreakBtn');
    const aarInputs = [...aarPanel.querySelectorAll('[data-amount]')];
    let aarOpen = false;
    let aarWasTanker = false;
    let aarWasRefueling = false;
    let aarAtcWasOpen = null;
    let aarQueue = Promise.resolve();
    let aarStepBusy = false;
    // A tapped row counts at once, so that ACCEPT right after it is for that row and not for the one before.
    const aarPicks = {};
    let aarNotice = { text: '', until: 0 };

    function updateAar() {
      const aar = snapshot?.aar;
      const isTanker = !!aar?.isTanker;
      const isRefueling = !!aar?.hasOperation;
      if ((isTanker && !aarWasTanker) || (isRefueling && !aarWasRefueling)) aarOpen = true;
      else if (!isTanker && aarWasTanker && !isRefueling) aarOpen = false;
      aarWasTanker = isTanker;
      aarWasRefueling = isRefueling;
      showAar();
      if (!aar) return;

      const has = value => Array.isArray(value) ? value.length > 0 : !!value;
      for (const element of aarPanel.querySelectorAll('[data-text]')) {
        const text = aar[element.dataset.text] || '';
        if (element.textContent !== text) element.textContent = text;
      }
      for (const element of aarPanel.querySelectorAll('[data-show]')) element.hidden = !has(aar[element.dataset.show]);
      for (const element of aarPanel.querySelectorAll('[data-hide]')) element.hidden = has(aar[element.dataset.hide]);
      for (const button of aarPanel.querySelectorAll('[data-enable]')) button.disabled = !aar[button.dataset.enable];
      for (const lamp of aarPanel.querySelectorAll('[data-light]')) {
        lamp.classList.toggle('on', lamp.dataset.light === aar.light);
        lamp.classList.toggle('flash', !!aar.isFlashing);
      }
      for (const button of aarPanel.querySelectorAll('.aar-choice button')) button.classList.toggle('active', (button.dataset.aar === 'mode:dry') === !!aar.useDry);
      for (const button of aarPanel.querySelectorAll('[data-aar^="unit:"]')) button.classList.toggle('active', button.dataset.aar === `unit:${aar.unit}`);
      for (const list of aarPanel.querySelectorAll('[data-list]')) updateAarList(list, aar[list.dataset.list] || []);
      for (const button of aarPanel.querySelectorAll('[data-item]')) button.disabled = !selectedAarItem(button.dataset.item);
      // What is being typed stays until it has been sent.
      for (const input of aarInputs) if (!input.dataset.typed && input.value !== (aar[input.dataset.value] || '')) input.value = aar[input.dataset.value] || '';
      document.getElementById('aarProgress').style.width = `${Math.round((aar.progress || 0) * 100)}%`;
      document.getElementById('tacanCard').setAttribute('transform', `rotate(${-(aar.tacanCard || 0)})`);
      const needle = document.getElementById('tacanNeedle');
      const hasSignal = Number.isFinite(aar.tacanNeedle);
      needle.style.display = hasSignal ? '' : 'none';
      for (const id of ['tacanOff', 'tacanMilesFlag']) document.getElementById(id).style.display = hasSignal ? 'none' : '';
      aarPanel.querySelectorAll('.tacan-drum').forEach((drum, index) => { drum.textContent = hasSignal && aar.tacanMiles?.[index] || '-'; });
      needle.setAttribute('transform', `rotate(${aar.tacanNeedle || 0})`);
      const course = aar.tacanCourse || '';
      aarPanel.querySelectorAll('.tacan-course').forEach((drum, index) => { drum.textContent = course[index] || '-'; });
      document.getElementById('tacanCourseArrow').setAttribute('transform', `rotate(${Number(course) - (aar.tacanCard || 0)})`);
      const bar = document.getElementById('tacanBar'), toFrom = document.getElementById('tacanToFrom');
      // 5 degrees for each dot.
      bar.setAttribute('transform', `translate(${Math.max(-10, Math.min(10, aar.tacanDeviation || 0)) * 3.2} 0)`);
      toFrom.setAttribute('transform', `rotate(${aar.isTacanCourseTo ? 0 : 180})`);
      bar.style.display = toFrom.style.display = hasSignal ? '' : 'none';
      document.getElementById('tankerAltitude').classList.toggle('wrong', !!aar.isTankerAltitudeWrong);
      document.getElementById('aarStatus').textContent = Date.now() < aarNotice.until ? aarNotice.text : aar.status || '';
    }

    function showAar() {
      const aar = snapshot?.aar;
      const isShown = aarOpen && !!aar;
      const atcPanel = document.getElementById('atcPanel');
      if (isShown && aarAtcWasOpen === null) {
        // The frequency list needs the same space, so it folds until the panel closes.
        aarAtcWasOpen = atcPanel.open;
        atcPanel.open = false;
      } else if (!isShown && aarAtcWasOpen !== null) {
        atcPanel.open = aarAtcWasOpen;
        aarAtcWasOpen = null;
      }
      aarPanel.hidden = !isShown;
      document.getElementById('sidePanels').classList.toggle('has-aar', isShown);
      document.body.classList.toggle('aar-open', isShown);
      aarBtn.hidden = !aar;
      aarBtn.classList.toggle('active', isShown);
      aarBreakBtn.hidden = isShown || !aar?.canBreakaway;
      updateAarConnection();
    }

    // An old picture of a refueling must not look like the present one.
    function updateAarConnection() {
      document.getElementById('aarLost').hidden = !snapshot?.outdated && Date.now() - lastOkAt <= 2500;
    }

    function selectedAarItem(name) {
      const items = snapshot?.aar?.[name] || [];
      const selected = items.find(item => item.isSelected)?.id;
      const pick = aarPicks[name];
      if (!pick) return selected;
      if (pick.id !== selected && Date.now() < pick.until && items.some(item => item.id === pick.id)) return pick.id;
      delete aarPicks[name];
      return selected;
    }

    // The rows are kept while they show the same aircraft, so that a tap is never lost to a refresh.
    function updateAarList(list, items) {
      const selected = selectedAarItem(list.dataset.list);
      while (list.children.length > items.length) list.lastChild.remove();
      items.forEach((item, index) => {
        let row = list.children[index];
        if (!row) {
          row = list.appendChild(document.createElement('button'));
          row.type = 'button';
          row.append(document.createElement('span'), document.createElement('span'));
          row.addEventListener('click', () => {
            aarPicks[list.dataset.list] = { id: row.dataset.id, until: Date.now() + 3000 };
            updateAar();
            sendAar(`${list.dataset.aarSelect}:${row.dataset.id}`);
          });
        }
        row.dataset.id = item.id;
        row.classList.toggle('active', item.id === selected);
        const name = item.detail ? `${item.name} ${item.detail}` : item.name;
        if (row.firstChild.textContent !== name) row.firstChild.textContent = name;
        if (row.lastChild.textContent !== item.range) row.lastChild.textContent = item.range;
      });
    }

    function sendAar(command) {
      const send = async () => {
        // An amount that was typed goes first. If it does not arrive, the command must not use the old one.
        for (const input of aarInputs.filter(input => input.dataset.typed)) {
          const text = input.value;
          if (!await sendCommand(`aar:${input.dataset.amount}:${text}`, showAarNotice)) return;
          if (input.value === text) delete input.dataset.typed;
        }
        await sendCommand(`aar:${command}`, showAarNotice);
      };
      aarQueue = aarQueue.then(send, send);
      return aarQueue;
    }

    function showAarNotice(text) {
      aarNotice = { text, until: Date.now() + 5000 };
      document.getElementById('aarStatus').textContent = text;
    }

    async function tapAar(button) {
      const action = button.dataset.aar;
      if (action === 'breakaway') {
        // Never waits for anything else.
        sendCommand('aar:breakaway', showAarNotice);
        return;
      }
      if (button.dataset.item) return sendAar(`${action}:${selectedAarItem(button.dataset.item) || ''}`);
      if (button.dataset.for) {
        // The id that is on the screen now. The panel may show another receiver before the command is sent.
        const command = `${action}:${snapshot?.aar?.[button.dataset.for] || ''}:${button.dataset.text ? button.textContent : ''}`;
        if (action !== 'step') return sendAar(command);
        return stepAar(command);
      }
      return sendAar(button.dataset.text ? `${action}:${button.textContent}` : action);
    }

    async function stepAar(command) {
      // A double tap must not give the next clearance too.
      if (aarStepBusy) return;
      aarStepBusy = true;
      try {
        await sendAar(command);
      } finally {
        aarStepBusy = false;
      }
    }

    function projectAirspacePolygon(polygon, center, radius) {
      const points = [];
      for (const coordinate of polygon.exterior || []) {
        const p = projectGeo(coordinate.latitudeDeg, coordinate.longitudeDeg, center, radius, false);
        if (isDrawableOverlayPoint(p)) points.push(p);
      }
      return points;
    }

    function drawAirspaceLabel(airspace, center, radius, color, usedLabelAreas) {
      const coordinates = [];
      for (const polygon of airspace.polygons || []) {
        for (const coordinate of polygon.exterior || []) coordinates.push(coordinate);
      }
      if (!coordinates.length) return;

      const latitude = coordinates.reduce((sum, coordinate) => sum + coordinate.latitudeDeg, 0) / coordinates.length;
      const longitude = coordinates.reduce((sum, coordinate) => sum + coordinate.longitudeDeg, 0) / coordinates.length;
      const point = projectGeo(latitude, longitude, center, radius, false);
      if (!isDrawableOverlayPoint(point) || !pointInViewport(point)) return;

      ctx.save();
      ctx.lineWidth = 3;
      ctx.strokeStyle = 'rgba(0,8,10,0.92)';
      ctx.textAlign = 'center';
      ctx.textBaseline = 'middle';
      ctx.fillStyle = color;
      ctx.font = '600 11px Consolas, monospace';
      const lineHeight = 13;
      const block = airspace.block;
      // The same limit as AirspaceLabel.EndTimeMinimumPixels on the desktop.
      const endTimeFits = airspace.extentNm * radius / snapshot.rangeNm >= 130;
      for (const title of airspace.firstTitleHasEnd && !endTimeFits ? airspace.titles.slice(1) : airspace.titles) {
        const half = Math.max(ctx.measureText(title).width, block ? ctx.measureText(block).width : 0) / 2;
        const halfHeight = block ? lineHeight : lineHeight / 2;
        const area = { left: point.x - half, right: point.x + half, top: point.y - halfHeight, bottom: point.y + halfHeight };
        if (airspace.isUpcoming && !airspace.isAdiz &&
            usedLabelAreas.some(used => area.left < used.right && area.right > used.left && area.top < used.bottom && area.bottom > used.top)) continue;
        const lines = block ? [[title, point.y - lineHeight / 2], [block, point.y + lineHeight / 2]] : [[title, point.y]];
        for (const [text, y] of lines) {
          ctx.strokeText(text, point.x, y);
          ctx.fillText(text, point.x, y);
        }
        usedLabelAreas.push(area);
        break;
      }
      ctx.restore();
    }

    function intersectsViewport(points) {
      let minX = points[0].x;
      let maxX = points[0].x;
      let minY = points[0].y;
      let maxY = points[0].y;
      for (const point of points) {
        if (pointInViewport(point)) return true;
        minX = Math.min(minX, point.x);
        maxX = Math.max(maxX, point.x);
        minY = Math.min(minY, point.y);
        maxY = Math.max(maxY, point.y);
      }
      const w = canvas.clientWidth;
      const h = canvas.clientHeight;
      return maxX >= 0 && minX <= w && maxY >= 0 && minY <= h;
    }

    function pointInViewport(point) {
      return point.x >= 0 && point.x <= canvas.clientWidth && point.y >= 0 && point.y <= canvas.clientHeight;
    }

    function isDrawableOverlayPoint(point) {
      return Number.isFinite(point.x) &&
        Number.isFinite(point.y) &&
        Math.abs(point.x) <= 100000 &&
        Math.abs(point.y) <= 100000;
    }

    function drawTarget(target, center, radius) {
      const p = projectPolar(target.rangeNm, target.bearingDegTrue, center, radius);
      const color = colorFor(target.category);
      const scale = Math.min(Math.max(snapshot.targetSymbolScale || 1, 0.6), 1.8);
      ctx.save();
      ctx.globalAlpha = target.isStale ? 0.45 : 1;
      ctx.strokeStyle = color;
      ctx.fillStyle = color;
      ctx.lineWidth = 1.5 * scale;
      drawTargetHeading(target, p, scale);
      if (target.category === 'Friend') {
        circle(p.x, p.y, 5 * scale, false);
      } else if (target.category === 'Enemy') {
        ctx.beginPath();
        ctx.moveTo(p.x - 5 * scale, p.y - 5 * scale);
        ctx.lineTo(p.x + 5 * scale, p.y + 5 * scale);
        ctx.moveTo(p.x - 5 * scale, p.y + 5 * scale);
        ctx.lineTo(p.x + 5 * scale, p.y - 5 * scale);
        ctx.stroke();
      } else if (target.category === 'Package') {
        ctx.beginPath();
        ctx.moveTo(p.x, p.y - 6 * scale);
        ctx.lineTo(p.x + 6 * scale, p.y);
        ctx.lineTo(p.x, p.y + 6 * scale);
        ctx.lineTo(p.x - 6 * scale, p.y);
        ctx.closePath();
        ctx.stroke();
      } else if (target.category === 'Support') {
        ctx.strokeRect(p.x - 4 * scale, p.y - 4 * scale, 8 * scale, 8 * scale);
      } else {
        circle(p.x, p.y, 2.5 * scale, true);
      }
      if (snapshot.interceptTargetId && target.id.toLowerCase() === snapshot.interceptTargetId.toLowerCase()) {
        ctx.strokeStyle = '#ffd25a';
        ctx.lineWidth = 1.4;
        ctx.strokeRect(p.x - 11 * scale, p.y - 11 * scale, 22 * scale, 22 * scale);
      }
      if (snapshot.labelMode !== 'Off') drawLabel(target, p);
      ctx.restore();
    }

    // The same as DrawTankerTracks on the desktop.
    function drawTankerTracks(center, radius) {
      if (!snapshot?.ownship) return;
      const project = at => projectGeo(at.latitudeDeg, at.longitudeDeg, center, radius, false);
      for (const track of snapshot.aar?.tracks || []) {
        if (!track.isOwn && !aarOpen) continue;
        const points = track.points.map(project);
        if (!points.length || !points.every(isDrawableOverlayPoint)) continue;
        ctx.save();
        ctx.strokeStyle = ctx.fillStyle = '#7dbeff';
        ctx.lineWidth = 1.6;
        ctx.setLineDash([]);
        ctx.beginPath();
        points.forEach((point, index) => index ? ctx.lineTo(point.x, point.y) : ctx.moveTo(point.x, point.y));
        ctx.closePath();
        ctx.stroke();
        ctx.beginPath();
        ctx.arc(points[0].x, points[0].y, 3.5, 0, Math.PI * 2);
        ctx.fill();
        const from = project(track.arrowFrom);
        const to = project(track.arrowTo);
        ctx.translate(from.x, from.y);
        ctx.rotate(Math.atan2(to.y - from.y, to.x - from.x));
        ctx.beginPath();
        ctx.moveTo(-4, -6);
        ctx.lineTo(6, 0);
        ctx.lineTo(-4, 6);
        ctx.stroke();
        ctx.restore();
        const label = project(track.labelAt);
        const labelWidth = Math.max(track.title.length, track.detail.length) * 6.6 + 8;
        ctx.fillStyle = 'rgba(5,16,20,0.82)';
        ctx.fillRect(label.x - labelWidth / 2, label.y - 17, labelWidth, 34);
        drawCenteredText(track.title, label.x, label.y - 8, '#7dbeff', 12, '700');
        drawCenteredText(track.detail, label.x, label.y + 8, '#7dbeff', 12, '700');
      }
    }

    // The same as DrawStationMarks on the desktop.
    function drawStationMarks(center, radius) {
      if (!snapshot?.ownship) return;
      for (const mark of snapshot.aar?.marks || []) {
        const at = projectGeo(mark.at.latitudeDeg, mark.at.longitudeDeg, center, radius, false);
        if (!(Math.hypot(at.x - center.x, at.y - center.y) <= radius)) continue;
        const direction = (mark.directionDeg - (snapshot.orientation === 'HeadingUp' ? snapshot.ownship.headingDeg : 0)) * Math.PI / 180;
        const x = at.x + Math.sin(direction) * 24;
        const y = at.y - Math.cos(direction) * 24;
        ctx.save();
        ctx.fillStyle = 'rgba(5,16,20,0.82)';
        ctx.strokeStyle = '#7dbeff';
        ctx.lineWidth = 1.6;
        ctx.setLineDash([]);
        ctx.fillRect(x - 8, y - 8, 16, 16);
        ctx.strokeRect(x - 8, y - 8, 16, 16);
        ctx.restore();
        drawCenteredText(mark.letter, x, y, '#7dbeff', 12, '700');
      }
    }

    function drawIntercept(center, radius) {
      if (!snapshot?.ownship || !snapshot.interceptTargetId) return;
      const target = snapshot.targets.find(item => item.id.toLowerCase() === snapshot.interceptTargetId.toLowerCase());
      if (!target || target.rangeNm > snapshot.rangeNm) return;

      const targetPoint = projectPolar(target.rangeNm, target.bearingDegTrue, center, radius);
      ctx.save();
      ctx.strokeStyle = '#ffd25a';
      ctx.fillStyle = '#ffd25a';
      ctx.lineWidth = 1.4;
      ctx.setLineDash([6, 4]);
      ctx.beginPath();
      ctx.moveTo(center.x, center.y);
      ctx.lineTo(targetPoint.x, targetPoint.y);
      ctx.stroke();
      ctx.setLineDash([]);

      const solution = calculateIntercept(target);
      if (solution.hasSolution) {
        const interceptPoint = projectGeo(solution.latitudeDeg, solution.longitudeDeg, center, radius, false);
        if (Number.isFinite(interceptPoint.x) && Number.isFinite(interceptPoint.y)) {
          ctx.globalAlpha = 0.75;
          ctx.beginPath();
          ctx.moveTo(targetPoint.x, targetPoint.y);
          ctx.lineTo(interceptPoint.x, interceptPoint.y);
          ctx.stroke();
          ctx.globalAlpha = 1;
          circle(interceptPoint.x, interceptPoint.y, 7, false);
          ctx.beginPath();
          ctx.moveTo(interceptPoint.x - 10, interceptPoint.y);
          ctx.lineTo(interceptPoint.x + 10, interceptPoint.y);
          ctx.moveTo(interceptPoint.x, interceptPoint.y - 10);
          ctx.lineTo(interceptPoint.x, interceptPoint.y + 10);
          ctx.stroke();
        }
      }

      drawInterceptReadout(target, solution, center);
      ctx.restore();
    }

    function calculateIntercept(target) {
      const ownSpeed = snapshot.ownship.speedKt || 0;
      const targetSpeed = target.speedKt || 0;
      const targetHeading = target.headingDeg || 0;
      if (ownSpeed <= 1 || target.rangeNm <= 0 || (target.headingDeg == null && targetSpeed > 1)) return { hasSolution: false };

      const bearingRad = target.bearingDegTrue * Math.PI / 180;
      const targetX = target.rangeNm * Math.sin(bearingRad);
      const targetY = target.rangeNm * Math.cos(bearingRad);
      const headingRad = targetHeading * Math.PI / 180;
      const targetVx = targetSpeed * Math.sin(headingRad);
      const targetVy = targetSpeed * Math.cos(headingRad);
      const a = targetVx * targetVx + targetVy * targetVy - ownSpeed * ownSpeed;
      const b = 2 * (targetX * targetVx + targetY * targetVy);
      const c = targetX * targetX + targetY * targetY;
      const t = solveInterceptTime(a, b, c);
      if (t == null) return { hasSolution: false };

      const interceptX = targetX + targetVx * t;
      const interceptY = targetY + targetVy * t;
      const interceptRange = Math.hypot(interceptX, interceptY);
      if (interceptRange <= 0.001) return { hasSolution: false };

      const headingDeg = normalize(Math.atan2(interceptX, interceptY) * 180 / Math.PI);
      const destination = destinationPoint(snapshot.ownship.latitudeDeg, snapshot.ownship.longitudeDeg, headingDeg, interceptRange);
      return {
        hasSolution: true,
        headingDeg,
        timeSeconds: t * 3600,
        latitudeDeg: destination.latitudeDeg,
        longitudeDeg: destination.longitudeDeg
      };
    }

    function solveInterceptTime(a, b, c) {
      const epsilon = 1e-9;
      if (Math.abs(a) < epsilon) {
        if (Math.abs(b) < epsilon) return null;
        const linear = -c / b;
        return linear > 0 ? linear : null;
      }
      const disc = b * b - 4 * a * c;
      if (disc < 0) return null;
      const root = Math.sqrt(disc);
      const candidates = [(-b - root) / (2 * a), (-b + root) / (2 * a)].filter(value => value > 0).sort((x, y) => x - y);
      return candidates.length ? candidates[0] : null;
    }

    function destinationPoint(latDeg, lonDeg, bearingDeg, distanceNm) {
      const earth = 3440.065;
      const ad = distanceNm / earth;
      const bearing = normalize(bearingDeg) * Math.PI / 180;
      const lat = latDeg * Math.PI / 180;
      const lon = lonDeg * Math.PI / 180;
      const destLat = Math.asin(Math.sin(lat) * Math.cos(ad) + Math.cos(lat) * Math.sin(ad) * Math.cos(bearing));
      const destLon = lon + Math.atan2(Math.sin(bearing) * Math.sin(ad) * Math.cos(lat), Math.cos(ad) - Math.sin(lat) * Math.sin(destLat));
      return {
        latitudeDeg: destLat * 180 / Math.PI,
        longitudeDeg: (((destLon * 180 / Math.PI) + 540) % 360) - 180
      };
    }

    function drawInterceptLabel(target, solution, x, y) {
      const altitude = target.relativeAltitudeFt >= 0 ? `+${Math.round(target.relativeAltitudeFt)}` : `${Math.round(target.relativeAltitudeFt)}`;
      const lines = [
        `INT ${target.displayName}`,
        `BRG ${formatDirection(target.bearingDegTrue)} RNG ${target.rangeNm.toFixed(1)}`,
        `ALT ${altitude} FT`,
        solution.hasSolution
          ? `HDG ${formatDirection(solution.headingDeg)} TTI ${formatInterceptTime(solution.timeSeconds)}`
          : 'NO INT'
      ];
      ctx.font = '12px Consolas, monospace';
      const width = Math.max(...lines.map(line => ctx.measureText(line).width)) + 8;
      const height = lines.length * 15 + 4;
      x = Math.max(2, Math.min(x, canvas.clientWidth - width - 2));
      y = Math.max(2, Math.min(y, canvas.clientHeight - height - 2));
      ctx.fillStyle = 'rgba(3,10,16,0.76)';
      ctx.strokeStyle = 'rgba(255,210,90,0.65)';
      ctx.lineWidth = 1;
      ctx.fillRect(x, y, width, height);
      ctx.strokeRect(x, y, width, height);
      lines.forEach((line, index) => {
        ctx.fillStyle = index === 0 ? '#ffe178' : line === 'NO INT' ? '#ff9090' : '#fff3c2';
        ctx.fillText(line, x + 4, y + 14 + index * 15);
      });
    }

    function formatInterceptTime(seconds) {
      const total = Math.max(0, Math.round(seconds));
      return `${Math.floor(total / 60).toString().padStart(2, '0')}:${(total % 60).toString().padStart(2, '0')}`;
    }

    function drawInterceptReadout(target, solution, center) {
      const text = solution.hasSolution
        ? `INT ${target.displayName} HDG ${formatDirection(solution.headingDeg)} TTI ${formatInterceptTime(solution.timeSeconds)}`
        : `INT ${target.displayName} NO INT`;
      drawTopReadout(text, center.x + 150, 10, solution.hasSolution ? '#ffe178' : '#ff9090');
    }

    function drawTargetHeading(target, p, scale) {
      if (target.headingDeg == null) return;
      const heading = snapshot.orientation === 'HeadingUp'
        ? normalize(target.headingDeg - snapshot.ownship.headingDeg)
        : normalize(target.headingDeg);
      const rad = heading * Math.PI / 180;
      ctx.beginPath();
      ctx.moveTo(p.x, p.y);
      ctx.lineTo(p.x + 12 * scale * Math.sin(rad), p.y - 12 * scale * Math.cos(rad));
      ctx.stroke();
    }

    function drawLabel(target, p) {
      const rel = target.relativeAltitudeFt >= 0 ? `+${Math.round(target.relativeAltitudeFt / 100)}` : `${Math.round(target.relativeAltitudeFt / 100)}`;
      const primary = `${target.displayName} ${target.rangeNm.toFixed(1)} ${rel}${target.isStale ? ' STALE' : ''}`;
      const lines = [primary];
      if (snapshot.labelMode === 'Full' && !target.isStale) {
        const heading = target.headingDeg == null ? '---' : formatDirection(target.headingDeg);
        const closure = target.closureKt == null ? 'C---' : `C${target.closureKt >= 0 ? '+' : ''}${Math.round(target.closureKt)}`;
        lines.push(`${heading} ${closure}`);
      }
      ctx.font = '14px Consolas, monospace';
      const width = Math.max(...lines.map(line => ctx.measureText(line).width)) + 8;
      const height = lines.length * 16 + 4;
      let x = p.x + 10;
      let y = p.y - 16;
      if (x + width > canvas.clientWidth) x = p.x - width - 10;
      if (y + height > canvas.clientHeight) y = canvas.clientHeight - height - 4;
      if (y < 4) y = 4;
      ctx.globalAlpha = 1;
      const labelBackgroundOpacity = Math.max(0, Math.min(snapshot.mapLabelBackgroundOpacity ?? 0.75, 1));
      ctx.fillStyle = `rgba(3,10,16,${0.72 * labelBackgroundOpacity})`;
      ctx.strokeStyle = `rgba(110,180,170,${0.45 * labelBackgroundOpacity})`;
      ctx.lineWidth = 1;
      if (labelBackgroundOpacity > 0.01) {
        ctx.fillRect(x, y, width, height);
        ctx.strokeRect(x, y, width, height);
      }
      ctx.fillStyle = '#bfffea';
      lines.forEach((line, index) => ctx.fillText(line, x + 4, y + 15 + index * 16));
      labelHitBoxes.push({ target, x, y, width, height });
      ctx.strokeStyle = 'rgba(120,210,200,0.45)';
      ctx.beginPath();
      ctx.moveTo(p.x, p.y);
      ctx.lineTo(Math.max(x, Math.min(p.x, x + width)), Math.max(y, Math.min(p.y, y + height)));
      ctx.stroke();
    }

    function projectPolar(rangeNm, bearingDeg, center, radius) {
      const used = snapshot.orientation === 'HeadingUp'
        ? normalize(bearingDeg - snapshot.ownship.headingDeg)
        : normalize(bearingDeg);
      const ratio = Math.min(rangeNm / Math.max(snapshot.rangeNm || 1, 1), 1);
      const rad = used * Math.PI / 180;
      return { x: center.x + ratio * radius * Math.sin(rad), y: center.y - ratio * radius * Math.cos(rad) };
    }

    function initMap() {
      if (!window.mapboxgl) {
        mapError = 'Map unavailable';
        return;
      }

      const token = (snapshot?.mapboxAccessToken || '').trim();
      const style = (snapshot?.mapboxStyleUrl || '').trim() || 'mapbox://styles/mapbox/outdoors-v12';
      if (!token) {
        if (map) {
          map.remove();
          map = null;
          mapReady = false;
        }
        mapError = 'Map unavailable';
        mapElement.style.opacity = '0';
        return;
      }

      if (token === currentMapboxToken && style === currentMapboxStyle && (mapError ? Date.now() < mapRetryAt : map)) {
        return;
      }

      if (map) {
        map.remove();
        map = null;
        mapReady = false;
      }

      currentMapboxToken = token;
      currentMapboxStyle = style;
      mapError = '';
      try {
        createMap(token, style);
      } catch (error) {
        // Without WebGL the map cannot start, but the traffic picture still works.
        map = null;
        reportMapError();
      }
    }

    function reportMapError() {
      mapError = 'Map unavailable';
      mapRetryAt = Date.now() + 30000;
    }

    function createMap(token, style) {
      mapboxgl.accessToken = token;
      map = new mapboxgl.Map({
        container: 'map',
        style,
        center: snapshot?.ownship ? [snapshot.ownship.longitudeDeg, snapshot.ownship.latitudeDeg] : [24.9633, 60.3172],
        zoom: 7,
        bearing: 0,
        pitch: 0,
        attributionControl: true,
        interactive: false
      });
      map.dragPan.disable();
      map.scrollZoom.disable();
      map.boxZoom.disable();
      map.dragRotate.disable();
      map.keyboard.disable();
      map.doubleClickZoom.disable();
      map.touchZoomRotate.disable();
      map.on('load', () => {
        mapReady = true;
        mapError = '';
        updateMap();
        draw();
      });
      map.on('error', () => {
        // One missing tile does not make a loaded map unusable.
        if (!mapReady) reportMapError();
      });
    }

    function updateMap() {
      initMap();
      const show = isMapShown();
      mapElement.style.opacity = show ? Math.max(0, Math.min(snapshot.mapOpacity ?? 0.65, 1)).toString() : '0';
      if (!show || !map) return;

      map.resize();
      moveMap();
    }

    function isMapShown() {
      return snapshot?.available && snapshot?.ownship && snapshot?.showMapLayer && mapReady;
    }

    function moveMap() {
      if (!isMapShown() || !map) return;
      map.jumpTo({
        center: [snapshot.ownship.longitudeDeg, snapshot.ownship.latitudeDeg],
        zoom: calculateZoom(),
        bearing: snapshot.orientation === 'HeadingUp' ? snapshot.ownship.headingDeg : 0,
        pitch: 0
      });
    }

    function calculateZoom() {
      const rect = mapElement.getBoundingClientRect();
      const radiusPixels = getScopeRadius(rect.width, rect.height);
      const rangeMeters = Math.max(1, snapshot.rangeNm) * metersPerNauticalMile;
      const metersPerPixel = rangeMeters / radiusPixels;
      const latitudeScale = Math.max(Math.cos(snapshot.ownship.latitudeDeg * Math.PI / 180.0), 0.05);
      const zoom = Math.log2(webMercatorMetersPerPixelAtEquator * latitudeScale / metersPerPixel);
      return Math.max(0, Math.min(18, zoom));
    }

    function projectGeo(lat, lon, center, radius, clamp) {
      const own = snapshot.ownship;
      const metersPerNm = 1852;
      const earth = 6378137;
      const ownMerc = merc(own.latitudeDeg, own.longitudeDeg, earth);
      const tgtMerc = merc(lat, lon, earth);
      const latScale = Math.max(Math.cos(own.latitudeDeg * Math.PI / 180), 0.05);
      let east = (tgtMerc.x - ownMerc.x) * radius * latScale / (Math.max(snapshot.rangeNm, 1) * metersPerNm);
      let north = (tgtMerc.y - ownMerc.y) * radius * latScale / (Math.max(snapshot.rangeNm, 1) * metersPerNm);
      if (snapshot.orientation === 'HeadingUp') {
        const rad = normalize(own.headingDeg) * Math.PI / 180;
        const rotatedEast = east * Math.cos(rad) - north * Math.sin(rad);
        const rotatedNorth = east * Math.sin(rad) + north * Math.cos(rad);
        east = rotatedEast;
        north = rotatedNorth;
      }
      if (clamp) {
        const length = Math.hypot(east, north);
        if (length > radius && length > 0) {
          east *= radius / length;
          north *= radius / length;
        }
      }
      return { x: center.x + east, y: center.y - north };
    }

    // The reverse of projectGeo, without its clamp.
    function unprojectGeo(x, y, center, radius) {
      const own = snapshot.ownship;
      const earth = 6378137;
      const ownMerc = merc(own.latitudeDeg, own.longitudeDeg, earth);
      const latScale = Math.max(Math.cos(own.latitudeDeg * Math.PI / 180), 0.05);
      const metersPerPixel = Math.max(snapshot.rangeNm, 1) * 1852 / (radius * latScale);
      const rad = snapshot.orientation === 'HeadingUp' ? own.headingDeg * Math.PI / 180 : 0;
      const right = x - center.x;
      const up = center.y - y;
      const east = right * Math.cos(rad) + up * Math.sin(rad);
      const north = up * Math.cos(rad) - right * Math.sin(rad);
      return {
        lat: Math.atan(Math.sinh((ownMerc.y + north * metersPerPixel) / earth)) * 180 / Math.PI,
        lon: normalize((ownMerc.x + east * metersPerPixel) / earth * 180 / Math.PI + 180) - 180
      };
    }

    function distanceFromOwnshipNm(lat, lon) {
      const own = snapshot.ownship;
      const rad = Math.PI / 180;
      const cos = Math.sin(own.latitudeDeg * rad) * Math.sin(lat * rad) +
        Math.cos(own.latitudeDeg * rad) * Math.cos(lat * rad) * Math.cos((lon - own.longitudeDeg) * rad);
      return 3440.065 * Math.acos(Math.min(1, cos));
    }

    function getScopeRadius(width, height) {
      return Math.max(12, Math.min(width, height) / 2 - 8);
    }

    function merc(lat, lon, earth) {
      const clamped = Math.max(-85.05112878, Math.min(85.05112878, lat));
      const latRad = clamped * Math.PI / 180;
      return {
        x: earth * lon * Math.PI / 180,
        y: earth * Math.log(Math.tan(Math.PI / 4 + latRad / 2))
      };
    }

    function findTargetAtPoint(x, y) {
      if (!snapshot?.targets?.length || !snapshot?.ownship) return null;
      for (let i = labelHitBoxes.length - 1; i >= 0; i--) {
        const box = labelHitBoxes[i];
        if (x >= box.x && x <= box.x + box.width && y >= box.y && y <= box.y + box.height) {
          return box.target;
        }
      }

      const center = { x: canvas.clientWidth / 2, y: canvas.clientHeight / 2 };
      const radius = getScopeRadius(canvas.clientWidth, canvas.clientHeight);
      const scale = Math.min(Math.max(snapshot.targetSymbolScale || 1, 0.6), 1.8);
      const hitRadius = 14 * scale;
      let best = null;
      for (const target of snapshot.targets) {
        if (target.rangeNm > snapshot.rangeNm) continue;
        const p = projectPolar(target.rangeNm, target.bearingDegTrue, center, radius);
        const distance = Math.hypot(p.x - x, p.y - y);
        if (distance <= hitRadius && (!best || distance < best.distance)) {
          best = { target, distance };
        }
      }

      return best?.target || null;
    }

    function updateBullseyeButton() {
      setToggle(fields.bullseyeBtn, bullseyeArmed || snapshot?.showBullseye, bullseyeArmed ? 'BE SEL' : 'BE');
      fields.bullseyeBtn.classList.toggle('selection-armed', bullseyeArmed);
    }

    function pickBullseye(x, y) {
      if (!snapshot?.available || !snapshot.ownship) return;
      const center = { x: canvas.clientWidth / 2, y: canvas.clientHeight / 2 };
      const at = unprojectGeo(x, y, center, getScopeRadius(canvas.clientWidth, canvas.clientHeight));
      // A bullseye outside the range is not drawn.
      if (distanceFromOwnshipNm(at.lat, at.lon) > snapshot.rangeNm) {
        showNotice('Tap inside the outer ring');
        return;
      }
      bullseyeArmed = false;
      updateBullseyeButton();
      sendCommand(`bullseye-set:${at.lat.toFixed(6)},${at.lon.toFixed(6)}`);
    }

    function handleCanvasClick(event) {
      const rect = canvas.getBoundingClientRect();
      if (bullseyeArmed) {
        event.preventDefault();
        pickBullseye(event.clientX - rect.left, event.clientY - rect.top);
        return;
      }
      if (!snapshot?.interceptSelectionArmed) return;
      const target = findTargetAtPoint(event.clientX - rect.left, event.clientY - rect.top);
      if (!target) return;
      event.preventDefault();
      sendCommand(`intercept-target:${target.id}`);
    }

    function handleButtonCommand(command) {
      if (command === 'bullseye' && !bullseyeArmed && !snapshot?.showBullseye) {
        bullseyeArmed = true;
        updateBullseyeButton();
        showNotice('Tap the map, or BE again to type');
        return;
      }
      if (command === 'intercept') {
        bullseyeArmed = false;
        updateBullseyeButton();
      }
      if (command === 'bullseye' && bullseyeArmed) {
        bullseyeArmed = false;
        updateBullseyeButton();
        notice.until = 0;
        const currentLat = snapshot?.bullseyeLatitudeDeg == null ? '' : snapshot.bullseyeLatitudeDeg.toFixed(6);
        const currentLon = snapshot?.bullseyeLongitudeDeg == null ? '' : snapshot.bullseyeLongitudeDeg.toFixed(6);
        const latitude = prompt('Bullseye latitude', currentLat || 'N60.3172');
        if (latitude == null) return;
        const longitude = prompt('Bullseye longitude', currentLon || 'E024.9633');
        if (longitude == null) return;
        sendCommand(`bullseye-set:${latitude},${longitude}`);
        return;
      }

      sendCommand(command);
    }

    function handleKeyboard(event) {
      if (!event.ctrlKey || event.altKey || event.metaKey || event.shiftKey) return;
      const key = event.key.toLowerCase();
      const command = key === 'h' ? 'settings' :
        key === 'd' ? 'declutter' :
        key === 't' ? 'pin' :
        key === 'k' ? 'kneepad' :
        key === 'pagedown' ? 'kneepad-next' :
        key === 'pageup' ? 'kneepad-prev' :
        null;
      if (!command) return;

      event.preventDefault();
      handleButtonCommand(command);
    }

    function colorFor(category) {
      if (category === 'Friend') return '#78dcff';
      if (category === 'Enemy') return '#ff5f5f';
      if (category === 'Package') return '#50f0aa';
      if (category === 'Support') return '#f0c864';
      return '#f0f5f4';
    }

    function circle(x, y, radius, fill) {
      ctx.beginPath();
      ctx.arc(x, y, radius, 0, Math.PI * 2);
      fill ? ctx.fill() : ctx.stroke();
    }

    function drawCenteredText(text, x, y, color, size, weight = '400') {
      ctx.save();
      ctx.font = `${weight} ${size}px Consolas, monospace`;
      ctx.fillStyle = color;
      ctx.textAlign = 'center';
      ctx.textBaseline = 'middle';
      ctx.fillText(text, x, y);
      ctx.restore();
    }

    function displayDirectionVariation() {
      return snapshot?.directionReferenceMode === 'Magnetic' &&
        Number.isFinite(snapshot?.ownship?.magneticVariationDeg)
          ? snapshot.ownship.magneticVariationDeg
          : 0;
    }

    function directionSuffix() {
      return snapshot?.directionReferenceMode === 'Magnetic' &&
        Number.isFinite(snapshot?.ownship?.magneticVariationDeg)
          ? 'M'
          : 'T';
    }

    function formatDirection(trueDirectionDeg) {
      const rounded = Math.round(normalize(trueDirectionDeg - displayDirectionVariation())) % 360;
      return `${rounded.toString().padStart(3, '0')}${directionSuffix()}`;
    }

    function normalize(deg) {
      return ((deg % 360) + 360) % 360;
    }

    window.addEventListener('resize', resize);
    // The map gets narrower and wider when the ATC list opens and closes.
    new ResizeObserver(resize).observe(canvas);
    window.addEventListener('keydown', handleKeyboard);
    canvas.addEventListener('click', handleCanvasClick);
    fullscreenBtn.addEventListener('click', toggleFullscreen);
    document.addEventListener('fullscreenchange', updateFullscreenButton);
    for (const button of document.querySelectorAll('[data-command]')) {
      button.addEventListener('click', () => handleButtonCommand(button.dataset.command));
    }
    for (const button of document.querySelectorAll('[data-aar]')) button.addEventListener('click', () => tapAar(button));
    for (const input of aarInputs) {
      input.addEventListener('input', () => input.dataset.typed = '1');
      input.addEventListener('keydown', event => { if (event.key === 'Enter') input.blur(); });
    }
    aarBtn.addEventListener('click', () => { aarOpen = aarPanel.hidden; showAar(); });
    setInterval(poll, 500);
    setInterval(() => {
      if (lastOkAt && Date.now() - lastOkAt > 2500) fields.message.textContent = 'Connection stale';
      updateAarConnection();
    }, 1000);
    initMap();
    updateFullscreenButton();
    resize();
    poll();
  </script>
</body>
</html>
""";
}
