# Changelog

<!-- Technical changes, for developers. The published notes for users are in docs/release-notes. -->

## 0.17.0-rc.12 - 2027-01-02
The published notes of this version cover everything since 0.17.0-rc.6, because 0.17.0-rc.7 to rc.10 are no longer available.

- QNH list: a setting for its range, 20 to 300 NM, in the `Functions` tab (`QnhRangeNm`, 100 NM by default). Show the values as `Q 0990` or `A 2923`, all in one unit, and change the unit with a click on the list on the scope or a tap on the tablet (`QnhInInches`, hPa by default). hPa is rounded down when converted, as in a METAR.
- AAR: hide `UPDATE BRIDGE` in the TAC view when the new bridge is installed already and only MSFS has to be restarted (`AarBridgeUpdateNotice.NeedsInstall`). The button had no visible effect then.

## 0.17.0-rc.11 - 2027-01-02
- AAR: stop the write probe of the MSFS AAR Bridge from draining the aircraft (bridge 1.2.2). MSFS leaves unusable fuel out of the tank quantity that it reports, but a write sets the whole content. Each probe took the unusable part out of every tank with fuel, 5 gallons each in the default F/A-18 Super Hornet, and a failed probe was repeated every ten seconds. The bridge now adds the unusable part to each write. A probe that is not kept puts the fuel back once, skips the other tanks, and is not repeated by itself.
- AAR: refuse bridges older than 1.2.2 (`MsfsAarFuelAdapter.DescribeUnsafeBridge`). VTSD asks them only for their version, which writes nothing.
- Take `SimConnect.dll` and the tools for the bridge from the MSFS 2024 SDK 1.8.3 (before: 1.8.1).

## 0.17.0-rc.10 - 2027-01-01
Replaces 0.17.0-rc.9 of the same day, which had everything from the entry about showing a TacticalLink aircraft once.

