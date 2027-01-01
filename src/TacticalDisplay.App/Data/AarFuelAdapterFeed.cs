using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.Data;

public sealed class AarFuelAdapterFeed : ITrafficDataFeed, IAarPoseSource, IAarFuelAdapter, IAarBridgeRuntimeStatusSource, IOwnFuelSource, IFuelLinkSource
{
    private readonly ITrafficDataFeed _inner;
    private readonly IAarFuelAdapter _adapter;
    private CancellationTokenSource _bridgeMonitorCts = new();
    private Task? _bridgeMonitorTask;
    private volatile bool _aircraftChanged;

    public AarFuelAdapterFeed(ITrafficDataFeed inner, IAarFuelAdapter adapter)
    {
        _inner = inner;
        _adapter = adapter;
        _inner.SnapshotReceived += OnSnapshotReceived;
        _inner.ConnectionChanged += OnConnectionChanged;
        _adapter.FuelSampled += OnFuelSampled;
        if (_adapter is MsfsAarFuelAdapter msfsAdapter) msfsAdapter.RuntimeStateChanged += OnBridgeRuntimeStateChanged;
        if (_inner is IAarPoseSource poseSource) poseSource.AarPoseSampled += OnAarPoseSampled;
        if (_inner is SimConnectTrafficFeed simConnectFeed) simConnectFeed.AircraftLoaded += OnAircraftLoaded;
    }

    public event EventHandler<TrafficSnapshot>? SnapshotReceived;
    public event EventHandler<bool>? ConnectionChanged;
    public event EventHandler<TacticalDisplay.Core.Models.OwnshipState>? AarPoseSampled;
    public event EventHandler<AarFuelReading>? FuelSampled;
    public event EventHandler<AarBridgeRuntimeState>? BridgeRuntimeStateChanged;
    public AarBridgeRuntimeState? BridgeRuntimeState => (_adapter as MsfsAarFuelAdapter)?.RuntimeState;
    public string? BridgeVersion => (_adapter as MsfsAarFuelAdapter)?.BridgeVersion;
    public string? BridgeDiagnostic => (_adapter as MsfsAarFuelAdapter)?.Diagnostic;
    public bool AarSamplingEnabled
    {
        get => _inner is IAarPoseSource poseSource && poseSource.AarSamplingEnabled;
        set { if (_inner is IAarPoseSource poseSource) poseSource.AarSamplingEnabled = value; }
    }
    public bool IsConnected => _inner.IsConnected;
    public bool IsAvailable => _adapter.IsAvailable;
    public bool CanReadFuel => _adapter.CanReadFuel;
    public bool CanWriteFuel => _adapter.CanWriteFuel;

    public AarFuelReading? ReadFuel() => _adapter.ReadFuel();
    public AarFuelReading? ReadOwnFuel() => _inner is IAarFuelAdapter inner ? inner.ReadFuel() : _adapter.ReadFuel();
    public Task<AarFuelApplyResult> ApplyFuelDeltaKgAsync(double deltaKg, CancellationToken cancellationToken) => _adapter.ApplyFuelDeltaKgAsync(deltaKg, cancellationToken);
    public async Task<IReadOnlyList<FuelLinkStep>> CheckFuelLinkAsync(CancellationToken cancellationToken)
    {
        if (_adapter is MsfsAarFuelAdapter msfs) return await msfs.CheckAsync(cancellationToken).ConfigureAwait(false);
        const string simulator = "Simulator", fuel = "Fuel in the aircraft";
        if (!_inner.IsConnected) return [new(simulator, false, "It is not connected. Start it and load an aircraft."), FuelLinkStep.NotChecked(fuel)];
        var reading = _adapter.ReadFuel();
        var amount = reading is null ? null : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{reading.CurrentFuelKg:0} of {reading.CapacityKg:0} kg");
        return [new(simulator, true, "Connected."), reading is null ? new(fuel, false, "It cannot be read.") :
            _adapter.CanWriteFuel ? new(fuel, true, $"{amount}. Ready to be changed; the check has not changed it.") :
            new(fuel, false, $"{amount}, but it cannot be changed in this aircraft.")];
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _inner.StartAsync(cancellationToken).ConfigureAwait(false);
        if (_adapter is MsfsAarFuelAdapter msfsAdapter && _bridgeMonitorTask is null)
        {
            if (_bridgeMonitorCts.IsCancellationRequested)
            {
                _bridgeMonitorCts.Dispose();
                _bridgeMonitorCts = new CancellationTokenSource();
            }
            var monitorToken = _bridgeMonitorCts.Token;
            _bridgeMonitorTask = Task.Run(() => MonitorBridgeAsync(msfsAdapter, monitorToken), CancellationToken.None);
        }
    }

