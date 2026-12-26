![VTSD logo](VTSD.png)

# Virtual Tactical Situation Display

Virtual Tactical Situation Display (VTSD) is a Windows app that shows a simple tactical air picture around your own simulator aircraft. It is the official tactical display of vFiAF, and anyone can use it.

**Simulator use only. Not for real-world aviation, air traffic control, or operational decision-making.**

![VTSD in Demo mode with traffic, open ATC, an active training area, and the ADIZ in red](TacticalDisplay.App.png)

## Features

- ownship and nearby simulator traffic
- support for MSFS, X-Plane 12, legacy X-Plane/XPUIPC, and Demo mode
- friend, package, support, enemy, and unknown target symbols
- map, trails, declutter, bullseye, and active and upcoming V-LARA airspace reservations
- the ADIZ, always visible
- open VATSIM ATC with its frequencies
- VTSD Cloud for synced collections, kneepad pages, and map features
- optional TacticalLink for directly sharing simulator ownship state with nearby, explicitly connected VTSD users
- experimental air-to-air refueling (AAR) between TacticalLink users in MSFS
- kneepad for mission text, images, briefing PDFs, URL pages, and Cloud pages
- tablet web display on the local network
- global keyboard and gamepad hotkeys
- a scrollable in-app guide opened with `?`

## Requirements

- Windows
- Microsoft Edge WebView2 Runtime
- a supported simulator if you want live traffic data

SimConnect is bundled for Microsoft Flight Simulator. X-Plane 12 uses its local Web API. Legacy X-Plane support requires XPUIPC.

## Quick Start

1. Download and extract the latest VTSD release.
2. Start `TacticalDisplay.App.exe`.
3. Use `Demo` first to check that the display works. It shows made-up traffic, an active training area, and the ADIZ.
4. Open the settings with the gear in the top right corner.
5. Select `MSFS`, `XPlane 12`, or `Xplane Legacy (XPUIPC)`.
6. Click `Apply Source`.

## VTSD Cloud

Open the settings > `VTSD Cloud` to sign in with VATSIM.

Cloud can sync authorized collections, redeem share codes, cache content for offline use, and show synced kneepad pages or map features in VTSD.

## Main Controls

Press `?` in the display for the in-app guide to setup, scope controls, traffic labels, TacticalLink and AAR, kneepad, tablet display, and settings.

The tablet has the same buttons in the same places, without `TAC`, `WEB`, settings, and pin, which belong to the computer.

**Left: range and traffic**
- `RNG` + and −: see farther or closer
- `TGT` + and −: larger or smaller target symbols
- `LBL`: change how much is shown next to each target
- `TRAIL`: show or hide trails
- `DCLR`: show only the nearest traffic
- `INT`: select or clear an intercept target

**Right: what the map shows**
- `MAP`: standard map (`STD`), tactical map with controlled airspace (`TAC`), or no map (`OFF`)
- `LARA`: reserved military airspace from V-LARA. Active reservations are filled in yellow, and upcoming ones have a dashed yellow outline. The ADIZ is always shown in red, also when `LARA` is off
- `ATC`: open VATSIM ATC and its frequencies
- `BE`: bullseye

A warning appears at the bottom before you reach the ADIZ and inside it. If you have a clearance, press `CLEARANCE` in the warning. `ADIZ CLEARED` then stays on the display; press it to turn the warnings on again. The Russian border always warns.

The warnings also sound on the computer, not on the tablet. Click or tap the warning text to acknowledge it: the sound stops until the situation gets worse. You can also set an `Acknowledge alert (ACK)` hotkey. Active TSA and TRA areas give a single call before you fly into one, before you leave it, and before its reservation ends. VTSD does not know which area is yours: active areas side by side count as one, so there is no call when you cross into an area that someone else has reserved beside yours. The volume and the output device are in the settings under `Sound`.

**Top: how it looks**
- `N/HDG`: north up or your heading up
- `MAP` + and −: brightness of the map, down to hidden
- `LBL` + and −: background of the labels

**Bottom: windows**
- `KNEE`: kneepad
- `TAC`: TacticalLink; Connect starts location sharing and Disconnect stops it. `JOIN AS TANKER` is here too
- `AAR`: the refueling panel, shown when your aircraft can refuel or be refueled; the ATC list folds while it is open
- `WEB`: start or stop the tablet display