- Add `CHECK FUEL LINK` to the TAC view (`MsfsAarFuelAdapter.CheckAsync`, `AarViewModel.CheckFuelLinkAsync`). It asks SimConnect.dll, the AAR Bridge, and the tanks with the reading commands only, and then waits up to eight seconds for the answer of the server to the regular fuel status. It sends no fuel status of its own, because that would reset the counting of a refueling. The result is in the log.
- Ask after a crash whether a short report may be sent (`CrashHistory`, `CrashReportDialog`). Crashes come from the log, the watchdog, and the Windows event log, are counted once each, and are grouped by error and place. The report has the last 120 log lines before the crash and goes to the same place as a debug report (`crash-report.txt`). It replaces the message `Crash log recovered`.
- Recognise a crash outside .NET (`EndsCleanly`). It leaves no line of its own in the log, so an older `Clean shutdown` line hid the crash message and deleted the dump.
- AAR: write a refueling number, the first six characters of the operation id, to the logs of both aircraft and the server (`RefuelingNumber`). Each fuel portion is always in the log of the aircraft. The server logs each step, refusal, and portion without names or participant ids. Apps and servers of older versions work together with the new ones. Only the log lines of the server need its update.
- Test the match of TacticalLink aircraft with a part of a real recording. It has no names, times, or places (`make-extract.py`).
- Keep `SimConnect.dll` loaded until VTSD ends. VTSD unloaded it after each session and check, while a background thread of the DLL could still be in it, and then crashed (`SimConnect.dll_unloaded`, 0xC0000005).
- Send to SimConnect from one thread at a time (`_sendLock`). The requests for aircraft data and the messages to the AAR Bridge share one buffer in the DLL without a lock, so they could garble each other.
- Log the crash dump settings of Windows at the start instead of writing them to HKCU, where Windows ignores them (`LocalDumpConfigurator.LogDumpSettings`). Full dumps need `DumpType` 2 in HKLM, which takes administrator rights.
- Write events (`INFO`) to the log also while debug logging is off, at most ten per minute and source (`DataSourceDebugLog.Info`). They include connections, the loaded aircraft, and failures that were only logged as events, such as a tablet display that did not start. Before, a log without debug logging had nothing but warnings about the time before a fault.
- Log the full version with the release candidate, the .NET and Windows versions at each start, and the version of the loaded `SimConnect.dll`. `metadata.json` in a debug report has the full version too (`fullVersion`). The server still gets the version without the suffix.
- Always log that TacticalLink connected. The setting `Include TacticalLink in the log` decided only on that line. It now decides on the callsign in it, and its text says so.
- Keep the newest crash dump for 14 days (`DeleteOldCrashFiles`). Each start after a normal exit deleted it, often before a report was sent.
- Debug report: leave crash dumps out of the logs, and add the newest one only when the user ticks it, because a dump can hold sign-ins. Add `Save as file`. A package over the 100 MB limit of the server can only be saved. Changing a choice after the review asks for a new review.
- Show a TacticalLink aircraft once in MSFS, on the scope and in Tacview. MSFS answers 0 for `GPS GROUND TRUE TRACK` of every aircraft but the own one, so each simulator copy seemed to fly north and matched its TacticalLink track only on a northerly course. The heading is used instead, which also corrects the closure speed of other traffic.
- Keep a confirmed match in a turn, when the two samples differ in age and direction (`TrafficDeduplicator`).
- AAR: update an installed MSFS AAR Bridge at the start when it is older than the one in VTSD (`UpdateInstalledAarBridgeAsync`). A missing bridge is never installed. When MSFS holds the files, the update is tried once more after MSFS has closed, and `UPDATE BRIDGE` stays available. MSFS loads the new bridge at its next start.
- AAR: a bridge update that fails because a file is in use keeps the old bridge and leaves no backup folder in `Community2024`.
- TacticalLink server: make the contact area of a boom 25% longer, wider, and deeper (`AarContactAreas.ForBoom`). The areas of the hoses stay. With one receiver at a time, a tanker that also has wing hoses keeps the boom capture at 18 m to each side, so that it does not reach the hoses.
- TacticalLink server: keep the clearance when the contact is lost (`LoseContact`), on a boom and on a hose. The contact returns by itself when the receiver is back in the area. Fuel that was flowing continues by itself too (`ResumesFuel`), once the last portion is counted. `HOLD` takes the clearance away and prevents this.
- TacticalLink server: hold a contact without fuel flow to the release limits, as during the fuel flow. At the edge of the capture area, the contact would otherwise come and go.
- Correct the shared tanker track from the holding that the tanker flies (`HoldingDetector`), in each turn from the second one on. It comes from the flown positions, because no common way exists to read a holding from the flight management system of an add-on, and works in every aircraft and simulator. Nothing is sent for differences within 1 NM, 2 degrees, or 20 kt. `USE MY POSITION` fills in the holding once it is known. No server change is needed.
- List the QNH of the airports within 100 NM of the own aircraft at the end of the ATC list, on the scope and tablet (`QnhList`, `VatsimAtcService.LoadQnhAsync`). It comes from the METARs of every airport at `metar.vatsim.net`, read every five minutes while `ATC` is on. Airports without a METAR and reports older than two hours are left out. Not shown in a replay.
- Set the bullseye with a click on the map: `BE` > `CLICK ON MAP` on the scope, and `BE` and a tap on the tablet, where a second `BE` asks for the coordinates as before (`ScopeProjection.UnprojectFromScope`). The button says `BE SEL` until then. Clicks outside the selected range are ignored, because a bullseye there is not drawn.
- AAR: MSFS AAR Bridge 1.2.1 reads `FUEL WEIGHT PER GALLON` in `Pounds`, the unit in the SDK documentation. MSFS 2024 gave no unit for `Pounds per gallon`, and bridge 1.2.0 then refused to read any fuel.
- AAR: CI and releases fail when the bundled `SimConnect.dll` has no CommBus functions (`Test-SimConnectClient.ps1`). With the old file, VTSD could not reach the bridge on computers without the MSFS SDK.
- Server: a refused fuel command says whether the tanker or the receiver is not ready, and why (`EnsureFreshFuelState`).
- Always log each refueling state, such as a lost contact, and each refused refueling command (`AarClient.LogChanges`).
- Move all projects, the server image and the build to .NET 10 (LTS, supported until November 2028). The support of .NET 8 ended in November 2026. The app still brings its own .NET, so users install nothing, and the server gets it with its image. `global.json` keeps the build on SDK 10, because the build machines of GitHub use the newest installed one.
- Update Markdig to 1.8.0, WebView2 to 1.0.4443.33, NAudio.WinMM to 2.4.0, Microsoft.Extensions.Http to 10.0.16, the test packages, and the GitHub actions.
- The fake server of the Cloud tests refuses a cancelled request like a real connection. .NET 10 no longer checks for a cancellation when it reads content that is already in memory.

## 0.17.0-rc.6 - 2026-12-29
- Tablet: load the page again after VTSD has been updated (`WebDisplayServer.IsCurrentPage`). The pairing survives an update, so an open page kept running its old script. Each request now carries a hash of the page, and a page without one, from an earlier version, is loaded again too.
- Show push numbers as a light badge in a column of their own, in the ATC list of the tablet and the scope, independent of the chosen ATC color.
- Remove the simulator copy of a TacticalLink aircraft as soon as the match is confirmed (`SuppressedDuplicateContactIds`). It stayed on the scope and in the Tacview recording for up to 12 seconds.
- Keep a confirmed match through a gap of up to three seconds in the telemetry while the copy stays on the predicted path (`TrafficDeduplicator`). After one second, the copy came back and became a new aircraft in Tacview.
- Show `VATSIM SIGN-IN EXPIRED` in the status bar when VTSD Cloud no longer accepts the session, at the start or while VTSD runs (`CloudSessionMonitor`). A click opens the `VATSIM account` box. The refused token is kept, so the warning returns at each start until the user signs in or disconnects. Not shown when offline or after a sign-out.
- A cancelled or failed sign-in returns to the state from before it, instead of always to signed out.
- Show the `AAR Bridge` box in the settings with every data source while the installed bridge needs an update and air refueling is on (`ShowAarBridgeSettings`). `AAR BRIDGE: ACTION NEEDED` in the status bar is now a link to `UPDATE BRIDGE` in the TAC view.
- Show `SIGN IN WITH VATSIM` in the TAC view in the place of `CONNECT TO TACTICAL LINK` until the user has signed in. It opens the `VATSIM account` box in the settings.
- Move the VTSD Cloud window into a tab of the settings (`CloudSettingsView`), and remove its own sign-in and `OPEN VTSD CLOUD`. The choices are saved when the tab or the settings are left, and before a sync, which used to drop them.
- Keep the choices for collections that are not in the list when it is saved (`CloudOverlaySettingsStore`).

