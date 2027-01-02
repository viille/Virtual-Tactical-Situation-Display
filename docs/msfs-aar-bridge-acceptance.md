# MSFS 2024 AAR Bridge

The v0.16 fuel adapter uses a VTSD-owned standalone WASM package. The bridge only exposes the local aircraft fuel system over MSFS CommBus; TacticalLink queue and operation state remain in the desktop/server domain.

## Build the package

Install the Microsoft Flight Simulator 2024 SDK, then run from the repository root in PowerShell 7 (`pwsh`). If Visual Studio/MSBuild with the MSFS platform toolset is available, the script uses it. Otherwise it compiles and links with the `clang-cl`, `wasm-ld`, WASI libraries, and `MSFS_WasmVersions.a` shipped in the SDK:

```powershell
$env:MSFS2024_SDK = 'C:\MSFS 2024 SDK'
.
src\MSFS.AarBridge\Build-MsfsAarBridge.ps1
```

The script builds `vtsd_aar_bridge.wasm`, prepares a versioned package with a generated `layout.json`, and stages it under `src/TacticalDisplay.App/Resources/MSFS/vtsd-aar-bridge`. It also creates `vtsd-aar-bridge.zip`; the desktop project embeds this archive into the app assembly and single-file release executable. `Test-BridgePackage.ps1` fails CI and releases when the committed package was not built from the current source version. VTSD extracts the archive to a temporary directory, validates every listed file and hash, then installs it into `Community2024`. This avoids relying on single-file content extraction being next to the executable. A build without the SDK cannot produce the module; it must not be treated as an AAR fuel capable release.

## Build and SDK verification status

The package is built with the locally installed Microsoft Flight Simulator 2024 SDK at `C:\MSFS 2024 SDK` using its bundled WASM toolchain and `MSFS_WasmVersions.a`. The fallback `clang-cl` build disables stack-protector instrumentation and exports the indirect function table plus `malloc` and `free`, which MSFS's WASM-to-DLL loader looks up. It also forces and exports `GetSimConnectVersion`; otherwise the archive member is discarded by the standalone linker and MSFS falls back to the last MSFS 2020 SimConnect version. The current package statically exports `__indirect_function_table`, `malloc`, `free`, `GetSimConnectVersion`, and `module_post_sim_systems_update`, which MSFS calls once per frame. Install it and reload the module to confirm MSFS no longer reports the MSFS 2020 fallback. No runtime fuel setter result, aircraft fuel-system behavior, or simulator read-back has been accepted. The bridge detects `NEW FUEL SYSTEM` and selects either indexed `FUELSYSTEM TANK QUANTITY` / `FUELSYSTEM TANK USABLE CAPACITY` values or named legacy `FUEL TANK ... QUANTITY` / `FUEL TANK ... CAPACITY` values. If the flag names a system without readable tanks, the bridge tries the other one. Legacy discovery must match `FUEL TOTAL QUANTITY` and `FUEL TOTAL CAPACITY` before it is accepted. Do not infer runtime support from compilation or desktop fake-bridge tests.

## Runtime safeguards

