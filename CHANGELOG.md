# Changelog

<!-- Written for the people who fly with VTSD. The section of a version is published as its release notes. -->

## 0.16.4-rc.4 - 2026-12-24

### New
- **Air traffic control:** the new `ATC` button colors the areas and airports that have open VATSIM ATC, and lists their frequencies and UNICOM in a column of its own, so that the list never covers the map. Click the list header to fold it.
- **Easier start:** every button on the main display explains itself when you point at it, the help starts with the target symbols and colors, and VTSD tells in plain words what to do when the simulator is not connected. Demo traffic is clearly marked.
- **Trail length:** set the trails behind targets from 10 seconds to 10 minutes in the Display settings.
- **AAR Bridge 1.1.10 for MSFS:** VTSD now tells you when your installed bridge is out of date, and the refueling panel has a button that updates it.
- **Correct a callsign:** right-click a target and choose the right callsign from the pilots nearby. It stays until the aircraft leaves your simulator.
- **Shared callsigns:** when one TacticalLink member knows which aircraft is which, members nearby can get the same callsigns. This starts working when the TacticalLink server has been updated.

### Better
- **Smooth turning:** the map and the compass rose turn evenly instead of in steps, also on the tablet.
- **Callsigns:** aircraft flying in formation get the right callsigns much more often, because VTSD follows how the formation joins up, changes shape, and splits. In MSFS it also compares aircraft types. If it still cannot tell the aircraft apart, it shows the flight, such as `HAWK 1-4`, instead of a wrong callsign.
- **Reserved airspace:** the text on the map is shorter, such as `EFD123 14:30Z` for an upcoming booking, and always has the altitude block, such as `FL095-FL245`. The end time appears when you zoom in. The texts of upcoming bookings no longer cover other airspace texts.
- **Less load:** finding callsigns uses far less processor time, and debug logging works in the background and turns itself off after 30 minutes.
- **Tablet:** the bullseye and declutter now work, web pages in the kneepad no longer reload by themselves, and the traffic picture works even if the map cannot start.

### Fixed
- Refueling in MSFS could empty a tank that was already full.
- Disconnecting while fuel was flowing stopped the refueling with an error. It now counts the last fuel and ends normally. This and the next fix start working when the TacticalLink server has been updated.
- Refueling failed when the tanker reached its fuel reserve or the receiver was full. The flow now ends and the aircraft stay in contact.
- Refueling stopped too early or showed the wrong amount when the engines were running.
- The selected tanker, receiver, and request disappeared while the refueling panel was open.
- Old traffic stayed on the display when the simulator stopped sending data. VTSD now shows NO NEW SIMULATOR DATA, and the traffic fades out.
- The callsign of a pilot who had left VATSIM stayed on the target.
- Hotkeys could stop working during a long flight, and the kneepad browser did not come back after a crash.
- VTSD Cloud stayed offline if the network was down when VTSD started.
- Closure and intercepts were wrong at high altitude on the older X-Plane connection.

### Good to know
- **Update the AAR Bridge** if you refuel in MSFS: press UPDATE BRIDGE in the refueling panel, and then restart MSFS. With an older bridge, VTSD does not add fuel while a tank is full.
- **Tablets ask for a code once.** You find it in the Online settings.
- `ATC` is off until you turn it on. The colored area is an estimate and can differ from the one the controller really covers.

## 0.16.4-rc.3 - 2026-12-22

### New
- **Beta versions:** choose under Support whether VTSD offers beta versions. If you turn them off while using one, VTSD offers the latest final version.
- **Full version number** in the window title and settings.

### Better
- **TacticalLink** recovers faster from connection problems, and others see at once when you disconnect. If you run VTSD twice on one account, the newest one stays connected and the other tells why it was disconnected.
- **Airspace bookings** stay visible for up to three hours when the booking service is down, and show their age. The tablet also shows upcoming bookings.
- **Recovery:** VTSD restarts after a crash, and the map comes back if its browser stops.
- **Updates:** the previous version comes back if the new one does not start.