## 0.17.0-rc.5 - 2026-12-28
- Show the notes of every version between the installed and the offered one in the update window (`UpdateReleaseSelector.SelectNotes`), newest first. Beta versions are left out when they are turned off. The release list is read once more when an update is found; without it, the notes of the offered version are shown.
- Add a `VATSIM account` box to the settings (`SettingsWindow`) to sign in with VATSIM and to sign out on this computer. Opening VTSD Cloud or the first-start guide cancels a sign-in that still waits for the browser.
- Give the magnetic variation in Demo (10 degrees east) and X-Plane Legacy (offset `0x02A0`, zero means unknown), so that `Magnetic north` works there. Without a variation, headings stay true and are marked `T`.
- Display: with north up, turn the ownship symbol at the turn rate. Move the map after a quarter of a pixel instead of a whole one, also in straight flight with heading up.

## 0.17.0-rc.4 - 2026-12-28
- Server: refuse a change of the planned fuel or to a dry hookup while the last portion after `HOLD` or a stop is still being counted, or after either aircraft has moved fuel. A change to a dry hookup at that moment counted the portion as zero.
- Server: keep the amount that the tanker chose when a refueling is changed to a dry hookup and back (`ApprovedKg`), and check it again. The full request came back instead.
- The tablet sends the id of the refueling with each command for one receiver (`WebAarPanel.RunFor`). A late tap could reach another receiver when the button said the same for both. `BREAK AWAY` is still never refused.
- `QRA`: remove a scramble that gets older than two hours while it is shown, ignore an answer from before it was turned off, and stop a VATSIM download that takes more than 30 seconds. A stalled download ended the position updates.
- Load a cloud collection again when its access returns with the same version, also one with an offline copy.

## 0.17.0-rc.3 - 2026-12-27
- Add a `QRA` button (`QraViewModel`, `QraService`) that shows the accepted scrambles of vFiAF on the scope and tablet, with whether the target is still on VATSIM and its bearing, distance, and altitude. It selects the target for `INT` once when it is the only one and is in the traffic. It reads `https://backend.virtualfiaf.org/qra` once each time it is turned on and keeps the result in memory. The VATSIM data is read every 15 seconds, only when there is an accepted scramble. Scrambles older than two hours are left out.

## 0.17.0-rc.2 - 2026-12-27
- Server: report tanker mode as off after the app of a tanker restarts or its callsign or aircraft type changes. The app showed it as on while the server refused every tanker command. A changed callsign or type now also removes the shared track.
- Server: tell a receiver at once that it is back in the queue. It saw the old instruction until the next refresh.