- The bridge uses the MSFS 2024 CommBus for `VTSD_AAR_REQUEST` and `VTSD_AAR_RESPONSE`.
- The bridge supports both modern `[FUEL_SYSTEM]` and legacy `[FUEL]` aircraft. It tries the system that `NEW FUEL SYSTEM` names first, because some aircraft report the wrong one.
- Modern tank quantity and usable capacity are read per index, also after gaps in the numbering. Tank selections that stand for several tanks are left out when the sum would exceed the larger of `FUEL TOTAL QUANTITY` and `FUEL TOTAL QUANTITY EX1`, which includes unusable fuel. Legacy named tank quantities/capacities are enumerated and checked against aggregate fuel SimVars. The bridge refuses writable capability if discovery is incomplete, aggregates disagree, or any discovered tank cannot pass a same-value setter/read-back probe.
- `UNLIMITED FUEL` withholds every write method. A refused write probe is repeated at most every ten seconds, because the aircraft may still have been loading. A probe that is accepted but not kept puts the fuel of that tank back once, skips the other tanks, and is not repeated until VTSD connects again, MSFS loads another aircraft, or the crew presses `CHECK FUEL LINK`.
- `FUELSYSTEM TANK QUANTITY` leaves out unusable fuel when it is read, but a write sets the whole content. The documentation does not say so. In the default F/A-18 Super Hornet, each write of the value just read took exactly 5 gallons from every tank that had fuel. The bridge adds `FUELSYSTEM TANK CAPACITY` minus `FUELSYSTEM TANK USABLE CAPACITY` to each write. Legacy tanks have no such values per tank, so a legacy aircraft with unusable fuel stays read-only.
- The FlyByWire A380X is written directly. Its fuel protection restores the previous quantities only above 661 US gallons per second, and below that it takes over the quantities it finds. Its five one-gallon engine supply tanks are left out.
- Tanks with the same priority share the fuel by free space when filling and by content when emptying. Every tank write is read back; a final aggregate read-back determines the actual applied mass. TacticalLink gives each aircraft its missing amount with the next portion, and ends the flow after three portions without progress.
- VTSD names each operation and gives it a duration of one to three seconds. The bridge writes it in steps from `module_post_sim_systems_update`. The SDK documentation does not say whether this callback stops while the simulator is paused, so a portion of at most three seconds may still finish then.
- Every operation has an expiry time, 35 seconds after VTSD first sent it. The bridge refuses a request that arrives later and ends an operation that is still running then. It also checks this when a request arrives, because a loading simulator may run no frames. VTSD measures the tanks at the latest after 40 seconds, so it sees everything that was written.
- Up to four failed readings in a row neither end an operation nor change the detected fuel system.
- VTSD and the bridge speak protocol 2 only. VTSD uses no bridge older than 1.2.2, because those take the unusable fuel out of each tank with every write probe. It sends them only `HELLO`, which does not start a probe, and asks for the update; Dry Hookup stays available.
- The A32NX family (FlyByWire A32NX, Headwind A339X) needs its own method, `a32nx-native`. Its engine control puts the previous fuel quantities back after any other change ([EngineControlA32NX.cpp](https://github.com/flybywiresim/aircraft/blob/master/fbw-a32nx/src/wasm/fadec_a32nx/src/Fadec/EngineControlA32NX.cpp)). The bridge borrows the crew's refuel rate for this and retries if giving it back fails. The FlyByWire A380X has the same protection but another tank layout, and is not supported.
- For the A32NX family the bridge moves the refuel targets about four times a second and starts the aircraft's own refueling for each step. The installed Headwind A339X 0.8.1 uses the same refuel script as FlyByWire.
- Tanks are filled and emptied in the order of `Priority` (`fuel_tank_priority` in a legacy aircraft): the highest value is filled first and emptied last. MSFS has no variable for it. VTSD reads it from the `flight_model.cfg` of the loaded aircraft and sends it with each portion, if the tanks and capacities in the file match the running aircraft. Streamed and encrypted aircraft have no readable file. Then the A32NX family and named legacy tanks use a built-in order, with the wings before the fuselage, and other tanks share the fuel.
- If an answer is lost, VTSD never tries another write method. It repeats the operation ID, and measures the tanks if the bridge no longer knows it. A result that cannot be measured within 40 seconds is not acknowledged, and TacticalLink ends the operation.
- After an interruption TacticalLink continues by itself when both aircraft have reported stable fuel for two seconds, the last portion is counted, and the contact still holds. It fails after 30 seconds. A stop or hold by the tanker during the interruption is kept.
- A repeated operation ID returns the original operation and writes nothing. Reuse for another amount is rejected. The bridge remembers 256 operations; a simulator or module restart clears them.
- The bridge does not use aircraft add-on names as an allow-list. If simulator metadata or writes cannot be verified, `fuel.write` is withheld.

## Bridge tests without the simulator

`src/MSFS.AarBridge/Tests/bridge_tests.cpp` runs the bridge source against simulated aircraft with a small mock of the documented SDK calls. The file header has the command. It does not replace the checks below.

## Manual MSFS 2024 acceptance matrix

These checks require MSFS 2024, the SDK-built package, and a real aircraft. They have not been run in this development environment.

Data-source debug logging is optional and should only be enabled for a focused diagnostic run. The WASM Debug window and VTSD's bridge status provide the basic runtime signal without enabling the high-volume data-feed diagnostics. When enabled, the log is written to:

```text
%APPDATA%\VirtualTacticalSituationDisplay\logs\debug.log
```

When built with the MSFS 2024 SDK installed, VTSD bundles that SDK's native SimConnect client so end users do not need the SDK. GitHub builds have no SDK and bundle `src/TacticalDisplay.App/simconnect/SimConnect.dll`, which must come from the MSFS 2024 SDK too. `Test-SimConnectClient.ps1` fails CI and releases when it has no CommBus functions. Runtime prefers any configured or discovered client exposing both required CommBus functions over older clients. The log records the selected DLL and whether `SimConnect_CallCommBusEvent` and `SimConnect_SubscribeToCommBusEvent` were found. If CommBus is unavailable, check the `Loaded SimConnect API` line first; a DLL without both exports cannot support AAR bridge communication.

An MSFS SimConnect internal exception while an AAR CommBus request is pending now fails that bridge request without closing the telemetry session. Inspect the MSFS DevMode **Debug > WASM Debug** window for the `vtsd-aar-bridge` module status and error details if it is not running.

For the first smoke test, inspect the `[MSFS-AAR]` entries and confirm that SimConnect opens, the CommBus response subscription succeeds, `HELLO` returns a matching protocol, `GET_CAPABILITIES` and `GET_FUEL_STATE` succeed, discovered tanks and capacity look plausible, and the same-value write probe either succeeds or records a concrete read-only reason. Then perform a controlled `+10 kg` mutation (or another small amount appropriate to the aircraft), confirm the `appliedKg` in the log, and compare the read-back with the simulator fuel state. Keep the log if any step fails, along with the aircraft used, MSFS build/version, VTSD version and build SHA, and bridge version. Do not rely on screenshots when the log contains the failure details.

| Check | Expected result | Status |
| --- | --- | --- |
| Install from VTSD UI into detected `Community2024` | Only `vtsd-aar-bridge` is created; sibling packages remain unchanged | Pending |
| Single-file release package | Bridge ZIP is embedded in the VTSD executable and can be extracted and installed without files beside the executable | SDK package build, embedded-archive install test, and Release single-file publish pass; simulator runtime pending |
| Install using manually selected folder | Invalid folders are rejected; chosen path persists | Pending |
| Restart MSFS after first install | Package is installed on disk, runtime remains not connected until MSFS loads it | Pending |
| CommBus `HELLO` and protocol match | Bridge version and protocol 2 are reported in the debug log | Pending |
| Protocol mismatch | Runtime reports mismatch; no write capability | Pending |
| Read fuel state | Per-tank quantity/capacity and total kg are fresh and finite | Pending |
| Legacy `[FUEL]` aircraft | Named tank discovery matches aggregate capacity and quantity; unsupported writes stay read-only | Pending |
| Receiver `+100 kg` | Tank quantities increase within usable capacities; read-back reports actual kg | Pending |
| Tanker `-100 kg` | Tank quantities decrease without going negative; read-back reports actual kg | Pending |
| Capacity/empty boundary | Applied mass is partial or zero and never exceeds available headroom/fuel | Pending |
| Repeated approximately 10 kg increments | Each successful increment matches simulator read-back; duplicate request ID does not apply twice | Pending |
| Unsupported aircraft fuel setter | Bridge remains read-only and Dry Hookup remains available | Pending |
| Smooth flow | Tanks change gradually over each portion, without visible one-second steps | Pending |
| Tank order | The debug log shows `Tank order` with priorities for an add-on aircraft; the wing tanks fill before the centre tank | Pending |
| A380X | All 11 tanks are offered, the method is `modern`, and the fuel is kept after the portion | Pending |
| A339X/A32NX smooth flow | Fuel rises in small steps, is kept after the portion, and the EFB refuel rate is unchanged | Pending |
| Pause during AAR | Fuel stops with the simulator and continues afterwards; both aircraft count the same amount | Pending |
| Aircraft change during AAR | The running portion stops and the new aircraft is probed again | Pending |
| Short bridge disconnect during AAR | Fuel stops, and continues by itself within 30 seconds once both readings are stable | Pending |
| Exit MSFS during AAR | Active operation fails and cannot be reconstructed from quantity alone | Pending |
| Update an installed bridge | Previous package remains intact if staging or validation fails; restart is required to load new module | Pending |
| Uninstall bridge | Only `Community2024/vtsd-aar-bridge` is removed | Pending |
| Two-client tanker/receiver transfer | Receiver gain and tanker loss match mutually acknowledged transferred kg | Pending |

## XP12 Web API adapter

XP12 uses its built-in local Web API (X-Plane 12.1.1 or later); it does not use the MSFS SDK or the MSFS WASM bridge. The API client discovers dataref IDs per simulator session, reads current tank mass and aggregate fuel, and only exposes writable capability after a same-value PATCH/read-back probe. Fuel changes are bounded by the calculated per-tank limits and checked against both tank values and the aggregate after every write. A failed, stale, or inconsistent read-back disables further writing and the current operation must stop.

The adapter currently interprets `sim/aircraft/weight/acf_m_fuel_tot` as maximum aircraft fuel capacity, converts pounds to kilograms, and distributes that capacity using `sim/aircraft/overflow/acf_tank_rat`. X-Plane's developer documentation confirms that `acf_m_fuel_tot` is maximum capacity and that `sim/flightmodel/weight/m_fuel[0..8]` are the per-tank values used to fill tanks; it does not specify the capacity unit or the semantics of `acf_tank_rat` on that page. Therefore the unit and capacity distribution assumptions still require validation against X-Plane's current dataref reference and real XP12 aircraft before enabling this adapter for a release. Runtime capability is withheld if the values fail consistency and read-back checks, but those checks do not replace the outstanding aircraft validation. Sources: [X-Plane fuel system](https://developer.x-plane.com/article/the-x-plane-fuel-system/) and [X-Plane local Web API](https://developer.x-plane.com/article/x-plane-web-api/).

During AAR operation, XP12 ownship pose sampling runs at 10 Hz using its built-in Web API. The adapter refreshes fuel at a lower rate. If initialization, connectivity, freshness, capacity validation, or write/read-back fails, XP12 fuel capability is unavailable; traffic continues. The MSFS SDK installed at `C:\MSFS 2024 SDK` was used only to build the separate MSFS WASM bridge described above. No XP12 simulator runtime validation has been performed.

XP12 manual acceptance remains pending: API disabled/forbidden behavior, timeout and reconnect handling, fresh 10 Hz pose during active operation, stock and third-party tank layouts, fuel capacity units and per-tank ratios, same-value write probe, bounded fuel writes, aggregate read-back, disconnect during transfer, and fail-closed behavior. Passing desktop fake-API tests does not establish XP12 runtime compatibility.
