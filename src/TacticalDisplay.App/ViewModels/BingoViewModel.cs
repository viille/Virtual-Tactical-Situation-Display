using System.Globalization;
using TacticalDisplay.App.Commands;
using TacticalDisplay.App.Data;
using TacticalDisplay.App.Services;
using TacticalDisplay.App.TacticalLink;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.ViewModels;

/// <param name="Name">The name of an airport, or the participant ID of a tanker.</param>
public sealed record BingoDestination(string Id, string Name, string Detail, bool IsTanker, AirspaceCoordinate? Location);

/// <summary>Bingo fuel for a chosen airport or tanker. The choice is for one flight, so it is not saved.</summary>
public sealed class BingoViewModel : ViewModelBase
{
    private const double PoundsPerKg = 2.2046226218;
    private const double DefaultReserve = 0.1;
    private const double NearNm = 10;
    private const double FlyingKt = 60;
    private static readonly TimeSpan OldestFuel = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromSeconds(1);

    private readonly TacticalDisplaySettings _settings;
    private readonly Func<OwnshipState?> _ownship;
    private readonly Func<AarFuelReading?> _fuel;
    private readonly AarViewModel _aar;
    private readonly Func<CancellationToken, Task<AtcSectorCatalog>> _airportData;
    private readonly Action _save;
    private readonly CancellationToken _token;
    private readonly FuelUseMeter _use = new();
    private readonly BingoMonitor _monitor = new();
    private AtcSectorCatalog? _catalog;
    private DateTimeOffset _updatedAt = DateTimeOffset.MinValue;
    private double? _capacityKg;
    private bool _isOpen;
    private string _airportCode = string.Empty;
    private string _reserveText = string.Empty;
    private string _message = string.Empty;
    private IReadOnlyList<BingoDestination> _airports = [];
    private IReadOnlyList<BingoDestination> _tankers = [];
    private BingoDestination? _destination;

    public BingoViewModel(TacticalDisplaySettings settings, Func<OwnshipState?> ownship, Func<AarFuelReading?> fuel, AarViewModel aar,
        Func<CancellationToken, Task<AtcSectorCatalog>> airportData, Action save, CancellationToken token)
    {
        (_settings, _ownship, _fuel, _aar, _airportData, _save, _token) = (settings, ownship, fuel, aar, airportData, save, token);
        ChooseAirportCommand = new RelayCommand(() => _ = ChooseAirportAsync());
        ClearCommand = new RelayCommand(() => Choose(null));
        KilogramsCommand = new RelayCommand(() => SetUnit("KG"));
        PoundsCommand = new RelayCommand(() => SetUnit("LB"));
    }