## 0.17.0-rc.1 - 2026-12-27
- ADIZ warning on the scope and tablet (`AdizMonitor`): when the ground track reaches the ADIZ within two minutes, or closer than 5 NM and closing by at least 20 kt, and `ADIZ - TURN AWAY` inside it. There are no warnings below 40 kt, because some airfields are inside the ADIZ.
- The warning has a `CLEARANCE` button on the scope and tablet. It silences the ADIZ but not the Russian border, and is not saved. An `ADIZ CLEARED` mark shows that it is on, and turns it off.
- Sounds for these warnings (`AlertSoundPolicy`, `AlertSoundPlayer`): a tone and a voice, repeated every 10 to 15 seconds until acknowledged. The voice is made in advance with Kokoro-82M (`af_kore`, speed 0.88, Apache 2.0). They are played with NAudio.WinMM (MIT).
- A general `ack` action: a hotkey without a default key, or a click or tap on the warning. It silences the current alert until it gets worse; across the border for a minute.
- An `ACK` button in the warning, on the scope and tablet, and a reminder in the status bar while the `ack` hotkey has no key (`AckHotkeyReminder`). The status bar goes on to a second line in a narrow window.
- A Sound tab in the settings: off, tone only, or tone and voice, volume, output device, and a test.
- Add a refueling panel to the right of the scope (`AarPanel`) for the tanker or the receiver, in place of the controls in the TacticalLink menu. It has signal lights, measured fuel rate, distance and closure, one large button for the next step, the radio call for each phase in the vFiAF phraseology, and `BREAKAWAY` at the bottom. While it is closed during a refueling, `BREAKAWAY` is beside the scope. No server change is needed.
- Show the same refueling panel on the tablet (`WebAarPanel`). It opens and closes separately from the computer. Each tap names the button text or the request it was for, so a late or double tap cannot give another clearance.
- Give the receiver an air-to-air TACAN to the tanker, drawn as a cockpit instrument (`TacanDial`), with bearing, slant range, and the track of the tanker on the course arrow, bar, and TO/FROM flag, and show the altitude difference. The tanker sees the distance and arrival time of each receiver (`AarRendezvous`). It uses the positions from TacticalLink and needs no server change.
- Server: detect contact at the wing hoses of a tanker (28 m to each side for a probe receiver, instead of 18 m), and use the fuel rate of the boom only for boom receivers.
- Server: give a stopped portion of fuel 20 seconds to be counted instead of 8, as for a running one, and end the flow when what is left is too small to count. Both could leave the refueling suspended until `RECONCILE`.
- A new connection to the same simulator, for example after the callsign lookup is switched, no longer ends the flight report and the recording. An ADIZ clearance ends with the flight.
- Show the vFiAF call `BREAK AWAY` in the refueling panel.
- Share the racetrack of a tanker (`TankerTrack`, `SET_TANKER_TRACK`): anchor point, inbound course, legs, side, flight level, and ground speed. It is on the map of the tanker and, with the refueling panel open, of everyone nearby, with the time to the next turn. Arrival times follow the track through its turns. The TacticalLink server must be updated first; until then only the tanker sees it.
- Open the settings in their own window (`SettingsWindow`) beside the scope. It keeps its place and size, follows the pin, and saves changes without a button.
- Bingo fuel (`BingoMonitor`, `FuelUseMeter`) for an airport from the VAT-Spy data or an available tanker: the fuel and time to leave on the scope and tablet, with calls five minutes before, at bingo, and when the destination is out of reach. The use is measured for each mile over the ground, without fuel that is transferred. MSFS fuel comes from SimConnect, so the AAR Bridge is not needed.
- Add a `Functions` tab to the settings: ADIZ and border warnings, TSA and TRA calls, bingo fuel, air refueling, refueling calls, tanker guidance, and tanker tracks can each be turned off.
- Number the open ATC stations (`PushNumberClient`, server module `push-numbers`), so that a flight can call "push 4". A number belongs to its station and is the same for everyone. It stays for 15 minutes after the station was last seen, and is used again only more than 1000 NM away. ATIS has no number. The server must be updated for this; with an older one the list has no numbers.
- Choose the buttons beside the radar (`ScopeButtons`) in the `Functions` tab and the first-start guide: all, only the essential ones, or each separately. The tablet follows. Hotkeys still work, and a hidden `DCLR`, `INT`, `KNEE`, or `TAC` comes back while it is on.
- Flight report (`FlightTracker`, `FlightReportWindow`): finds the takeoff and landing from `SIM ON GROUND` (MSFS) or `onground_any` (X-Plane 12), and otherwise from speed and height. Block and flight times, the own VATSIM flight plan, fuel used, given, and received, distance, highest altitude, and time in active TSA and TRA areas, copied by a click on a line or all at once. The last 30 flights are kept in `flights.json`.
- Record flights as Tacview files (`TacviewWriter`, `FlightRecorder`), off by default: own aircraft, traffic with names and symbols, warnings, and refueling steps. The own aircraft also has indicated airspeed, Mach, G-force, and angle of attack. Aircraft within 10 NM are recorded up to five times a second and others once a second.
- Stop a data source safely when it has only just started, for example when the source is changed twice quickly. It could fail with an error.
- Replay a recorded flight in place of the simulator (`TacviewReader`, `FlightReplay`, `ReplayFeed`, `ReplayBar`): pause, time line with events, and up to 16 times the speed. The source in the settings, the target marks, and the flight log stay as they are, and nothing is sent to TacticalLink. The recording now also has the magnetic variation, as a comment.
- Read bank and pitch of the own aircraft and the traffic in MSFS and X-Plane 12, and share the own ones over TacticalLink in the fields that were empty until now.
- Ask about extended telemetry in the first-start guide instead of a separate box.
- Show a first-start guide (`FirstStartWindow`) on a new installation: simulator, VATSIM sign-in, and connection test. It opens again from the settings under Simulator. The test asks the TacticalLink server for `/healthz` and does not connect, so it does not share the position.
- Do not show a new simulator as connected because the previous source was. With XPUIPC this never corrected itself.
- Save a changed simulator at once, not only when the settings close.
- Choose the colors of active reservations, upcoming reservations, and open ATC (`MapColors`) in the settings under Colors, with a live preview, for the scope and the tablet, with a button for the defaults. There are six ready colors, and sliders for any other. Red is not offered, because it means the ADIZ and danger.
- List the hotkeys directly in the settings, without a second window. A key or button that two actions share is marked, and Delete now also removes a gamepad or joystick button.
- Edit the callsigns that always get a symbol in the settings under Traffic.
- Show unknown targets as a white dot instead of a red one, which looked like an enemy.
- Use plainer words in the settings, and show the AAR Bridge only when MSFS is chosen.
- Choose fuel or dry-hookup for a request with two buttons. The first request in the queue is selected.
- Play refueling (AAR) calls: the tanker hears a new request, contact, disconnect, and refueling complete, and both crews hear a breakaway. Lost contact also calls when the connection is the reason. One sound plays at a time, and breakaway interrupts all others. No change to the TacticalLink server is needed.
- Show a briefing PDF on a kneepad page, on the desktop and the tablet, with page turning, zoom by wheel, buttons, or pinching, and dragging. The page that was open is remembered. The kneepad hotkeys turn the pages of the PDF before they go to the next kneepad page. The file is drawn by Windows and stays on the computer.
- Warn about active TSA, TRA, and Local TRA areas and free-form bookings (`AreaMonitor`): 60 seconds before entering, 30 seconds before leaving at the side or the altitude limit, and 15 and 5 minutes before the reservation ends. Areas side by side count as one. Flight levels are compared with the pressure altitude of MSFS and X-Plane 12. Each call sounds once.
- Show the Russian side of the border as a forbidden area (`AdizAirspace.CreateForbiddenArea`). It is made from the border in the outline of EFD400. Its other sides, in the Gulf of Finland and inland, are approximate and are drawn without a line.
- AAR: MSFS AAR Bridge 1.2.0 with protocol 2 spreads each portion over one to three seconds (`module_post_sim_systems_update`) and never writes a repeated operation twice. It finds tanks after index gaps, tries both fuel systems, and offers only confirmed write methods. Protocol 1 is removed: VTSD asks for the update when an older bridge is installed.
- AAR: MSFS AAR Bridge 1.2.0 ends every operation before VTSD stops waiting for it (`expiresAtUnixMs`), tolerates short read failures, accepts aircraft with unusable fuel, retries giving back the A32NX refuel rate, and parses requests without recursion.
- AAR: fill and empty the tanks in the aircraft's own order. `MsfsTankPriorityReader` reads `Priority` from `flight_model.cfg`. The A32NX family is refueled in steps instead of all at once, and the `aliases` write method is removed.
- AAR: leave out the tiny engine supply tanks of the FlyByWire A380X, so that its fuel tanks can be refueled.
- AAR: measure the tanks after a lost bridge answer instead of reporting zero or trying another write method. A result that cannot be measured is `Unknown` and is not acknowledged.
- AAR: the TacticalLink server evens out partial writes with the next portion and continues by itself after a fuel interruption (`RecoverFromFuelInterruption`). The server must be updated for this.
- TacticalLink server: several receivers for one tanker (`AarStations`), two on the wing hoses or one on the boom or the center hose, with a contact area for each and one common fuel account. A tanker app has to ask for it with `severalReceivers` in `JOIN_AS_TANKER`. See `docs/aar-multi-receiver-plan.md`.
- TacticalLink server: the queue of a tanker has no limit of eight requests anymore.
- Refueling calls for both crews when the fuel starts to flow, when the refueling stops because of a fault or a lost connection, also the own one (`NoteConnectionLost`), and when it continues.
- Without a warning, the `ack` hotkey presses the large button of the open refueling panel when that is a step forward (`AckContinuesRefueling`, on by default). It does nothing for three seconds after a warning, and it never stops the fuel or disconnects.
- Fixed in the app and in the server, and either one is enough: a tanker did not see a new request until it connected again.
- Refueling panel for several receivers (`SeveralReceivers`, off by default): a tile for each boom and hose, buttons that name the receiver, `CALL TO LEFT` for the next one, and `BREAK AWAY - ALL`. A waiting receiver sees its place in the queue and who is at the tanker. The tablet has the same as a list. The map of the tanker marks each receiver with its boom or hose (`AarStationMark`), and the voice says it before the call (`AlertCall`).
- Receivers can choose a tanker that is busy, and wait in its queue. The server already allowed it.
- TacticalLink server: a refueling and a request wait 60 seconds instead of 12 for a crew that has lost the connection, and the refueling continues by itself when both are back (`ContinueWhenBothAreBack`). The tanker gives the clearances again. `RECONCILE` is now called `CONTINUE REFUELING` in VTSD and is rarely needed.
- TacticalLink: repeat only commands after a reconnect, not periodic messages, for two minutes instead of 24 hours, and at most ten a second.
- X-Plane 12: a fuel write that was sent but cannot be measured is `Unknown`, as in MSFS, and no longer zero kilograms.
- MSFS: ask the AAR Bridge again every ten seconds when it could not read the tanks at first (`RetryFuelReadAsync`).
- TacticalLink server: a refueling that was already suspended ends when a crew leaves (`LimitSuspension`), a restarted program cancels its requests for the other crew too, and the oldest command results are forgotten instead of refusing new commands.
- Tablet: accept the pairing code only on the page, where a wrong one costs a second.
- Write warnings and errors to the log also while debug logging is off. A repeated one is written every ten minutes, and each source at most ten times a minute (`WarningLimiter`).
- TacticalLink server: the contact areas match the hoses and the boom in the A330 MRTT add-on, and a receiver behind a wing hose may be level with the tanker (`AarContactAreas`).
- TacticalLink server: a `FULL` request follows the free space of the receiver during the transfer (`FillsToTheEnd`). The amount was fixed when the tanker accepted, so the fuel used after that was missing at the end.
- TacticalLink server: a receiver that never comes back after a lost connection no longer holds the next receiver or the returned tanker.
- TacticalLink server: one member can add at most 256 stations to the push numbers.
- Fuel amounts may be typed with a thousands separator, such as `1,500` (`FuelAmount`).
- `FlightLogStore` does not write over saved flights that it could not read.
- Remove code that nothing used: the `TacticalDisplay.Rendering` project, `CsvCacheService`, the plaintext `FileFallbackTokenStore`, `AarBridgeFuelDistributionPolicy`, two diagnostic methods of `VatsimCallsignMatcher`, and unused members, parameters, styles, and usings.
- Remove `src/SimConnect.dll`, a copy of `src/TacticalDisplay.App/simconnect/SimConnect.dll`.
- Store `ADIZ.geojson` with six decimals and one area per line. It shrinks from 2.3 MB to 0.5 MB, and no point moves more than 10 cm.
- Update the setting names in `config/display.json`: `TrailLengthSeconds` instead of `TrailLengthSamples`, and no `RenderRateFps`.

