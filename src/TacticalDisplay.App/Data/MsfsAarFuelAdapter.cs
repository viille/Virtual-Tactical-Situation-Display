using System.IO;
using System.Diagnostics;
using TacticalDisplay.App.Services;

namespace TacticalDisplay.App.Data;

public sealed class MsfsAarFuelAdapter(IAarBridgeTransport transport, TimeProvider? timeProvider = null,
    Func<AarBridgeFuelState, IReadOnlyDictionary<string, int>?>? tankPriorities = null) : IAarFuelAdapter
{
    private const string LogSource = "MSFS-AAR";
    private const int ProtocolVersion = 2;
    // A paused or loading simulator does not answer. The result is awaited for as long as TacticalLink waits for it.
    private static readonly TimeSpan ResultTimeout = TimeSpan.FromSeconds(40);
    // The bridge writes nothing after this time, so that the last measurement sees everything it wrote.
    private static readonly TimeSpan WriteTimeLimit = TimeSpan.FromSeconds(35);
    private static readonly TimeSpan MinimumFlowTime = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaximumFlowTime = TimeSpan.FromSeconds(3);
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
    private static readonly Version SafeBridgeVersion = new(1, 2, 2);
    private string[] _writeMethods = [];
    private string? _preferredWriteMethod;
    private string? _writeProfileSignature;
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
        }
        _burn.Restart(forgetEstimate: true);
        SetRuntime(AarBridgeRuntimeState.Connecting, null);
        DataSourceDebugLog.Info(LogSource, $"MSFS AAR bridge connection attempt started | protocol={ProtocolVersion}");
        try
        {
            DataSourceDebugLog.Debug(LogSource, "CommBus transport available");
            DataSourceDebugLog.Debug(LogSource, "Sending HELLO");
            var hello = await SendAsync("HELLO", cancellationToken).ConfigureAwait(false);
            if (hello.ProtocolVersion != ProtocolVersion)
            {
                lock (_gate) _bridgeVersion = hello.BridgeVersion;
                DataSourceDebugLog.Warn(LogSource, $"Protocol mismatch | desktop={ProtocolVersion} bridge={hello.ProtocolVersion?.ToString() ?? "unknown"} bridgeVersion={hello.BridgeVersion ?? "unknown"}");
                SetRuntime(AarBridgeRuntimeState.ProtocolMismatch, $"Bridge protocol {hello.ProtocolVersion?.ToString() ?? "unknown"}; VTSD requires {ProtocolVersion}.");
                return;
            }

            lock (_gate) _bridgeVersion = hello.BridgeVersion;
            if (DescribeUnsafeBridge(hello.BridgeVersion) is { } unsafeBridge)
            {
                DataSourceDebugLog.Warn(LogSource, $"Bridge refused | {unsafeBridge}");
                SetRuntime(AarBridgeRuntimeState.ProtocolMismatch, unsafeBridge);
                return;
            }
            DataSourceDebugLog.Important(LogSource, $"===== MSFS AAR bridge connected | bridge={hello.BridgeVersion ?? "unknown"} protocol={ProtocolVersion} =====");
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
            DataSourceDebugLog.Debug(LogSource, $"Runtime readiness | bridgeVersion={BridgeVersion ?? "unknown"} protocol={ProtocolVersion} fuelRead={_canRead} fuelWrite={canWrite} tanks={_fuelState?.Tanks.Length ?? 0} currentKg={_fuelState?.CurrentFuelKg:0.00} capacityKg={_fuelState?.CapacityKg:0.00} reason={Diagnostic ?? "none"}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DataSourceDebugLog.Error(LogSource, "Bridge initialization failed", ex);
            SetRuntime(AarBridgeRuntimeState.Error, ex.Message);
        }
    }

    /// <summary>The bridge could not read the tanks when it was asked, for example because the aircraft was still loading.</summary>
    internal bool HasNoFuelRead { get { lock (_gate) return !_canRead && _runtimeState == AarBridgeRuntimeState.ConnectedReadOnly; } }

    internal async Task RetryFuelReadAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync("GET_CAPABILITIES", cancellationToken).ConfigureAwait(false);
        if (response.Capabilities.Contains("fuel.read", StringComparer.Ordinal)) await ConnectAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Asks for everything that a refueling needs, from SimConnect.dll to the tanks. It only reads.</summary>
    public async Task<IReadOnlyList<FuelLinkStep>> CheckAsync(CancellationToken cancellationToken)
    {
        const string library = "SimConnect.dll", bridge = "AAR Bridge", fuel = "Fuel in the aircraft";
        var version = transport.Library is { Version: not "unknown" } loaded ? $"Version {loaded.Version}. " : string.Empty;
        if (!transport.IsConnected)
            return [new(library, false, transport.ConnectionFault ?? "MSFS is not connected. Start MSFS and load an aircraft."), FuelLinkStep.NotChecked(bridge), FuelLinkStep.NotChecked(fuel)];
        if (transport.Library is { HasCommBus: false })
            return [new(library, false, version + "It cannot reach the AAR Bridge. Install VTSD again, or choose another SimConnect.dll in the settings."),
                FuelLinkStep.NotChecked(bridge), FuelLinkStep.NotChecked(fuel)];
        var steps = new List<FuelLinkStep> { new(library, true, version + "Connected to MSFS.") };

        try
        {
            var hello = await SendAsync("HELLO", cancellationToken).ConfigureAwait(false);
            if (hello.ProtocolVersion != ProtocolVersion)
            {
                steps.Add(new(bridge, false, $"Version {hello.BridgeVersion ?? "unknown"} does not fit this VTSD. Update the bridge, then restart MSFS."));
                steps.Add(FuelLinkStep.NotChecked(fuel));
                return steps;
            }
            if (DescribeUnsafeBridge(hello.BridgeVersion) is { } unsafeBridge)
            {
                steps.Add(new(bridge, false, unsafeBridge));
                steps.Add(FuelLinkStep.NotChecked(fuel));
                return steps;
            }
            var notice = AarBridgeUpdateNotice.Describe(MsfsAarBridgeInstaller.ReadBundledVersion(typeof(MsfsAarFuelAdapter).Assembly), null, hello.BridgeVersion);
            steps.Add(new(bridge, notice is null, notice ?? $"Version {hello.BridgeVersion ?? "unknown"} answers."));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            steps.Add(new(bridge, false, ex is TimeoutException
                ? "It does not answer. Check in the settings under Simulator that it is installed, restart MSFS, and load an aircraft."
                : ex.Message));
            steps.Add(FuelLinkStep.NotChecked(fuel));
            return steps;
        }

        try
        {
            var capabilities = await SendAsync("GET_CAPABILITIES", cancellationToken).ConfigureAwait(false);
            if (!capabilities.Capabilities.Contains("fuel.read", StringComparer.Ordinal))
            {
                steps.Add(new(fuel, false, $"It cannot be read: {FirstText(capabilities.Diagnostics?.FuelReadDiagnostic, capabilities.Diagnostics?.FuelReadOnlyReason)}"));
                return steps;
            }
            var response = await SendAsync("GET_FUEL_STATE", cancellationToken).ConfigureAwait(false);
            if (response.FuelState is not { } state || !IsValid(state))
            {
                steps.Add(new(fuel, false, $"The amounts are not valid: {FirstText(response.Error)}"));
                return steps;
            }
            var amount = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{state.CurrentFuelKg:0} of {state.CapacityKg:0} kg in {state.Tanks.Length} tanks");
            var methods = response.Diagnostics?.WriteMethods ?? capabilities.Diagnostics?.WriteMethods ?? [];
            if (!capabilities.Capabilities.Contains("fuel.write", StringComparer.Ordinal) || methods.Length == 0)
            {
                steps.Add(new(fuel, false, $"{amount}, but it cannot be changed: {FirstText(response.Diagnostics?.FuelReadOnlyReason, capabilities.Diagnostics?.FuelReadOnlyReason)}"));
                return steps;
            }
            steps.Add(new(fuel, true, $"{amount}. Ready to be changed; the check has not changed it."));
            UpdateFuelState(state);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            steps.Add(new(fuel, false, ex.Message));
            return steps;
        }

        // Everything works, but an earlier fault is still remembered. The next attempt would otherwise take a while.
        if (!CanWriteFuel && steps.All(step => step.IsOk == true)) await ConnectAsync(cancellationToken).ConfigureAwait(false);
        return steps;
    }

    /// <summary>Bridges before 1.2.2 take the unusable fuel out of each tank whenever they test it. HELLO is the only request that does not start a test.</summary>
    private static string? DescribeUnsafeBridge(string? version) => Version.TryParse(version, out var running) && running >= SafeBridgeVersion ? null :
        $"Version {version ?? "unknown"} can remove fuel from the aircraft, so VTSD does not use it. Update the bridge, then restart MSFS.";

    private static string FirstText(params string?[] texts) => texts.FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)) ?? "the bridge gives no reason";

    public async Task RefreshFuelStateAsync(CancellationToken cancellationToken)
    {
        if (!transport.IsConnected || !_canRead) return;
        var response = await SendAsync("GET_FUEL_STATE", cancellationToken).ConfigureAwait(false);
        if (response.FuelState is null || !IsValid(response.FuelState))
            throw new InvalidDataException(response.Error ?? "The bridge returned invalid fuel state.");
        UpdateWriteMethods(response.Diagnostics);
        UpdateFuelState(response.FuelState);
        LogFuelState(response.FuelState);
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
            var priorities = tankPriorities?.Invoke(before);
            var configuredMethods = _writeMethods;
            IReadOnlyList<string> methods = preferredMethod is null ? configuredMethods :
                new[] { preferredMethod }.Concat(configuredMethods.Where(method => method != preferredMethod)).ToArray();
            var lastError = "No supported write method produced a persistent fuel change.";
            foreach (var method in methods)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var baselineResponse = await SendAsync("GET_FUEL_STATE", cancellationToken).ConfigureAwait(false);
                UpdateWriteMethods(baselineResponse.Diagnostics);
                var attemptBefore = baselineResponse.FuelState is { } baseline && IsValid(baseline) ? baseline : before;
                UpdateFuelState(attemptBefore);
                DataSourceDebugLog.Important(LogSource, $"Fuel write strategy | method={method} requestedKg={deltaKg:0.00} beforeKg={attemptBefore.CurrentFuelKg:0.00}");
                var movementToleranceKg = Math.Max(0.01, Math.Min(0.25, Math.Abs(deltaKg) * 0.001));
                var requestToleranceKg = Math.Max(0.01, Math.Min(0.25, Math.Abs(deltaKg) * 0.001));
                var stableToleranceKg = Math.Max(0.05, Math.Min(3, Math.Abs(deltaKg) * 0.01));
                string? requestError = null;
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
                    (requestError, resultUnclear) = await RunFlowAsync(deltaKg, method, baselineTimestamp, priorities).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    requestError = ex.Message;
                    resultUnclear = true;
                    DataSourceDebugLog.Warn(LogSource, $"Fuel write strategy request failed | method={method} error={ex.Message}");
                }

                AarBridgeFuelState? previousSample = null;
                AarBridgeFuelState? verifiedState = null;
                AarBridgeFuelState? lastObservedState = null;
                var lastObservedTimestamp = _clock.GetTimestamp();
                var previousTimestamp = lastObservedTimestamp;
                var possibleMutationObserved = false;
                var sampleCount = method == preferredMethod && !resultUnclear ? 2 : 3;
                var stoppedChanging = false;
                for (var sample = 0; sample < sampleCount; sample++)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(sample > 0 ? 650 : 150), _clock, CancellationToken.None).ConfigureAwait(false);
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
                    stable |= method == preferredMethod && !resultUnclear && burnKgPerSecond is not null &&
                        Math.Abs(applied - deltaKg) <= requestToleranceKg + uncertaintyKg;
                    DataSourceDebugLog.Debug(LogSource, $"Fuel write verification | method={method} sample={sample + 1} beforeKg={attemptBefore.CurrentFuelKg:0.00} readKg={current.CurrentFuelKg:0.00} appliedKg={applied:0.00} burnKgPerSecond={burnKgPerSecond ?? 0:0.000} direction={directionMatches} stable={stable}");
                    previousSample = current;
                    previousTimestamp = currentTimestamp;
                    lastObservedState = current;
                    lastObservedTimestamp = currentTimestamp;
                    verifiedState = directionMatches && withinRequest && stable ? current : null;
                    if (verifiedState is not null) break;
                }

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
                    if (requestError is not null) lastError = $"{method}: {requestError}";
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
                LogFuelState(verifiedState);
                return new AarFuelApplyResult(deltaKg, actual, status,
                    status == AarFuelApplyStatus.Partial ? $"{method} applied a stable partial change." : null);
            }

            return new AarFuelApplyResult(deltaKg, 0, AarFuelApplyStatus.Failed, lastError);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (_writingFuel)
        {
            DataSourceDebugLog.Error(LogSource, $"Fuel write result unknown | requestedKg={deltaKg:0.00}", ex);
            return new AarFuelApplyResult(deltaKg, 0, AarFuelApplyStatus.Unknown, ex.Message);
        }
        catch (Exception ex)
        {
            DataSourceDebugLog.Error(LogSource, $"Fuel mutation failed | requestedKg={deltaKg:0.00} beforeKg={before.CurrentFuelKg:0.00} afterKg=unknown appliedKg=unknown", ex);
            return new AarFuelApplyResult(deltaKg, 0, AarFuelApplyStatus.Failed, ex.Message);
        }
    }

    /// <summary>
    /// Lets the bridge write the fuel over time and waits until it has finished. A repeated request with the same ID never
    /// writes twice, so a lost answer can simply be asked for again. The result is unclear when the bridge did not report the end.
    /// </summary>
    private async Task<(string? Error, bool Unclear)> RunFlowAsync(double deltaKg, string method, long startedAt,
        IReadOnlyDictionary<string, int>? priorities)
    {
        var flowTime = FlowTime(_lastFlowStartedAt is { } previous ? _clock.GetElapsedTime(previous, startedAt) : null);
        _lastFlowStartedAt = startedAt;
        var operationId = Guid.NewGuid().ToString("N");
        var expiresAt = (_clock.GetUtcNow() + WriteTimeLimit).ToUnixTimeMilliseconds();
        var accepted = false;
        while (true)
        {
            AarBridgeResponse? response = null;
            try
            {
                response = accepted
                    ? await SendAsync("GET_OPERATION", CancellationToken.None, operationId: operationId).ConfigureAwait(false)
                    : await SendAsync("APPLY_FUEL_DELTA", CancellationToken.None, deltaKg, allowFailedResponse: true, writeMethod: method,
                        operationId: operationId, durationMs: (int)flowTime.TotalMilliseconds, expiresAtUnixMs: expiresAt, priorities: priorities).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && transport.IsConnected && _clock.GetElapsedTime(startedAt) < ResultTimeout)
            {
                DataSourceDebugLog.Warn(LogSource, $"Fuel operation answer missed | operationId={operationId} error={ex.Message}");
            }
            if (response is not null)
            {
                // Rejected before anything was written.
                if (string.Equals(response.Status, "Failed", StringComparison.OrdinalIgnoreCase)) return (response.Error ?? "the bridge rejected the request", false);
                if (response.Operation?.State is "Completed" or "Stopped" or "Failed") return (response.Operation.Reason, false);
                // The bridge restarted in the meantime and no longer knows what it wrote.
                if (accepted && response.Operation?.State != "Running") return ("the bridge no longer knows the fuel operation", true);
                accepted = true;
            }
            var remaining = flowTime - _clock.GetElapsedTime(startedAt);
            if (_clock.GetElapsedTime(startedAt) >= ResultTimeout) return ("the bridge did not report how the fuel operation ended", true);
            await Task.Delay(remaining > TimeSpan.FromMilliseconds(150) ? remaining : TimeSpan.FromMilliseconds(150), _clock, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Spreads a portion over most of the time until the next one, so that the flow has only short breaks.</summary>
    internal static TimeSpan FlowTime(TimeSpan? sincePreviousPortion) =>
        sincePreviousPortion is not { } interval || interval > TimeSpan.FromSeconds(6) ? MinimumFlowTime :
        TimeSpan.FromSeconds(Math.Clamp(interval.TotalSeconds * 0.85, MinimumFlowTime.TotalSeconds, MaximumFlowTime.TotalSeconds));

    public void MarkSimulatorDisconnected() => SetRuntime(AarBridgeRuntimeState.Error, "Microsoft Flight Simulator is disconnected; live fuel transfer is stopped.");

    private async Task<AarBridgeResponse> SendAsync(string action, CancellationToken cancellationToken, double? deltaKg = null,
        bool allowFailedResponse = false, string? writeMethod = null, string? operationId = null, int? durationMs = null, long? expiresAtUnixMs = null, IReadOnlyDictionary<string, int>? priorities = null)
    {
        if (!transport.IsConnected) throw new IOException("Microsoft Flight Simulator is not connected.");
        var request = new AarBridgeRequest(Guid.NewGuid().ToString("N"), action, ProtocolVersion, deltaKg, writeMethod, operationId, durationMs, expiresAtUnixMs, priorities);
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
        if (!string.Equals(action, "HELLO", StringComparison.Ordinal) && response.ProtocolVersion is { } protocol && protocol != ProtocolVersion)
            throw new InvalidDataException($"Bridge protocol {protocol} does not match {ProtocolVersion}.");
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
            SetRuntime(AarBridgeRuntimeState.ConnectedReadOnly, $"{(string.IsNullOrWhiteSpace(diagnostics.FuelReadOnlyReason) ? "The current aircraft has no detected fuel write method" : diagnostics.FuelReadOnlyReason)}. Dry Hookup is available.");
    }

    private static void LogFuelState(AarBridgeFuelState state)
    {
        DataSourceDebugLog.ThrottledDebug(LogSource, "fuel-summary", TimeSpan.FromSeconds(5), () =>
            $"Fuel system | tanks={state.Tanks.Length} currentKg={state.CurrentFuelKg:0.00} capacityKg={state.CapacityKg:0.00} fuelWeightPerGallonLb={state.FuelWeightPerGallonLb:0.00} sampledAt={state.SampledAtUtc:O}");
        if (!DataSourceDebugLog.IsEnabled) return;
        foreach (var tank in state.Tanks)
            DataSourceDebugLog.Debug(LogSource, $"Fuel tank | id={tank.TankId} currentKg={tank.CurrentKg:0.00} capacityKg={tank.CapacityKg:0.00}");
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

    private static bool IsValid(AarBridgeFuelState state) =>
        double.IsFinite(state.CurrentFuelKg) && double.IsFinite(state.CapacityKg) &&
        state.CurrentFuelKg >= 0 && state.CapacityKg > 0 && state.CurrentFuelKg <= state.CapacityKg + 0.05 &&
        state.Tanks.Length > 0 && state.Tanks.All(tank => !string.IsNullOrWhiteSpace(tank.TankId) &&
            double.IsFinite(tank.CurrentKg) && double.IsFinite(tank.CapacityKg) &&
            tank.CurrentKg >= 0 && tank.CapacityKg >= 0 && tank.CurrentKg <= tank.CapacityKg + 0.05);
}
