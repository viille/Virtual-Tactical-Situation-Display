using System.Globalization;
using TacticalDisplay.App.Commands;
using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App.ViewModels;

/// <summary>Helps with a scramble that vFiAF has accepted: whether its target is still online, where it is, and the intercept guidance. It gives no alarm.</summary>
public sealed class QraViewModel : ViewModelBase
{
    private const int MaxShown = 3;
    /// <summary>For the positions on VATSIM. The list of vFiAF is read only once.</summary>
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(15);
    /// <summary>A scramble can stay in the list as accepted until its debrief is written.</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(2);
    /// <summary>How long the last positions count while the internet connection fails.</summary>
    private static readonly TimeSpan PositionMaxAge = TimeSpan.FromSeconds(60);

    private readonly TacticalDisplaySettings _settings;
    private readonly QraService _service;
    private readonly Func<OwnshipState?> _ownship;
    private readonly Func<string, TrafficContactState?> _findContact;
    private readonly Func<string?> _interceptTarget;
    private readonly Action<string> _intercept;
    private readonly CancellationToken _token;
    private readonly HashSet<long> _intercepted = [];
    /// <summary>Ends when the pilot turns it off, so that a late answer is not used after it is turned on again.</summary>
    private CancellationTokenSource? _session;
    private QraScramble? _interceptScramble;
    private string? _interceptId;
    private IReadOnlyList<QraScramble>? _scrambles;
    private IReadOnlyList<QraTargetPosition>? _positions;
    private DateTimeOffset _positionsAt;
    private DateTimeOffset _positionsRequestedAt;
    private bool _isLoadingScrambles;
    private bool _isLoadingPositions;
    private bool _hasFailed;
    private bool _hasPositionsFailed;
    private bool _isOn;
    private string _text = string.Empty;
    private bool _isCaution;

    /// <param name="ownship">Null when there is no live position of the own aircraft.</param>
    /// <param name="findContact">Finds an aircraft in the traffic of the simulator by its callsign.</param>
    public QraViewModel(TacticalDisplaySettings settings, QraService service, Func<OwnshipState?> ownship, Func<string, TrafficContactState?> findContact,
        Func<string?> interceptTarget, Action<string> intercept, CancellationToken token)
    {
        (_settings, _service, _ownship, _findContact, _interceptTarget, _intercept, _token) = (settings, service, ownship, findContact, interceptTarget, intercept, token);
        ToggleCommand = new RelayCommand(() => IsOn = !IsOn);
    }

    public RelayCommand ToggleCommand { get; }

    /// <summary>Not saved: a pilot turns it on for a scramble. Turning it on reads the list again, and nothing is downloaded while it is off.</summary>
    public bool IsOn
    {
        get => _isOn;
        private set
        {
            _session?.Cancel();
            _session?.Dispose();
            _session = value ? CancellationTokenSource.CreateLinkedTokenSource(_token) : null;
            _isLoadingScrambles = _isLoadingPositions = false;
            _scrambles = null;
            _positions = null;
            _hasFailed = _hasPositionsFailed = false;
            _positionsRequestedAt = DateTimeOffset.MinValue;
            _intercepted.Clear();
            (_interceptScramble, _interceptId) = (null, null);
            SetField(ref _isOn, value);
            Update(isLive: true, DateTimeOffset.UtcNow);
        }
    }

    /// <summary>Empty while it is off.</summary>
    public string Text { get => _text; private set => SetField(ref _text, value); }
    /// <summary>A target is offline, or something could not be read.</summary>
    public bool IsCaution { get => _isCaution; private set => SetField(ref _isCaution, value); }

    /// <summary>Once a second.</summary>
    /// <param name="isLive">False during a replay.</param>
    public void Update(bool isLive, DateTimeOffset now)
    {
        if (_session is not { } session || !isLive)
        {
            IsCaution = false;
            Text = IsOn ? "QRA: NOT SHOWN IN A REPLAY" : string.Empty;
            return;
        }

        if (_scrambles is not { } loaded)
        {
            if (!_hasFailed && !_isLoadingScrambles) _ = LoadScramblesAsync(session);
            IsCaution = _hasFailed;
            Text = _hasFailed ? "QRA: LIST NOT AVAILABLE - TURN QRA OFF AND ON" : "QRA: LOADING";
            return;
        }

        // The list is read only once, so a scramble also gets too old while it is shown.
        var scrambles = loaded.Where(scramble => now - scramble.CreatedAt < MaxAge).ToArray();
        if (scrambles.Length > 0 && !_isLoadingPositions && (now - _positionsRequestedAt).Duration() >= RefreshInterval) _ = LoadPositionsAsync(session, scrambles, now);
        var positions = now - _positionsAt <= PositionMaxAge ? _positions : null;
        // With several, only the pilot knows which one is theirs.
        if (loaded.Count == 1 && scrambles is [var only]) Intercept(only);
        var lines = scrambles.Take(MaxShown).Select(scramble => Describe(scramble, positions)).ToArray();
        IsCaution = lines.Any(line => line.IsCaution);
        Text = lines.Length == 0 ? "QRA: NO ACCEPTED SCRAMBLE" : string.Join("\n", lines.Select(line => line.Text));
    }