## 0.16.4 - 2026-12-27
All changes since 0.16.2, the previous final version. The release candidate sections below have the details.
- Display: turn the map, compass, and scope together at 60 Hz (`TurnRateHz` replaces `RenderRateFps`), and draw less for each frame (`ScopeTextCache`, `TrailThinner`, `OutlineSimplifier`).
- Airspace: always draw the ADIZ, show V-LARA bookings up to three hours ahead, and keep bookings through feed outages.
- ATC: outline open VATSIM area control, draw approach areas with a soft inner edge, mark open airports with their services, and list their frequencies beside the map.
- Traffic: show moving and identified ground traffic, and aircraft below 200 ft. The minimum tracked altitude is now zero, and the former 200 ft default is migrated once.
- Targets: mark any target as friend, enemy, package, support, or unknown. Do not show the ownship as an MSFS target.
- Callsigns: match with trajectory evidence over about ten minutes and the MSFS aircraft type, correct them by hand, and share them over TacticalLink.
- Recovery: restart after a crash or a dead render thread (`RenderThreadMonitor`), recreate the map and kneepad browsers, keep running when settings cannot be saved, and limit the time of every shutdown step.
- Updater: compare versions by semantic-versioning precedence, offer beta versions by choice, check the new file before replacing the installed one, and restore the previous version when an update does not start.
- Updates: check for a newer version from the settings, and start the installed version again when an update cannot be installed.
- Tablet: require a pairing code on other devices, compress `/api/snapshot`, and work without WebGL or internet access.
- TacticalLink: detect silent connections, limit reconnecting, and report stalled server loops from `/healthz`. The server has changed since 0.16.2 and is updated separately.
- AAR: embed MSFS AAR Bridge 1.1.10, which no longer empties full tanks, and correct the fuel accounting. AAR stays experimental until its live test with two aircraft in 0.17.
- Cloud: send usage events only with consent, follow the owner's offline setting, and keep syncing when one collection fails.
- Releases: run the tests, and check the bridge package, release notes, and changelog before publishing.