    public async Task StopAsync()
    {
        _bridgeMonitorCts.Cancel();
        if (_bridgeMonitorTask is not null)
        {
            try { await _bridgeMonitorTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            _bridgeMonitorTask = null;
        }
        _bridgeMonitorCts.Dispose();
        _bridgeMonitorCts = new CancellationTokenSource();
        if (_adapter is MsfsAarFuelAdapter msfsAdapter) msfsAdapter.MarkSimulatorDisconnected();
        await _inner.StopAsync().ConfigureAwait(false);
    }

    private void OnSnapshotReceived(object? sender, TrafficSnapshot snapshot) => SnapshotReceived?.Invoke(this, snapshot);
    private void OnConnectionChanged(object? sender, bool connected)
    {
        if (!connected && _adapter is MsfsAarFuelAdapter msfsAdapter) msfsAdapter.MarkSimulatorDisconnected();
        ConnectionChanged?.Invoke(this, connected);
    }
    private void OnAarPoseSampled(object? sender, TacticalDisplay.Core.Models.OwnshipState sample) => AarPoseSampled?.Invoke(this, sample);
    private void OnFuelSampled(object? sender, AarFuelReading sample) => FuelSampled?.Invoke(this, sample);
    private void OnBridgeRuntimeStateChanged(object? sender, AarBridgeRuntimeState state) => BridgeRuntimeStateChanged?.Invoke(this, state);

    private void OnAircraftLoaded(object? sender, EventArgs e) => _aircraftChanged = true;

    private async Task MonitorBridgeAsync(MsfsAarFuelAdapter adapter, CancellationToken cancellationToken)
    {
        var wasConnected = false;
        var nextConnectionAttemptAt = DateTimeOffset.MinValue;
        var failedRefreshes = 0;
        // TacticalLink regards fuel data older than five seconds as lost, so it must be read well within that.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!_inner.IsConnected)
            {
                if (wasConnected) adapter.MarkSimulatorDisconnected();
                wasConnected = false;
                nextConnectionAttemptAt = DateTimeOffset.MinValue;
                continue;
            }
            wasConnected = true;
            if (_aircraftChanged)
            {
                // What the previous aircraft could do says nothing about this one.
                _aircraftChanged = false;
                await adapter.ConnectAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (adapter.RuntimeState is AarBridgeRuntimeState.Error or AarBridgeRuntimeState.InstalledNotRunning or AarBridgeRuntimeState.NotInstalled)
            {
                var now = DateTimeOffset.UtcNow;
                if (now < nextConnectionAttemptAt)
                {
                    continue;
                }

                nextConnectionAttemptAt = now.AddSeconds(10);
                await adapter.ConnectAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (adapter.RuntimeState is AarBridgeRuntimeState.ConnectedReadOnly or AarBridgeRuntimeState.ConnectedWritable)
            {
                try
                {
                    if (adapter.HasNoFuelRead && DateTimeOffset.UtcNow >= nextConnectionAttemptAt)
                    {
                        nextConnectionAttemptAt = DateTimeOffset.UtcNow.AddSeconds(10);
                        await adapter.RetryFuelReadAsync(cancellationToken).ConfigureAwait(false);
                    }
                    await adapter.RefreshFuelStateAsync(cancellationToken).ConfigureAwait(false);
                    failedRefreshes = 0;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch
                {
                    // A single missed answer, for example while the simulator loads scenery, is not a disconnect.
                    if (++failedRefreshes < 2) continue;
                    failedRefreshes = 0;
                    adapter.MarkSimulatorDisconnected();
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _inner.SnapshotReceived -= OnSnapshotReceived;
        _inner.ConnectionChanged -= OnConnectionChanged;
        _adapter.FuelSampled -= OnFuelSampled;
        if (_inner is IAarPoseSource poseSource) poseSource.AarPoseSampled -= OnAarPoseSampled;
        if (_inner is SimConnectTrafficFeed simConnectFeed) simConnectFeed.AircraftLoaded -= OnAircraftLoaded;
        if (_adapter is MsfsAarFuelAdapter msfsAdapter) msfsAdapter.RuntimeStateChanged -= OnBridgeRuntimeStateChanged;
        _bridgeMonitorCts.Cancel();
        if (_adapter is MsfsAarFuelAdapter bridgeAdapter) bridgeAdapter.MarkSimulatorDisconnected();
        if (_bridgeMonitorTask is not null)
        {
            try { await _bridgeMonitorTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        _bridgeMonitorCts.Dispose();
        await _inner.DisposeAsync();
    }
}