### Fixed
- VTSD could use a lot of processor time when the connection to MSFS failed.
- VTSD closed when it could not save the settings, and one invalid setting reset all of them.
- VTSD could hang when closing.

## 0.16.4-rc.2 (Unreleased)
- Add an optional three-hour V-LARA booking overlay with upcoming reservation labels in desktop and tablet displays.
- Add an isolated, time-limited TacticalLink endpoint for testing two synthetic callsigns from one PC without a simulator or VATSIM sign-in.
- Add a TacticalLink production smoke check for HTTPS, registry availability, and WebSocket authentication.
- Retry failed TacticalLink AAR registry refreshes after one minute and resume five-minute checks after a successful refresh.
- Add a solo TacticalLink relay test using two signed test identities and a temporary loopback server.
- Load browser kneepad pages on demand, release map resources on reload and shutdown, and limit overlapping tablet requests.
- Expire stale SimConnect identity records and old TacticalLink session records to limit memory growth in long sessions.
- Align the desktop compass rose and overlays to the bearing applied by Mapbox. Set the desktop scope update rate and map turn limit from 10 to 120 Hz in Display settings, with 24 Hz as the default. Skip camera updates for very small changes.
- Keep settings and window pinning on the desktop by removing SET and PIN from the tablet toolbar.
- Organize desktop settings into Display, Simulator, Online, Hotkeys, and Support tabs. Keep Save Settings visible and show the tablet display toggle and address under Online.
- Show Privacy and Debug controls directly in the Support tab.
- Update direct TacticalLink peer traffic independently of simulator traffic snapshots so connected peers stay visible when the simulator feed is idle.
- Scan for MSFS traffic out to at least 100 NM even when the display is zoomed in, so VATSIM callsign matching can continue outside the visible range.
- Keep confirmed VATSIM callsigns through temporary gaps or ambiguous matches for as long as the contact is tracked. Revoke a callsign when matching evidence identifies a conflict.
- Extend the evidence window used to resolve competing claims to the same VATSIM callsign from 30 seconds to 3 minutes.
- Add a local TacticalLink traffic test program for peer updates, disconnects, and reconnects.
- Keep close formation traffic visible by filtering MSFS ownship mirrors and handling SimConnect object creation and removal separately.
- Default the minimum tracked altitude to zero and migrate the former 200 ft default once.
- Show moving and identified ground traffic, including slow taxiing contacts whose speed is missing or reported as zero.
- Try direct current-position VATSIM matches before fallback matches and enforce the altitude limit for fallback matches.
- Keep simulator snapshots flowing during VATSIM refreshes and reserve callsigns already supplied by a contact.

## 0.16.2 - 2026-10-11
- Route recognized five-tank Headwind A339X/FBW aircraft through their native refuel controller only; prevent a transient direct SimVar write from being reported as a successful transfer.
- Keep the native refuel controller active while verifying settled simulator fuel read-back, up to 15 seconds, and make the local AAR tester use and verify the same method.
- Initialize the numeric unit required by the A339X/FBW LVar refuel controller.
- Smoke-test fuel addition and removal on the Headwind A339X locally.
- Upgrade the embedded MSFS AAR Bridge to 1.1.9.
- Detect active MSFS fuel write methods and try them in order, accepting a method only after delayed stable read-back confirms the requested direction; continue from a fresh fuel snapshot if a method is rejected or reverted.
- Add Headwind A339X/A32NX native refuel control through its tank target LVars and user-refuel flag, temporarily selecting instant mode for in-flight AAR and restoring the prior rate after verification.
- Expose detected write strategies in AAR bridge capability diagnostics.

## 0.16.1 - 2026-10-10

- Fix duplicate ownship targets in MSFS by filtering traffic mirrors using horizontal distance.