## 0.16.4-rc.11 - 2026-12-26
- TacticalLink: ask the server for the refueling state when the connection opens and then every five seconds. Each answer led to the next question, which used up the message limit of the server.
- Callsigns: keep the matches when the own pilot is missing from the VATSIM data, for example during an outage.
- Updater: start the installed version again when an update cannot be installed.
- `Clear WebView Cookies` clears the browser data of the kneepad through WebView2 (`KneepadBrowserData`). It looked in the wrong folder and signed nobody out.

## 0.16.4-rc.10 - 2026-12-26
- MSFS: do not show the ownship as a target. The traffic scan returns the user aircraft with an object ID that varies, and it was compared with the constant 0. It is now recognized by `IS USER SIM`, which is trusted only within 500 m of the ownship so that a wrong flag cannot hide players farther away.
- `OwnshipMirrorFilter`, which finds other copies of the ownship, allows for the distance flown between the two samples. At 470 kt its 5.6 m tolerance was passed in 23 ms.
- Check for updates from Settings > Support > Updates. `UpdateCheckService` now throws when the releases cannot be read, which looked the same as having the latest version.

## 0.16.4-rc.9 - 2026-12-26
- Mark a target as package or support by clicking it, or choose its symbol in the right-click window (`TargetMarks`). These two could be set only in `package.json` and `support.json`. New marks have new numbers in `manual-targets.json`; older versions show them as unknown.
- Forget the marks, names, and label positions of MSFS targets at every start (`TargetMarks.ForgetMsfsTargets`), because MSFS gives the same numbers to other aircraft on the next flight. A restart after a crash keeps them.
- Moving the label of a target listed in `friends.json` no longer turns it into unknown.

## 0.16.4-rc.8 - 2026-12-26
- AAR: notice joining and leaving tanker mode. The server answered `JOIN_AS_TANKER` but never sent the new operational state to the tanker itself, so `AarClient.IsTankerJoined` stayed false. The app now takes it from the answer (`TacticalLinkClient.SetLocalOperationalState`), which also works with the present server, and the server sends `CAPABILITY_UPDATED`.

## 0.16.4-rc.7 - 2026-12-25
- Draw open center sectors (`_CTR`, `_FSS`) as a thicker blue outline with a narrow, dim inner band on the scope and tablet. The fill tinted the whole map inside a large sector such as `EFIN_CTR`.
- Draw open approach areas with a thin outline and a wide band that fades inwards (`AtcSector.IsApproach`), including towers with radar service such as `EFRO_R_TWR`. The areas come from the latest release of the SimAware TRACON Project and are cached for a week. Without them, approach is shown only at its airport.
- Write the open services of each airport (`D G T A`) under its dot (`AtcSector.Services`).
- Approach positions without a known airport are placed by their area instead of being listed as not on the map.