    public RelayCommand ChooseAirportCommand { get; }
    public RelayCommand ClearCommand { get; }
    public RelayCommand KilogramsCommand { get; }
    public RelayCommand PoundsCommand { get; }

    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            SetField(ref _isOpen, value);
            if (value) _ = ShowDestinationsAsync();
        }
    }

    public string AirportCode { get => _airportCode; set => SetField(ref _airportCode, value); }
    public string Message { get => _message; private set => SetField(ref _message, value); }
    public IReadOnlyList<BingoDestination> Airports { get => _airports; private set => SetField(ref _airports, value); }
    public IReadOnlyList<BingoDestination> Tankers { get => _tankers; private set { SetField(ref _tankers, value); Raise(nameof(HasTankers)); } }
    public bool HasTankers => _tankers.Count > 0;

    /// <summary>For the lists: picking a row chooses the destination.</summary>
    public BingoDestination? Picked { get => null; set { if (value is not null) Choose(value); Raise(); } }

    public bool HasDestination => _destination is not null;
    public string DestinationText => _destination is null ? "None chosen" : _destination.IsTanker ? _destination.Id : $"{_destination.Id}  {_destination.Name}".TrimEnd();
    public bool UsesPounds => Unit == "LB";
    public bool UsesKilograms => !UsesPounds;
    public string ReserveHint => !string.IsNullOrWhiteSpace(_reserveText) && _settings.BingoReserveKg is null ? "Enter a number, such as 1500. Until then, 10% of the tanks is used." : $"What you want to have left on arrival. Empty: 10% of the tanks{(_capacityKg is { } capacity ? $", {Amount(capacity * DefaultReserve)}" : string.Empty)}.";

    public string ReserveText
    {
        get => _reserveText;
        set
        {
            SetField(ref _reserveText, value);
            // Remembered with the tanks, because another aircraft needs another reserve.
            _settings.BingoReserveKg = FuelAmount.TryParse(value, out var amount) && amount is > 0 and < 1_000_000
                ? UsesPounds ? amount / PoundsPerKg : amount : null;
            _settings.BingoReserveCapacityKg = _capacityKg;
            Raise(nameof(ReserveHint));
            _updatedAt = DateTimeOffset.MinValue;
            _save();
        }
    }

    /// <summary>Two lines for the scope and the tablet. Empty without a destination.</summary>
    public string Readout { get; private set; } = string.Empty;
    public BingoLevel Level { get; private set; }
    public bool IsCaution => Level is BingoLevel.Soon or BingoLevel.Bingo;
    public bool IsWarning => Level == BingoLevel.OutOfReach;
    /// <summary>The message for the warning bar, or empty.</summary>
    public string AlertText { get; private set; } = string.Empty;

    private string Unit => string.Equals(_settings.AarFuelUnit, "LB", StringComparison.OrdinalIgnoreCase) ? "LB" : "KG";

    public void Acknowledge()
    {
        _monitor.Acknowledge();
        AlertText = string.Empty;
    }

    public void TurnOff()
    {
        IsOpen = false;
        Choose(null);
    }

    /// <summary>Another simulator or flight.</summary>
    public void Reset()
    {
        _use.Reset();
        _monitor.Reset();
        _capacityKg = null;
        _updatedAt = DateTimeOffset.MinValue;
        AlertText = string.Empty;
    }

    /// <returns>The call to play now, or null.</returns>
    public AlertSound? Update(DateTimeOffset now)
    {
        if (now - _updatedAt < UpdateInterval) return null;
        _updatedAt = now;
        var own = _ownship();
        var fuel = _fuel() is { } reading && now - reading.SampledAtUtc < OldestFuel ? reading : null;
        if (own is not null && fuel is not null)
        {
            // Measured from the start of the flight, so that the result is there when a destination is chosen.
            _use.Update(fuel.CurrentFuelKg, fuel.CapacityKg, own.LatitudeDeg, own.LongitudeDeg, _aar.IsFuelMoving, now);
            SetCapacity(fuel.CapacityKg);
        }

        if (IsOpen) UpdateTankers();
        var sound = Describe(own, fuel, now);
        Raise(nameof(Readout));
        Raise(nameof(IsCaution));
        Raise(nameof(IsWarning));
        return sound;
    }

    private AlertSound? Describe(OwnshipState? own, AarFuelReading? fuel, DateTimeOffset now)
    {
        Level = BingoLevel.Enough;
        AlertText = string.Empty;
        if (_destination is not { } destination)
        {
            Readout = string.Empty;
            return null;
        }

        if (own is null)
        {
            Readout = $"BINGO {destination.Id}\nNO POSITION";
            return null;
        }

        double distance, bearing, way;
        if (destination.Location is { } airport)
        {
            distance = way = GeoMath.DistanceNm(own.LatitudeDeg, own.LongitudeDeg, airport.LatitudeDeg, airport.LongitudeDeg);
            bearing = GeoMath.InitialBearingDeg(own.LatitudeDeg, own.LongitudeDeg, airport.LatitudeDeg, airport.LongitudeDeg);
        }
        else
        {
            if (_aar.FindWayToTanker(destination.Name, now) is not { } tanker)
            {
                Level = BingoLevel.Soon;
                Readout = $"BINGO {destination.Id}\nTANKER POSITION LOST";
                return null;
            }

            (distance, bearing) = (tanker.DistanceNm, tanker.CourseDeg);
            if (tanker.WayNm is not { } toTanker)
            {
                Level = BingoLevel.Soon;
                Readout = $"BINGO {destination.Id}\nTANKER IS FASTER THAN YOU";
                return null;
            }

            way = toTanker;
        }

        var where = $"{destination.Id} {Direction(bearing, own)} {distance:0} NM";
        if (fuel is null)
        {
            Readout = $"NO FUEL DATA\n{where}";
            return null;
        }

        if (_use.KgPerNm is not { } use)
        {
            Readout = $"BINGO: MEASURING FUEL USE\n{where}";
            return null;
        }

        var bingo = BingoFuel.Calculate(fuel.CurrentFuelKg, FindReserve(fuel.CapacityKg), use, way, own.SpeedKt ?? 0);
        var isOnTheWay = System.Math.Abs(GeoMath.SignedRelativeBearingDeg(own.GroundTrackDeg ?? own.HeadingDeg, bearing)) < 25;
        var status = _monitor.Update(bingo, isOnTheWay, distance < NearNm || (own.SpeedKt ?? 0) < FlyingKt || _aar.IsFuelMoving, now);
        Level = status.Level;
        var action = status.Level switch
        {
            BingoLevel.OutOfReach => "OUT OF REACH",
            BingoLevel.Bingo => isOnTheWay ? "ON THE WAY" : "LEAVE NOW",
            _ when bingo.TimeLeft >= TimeSpan.FromHours(10) => "LEAVE IN 10 H+",
            _ => $"LEAVE IN {(int)bingo.TimeLeft.TotalHours}:{bingo.TimeLeft.Minutes:00}"
        };
        Readout = string.Create(CultureInfo.InvariantCulture, $"BINGO {Rounded(bingo.BingoKg)}  FUEL {Amount(fuel.CurrentFuelKg)}\n{where}  {action}");
        if (status.IsShown)
            AlertText = status.Level switch
            {
                BingoLevel.OutOfReach => $"{destination.Id} OUT OF REACH - FUEL",
                BingoLevel.Bingo => $"BINGO - {where}",
                _ => $"BINGO IN {System.Math.Ceiling(bingo.TimeLeft.TotalMinutes):0} MIN"
            };
        return !status.Sounds ? null : status.Level == BingoLevel.Soon ? AlertSound.BingoSoon : AlertSound.Bingo;
    }

    private async Task ShowDestinationsAsync()
    {
        UpdateTankers();
        if (await LoadAirportsAsync() is not { } catalog || _ownship() is not { } own) return;
        Airports = catalog.FindNearestAirports(own.LatitudeDeg, own.LongitudeDeg, 8)
            .Select(airport => ToDestination(airport, own)).ToArray();
    }

    internal async Task ChooseAirportAsync()
    {
        var code = AirportCode.Trim().ToUpperInvariant();
        if (code.Length == 0)
        {
            Message = "Type the code of the airport, for example EFHK.";
            return;
        }

        if (await LoadAirportsAsync() is not { } catalog) return;
        if (catalog.FindAirport(code) is not { } airport)
        {
            Message = $"{code} was not found.";
            return;
        }

        AirportCode = string.Empty;
        Choose(ToDestination(airport, _ownship()));
    }

    private async Task<AtcSectorCatalog?> LoadAirportsAsync()
    {
        if (_catalog is not null) return _catalog;
        Message = "Loading airports...";
        try
        {
            _catalog = await Task.Run(() => _airportData(_token), _token);
            Message = string.Empty;
            return _catalog;
        }
        catch (Exception ex)
        {
            DataSourceDebugLog.Info("Bingo", $"Airports unavailable | {ex.Message}");
            Message = "The airports could not be loaded. Check the internet connection.";
            return null;
        }
    }

    private void Choose(BingoDestination? destination)
    {
        _destination = destination;
        _monitor.Reset();
        _updatedAt = DateTimeOffset.MinValue;
        Message = string.Empty;
        Raise(nameof(HasDestination));
        Raise(nameof(DestinationText));
        // Heard at the next update if it is due.
        if (destination is not null) IsOpen = false;
    }

    private void UpdateTankers()
    {
        var tankers = _aar.AvailableAarTankers.Select(tanker => new BingoDestination(tanker.Callsign, tanker.ParticipantId, tanker.AircraftType, true, null)).ToArray();
        if (!tankers.SequenceEqual(_tankers)) Tankers = tankers;
    }

    private BingoDestination ToDestination(Airport airport, OwnshipState? own) => new(airport.Id, airport.Name, own is null ? string.Empty :
        $"{Direction(GeoMath.InitialBearingDeg(own.LatitudeDeg, own.LongitudeDeg, airport.Location.LatitudeDeg, airport.Location.LongitudeDeg), own)} " +
        $"{GeoMath.DistanceNm(own.LatitudeDeg, own.LongitudeDeg, airport.Location.LatitudeDeg, airport.Location.LongitudeDeg):0} NM", false, airport.Location);

    private void SetCapacity(double capacityKg)
    {
        if (_capacityKg is { } known && System.Math.Abs(known - capacityKg) < 1) return;
        _capacityKg = capacityKg;
        ShowReserve();
    }

    private double FindReserve(double capacityKg) => SavedReserve(capacityKg) ?? capacityKg * DefaultReserve;

    private double? SavedReserve(double capacityKg) =>
        _settings.BingoReserveKg is { } reserve && double.IsFinite(reserve) && reserve > 0 &&
        // Set before the first fuel reading, it is for the aircraft that is flown now.
        (_settings.BingoReserveCapacityKg is not { } tanks || System.Math.Abs(tanks - capacityKg) < capacityKg * 0.1) ? reserve : null;

    private void SetUnit(string unit)
    {
        _aar.AarFuelUnit = unit;
        _save();
        ShowReserve();
        _updatedAt = DateTimeOffset.MinValue;
    }

    private void ShowReserve()
    {
        _reserveText = _capacityKg is { } capacity && SavedReserve(capacity) is { } reserve ? InUnit(reserve).ToString("0", CultureInfo.InvariantCulture) : string.Empty;
        foreach (var name in (string[])[nameof(ReserveText), nameof(ReserveHint), nameof(UsesPounds), nameof(UsesKilograms)]) Raise(name);
    }

    private double InUnit(double kg) => UsesPounds ? kg * PoundsPerKg : kg;
    private string Rounded(double kg) => (System.Math.Ceiling(InUnit(kg) / 10) * 10).ToString("0", CultureInfo.InvariantCulture);
    private string Amount(double kg) => $"{(System.Math.Floor(InUnit(kg) / 10) * 10).ToString("0", CultureInfo.InvariantCulture)} {Unit}";

    private string Direction(double trueDeg, OwnshipState own)
    {
        var variation = _settings.DirectionReferenceMode == DirectionReferenceMode.Magnetic ? own.MagneticVariationDeg : null;
        return $"{(int)System.Math.Round(GeoMath.NormalizeDegrees(trueDeg - (variation ?? 0))) % 360:000}{(variation is null ? "T" : "M")}";
    }
}
