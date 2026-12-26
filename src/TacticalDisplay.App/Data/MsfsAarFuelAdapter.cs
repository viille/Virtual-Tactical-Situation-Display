using System.IO;
using System.Diagnostics;
using TacticalDisplay.App.Services;

namespace TacticalDisplay.App.Data;

public sealed class MsfsAarFuelAdapter(IAarBridgeTransport transport, TimeProvider? timeProvider = null) : IAarFuelAdapter
{
    private const string LogSource = "MSFS-AAR";
    /// <summary>The oldest protocol. HELLO always uses it, and the bridge answers with the newest one it knows.</summary>
    public const int SupportedProtocolVersion = 1;
    private const int FlowProtocolVersion = 2;
    // A paused or loading simulator does not answer. The result is awaited for as long as TacticalLink waits for it.
    private static readonly TimeSpan ResultTimeout = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan MinimumFlowTime = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaximumFlowTime = TimeSpan.FromSeconds(3);
    private const string ClientVersion = "0.16.0";
    // Bridges up to this version write a tank that is already full as empty when fuel is added.
    private static readonly Version LastBridgeThatEmptiesFullTanks = new(1, 1, 9);
    private static readonly TimeSpan FuelFreshness = TimeSpan.FromSeconds(5);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _fuelMutationGate = new(1, 1);
    private readonly FuelBurnEstimator _burn = new(timeProvider ?? TimeProvider.System);
    private volatile bool _writingFuel;
    private AarBridgeRuntimeState _runtimeState = AarBridgeRuntimeState.InstalledNotRunning;
    private AarBridgeFuelState? _fuelState;
    private string? _bridgeVersion;
    private string? _diagnostic;
    private bool _canRead;
    private bool _canWrite;
    private string[] _writeMethods = [];
    private string? _preferredWriteMethod;
    private string? _writeProfileSignature;
    private int _protocolVersion = SupportedProtocolVersion;
    private long? _lastFlowStartedAt;

    public event EventHandler<AarFuelReading>? FuelSampled;
    public event EventHandler<AarBridgeRuntimeState>? RuntimeStateChanged;
    public AarBridgeRuntimeState RuntimeState { get { lock (_gate) return _runtimeState; } }
    public string? BridgeVersion { get { lock (_gate) return _bridgeVersion; } }
    public string? Diagnostic { get { lock (_gate) return _diagnostic; } }
    public bool IsAvailable => transport.IsConnected && RuntimeState is AarBridgeRuntimeState.ConnectedReadOnly or AarBridgeRuntimeState.ConnectedWritable;
    public bool CanReadFuel => IsAvailable && _canRead && ReadFuel() is not null;
    public bool CanWriteFuel => IsAvailable && RuntimeState == AarBridgeRuntimeState.ConnectedWritable && _canWrite &&
        CanReadFuel && _fuelState is { Tanks.Length: > 0 };