    /// <summary>Chooses the target once. The pilot can choose another one or none, and that choice stays.</summary>
    private void Intercept(QraScramble scramble)
    {
        if (_ownship() is null || _findContact(scramble.Callsign) is not { } contact) return;
        var chosen = _interceptTarget();
        // The simulator can give the aircraft a new number when it comes back into range.
        var isRenumbered = _interceptId is not null && chosen == _interceptId && scramble.Id == _interceptScramble?.Id && contact.Id != chosen;
        if (!isRenumbered && (!string.IsNullOrWhiteSpace(chosen) || !_intercepted.Add(scramble.Id))) return;
        (_interceptScramble, _interceptId) = (scramble, contact.Id);
        _intercept(contact.Id);
    }

    private (string Text, bool IsCaution) Describe(QraScramble scramble, IReadOnlyList<QraTargetPosition>? positions)
    {
        var name = $"QRA {scramble.Callsign} {scramble.AircraftType}".TrimEnd();
        var place = _findContact(scramble.Callsign) is { } contact
            ? new QraTargetPosition(scramble.Callsign, contact.LatitudeDeg, contact.LongitudeDeg, contact.AltitudeFt)
            : positions?.FirstOrDefault(position => position.Callsign == scramble.Callsign);
        if (place is null)
            return positions is not null ? ($"{name}  OFFLINE", true) :
                _hasPositionsFailed || _positions is not null ? ($"{name}  NO VATSIM DATA", true) : ($"{name}  LOADING", false);

        var altitude = string.Create(CultureInfo.InvariantCulture, $"{System.Math.Round(place.AltitudeFt / 100) * 100:0} FT");
        if (_ownship() is not { } own) return ($"{name}  ONLINE  {altitude}", false);
        var variation = _settings.DirectionReferenceMode == DirectionReferenceMode.Magnetic ? own.MagneticVariationDeg : null;
        var bearing = (int)System.Math.Round(GeoMath.NormalizeDegrees(
            GeoMath.InitialBearingDeg(own.LatitudeDeg, own.LongitudeDeg, place.LatitudeDeg, place.LongitudeDeg) - (variation ?? 0))) % 360;
        var distance = GeoMath.DistanceNm(own.LatitudeDeg, own.LongitudeDeg, place.LatitudeDeg, place.LongitudeDeg);
        return (string.Create(CultureInfo.InvariantCulture, $"{name}  ONLINE  {bearing:000}{(variation is null ? "T" : "M")}  {distance:0} NM  {altitude}"), false);
    }

    /// <summary>One query to vFiAF each time the pilot turns it on.</summary>
    private async Task LoadScramblesAsync(CancellationTokenSource session)
    {
        _isLoadingScrambles = true;
        var token = session.Token;
        try
        {
            var scrambles = await Task.Run(() => _service.LoadAcceptedAsync(token), token);
            if (session == _session) _scrambles = scrambles.Where(scramble => DateTimeOffset.UtcNow - scramble.CreatedAt < MaxAge).ToArray();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (session == _session) _hasFailed = true;
            DataSourceDebugLog.Info("QRA", $"Scrambles unavailable | {ex.Message}");
        }
        finally
        {
            if (session == _session) _isLoadingScrambles = false;
        }
    }

    private async Task LoadPositionsAsync(CancellationTokenSource session, IReadOnlyList<QraScramble> scrambles, DateTimeOffset now)
    {
        var token = session.Token;
        _isLoadingPositions = true;
        _positionsRequestedAt = now;
        try
        {
            var url = _settings.VatsimDataFeedUrl;
            var callsigns = scrambles.Select(scramble => scramble.Callsign).ToArray();
            var positions = await Task.Run(() => _service.LoadPositionsAsync(url, callsigns, token), token);
            if (session == _session) (_positions, _positionsAt) = (positions, now);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (session == _session) _hasPositionsFailed = true;
            DataSourceDebugLog.Info("QRA", $"Target positions unavailable | {ex.Message}");
        }
        finally
        {
            if (session == _session) _isLoadingPositions = false;
        }
    }
}