## Unreleased (v0.16.0 draft)

## 0.16.0-alpha.4 - 2026-10-10

- Expand the in-app ? help from a control list into a scrollable guide to setup, traffic, map, TacticalLink/AAR, kneepad, web display and settings.
- Keep previously confirmed callsign labels visible through temporary matcher gaps for 30 seconds; revoke them if supporting evidence does not return.
- Keep range rings at exactly 25%, 50%, 75% and 100% of the selected range and show distinct whole-number NM labels.
- Skip throttled debug message construction entirely when diagnostic logging is disabled.
- Restore WebView2 map message handlers after control reload and recover the map after a WebView2 process failure.
- Detect an unresponsive Mapbox WebView2 renderer with an idle-safe heartbeat and reload it when necessary.
- Index historical traffic samples once per matcher pass and retry failed AAR bridge handshakes at a bounded interval.
- Align the outer selected-range ring and plotted tactical contacts with the compass rose perimeter.
- Keep debug logging lightweight by removing repeated full VATSIM candidate ranking and historical rematching from the live snapshot path.
- Recover the Mapbox WebView2 layer when WebGL context is lost, render frames stop, or map state acknowledgements stop.
- Keep the TacticalLink tanker join control visible and explain when connection or aircraft registry capability prevents joining.
- Export the WASM indirect function table required for MSFS to convert the AAR bridge module to a DLL.
- Export the WASM `malloc` and `free` functions required by MSFS's module loader.
- Retain and export the MSFS 2024 SimConnect version marker from the SDK archive.
- Log AAR CommBus subscription failures and bridge response timeouts even when high-volume debug logging is disabled.
- Print focused WASM CommBus listener and HELLO diagnostics to the MSFS developer console.
- Log each AAR fuel mutation request with its verified read-back or specific rejection reason in the MSFS developer console.
- Restore fuel capability and probe diagnostics in GET_CAPABILITIES responses so writable aircraft are recognized by the desktop adapter.
- Write the recognized five-tank A330 fuel layout through its aircraft fuel quantity aliases instead of directly setting the read-only modern tank SimVars.
- Dispatch MSFS 2024 CommBus responses using the receive ID defined by its SimConnect SDK.
- Report precise MSFS fuel AVar discovery/read failures in the bridge response, app status, and developer console.
- Support both modern and legacy MSFS fuel systems with aggregate-checked legacy tank discovery and per-tank write/readback probes.
- Give VTSD, its watchdog, and updater one Windows app identity and VTSD executable metadata for clearer process identification and taskbar grouping.
- Fall back to a verified in-place bridge update if Windows denies renaming the existing package directory.
- Keep verified AAR fuel write capability when a healthy tank snapshot carries a stale read-only diagnostic.
- Force high-volume data-source debug logging off at application startup; it can still be enabled manually for a diagnostic session.
- Match VATSIM callsigns for simulator traffic up to 100 NM when altitude, motion, and global assignment identify a unique pilot; position-only fallback remains short-range.
- Prefer an MSFS/SDK-specific SimConnect DLL before the bundled client and log whether the loaded DLL exposes the MSFS 2024 CommBus functions needed by the AAR bridge.
- Bundle the MSFS 2024 SDK SimConnect client automatically when the SDK is available at build time, so end users do not need the SDK installed.
- Keep a live SimConnect feed open when an AAR CommBus call produces MSFS's internal exception; fail the bridge request without recycling telemetry and identify the pending bridge action in the error.
- Added tanker-controlled AAR queue management, planned onload changes, astern clearance, HOLD, explicit transfer start/stop, and DryHookup mode to TacticalLink.Server.
- Added receiver-side internal transfer proposal data and cumulative application acknowledgements with operation revision validation.
- Added local KG/LB presentation and specific-amount or FULL receiver requests.
- Added the MSFS 2024 VTSD AAR Bridge, versioned CommBus protocol, desktop adapter, and read-after-write fuel acknowledgement path. The WASM module builds with the installed MSFS 2024 SDK; in-simulator validation is still pending.
- Removed the fallback WASM build's `env.__stack_chk_fail` import, which was present in the module MSFS reported as Failed.
- Routed AAR protocol state through typed `AarClient`/`AarState` modules, kept operational presentation in `AarViewModel`, and moved proposal application into `AarFuelTransferCoordinator`.
- Added the X-Plane 12 built-in Local Web API fuel adapter and a separate 10 Hz ownship pose sampler that does not accelerate normal traffic polling; API unit/capacity assumptions and runtime read/write behavior still require simulator validation. XP12 API negotiation fails closed for unknown versions. The MSFS SDK is not used for XP12.
- Restored the receiver's pending request after reconnect, made queue source and request intent visible, and added tanker-authoritative TOP/UP/DOWN/BOTTOM ordering.
- Added the tanker active-operation summary for receiver, aircraft, request intent, plan, transferred mass, remaining mass, and fuel authorization.
- Added state- and role-aware AAR command enablement; DryHookup does not enable fuel transfer.
- Added bridge status and package management UI, safe Community2024 install/update/uninstall, and an embedded single-file package archive path.
- Distinguishes invalid installed bridge packages from missing packages, supports repair, and preserves the previous package backup if rollback fails.
- Contact loss returns the operation to Astern and revokes clearance; committed-next promotion and reconciliation require a fresh CLEAR ASTERN before another contact clearance.
- v0.16 AAR eligibility is role-capability based and does not enforce Boom/Drogue compatibility. Registry method metadata remains available for conservative flow selection; the 10 kg/s fallback is generic. Broad procedural contact envelopes remain unchanged, and only tanker `START_TRANSFER` authorizes fuel.
- Hardened cancelled in-flight fuel proposals so verified simulator read-backs can settle accounting without restoring fuel authorization; fuel watermarks are scoped to operation IDs.
- Added bounded terminal AAR retention, failure cleanup and queue promotion, DryHookup reconnect reconciliation, and pending-request cancellation when leaving tanker mode.
- Added MSFS AAR runtime diagnostics to `debug.log`, including bridge negotiation, fuel discovery/mutations, runtime transitions, and installer path/stage details. See `docs/msfs-aar-bridge-acceptance.md` before runtime qualification.
- Added draft F-15 and F-16 receiver registry profiles with ICAO designator and boom-method sources in Cloud migration `0005_aar_receiver_seed`.
- Made v0.16 AAR eligibility method-agnostic: enabled tanker/receiver role capabilities are sufficient, while registry method metadata remains available for conservative flow selection and future method-aware behavior. Contact remains a broad procedural region; only the tanker can authorize fuel with `START_TRANSFER`. See `docs/aar-v0.16-policy.md`.