## 0.16.4-rc.6 - 2026-12-24
Cloud only. The display, traffic, and refueling are the same as in 0.16.4-rc.5.
- Send the Cloud usage events only when diagnostic telemetry is allowed, with the anonymous installation ID and without the session token (`CloudTelemetryConsent`). They were sent regardless of the setting, but the service rejected them.
- Follow the owner's "Allow offline use" setting (`allowOfflineCache`). A forbidden copy is removed when the collection list is read. Service migration 0008 allows copies for existing collections and has been run.
- Show the sign-in code (`userCode`) when the service sends one. It comes with the next update of the service.
- Sync the other collections when one cannot be read (`SyncAllAsync`), and update collections without an offline copy when their version changes (`NeedsSync`).
- Show errors such as a full disk in the Cloud settings. They ended the app from `async void` handlers.
- Create Release Tag: do not take every new tag for an existing one. `git rev-parse` prints an unknown name back.

## 0.16.4-rc.5 - 2026-12-24
- Mark air refueling (AAR) as experimental in the TacticalLink panel and the help. Its live test with two aircraft moves to 0.17.
- Updater: check that the new file is a complete x64 program before replacing the installed one (`UpdateInstallation.IsCompleteProgram`). Windows answered a damaged file with an error window, and the previous version came back only after someone closed it.
- Give the map its own WebView2 folder (`WebView2-map`). Recent runtimes refuse to open the windowed kneepad pages in the browser of the composited map (`0x8007139F`), so web pages in the kneepad stayed empty. Handle a kneepad change that arrives during a failed attempt.
- Always draw the ADIZ (EFR100, EFD400) at full strength on the desktop and tablet, also when `LARA` is off or the areas are dimmed, and show it at startup before the reservations have been downloaded.
- Thin the ADIZ outlines from 23941 to about 4000 points when they are loaded (`OutlineSimplifier`, at most 9 m off the original line). They were projected and drawn in full on every frame.
- Skip the MSFS closure diagnostics when debug logging is off. They calculated the whole picture once more for every snapshot.
- Compress `/api/snapshot` with gzip when the browser accepts it.
- Tablet: turn the map on every frame of a turn together with the scope. Only the scope was animated, and the map turned twice a second.
- Move the desktop map in straight flight whenever the aircraft has flown a pixel instead of twice a second.
- Draw turns 60 times a second. The map page interpolates the timed headings on its own frames (about 0.25 s behind the simulator in all), and the scope follows the bearing that the map shows. Without the map, the render timer draws the turn at this rate. The `RenderRateFps` setting is replaced by `TurnRateHz`; a changed value is kept.
- Recalculate the picture only for new data or ten times a second, and draw the scope once per step instead of twice.
- Thin the target trails to about two pixels a point (`TrailThinner`). Drawing them took most of a processor core in turns with 60 targets.
- Project the areas, ATC sectors, and trails once for each new picture, and only rotate the ready drawings in turns. Keep texts (`ScopeTextCache`), pens, and range rings until they change. The app takes about a third less processor time in turns.
- Keep the picture alive when Windows turns the display off (`RenderThreadMonitor`). On a test computer this killed the WPF render thread (`UCEERR_RENDERTHREADFAILURE`), also without the map, and the last picture stayed on the screen while the app ran on. WPF now draws without the graphics card while the display is off, and the map and scope rest. A check after display changes and every 30 seconds finds a thread that died anyway. The app then ends with the fatal exit code and the watchdog restarts it.
- End a crashed app in five seconds with the fatal exit code. The shutdown could hang after a crash, and the time limit then ended the process with exit code 0, so the watchdog did not restart it.
- Fix an error when Demo stops exactly between two updates, which skipped the rest of the shutdown step.
- Demo: fly everything in circles (`DemoScenario`) near EFHK, a TSA, and the ADIZ. Demo makes the nearest TSA active and opens EFHK, unless it is really open on VATSIM. Both disappear when a simulator is selected.