**Top right corner**
- Pin: keep the window on top
- Gear: settings
- `?`: help
- Minimize, fullscreen, and close, in the usual Windows order

Click a target to cycle its affiliation. Right click a target or label to correct its callsign or to give it a name of your own. A name such as `HAWK 1-4` means that the flight is known, but not which member the aircraft is. Drag a label to move it. Middle click a target or label to hide or show that label.

TacticalLink is opt-in. VTSD Cloud sign-in alone does not connect or share location. TacticalLink uses the active VATSIM callsign to identify a connected simulator participant and sends direct simulator telemetry only to nearby TacticalLink peers. It is a simulator feature and is not a public tracking service.

## VATSIM ATC

`ATC` colors the sectors and airports that have open VATSIM ATC in blue on the map. A column beside the scope lists the frequencies: UNICOM first, then the sector you are in, the airports in range from the nearest, and the other sectors. Click its header to fold it. Sectors are found from the controller's callsign, so the drawn area can differ from the one the controller really covers. Altitude limits are not shown, and positions without a known location are listed under `Settings`.

The alert voice was made with [Kokoro-82M](https://github.com/hexgrad/kokoro), licensed under Apache 2.0.

Sector boundaries come from the [VAT-Spy Data Project](https://github.com/vatsimnetwork/vatspy-data-project), licensed under [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/).

## Tablet Display

Turn on `WEB`, then open the `Web: http://...:8787/` address shown in the app footer from a tablet or another device on the same local network. The tablet asks once for a code, which VTSD shows under `Settings > Online`. A browser on the same computer needs no code when it is opened through `localhost`.

If the tablet cannot connect, allow VTSD through Windows Firewall for private networks and check that both devices are on the same network.

## Kneepad

Open the kneepad with `KNEE` or `Ctrl+K`.

Kneepad pages can contain mission text, imported images, briefing PDFs, URL pages, and synced VTSD Cloud kneepad pages. Use `<` / `>` or `Ctrl+PageUp` / `Ctrl+PageDown` to change pages.

On a PDF page, the hotkeys turn the pages of the PDF first. Enlarge it with the mouse wheel, `+`, or two fingers on the tablet, drag to move it, and press `FIT` to see the whole page. The PDF stays on your computer and is sent only to your paired tablet. Local pages, also PDFs, are hidden on the desktop while a VTSD Cloud collection with kneepad pages is active.

## Hotkeys

Open the settings > `Hotkeys` > `Configure Hotkeys` to change keyboard and XInput gamepad bindings.

Common default keyboard bindings:

- `Ctrl+H`: settings
- `Ctrl+D`: declutter
- `Ctrl+T`: pin window on top
- `Ctrl+K`: kneepad
- `Ctrl+PageUp` / `Ctrl+PageDown`: kneepad pages

## Troubleshooting

If live data does not appear, check that the correct source is selected, the simulator is running, and the required simulator interface is enabled.

For X-Plane 12, check that the local Web API is available at `http://localhost:8086/`. For legacy X-Plane, check that XPUIPC is installed in `X-Plane\Resources\plugins`.

If the picture stops, for example after the display has been off, VTSD restarts itself. If it does not, close VTSD and start it again.

If the map says `Map unavailable`, install or repair Microsoft Edge WebView2 Runtime.

Debug logs are written to `%APPDATA%\VirtualTacticalSituationDisplay\logs\debug.log` when Debug is enabled in settings. Debug turns itself off after 30 minutes.

## Roadmap

The goal is one tool for vFiAF and other groups that fly together. VTSD works alongside the tools that are already in use: a planning dashboard with PDF briefings, JoinFS for shared traffic, and Tacview for the debrief. This is the current plan. It has no fixed dates, and the order can change. Finished changes are listed in the [changelog](CHANGELOG.md).

### 0.16.4: reliability

- [x] show open VATSIM sectors and their frequencies on the scope and tablet
- [x] ship MSFS AAR Bridge 1.1.10, which no longer empties full tanks when fuel is added
- [x] turn the map, compass, and traffic smoothly together, 60 times a second, on the desktop and the tablet
- [x] keep the ADIZ visible at all times
- [x] test updates and recovery after crashes on Windows
- [x] keep the picture alive when Windows turns the display off
- [ ] test a long flight and the tablet with a live simulator

### 0.17: air-to-air refueling, briefings, and an easier start

In planned order:

- [x] ADIZ warning on the desktop and the tablet: a warning before you reach the ADIZ, and `ADIZ - TURN AWAY` inside it, unless you have pressed `CLEARANCE` in the warning, which is forgotten at every start; the Russian side of the border is marked as forbidden and always gives a warning
- [x] a sound and a voice for the ADIZ and border warnings, with an acknowledge (ACK) hotkey and a Sound tab in the settings
- [x] calls for active TSA and TRA areas: before you fly into one, before you leave it at the side or the altitude limit, and before its reservation ends
- [x] open a briefing PDF in the kneepad, on the desktop and the tablet
- [ ] test air-to-air refueling (AAR) with two aircraft in a live simulator, including connection loss and breakaway; until then it is marked as experimental
- [ ] smoother refueling for both crews: `FULL` fills the tanks to the end; receivers can join the queue of a tanker that is already refueling
- [x] refueling panel beside the radar for the tanker: the receiver's distance and closure rate, the queue, fuel left to give, and one large button for the next step, with `BREAKAWAY` always in the same place
- [x] refueling panel for the receiver: signal lights, received fuel, rate, and space left, and a request form with fuel or dry-hookup; both panels show the radio call for each phase
- [x] the same refueling panels on the tablet, which open and close separately from the computer
- [ ] receiver guidance on the scope and tablet: lateral and vertical offset from the contact position
- [x] rendezvous help for both, with an air-to-air TACAN: heading and time to the join point 1 NM behind and 1000 ft below the selected tanker, also on the map, and for the tanker the distance and arrival time of each receiver
- [x] tanker track on the map, shared with the receivers, with altitude, speed, and time to the next turn
- [x] sounds for a new request, contact, disconnect, breakaway, and completed transfer
- [ ] separate contact areas for boom and drogue refueling, by aircraft type
- [ ] bingo fuel: when to leave for the selected airport or tanker
- [ ] your own colors for active reservations, upcoming reservations, and open ATC, with a button that brings the defaults back; red stays the same for everyone
- [ ] practice mode with a simulated tanker or receiver, for training either role without another pilot
- [ ] first-start guide in three steps: simulator, sign-in, and connection test
- [ ] push numbers for the open ATC frequencies around the aircraft on TacticalLink, anywhere in the world, given out by the server so that everyone in the group has the same ones and a flight can call "push 4" instead of a frequency; ATIS is listed without a number
- [ ] basic mode with only the most important buttons

### 0.18: shared tactical picture

- [ ] groups that are joined with a code, so that shared data stays inside the group
- [ ] shared target classifications, bullseye, marked points, and intercept assignments
- [ ] tabs in the ATC column for other lists, with a separate choice on the desktop and the tablet:
  - `GROUP`: your flight, package, and support with bearing, distance, altitude difference, and closure rate; click a row to find the aircraft on the map
  - `THREAT`: enemy and unknown targets from the nearest, with bearing, distance, altitude, aspect, and closure rate
  - `AREA`: active and upcoming V-LARA reservations nearby, with altitudes and time left
- [ ] flight overview: fuel and state of every member in the `GROUP` list
- [ ] grouping of close targets into one symbol with count and altitude
- [ ] picture call: the situation as one line to read on the radio or hear as live speech (Kokoro, an optional download)

### 0.19: from plan to debrief

- [ ] pick coordinates, times, and frequencies from the briefing, and draw them on the scope after the pilot has checked them
- [ ] share the mission points with the group
- [ ] save the flight as a Tacview file, with callsigns, target classifications, and refueling events
- [ ] controller view without an own aircraft

### Under the hood

- [ ] record simulator data from real flights and replay it in automated tests
- [ ] move the tablet page into its own files and test it in a browser on every change
- [ ] alert the maintainers when the TacticalLink server stops responding

### Later

These are not planned for a specific version:

- refueling several receivers from one tanker at the same time
- hose physics and manual boom control
- CAP and refueling tracks, and speed for a time on target
- alerts for target distance
- wind and METAR for the selected airport
- settings profiles by aircraft role
- a different range on the tablet than on the desktop
- Stream Deck support
- an open interface for add-ons

Ideas and bug reports are welcome in [GitHub issues](https://github.com/viille/Virtual-Tactical-Situation-Display/issues).

## License

This project is licensed under the terms in `LICENSE`.