## 0.15.0 - 2026-10-07

- Made TacticalLink aircraft identity and capabilities server-authoritative from the active VATSIM flight plan.
- Expanded the desktop map by equalizing the side control columns and removing excess display margins.
- Moved the desktop intercept readout to the bottom center so it no longer overlaps the heading readout.
- Fixed the top-right window controls so the help button remains visible with the expanded map layout.
- Added opt-in global TacticalLink presence and direct peer telemetry with spatial interest filtering and reconnect handling.
- Added Cloud-issued short-lived identity tokens, per-peer protocol validation and rate limits, and direct callsign ownership safeguards.
- Added configurable 10/20 Hz TacticalLink telemetry, capability status, diagnostics and deployment configuration.
- Corrected 50- and 100-peer load tests to attempt 20 telemetry frames per second per peer.
- Fixed the app footer so connection, traffic and version details fit across the full window width.
- Restored the separate MFD bottom control bar while keeping connection and traffic details in the full-width window footer.
- Fixed VTSD Cloud device-login completion to work with the Neon HTTP database driver.
- AAR simulator fuel transfer and dedicated high-rate ownship sampling are planned for v0.16.0; live simulator acceptance remains pending.

- Added the first global, opt-in TacticalLink protocol/server foundation with transient in-memory presence, spatial interest filtering, capability updates and direct peer telemetry.
- Added VTSD Cloud active VATSIM callsign resolution and short-lived RS256 TacticalLink JWT issuance.
- Added a TAC menu and persistent connection indicator, direct peer traffic tracks, and conservative SimConnect duplicate suppression.
- Prepared a tanker-capability profile field and availability protocol state; fuel transfer and AAR operations remain future work.
- Added TacticalLink reconnect, 10/20 Hz telemetry, interest-radius and diagnostics settings; server expires stale simulator telemetry and clamps client interest to a configured maximum.
- Reserved direct TacticalLink callsigns during VATSIM enrichment, aligned short-skew deduplication with motion, and separated network publishing cadence from simulator polling.
- Added a versioned TacticalLink wire protocol, per-connection sequence reset, per-peer rate limits, malformed-message handling, random public participant IDs and structured operational counters.
- Added expiring shared VATSIM identity caching and a Caddy TLS reverse proxy deployment alongside the internal TacticalLink service.
- TODO for future AAR work: evaluate a dedicated high-rate ownship sampling path for fresh 20 Hz AAR telemetry while keeping normal simulator traffic polling near 10 Hz.

