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
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(15);
    /// <summary>A scramble can stay in the list as accepted until its debrief is written.</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(2);
    /// <summary>How long the last answers count while the internet connection fails.</summary>
    private static readonly TimeSpan DataMaxAge = TimeSpan.FromSeconds(60);

    private readonly TacticalDisplaySettings _settings;
    private readonly QraService _service;
    private readonly Func<OwnshipState?> _ownship;
    private readonly Func<string, TrafficContactState?> _findContact;
    private readonly Func<string?> _interceptTarget;
    private readonly Action<string> _intercept;
    private readonly CancellationToken _token;
    private readonly HashSet<long> _intercepted = [];
    private QraScramble? _interceptScramble;
    private string? _interceptId;
    private Answer? _answer;
    private DateTimeOffset _requestedAt;
    private bool _isLoading;
    private bool _hasFailed;
    private bool _isOn;
    private string _text = string.Empty;
    private bool _isCaution;

    /// <param name="Positions">Null when VATSIM did not answer.</param>
    private sealed record Answer(DateTimeOffset At, IReadOnlyList<QraScramble> Scrambles, IReadOnlyList<QraTargetPosition>? Positions);

    /// <param name="ownship">Null when there is no live position of the own aircraft.</param>
    /// <param name="findContact">Finds an aircraft in the traffic of the simulator by its callsign.</param>
    public QraViewModel(TacticalDisplaySettings settings, QraService service, Func<OwnshipState?> ownship, Func<string, TrafficContactState?> findContact,
        Func<string?> interceptTarget, Action<string> intercept, CancellationToken token)
    {
        (_settings, _service, _ownship, _findContact, _interceptTarget, _intercept, _token) = (settings, service, ownship, findContact, interceptTarget, intercept, token);
        ToggleCommand = new RelayCommand(() => IsOn = !IsOn);
    }

    public RelayCommand ToggleCommand { get; }

    /// <summary>Not saved: a pilot turns it on for a scramble. Nothing is downloaded while it is off.</summary>
    public bool IsOn
    {
        get => _isOn;
        private set
        {
            _answer = null;
            _hasFailed = false;
            _requestedAt = DateTimeOffset.MinValue;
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
        if (!IsOn || !isLive)
        {
            IsCaution = false;
            Text = IsOn ? "QRA: NOT SHOWN IN A REPLAY" : string.Empty;
            return;
        }

        if (!_isLoading && (now - _requestedAt).Duration() >= RefreshInterval) _ = LoadAsync(now);
        if (_answer is not { } answer || now - answer.At > DataMaxAge)
        {
            IsCaution = _hasFailed;
            Text = _hasFailed ? "QRA: LIST NOT AVAILABLE" : "QRA: LOADING";
            return;
        }

        var scrambles = answer.Scrambles.Where(scramble => now - scramble.CreatedAt < MaxAge).ToArray();
        // With several, only the pilot knows which one is theirs.
        if (scrambles is [var only]) Intercept(only);
        var lines = scrambles.Take(MaxShown).Select(scramble => Describe(scramble, answer.Positions)).ToArray();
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
        if (place is null) return positions is null ? ($"{name}  NO VATSIM DATA", true) : ($"{name}  OFFLINE", true);

        var altitude = string.Create(CultureInfo.InvariantCulture, $"{System.Math.Round(place.AltitudeFt / 100) * 100:0} FT");
        if (_ownship() is not { } own) return ($"{name}  ONLINE  {altitude}", false);
        var variation = _settings.DirectionReferenceMode == DirectionReferenceMode.Magnetic ? own.MagneticVariationDeg : null;
        var bearing = (int)System.Math.Round(GeoMath.NormalizeDegrees(
            GeoMath.InitialBearingDeg(own.LatitudeDeg, own.LongitudeDeg, place.LatitudeDeg, place.LongitudeDeg) - (variation ?? 0))) % 360;
        var distance = GeoMath.DistanceNm(own.LatitudeDeg, own.LongitudeDeg, place.LatitudeDeg, place.LongitudeDeg);
        return (string.Create(CultureInfo.InvariantCulture, $"{name}  ONLINE  {bearing:000}{(variation is null ? "T" : "M")}  {distance:0} NM  {altitude}"), false);
    }

    private async Task LoadAsync(DateTimeOffset now)
    {
        _isLoading = true;
        _requestedAt = now;
        try
        {
            var url = _settings.VatsimDataFeedUrl;
            var answer = await Task.Run(() => FetchAsync(url, now), _token);
            if (!IsOn) return;
            _answer = answer;
            _hasFailed = false;
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _hasFailed = true;
            DataSourceDebugLog.Info("QRA", $"Scrambles unavailable | {ex.Message}");
        }
        finally
        {
            _isLoading = false;
        }
    }

    private async Task<Answer> FetchAsync(string url, DateTimeOffset now)
    {
        var scrambles = await _service.LoadAcceptedAsync(_token).ConfigureAwait(false);
        if (scrambles.Count == 0) return new Answer(now, scrambles, []);
        try
        {
            return new Answer(now, scrambles, await _service.LoadPositionsAsync(url, scrambles.Select(scramble => scramble.Callsign).ToArray(), _token).ConfigureAwait(false));
        }
        catch (Exception ex) when (!_token.IsCancellationRequested)
        {
            DataSourceDebugLog.Info("QRA", $"Target positions unavailable | {ex.Message}");
            return new Answer(now, scrambles, null);
        }
    }
}