## 0.16.4-rc.4 - 2026-12-24
- Explain every button on the main display with a tooltip, and start the help with the target symbols and colors.
- Mark demo traffic clearly on the scope and tablet, and tell in plain words what to do when the simulator is not connected. The MSFS diagnostics open only when MSFS has been running for 90 seconds without a connection.
- Add an `ATC` button on the scope and tablet. It colors the sectors and airports that have open VATSIM ATC, and lists every open position nearby with its frequency, and UNICOM, in a foldable column outside the map. Off by default.
- Refuse to add fuel in MSFS when a tank is already full. Bridges up to 1.1.9 write such a tank as empty. The embedded bridge is 1.1.10, which fixes it.
- Do not count engine fuel burn as transferred AAR fuel, and always report fuel that was added when a transfer is cancelled during verification.
- Keep the agreed AAR flow rate when a fuel write takes longer than a second, compensate for clock differences between the aircraft, and tolerate one missed fuel reading.
- Keep the selected tanker, receiver, and request while the AAR panel updates. Let the receiver choose Dry Hookup before requesting, accept requests in the mode they were made in, and show failed commands.
- Require a pairing code for the tablet display on other devices. Tablets keep working after VTSD restarts.
- Show NO NEW SIMULATOR DATA and age the traffic when the simulator stops sending data.
- Add a trail length setting from 10 seconds to 10 minutes, also used on the tablet. It replaces the earlier limit of 90 updates.
- Tablet: draw the bullseye, follow declutter, keep web pages in the kneepad from reloading, keep error messages visible, and work without WebGL or internet access. Send airspace and kneepad text only when they change.
- Retry VTSD Cloud in the background after a failed start, and continue signing in through short network outages.
- Keep global hotkeys working when Windows removes the keyboard hook, and recover the kneepad browser after a crash.
- Use ground speed instead of indicated airspeed for ownship on the older X-Plane connection. Show no intercept for a moving target without a known heading.
- Tell the aircraft of a formation apart by comparing its shape with VATSIM over several updates. Aircraft too close to tell apart get no callsign instead of a guess.
- Use the ID that the simulator has for an MSFS aircraft as its callsign when a pilot with that callsign is online nearby.
- Give an aircraft the callsign of a pilot more than 5 NM from it only after both have flown the same way for 45 seconds, and take back a callsign when the two fly apart.
- Match callsigns once a second and when VATSIM data changes, instead of at every update.
- Write the debug log in the background once a second, combine repeated lines, and turn debug logging off after 30 minutes.
- Release a VATSIM callsign when its pilot has been offline for three minutes, and retry a failed VATSIM download sooner.
- Create debug reports even when a log cannot be read, and delete unfinished packages.
- Run the tests before publishing a release. The TacticalLink server refuses to start without a valid JWT public key, and its container has a health check.
- Show when the installed MSFS AAR Bridge is older than the one in VTSD, in the footer, the AAR panel, and the settings. The AAR panel has an update button.
- Fail CI and releases when the embedded MSFS AAR Bridge was not built from the current source.
- Start the release build from the Create Release Tag workflow.
- Interpolate ownship heading for the map and compass (`HeadingSmoother`), about 0.15 s behind the samples. Draw the compass rose once and rotate it, and send the next camera update only after the previous one is drawn.
- Match callsigns with trajectory evidence over about ten minutes (`CallsignTrajectoryEvidence`) and with the MSFS aircraft type. The assignment search is bounded. Show the flight, such as `HAWK 1-4`, when its members cannot be told apart.
- Correct a callsign by hand from the target's context menu.
- Add the TacticalLink callsign module, which shares confirmed and corrected callsigns within 150 NM.
- AAR server: DISCONNECT with a fuel portion under way enters `Disconnecting` and completes on both acknowledgements or after 5 s. Reaching the tanker reserve or a full receiver returns to `Contact` with `TRANSFER_STOPPED` and a reason, 10 kg before the limit.
- Shorten airspace labels, always include the altitude block, and skip upcoming labels that would overlap (`AirspaceLabel`). Draw upcoming reservations in the reservation yellow, dashed and without fill.
- Group the display buttons by purpose, in the same order on the desktop and the tablet. Raised ridges separate the buttons, as on the real bezel. `RNG` and `TGT` are rocker keys of the same size as the other side keys, and the `MAP` and `LBL` keys at the top use the same signs. `SET` and `PIN` moved from the bottom row to the window buttons, which now use Windows symbols in the Windows order.
- Combine `MAP` and `AREA` into one button that goes around standard, tactical, and off. The hotkeys still show and hide the map and switch the style.
- Show the full release notes in a scrolling update window (`UpdateDialog`) instead of the first 1500 characters in a message box.
- Write times and ranges on the scope with `:` and `.` in every Windows language (`14:30Z`, `19.5`), as on the tablet. Keep the window buttons at the window edge when the ATC list is open.
- Keep technical changes in this file and the published release notes in `docs/release-notes`. Releases fail without notes for the version.

## 0.16.4-rc.3 - 2026-12-22
- Wait between SimConnect sessions that fail or end, instead of reopening them without a pause, and keep at most ten archived debug logs.
- Keep TacticalLink server loops running after a failed pass, and return HTTP 503 with the loop names from `/healthz` when one stalls.
- Reset the TacticalLink reconnect delay after a stable connection, stop reconnecting when the setting is turned off, and limit how long a connection attempt can take.
- Detect silent TacticalLink connections with pings, announce disconnects before closing, and remove clients that drop during setup.
- Stop two VTSD instances on one account from disconnecting each other in turn. The newest one keeps the link and the other shows why it ended.
- Keep V-LARA bookings through feed outages for up to three hours and show their age. Never store an invalid airspace download.
- Show upcoming bookings on the tablet when only active airspace is shown, and count active bookings correctly in the status text.
- Add a Receive beta versions setting under Support. It offers release candidates as well as final releases, and is on by default only in release candidate builds.
- Offer the latest final version when beta versions are turned off in a release candidate build. Going back to an older version is confirmed first and keeps a copy of the settings.
- Show the full version, including the release candidate number, in the window title and settings.
- Let the Create Release Tag workflow create numbered release candidates, and stop it from failing when the newest tag is a prerelease.
- Keep running when settings cannot be saved, show it in the footer, and retry. Restart the app after a crash, at most three times in ten minutes.
- Reset only invalid settings values, restore the last working settings file when the current one is corrupt, and wait for short file locks.
- Recreate the map when its browser process ends.
- Restore the previous version when an update does not start, and close a hung app reliably before updating.
- Limit every shutdown step in time and end the process after 20 seconds at the latest.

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