## 0.14.13 - 2026-10-05

- Kept clearly supported callsign assignments when another formation component is ambiguous; weak matches now compete with an unmatched result.
- Replaced exponential callsign assignment enumeration with a polynomial cost-minimization search while preserving unmatched alternatives and stable pairs across plausible assignments.
- Kept fresh traffic visible through brief timestamp alignment gaps using degraded or short-lived retained geometry, without feeding unaligned positions into closure history.
- Added 6/8/10/12/15-contact ambiguous-formation performance coverage and exposed closure benchmark tables in GitHub Actions summaries.
- Added conservative closure regression limits for steady closure, step response, outlier recovery, alignment loss, vector disagreement and source transitions; preserved recency weighting and position-preferred source selection.
- Expanded throttled formation diagnostics with ranked candidate alternatives, generation and revocation details, and disconnect/reconnect ownership events.

## 0.14.12 - 2026-09-28

- Fixed MSFS traffic closure to use smoothed position-based range changes, with velocity-based startup fallback and diagnostics for comparing both calculations.
- Improved closure stability around target teleports and added explicit closure labels and high-speed head-on regression coverage.
- Improved tactical closure responsiveness by weighting recent position-derived range samples more heavily.

## 0.14.11 - 2026-08-23

- Reduced GPU work in the WebView2/Mapbox map layer by lowering camera updates to two per second and disabling unnecessary fade and world-copy rendering.

## 0.14.10 — 2026-08-05

- Fixed long-running memory growth in the WebView2/Mapbox map layer by coalescing map updates and limiting them to four per second.

## 0.14.7 — 2026-07-27

- Improved VATSIM callsign matching for MSFS traffic with conservative kinematic fallback matching.
- Added stronger ambiguity checks and multi-observation confirmation to reduce incorrect callsign assignments.
- Added a short-range fallback for contacts where SimConnect does not provide complete motion data.
- Added regression tests for offset, ambiguous, and incomplete-motion VATSIM matches.

## 0.14.6 — 2026-07-26

- Switched debug report uploads to direct Vercel Blob client multipart uploads.

## 0.14.5 — 2026-07-23

- Improved VATSIM callsign matching with timestamp-aware historical samples and position interpolation.
- Added monitor-local borderless fullscreen mode for multi-monitor setups.
- Added configurable global hotkeys for Windows joystick/HOTAS buttons alongside XInput controllers.
- Added `Ctrl+Shift+F` as the default fullscreen hotkey.