    public AarFuelReading? ReadFuel()
    {
        lock (_gate)
        {
            if (_fuelState is not { } fuel || !IsValid(fuel) || fuel.SampledAtUtc == default ||
                _clock.GetUtcNow() - fuel.SampledAtUtc > FuelFreshness || fuel.SampledAtUtc - _clock.GetUtcNow() > TimeSpan.FromSeconds(1)) return null;
            return new AarFuelReading(fuel.CurrentFuelKg, fuel.CapacityKg, fuel.SampledAtUtc);
        }
    }

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _canRead = false;
            _canWrite = false;
            _fuelState = null;
            _writeMethods = [];
            _preferredWriteMethod = null;
            _writeProfileSignature = null;
            _protocolVersion = SupportedProtocolVersion;
        }
        _burn.Restart(forgetEstimate: true);
        SetRuntime(AarBridgeRuntimeState.Connecting, null);
        DataSourceDebugLog.Info(LogSource, $"MSFS AAR bridge connection attempt started | VTSD={ClientVersion} protocol={SupportedProtocolVersion}");
        try
        {
            DataSourceDebugLog.Debug(LogSource, "CommBus transport available");
            DataSourceDebugLog.Debug(LogSource, "Sending HELLO");
            var hello = await SendAsync("HELLO", cancellationToken).ConfigureAwait(false);
            if (hello.ProtocolVersion != SupportedProtocolVersion)
            {
                lock (_gate) _bridgeVersion = hello.BridgeVersion;
                DataSourceDebugLog.Warn(LogSource, $"Protocol mismatch | desktop={SupportedProtocolVersion} bridge={hello.ProtocolVersion?.ToString() ?? "unknown"} bridgeVersion={hello.BridgeVersion ?? "unknown"}");
                SetRuntime(AarBridgeRuntimeState.ProtocolMismatch, $"Bridge protocol {hello.ProtocolVersion?.ToString() ?? "unknown"}; VTSD requires {SupportedProtocolVersion}.");
                return;
            }

            lock (_gate)
            {
                _bridgeVersion = hello.BridgeVersion;
                _protocolVersion = hello.MaxProtocolVersion >= FlowProtocolVersion ? FlowProtocolVersion : SupportedProtocolVersion;
            }
            DataSourceDebugLog.Debug(LogSource, $"HELLO accepted | protocol={_protocolVersion} bridgeVersion={hello.BridgeVersion ?? "unknown"}");
            DataSourceDebugLog.Important(LogSource, $"===== MSFS AAR bridge connected | VTSD={ClientVersion} bridge={hello.BridgeVersion ?? "unknown"} protocol={_protocolVersion} =====");
            DataSourceDebugLog.Debug(LogSource, "Requesting bridge capabilities");
            var capabilities = await SendAsync("GET_CAPABILITIES", cancellationToken).ConfigureAwait(false);
            if (DataSourceDebugLog.IsEnabled && capabilities.Diagnostics is { } diagnostics)
            {
                DataSourceDebugLog.Debug(LogSource, $"Write probe reason | reason={diagnostics.FuelReadOnlyReason ?? "none"}");
                foreach (var probe in diagnostics.WriteProbe) DataSourceDebugLog.Debug(LogSource, "Write probe | " + probe);
            }
            lock (_gate)
            {
                _canRead = capabilities.Capabilities.Contains("fuel.read", StringComparer.Ordinal);
                _canWrite = capabilities.Capabilities.Contains("fuel.write", StringComparer.Ordinal);
                _writeMethods = capabilities.Diagnostics?.WriteMethods ?? [];
            }
            var fuelReadDiagnostic = capabilities.Diagnostics?.FuelReadDiagnostic;
            var fuelReadOnlyReason = capabilities.Diagnostics?.FuelReadOnlyReason;
            if (!_canRead)
            {
                var detail = !string.IsNullOrWhiteSpace(fuelReadDiagnostic) ? fuelReadDiagnostic : fuelReadOnlyReason ?? "the bridge did not report a reason";
                DataSourceDebugLog.Important(LogSource, $"Aircraft fuel read unavailable | diagnostic={detail}");
            }
            if (_canRead) await RefreshFuelStateAsync(cancellationToken).ConfigureAwait(false);
            // GET_CAPABILITIES performs the bridge's same-value setter/read-back probe. Each
            // APPLY_FUEL_DELTA request probes again before writing, so a normal state snapshot
            // must not independently revoke that advertised capability based on per-tank flags.
            var canWrite = _canRead && _canWrite && _fuelState is { Tanks.Length: > 0 };
            DataSourceDebugLog.Debug(LogSource, $"Capabilities | fuelRead={_canRead} fuelWrite={_canWrite}");
            if (!canWrite)
            {
                var reason = !_canRead ? "protocol capability did not advertise fuel.read" : !_canWrite ? "protocol capability did not advertise fuel.write" :
                    "no valid fuel tank state is available";
                DataSourceDebugLog.Warn(LogSource, $"Fuel write unavailable | reason={reason}");
            }
            SetRuntime(canWrite ? AarBridgeRuntimeState.ConnectedWritable : AarBridgeRuntimeState.ConnectedReadOnly,
                !_canRead ? $"Fuel read unavailable: {fuelReadDiagnostic ?? fuelReadOnlyReason ?? "the bridge did not report a reason"}. Dry Hookup is available." :
                !canWrite ? "This aircraft does not expose a verified writable fuel system. Dry Hookup is available." : null);
            DataSourceDebugLog.Debug(LogSource, $"Runtime readiness | bridgeVersion={BridgeVersion ?? "unknown"} protocol={_protocolVersion} fuelRead={_canRead} fuelWrite={canWrite} tanks={_fuelState?.Tanks.Length ?? 0} currentKg={_fuelState?.CurrentFuelKg:0.00} capacityKg={_fuelState?.CapacityKg:0.00} reason={Diagnostic ?? "none"}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DataSourceDebugLog.Error(LogSource, "Bridge initialization failed", ex);
            SetRuntime(AarBridgeRuntimeState.Error, ex.Message);
        }
    }

    public async Task RefreshFuelStateAsync(CancellationToken cancellationToken)
    {
        if (!transport.IsConnected || !_canRead) return;
        var response = await SendAsync("GET_FUEL_STATE", cancellationToken).ConfigureAwait(false);
        if (response.FuelState is null || !IsValid(response.FuelState))
            throw new InvalidDataException(response.Error ?? "The bridge returned invalid fuel state.");
        UpdateWriteMethods(response.Diagnostics);
        UpdateFuelState(response.FuelState);
        LogFuelState(response.FuelState, logTanks: true);
        if (response.Diagnostics is { WriteMethods.Length: 0, FuelReadOnlyReason.Length: > 0 } diagnostics &&
            response.FuelState.Tanks.Any(tank => !tank.Writable))
        {
            var reason = diagnostics.FuelReadOnlyReason!;
            DataSourceDebugLog.Warn(LogSource, $"Fuel write capability revoked by tank state | reason={reason}");
            SetRuntime(AarBridgeRuntimeState.ConnectedReadOnly, reason);
        }
    }

    public async Task<AarFuelApplyResult> ApplyFuelDeltaKgAsync(double deltaKg, CancellationToken cancellationToken)
    {
        await _fuelMutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await ApplyFuelDeltaCoreAsync(deltaKg, cancellationToken).ConfigureAwait(false); }
        finally
        {
            _writingFuel = false;
            _burn.Restart();
            _fuelMutationGate.Release();
        }
    }

    private async Task<AarFuelApplyResult> ApplyFuelDeltaCoreAsync(double deltaKg, CancellationToken cancellationToken)
    {
        if (!double.IsFinite(deltaKg) || deltaKg == 0)
            return new AarFuelApplyResult(deltaKg, 0, AarFuelApplyStatus.Failed, "Fuel delta must be finite and non-zero.");
        if (!CanWriteFuel)
        {
            DataSourceDebugLog.Warn(LogSource, $"Fuel mutation rejected | requestedKg={deltaKg:0.00} reason=bridge not writable");
            return new AarFuelApplyResult(deltaKg, 0, AarFuelApplyStatus.Failed, "MSFS AAR Bridge is not connected with writable fuel capability.");
        }

        AarBridgeFuelState? before;
        lock (_gate) before = _fuelState;
        if (before is null || ReadFuel() is null)
        {
            DataSourceDebugLog.Warn(LogSource, $"Fuel mutation rejected | requestedKg={deltaKg:0.00} reason=fuel state stale");
            return new AarFuelApplyResult(deltaKg, 0, AarFuelApplyStatus.Failed, "Fuel state is stale.");
        }

        try
        {
            var liveCapabilities = await SendAsync("GET_FUEL_STATE", cancellationToken).ConfigureAwait(false);
            UpdateWriteMethods(liveCapabilities.Diagnostics);
            if (liveCapabilities.FuelState is { } liveState && IsValid(liveState))
            {
                before = liveState;
                UpdateFuelState(liveState);
            }
            DataSourceDebugLog.Debug(LogSource, $"Fuel mutation started | requestedKg={deltaKg:0.00} beforeKg={before.CurrentFuelKg:0.00} tanks={before.Tanks.Length}");
            var profileSignature = string.Join("|", before.Tanks.Select(tank => $"{tank.TankId}:{tank.CapacityKg:0.0}"));
            string? preferredMethod;
            lock (_gate)
            {
                if (!string.Equals(_writeProfileSignature, profileSignature, StringComparison.Ordinal))
                {
                    // The first write has no earlier aircraft to compare with, so its burn estimate stays valid.
                    if (_writeProfileSignature is not null) _burn.Restart(forgetEstimate: true);
                    _preferredWriteMethod = null;
                    _writeProfileSignature = profileSignature;
                }
                preferredMethod = _preferredWriteMethod;
            }
            var configuredMethods = _writeMethods.Length == 0 ? new[] { "auto" } : _writeMethods;
            IReadOnlyList<string> methods = preferredMethod is null ? configuredMethods :
                new[] { preferredMethod }.Concat(configuredMethods.Where(method => method != preferredMethod)).ToArray();
            var lastError = "No supported write method produced a persistent fuel change.";
            var flows = _protocolVersion >= FlowProtocolVersion;
            foreach (var method in methods)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var baselineResponse = await SendAsync("GET_FUEL_STATE", cancellationToken).ConfigureAwait(false);
                UpdateWriteMethods(baselineResponse.Diagnostics);
                var attemptBefore = baselineResponse.FuelState is { } baseline && IsValid(baseline) ? baseline : before;
                UpdateFuelState(attemptBefore);
                if (deltaKg > 0 && EmptiesFullTanks(BridgeVersion) && attemptBefore.Tanks.FirstOrDefault(IsFull) is { } fullTank)
                {
                    lastError = $"Tank {fullTank.TankId} is full. MSFS AAR Bridge {BridgeVersion ?? "(unknown version)"} would empty it, so no fuel was added. Use Dry Hookup, or fly until no tank is full.";
                    DataSourceDebugLog.Warn(LogSource, $"Fuel mutation rejected | requestedKg={deltaKg:0.00} reason=full tank with an affected bridge tank={fullTank.TankId}");
                    return new AarFuelApplyResult(deltaKg, 0, AarFuelApplyStatus.Failed, lastError);
                }
                DataSourceDebugLog.Important(LogSource, $"Fuel write strategy | method={method} requestedKg={deltaKg:0.00} beforeKg={attemptBefore.CurrentFuelKg:0.00}");
                var movementToleranceKg = Math.Max(0.01, Math.Min(0.25, Math.Abs(deltaKg) * 0.001));
                var requestToleranceKg = Math.Max(0.01, Math.Min(0.25, Math.Abs(deltaKg) * 0.001));
                var stableToleranceKg = Math.Max(0.05, Math.Min(3, Math.Abs(deltaKg) * 0.01));
                AarBridgeResponse response;
                var requestError = (string?)null;
                var isAircraftNativeMethod = string.Equals(method, "a32nx-native", StringComparison.Ordinal);
                var burnKgPerSecond = _burn.CurrentKgPerSecond;
                var baselineTimestamp = _clock.GetTimestamp();
                // The change caused by the write alone, and how far a changing engine setting can move that result.
                (double AppliedKg, double UncertaintyKg) Measure(AarBridgeFuelState state, long timestamp)
                {
                    var burnedKg = (burnKgPerSecond ?? 0) * _clock.GetElapsedTime(baselineTimestamp, timestamp).TotalSeconds;
                    return (state.CurrentFuelKg - attemptBefore.CurrentFuelKg + burnedKg, Math.Min(2, burnedKg * 0.25));
                }
                double MovementTolerance(double uncertaintyKg) => Math.Max(movementToleranceKg, Math.Min(uncertaintyKg, Math.Abs(deltaKg) * 0.5));
                _writingFuel = true;
                var resultUnclear = false;
                try
                {
                    // From here on fuel may have moved. Cancelling must not lose the result, so only the bridge timeout ends these requests.
                    if (flows)
                    {
                        var (flow, unclear) = await RunFlowAsync(deltaKg, method, baselineTimestamp).ConfigureAwait(false);
                        response = flow;
                        resultUnclear = unclear;
                        if (unclear) lastError = requestError = $"{method}: the bridge did not report how the fuel operation ended.";
                    }
                    else response = await SendAsync("APPLY_FUEL_DELTA", CancellationToken.None, deltaKg,
                        allowFailedResponse: true, writeMethod: method).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    requestError = $"{method}: {ex.Message}";
                    resultUnclear = true;
                    lastError = requestError;
                    DataSourceDebugLog.Warn(LogSource, $"Fuel write strategy request failed | method={method} error={ex.Message}");
                    response = new AarBridgeResponse();
                }

                if (response.FuelState is { } immediate && IsValid(immediate)) UpdateFuelState(immediate);
                else if (string.Equals(response.Status, "Failed", StringComparison.OrdinalIgnoreCase))
                    lastError = $"{method}: {response.Error ?? "bridge rejected the strategy"}";

                AarBridgeFuelState? previousSample = null;
                AarBridgeFuelState? verifiedState = null;
                AarBridgeFuelState? lastObservedState = response.FuelState is { } responseState && IsValid(responseState)
                    ? responseState
                    : null;
                var lastObservedTimestamp = _clock.GetTimestamp();
                var previousTimestamp = lastObservedTimestamp;
                var possibleMutationObserved = lastObservedState is not null &&
                    Math.Abs(Measure(lastObservedState, lastObservedTimestamp).AppliedKg) >= movementToleranceKg;
                // With protocol 2 the bridge waits for the aircraft's own refueling, so only the final value is left to verify.
                var waitsForAircraft = isAircraftNativeMethod && !flows;
                var sampleCount = waitsForAircraft ? 30 : method == preferredMethod && !resultUnclear ? 2 : 3;
                var stoppedChanging = false;
                for (var sample = 0; sample < sampleCount; sample++)
                {
                    await Task.Delay(waitsForAircraft ? TimeSpan.FromMilliseconds(500)
                        : sample > 0 ? TimeSpan.FromMilliseconds(650)
                        : TimeSpan.FromMilliseconds(flows ? 150 : 450), _clock, CancellationToken.None).ConfigureAwait(false);
                    AarBridgeResponse stateResponse;
                    try { stateResponse = await SendAsync("GET_FUEL_STATE", CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is not OperationCanceledException && transport.IsConnected && _clock.GetElapsedTime(baselineTimestamp) < ResultTimeout)
                    {
                        // The fuel may already be in the tanks. A missing answer must not be reported as "nothing was written".
                        DataSourceDebugLog.Warn(LogSource, $"Fuel write verification reading missed | method={method} error={ex.Message}");
                        sample--;
                        continue;
                    }
                    UpdateWriteMethods(stateResponse.Diagnostics);
                    if (stateResponse.FuelState is not { } current || !IsValid(current)) continue;
                    UpdateFuelState(current);
                    var currentTimestamp = _clock.GetTimestamp();
                    // Without an earlier estimate the slope between the first two samples is the best one available.
                    // An aircraft that fuels gradually moves on its own, so its slope says nothing about the engines.
                    if (burnKgPerSecond is null && !isAircraftNativeMethod && previousSample is not null)
                    {
                        burnKgPerSecond = FuelBurnEstimator.ToBurnRate(previousSample.CurrentFuelKg - current.CurrentFuelKg,
                            _clock.GetElapsedTime(previousTimestamp, currentTimestamp));
                        // A continuous transfer leaves no quiet period in which the burn could be measured again.
                        if (burnKgPerSecond is { } measuredBurn) _burn.SetEstimate(measuredBurn);
                    }
                    var (applied, uncertaintyKg) = Measure(current, currentTimestamp);
                    possibleMutationObserved |= Math.Abs(applied) >= MovementTolerance(uncertaintyKg);
                    var directionMatches = Math.Abs(applied) >= MovementTolerance(uncertaintyKg) && Math.Sign(applied) == Math.Sign(deltaKg);
                    var withinRequest = Math.Abs(applied) <= Math.Abs(deltaKg) + requestToleranceKg + uncertaintyKg;
                    var stable = previousSample is not null &&
                        Math.Abs(applied - Measure(previousSample, previousTimestamp).AppliedKg) <= stableToleranceKg + uncertaintyKg;
                    stoppedChanging = stable;
                    // A method that this aircraft has kept before needs no second look when the full amount has arrived.
                    stable |= flows && method == preferredMethod && !resultUnclear && burnKgPerSecond is not null &&
                        Math.Abs(applied - deltaKg) <= requestToleranceKg + uncertaintyKg;
                    DataSourceDebugLog.Debug(LogSource, $"Fuel write verification | method={method} sample={sample + 1} beforeKg={attemptBefore.CurrentFuelKg:0.00} readKg={current.CurrentFuelKg:0.00} appliedKg={applied:0.00} burnKgPerSecond={burnKgPerSecond ?? 0:0.000} direction={directionMatches} stable={stable}");
                    previousSample = current;
                    previousTimestamp = currentTimestamp;
                    lastObservedState = current;
                    lastObservedTimestamp = currentTimestamp;
                    verifiedState = directionMatches && withinRequest && stable ? current : null;
                    if (verifiedState is not null) break;
                    // Gradual fuelling continues for up to 15 seconds; a cancelled transfer stops it and reports what was added so far.
                    if (waitsForAircraft && cancellationToken.IsCancellationRequested) break;
                }

                if (waitsForAircraft) await FinishFuelOperationAsync().ConfigureAwait(false);
                if (verifiedState is null)
                {
                    lastError = $"{method}: the simulator did not retain a stable change in the requested direction.";
                    DataSourceDebugLog.Warn(LogSource, $"Fuel write strategy not retained | method={method}");
                    if (possibleMutationObserved && lastObservedState is not null)
                    {
                        var (observedDelta, uncertaintyKg) = Measure(lastObservedState, lastObservedTimestamp);
                        var directionMatches = Math.Abs(observedDelta) >= MovementTolerance(uncertaintyKg) && Math.Sign(observedDelta) == Math.Sign(deltaKg);
                        var withinRequest = Math.Abs(observedDelta) <= Math.Abs(deltaKg) + requestToleranceKg + uncertaintyKg;
                        var reconciledStatus = directionMatches && withinRequest ? AarFuelApplyStatus.Partial : AarFuelApplyStatus.Failed;
                        var error = $"{method} changed fuel, but the result did not settle to a verified value; no fallback write was attempted.";
                        DataSourceDebugLog.Warn(LogSource, $"Fuel write strategy reconciled without retry | method={method} observedKg={observedDelta:0.00} status={reconciledStatus}");
                        return new AarFuelApplyResult(deltaKg, observedDelta, reconciledStatus, error);
                    }
                    if (requestError is not null) lastError = requestError;
                    if (resultUnclear)
                    {
                        // The simulator handles requests in order. It has answered later ones and the fuel did not move, so this
                        // one had no effect. Another method would still risk writing the fuel twice.
                        if (stoppedChanging) return new AarFuelApplyResult(deltaKg, 0, AarFuelApplyStatus.Failed, lastError);
                        DataSourceDebugLog.Error(LogSource, $"Fuel write result unknown | method={method} requestedKg={deltaKg:0.00}");
                        return new AarFuelApplyResult(deltaKg, 0, AarFuelApplyStatus.Unknown, lastError);
                    }
                    _writingFuel = false;
                    continue;
                }

                var (measuredKg, measurementUncertaintyKg) = Measure(verifiedState, lastObservedTimestamp);
                lock (_gate) _preferredWriteMethod = method;
                var status = Math.Abs(measuredKg - deltaKg) <= requestToleranceKg + measurementUncertaintyKg ? AarFuelApplyStatus.Success : AarFuelApplyStatus.Partial;
                // A difference within the burn uncertainty is measurement noise. Both aircraft must report the same transferred
                // mass, so the confirmed amount is the requested one. Without fuel burn the read-back is reported as it is.
                var actual = status == AarFuelApplyStatus.Success && measurementUncertaintyKg > 0 ? deltaKg : measuredKg;
                var mutationMessage = $"Fuel mutation verified | method={method} beforeKg={attemptBefore.CurrentFuelKg:0.00} afterKg={verifiedState.CurrentFuelKg:0.00} requestedKg={deltaKg:0.00} appliedKg={actual:0.00} measuredKg={measuredKg:0.00} burnKgPerSecond={burnKgPerSecond ?? 0:0.000} status={status}";
                if (status == AarFuelApplyStatus.Success) DataSourceDebugLog.Important(LogSource, mutationMessage);
                else DataSourceDebugLog.Warn(LogSource, mutationMessage);
                LogFuelState(verifiedState, logTanks: true);
                return new AarFuelApplyResult(deltaKg, actual, status,
                    status == AarFuelApplyStatus.Partial ? $"{method} applied a stable partial change." : null);
            }

            return new AarFuelApplyResult(deltaKg, 0, AarFuelApplyStatus.Failed, lastError);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await FinishFuelOperationAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (_writingFuel)
        {
            DataSourceDebugLog.Error(LogSource, $"Fuel write result unknown | requestedKg={deltaKg:0.00}", ex);
            return new AarFuelApplyResult(deltaKg, 0, AarFuelApplyStatus.Unknown, ex.Message);
        }
        catch (Exception ex)
        {
            await FinishFuelOperationAsync().ConfigureAwait(false);
            DataSourceDebugLog.Error(LogSource, $"Fuel mutation failed | requestedKg={deltaKg:0.00} beforeKg={before.CurrentFuelKg:0.00} afterKg=unknown appliedKg=unknown", ex);
            return new AarFuelApplyResult(deltaKg, 0, AarFuelApplyStatus.Failed, ex.Message);
        }
    }

    /// <summary>
    /// Lets the bridge write the fuel over time and waits until it has finished. A repeated request with the same ID never
    /// writes twice, so a lost answer can simply be asked for again.
    /// </summary>
    private async Task<(AarBridgeResponse Response, bool Unclear)> RunFlowAsync(double deltaKg, string method, long startedAt)
    {
        var flowTime = FlowTime(_lastFlowStartedAt is { } previous ? _clock.GetElapsedTime(previous, startedAt) : null);
        _lastFlowStartedAt = startedAt;
        var operationId = Guid.NewGuid().ToString("N");
        var accepted = false;
        while (true)
        {
            AarBridgeResponse? response = null;
            try
            {
                response = accepted
                    ? await SendAsync("GET_OPERATION", CancellationToken.None, operationId: operationId).ConfigureAwait(false)
                    : await SendAsync("APPLY_FUEL_DELTA", CancellationToken.None, deltaKg, allowFailedResponse: true, writeMethod: method,
                        operationId: operationId, durationMs: (int)flowTime.TotalMilliseconds).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && transport.IsConnected && _clock.GetElapsedTime(startedAt) < ResultTimeout)
            {
                DataSourceDebugLog.Warn(LogSource, $"Fuel operation answer missed | operationId={operationId} error={ex.Message}");
            }
            if (response is not null)
            {
                // Rejected before anything was written.
                if (string.Equals(response.Status, "Failed", StringComparison.OrdinalIgnoreCase)) return (response, false);
                if (response.Operation?.State is "Completed" or "Stopped" or "Failed") return (response, false);
                // The bridge restarted in the meantime and no longer knows what it wrote.
                if (accepted && response.Operation?.State != "Running") return (response, true);
                accepted = true;
            }
            var remaining = flowTime - _clock.GetElapsedTime(startedAt);
            if (_clock.GetElapsedTime(startedAt) >= ResultTimeout) return (response ?? new AarBridgeResponse(), true);
            await Task.Delay(remaining > TimeSpan.FromMilliseconds(150) ? remaining : TimeSpan.FromMilliseconds(150), _clock, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Spreads a portion over most of the time until the next one, so that the flow has only short breaks.</summary>
    internal static TimeSpan FlowTime(TimeSpan? sincePreviousPortion) =>
        sincePreviousPortion is not { } interval || interval > TimeSpan.FromSeconds(6) ? MinimumFlowTime :
        TimeSpan.FromSeconds(Math.Clamp(interval.TotalSeconds * 0.85, MinimumFlowTime.TotalSeconds, MaximumFlowTime.TotalSeconds));

    public void MarkNotInstalled() => SetRuntime(AarBridgeRuntimeState.NotInstalled, "MSFS AAR Bridge is required for live fuel transfer. Dry Hookup remains available without the bridge.");

    public void MarkSimulatorDisconnected() => SetRuntime(AarBridgeRuntimeState.Error, "Microsoft Flight Simulator is disconnected; live fuel transfer is stopped.");

    public void MarkInstalledNotRunning(string? version)
    {
        lock (_gate) _bridgeVersion = version;
        SetRuntime(AarBridgeRuntimeState.InstalledNotRunning, "Bridge installed. Restart Microsoft Flight Simulator to activate it.");
    }

    private async Task FinishFuelOperationAsync()
    {
        try { await SendAsync("FINISH_FUEL_OPERATION", CancellationToken.None, allowFailedResponse: true).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { DataSourceDebugLog.Warn(LogSource, $"Fuel operation cleanup request failed | error={ex.Message}"); }
    }

    private async Task<AarBridgeResponse> SendAsync(string action, CancellationToken cancellationToken, double? deltaKg = null,
        bool allowFailedResponse = false, string? writeMethod = null, string? operationId = null, int? durationMs = null)
    {
        if (!transport.IsConnected) throw new IOException("Microsoft Flight Simulator is not connected.");
        var requestProtocol = action == "HELLO" ? SupportedProtocolVersion : _protocolVersion;
        var request = new AarBridgeRequest(Guid.NewGuid().ToString("N"), action, requestProtocol, ClientVersion, deltaKg, writeMethod, operationId, durationMs);
        var timer = Stopwatch.StartNew();
        DataSourceDebugLog.Debug(LogSource, $"Request | action={action} requestId={request.RequestId}{(deltaKg.HasValue ? $" requestedKg={deltaKg.Value:0.00}" : string.Empty)}");
        AarBridgeResponse response;
        try { response = await transport.SendAsync(request, cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException ex)
        {
            var diagnostic = $"AAR Bridge did not respond to {action} within {timer.ElapsedMilliseconds} ms.";
            DataSourceDebugLog.Important(LogSource, $"Bridge request timeout | action={action} requestId={request.RequestId} timeoutMs={timer.ElapsedMilliseconds} simConnectConnected={transport.IsConnected}");
            throw new TimeoutException(diagnostic, ex);
        }
        catch (Exception ex)
        {
            DataSourceDebugLog.Error(LogSource, $"Request failed | action={action} requestId={request.RequestId} durationMs={timer.ElapsedMilliseconds}", ex);
            throw;
        }
        DataSourceDebugLog.Debug(LogSource, $"Response | action={action} requestId={request.RequestId} status={response.Status ?? "unknown"} durationMs={timer.ElapsedMilliseconds} error={response.Error ?? "none"}");
        if (!string.Equals(response.RequestId, request.RequestId, StringComparison.Ordinal))
            throw new InvalidDataException("Bridge response request ID did not match.");
        if (!string.Equals(response.Action, action, StringComparison.Ordinal))
            throw new InvalidDataException("Bridge response action did not match the request.");
        if (!string.Equals(action, "HELLO", StringComparison.Ordinal) && response.ProtocolVersion is { } protocol && protocol != requestProtocol)
            throw new InvalidDataException($"Bridge protocol {protocol} does not match {requestProtocol}.");
        if (!allowFailedResponse && string.Equals(response.Status, "Failed", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(response.Error ?? $"Bridge operation {action} failed.");
        return response;
    }

    private void UpdateFuelState(AarBridgeFuelState state)
    {
        lock (_gate) _fuelState = state;
        if (!_writingFuel && IsValid(state)) _burn.AddReading(state.CurrentFuelKg);
        if (IsValid(state) && state.SampledAtUtc != default)
            FuelSampled?.Invoke(this, new AarFuelReading(state.CurrentFuelKg, state.CapacityKg, state.SampledAtUtc));
    }

    private void UpdateWriteMethods(AarBridgeDiagnostics? diagnostics)
    {
        if (diagnostics is null) return;
        bool canWrite;
        lock (_gate)
        {
            _writeMethods = diagnostics.WriteMethods ?? [];
            _canWrite = _writeMethods.Length > 0;
            canWrite = _canWrite;
        }
        if (RuntimeState is not (AarBridgeRuntimeState.ConnectedReadOnly or AarBridgeRuntimeState.ConnectedWritable)) return;
        if (canWrite && RuntimeState == AarBridgeRuntimeState.ConnectedReadOnly)
            SetRuntime(AarBridgeRuntimeState.ConnectedWritable, null);
        else if (!canWrite && RuntimeState == AarBridgeRuntimeState.ConnectedWritable)
            SetRuntime(AarBridgeRuntimeState.ConnectedReadOnly, "The current aircraft has no detected fuel write method. Dry Hookup is available.");
    }

    private static void LogFuelState(AarBridgeFuelState state, bool logTanks, string? requestId = null)
    {
        DataSourceDebugLog.ThrottledDebug(LogSource, "fuel-summary", TimeSpan.FromSeconds(5), () =>
            $"Fuel system | tanks={state.Tanks.Length} currentKg={state.CurrentFuelKg:0.00} capacityKg={state.CapacityKg:0.00} fuelWeightPerGallonLb={state.FuelWeightPerGallonLb:0.00} writable={state.Tanks.All(tank => tank.Writable)} sampledAt={state.SampledAtUtc:O}");
        if (!logTanks || !DataSourceDebugLog.IsEnabled) return;
        foreach (var tank in state.Tanks)
            DataSourceDebugLog.Debug(LogSource, $"Fuel mutation tank | requestId={requestId ?? "discovery"} id={tank.TankId} currentKg={tank.CurrentKg:0.00} capacityKg={tank.CapacityKg:0.00} writable={tank.Writable}");
    }

    private void SetRuntime(AarBridgeRuntimeState state, string? diagnostic)
    {
        bool changed;
        AarBridgeRuntimeState previous;
        lock (_gate)
        {
            previous = _runtimeState;
            changed = _runtimeState != state;
            _runtimeState = state;
            _diagnostic = diagnostic;
            if (state is AarBridgeRuntimeState.NotInstalled or AarBridgeRuntimeState.InstalledNotRunning or AarBridgeRuntimeState.Error)
            {
                _canRead = false;
                _canWrite = false;
            }
        }
        if (changed)
        {
            var message = $"Runtime state | from={previous} to={state} bridgeVersion={BridgeVersion ?? "unknown"} diagnostic={diagnostic ?? "none"}";
            if (previous == AarBridgeRuntimeState.ConnectedWritable && state != AarBridgeRuntimeState.ConnectedWritable)
                DataSourceDebugLog.Warn(LogSource, "Writable fuel capability lost | " + message);
            else DataSourceDebugLog.Debug(LogSource, message);
            if (state is AarBridgeRuntimeState.NotInstalled or AarBridgeRuntimeState.InstalledNotRunning or AarBridgeRuntimeState.Error)
                DataSourceDebugLog.Warn(LogSource, "===== MSFS AAR runtime session ended =====");
        }
        if (changed) RuntimeStateChanged?.Invoke(this, state);
    }

    private static bool EmptiesFullTanks(string? bridgeVersion) =>
        !Version.TryParse(bridgeVersion, out var version) || version <= LastBridgeThatEmptiesFullTanks;

    // Wider than the bridge's own limit, because the simulator rounds quantities and fuel keeps moving between tanks.
    private static bool IsFull(AarBridgeFuelTank tank) => tank.CapacityKg > 0 && tank.CapacityKg - tank.CurrentKg <= 0.05;

    private static bool IsValid(AarBridgeFuelState state) =>
        double.IsFinite(state.CurrentFuelKg) && double.IsFinite(state.CapacityKg) &&
        state.CurrentFuelKg >= 0 && state.CapacityKg > 0 && state.CurrentFuelKg <= state.CapacityKg + 0.05 &&
        state.Tanks.Length > 0 && state.Tanks.All(tank => !string.IsNullOrWhiteSpace(tank.TankId) &&
            double.IsFinite(tank.CurrentKg) && double.IsFinite(tank.CapacityKg) &&
            tank.CurrentKg >= 0 && tank.CapacityKg >= 0 && tank.CurrentKg <= tank.CapacityKg + 0.05);
}
