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
- kneepad for mission text, images, URL pages, and Cloud pages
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

**Top: how it looks**
- `N/HDG`: north up or your heading up
- `MAP` + and −: brightness of the map, down to hidden
- `LBL` + and −: background of the labels

**Bottom: windows**
- `KNEE`: kneepad
- `TAC`: TacticalLink and refueling; Connect starts location sharing and Disconnect stops it
- `WEB`: start or stop the tablet display

**Top right corner**
- Pin: keep the window on top
- Gear: settings
- `?`: help
- Minimize, fullscreen, and close, in the usual Windows order

Click a target to change its symbol: friend, enemy, package, support, unknown. Right click a target or label to choose the symbol from a list, to correct its callsign, or to give it a name of your own. A name such as `HAWK 1-4` means that the flight is known, but not which member the aircraft is. Drag a label to move it. Middle click a target or label to hide or show that label.

TacticalLink is opt-in. VTSD Cloud sign-in alone does not connect or share location. TacticalLink uses the active VATSIM callsign to identify a connected simulator participant and sends direct simulator telemetry only to nearby TacticalLink peers. It is a simulator feature and is not a public tracking service.

## VATSIM ATC

`ATC` shows open VATSIM ATC in blue: a thicker line around area control, a thin line with a wide soft inner edge around approach areas, and a dot on airports. The letters under the dot tell what is open: `D` delivery, `G` ground, `T` tower, and `A` approach. A column beside the scope lists the frequencies: UNICOM first, then the sector you are in, the airports in range from the nearest, and the other sectors. Click its header to fold it. Sectors are found from the controller's callsign, so the drawn area can differ from the one the controller really covers. Altitude limits are not shown, and positions without a known location are listed under `Settings`.

Sector boundaries come from the [VAT-Spy Data Project](https://github.com/vatsimnetwork/vatspy-data-project), licensed under [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/). Approach areas come from the [SimAware TRACON Project](https://github.com/vatsimnetwork/simaware-tracon-project).

## Tablet Display

Turn on `WEB`, then open the `Web: http://...:8787/` address shown in the app footer from a tablet or another device on the same local network. The tablet asks once for a code, which VTSD shows under `Settings > Online`. A browser on the same computer needs no code when it is opened through `localhost`.

If the tablet cannot connect, allow VTSD through Windows Firewall for private networks and check that both devices are on the same network.

## Kneepad

Open the kneepad with `KNEE` or `Ctrl+K`.

Kneepad pages can contain mission text, imported images, URL pages, and synced VTSD Cloud kneepad pages. Use `<` / `>` or `Ctrl+PageUp` / `Ctrl+PageDown` to change pages.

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

- [ ] ADIZ warning on the desktop and the tablet: a warning before you reach the ADIZ, and `ADIZ - TURN AWAY` inside it, unless you have turned on `ADIZ CLEARANCE`, which is off at every start; the Russian side of the border is marked as forbidden and always gives a warning
- [ ] open a briefing PDF in the kneepad, on the desktop and the tablet
- [ ] test air-to-air refueling (AAR) with two aircraft in a live simulator, including connection loss and breakaway; until then it is marked as experimental
- [ ] smoother refueling for both crews: `FULL` fills the tanks to the end; receivers can join the queue of a tanker that is already refueling
- [ ] tanker view on the scope and tablet: the receiver's position and closure rate, the queue, fuel left to give, and one large button for the next step, with `BREAKAWAY` always in the same place
- [ ] receiver guidance on the scope and tablet: distance, lateral and vertical offset, closure rate, and contact state
- [ ] rendezvous help for both: heading and time to the selected tanker, and for the tanker the distance and arrival time of each receiver
- [ ] tanker track on the map, shared with the receivers, with altitude, speed, and time to the next turn
- [ ] sounds for a new request, contact, disconnect, breakaway, and completed transfer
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
- [ ] training area monitor: pick your reserved V-LARA area to see the time and distance to its edge and the time left on the reservation, with a warning before you leave it sideways or vertically
- [ ] grouping of close targets into one symbol with count and altitude
- [ ] picture call: the situation as one line to read on the radio or hear as speech

### 0.19: from plan to debrief

- [ ] pick coordinates, times, and frequencies from the briefing, and draw them on the scope after the pilot has checked them
- [ ] share the mission points with the group
- [ ] save the flight as a Tacview file, with callsigns, target classifications, and refueling events
- [ ] controller view without an own aircraft

### 0.20: air shows and formation flying

Made with the display flying of the vFiAF Midnight Hawks in mind, for the leader, the wingmen, and the show director. It works with TacticalLink and with JoinFS traffic alone; TacticalLink adds what only the other pilot's VTSD can send. It helps with joining up, timing, and placement. Close formation is still flown by looking outside.

In planned order:

- [ ] `SHOW` mode for the pilot: a few large numbers and sounds, on the desktop and the tablet
- [ ] display box: crowd line, show center, minimum distance lines, and height limits on the map, with a warning before you cross them
- [ ] show clock: time to show center, seconds early or late, and the speed needed to arrive on time
- [ ] formation zoom: ranges of about 0.5, 1, and 2 km
- [ ] rejoin view: distance in meters, closure rate, altitude difference, and a warning when you close too fast
- [ ] measure how exact the positions are with two aircraft in a live simulator, over TacticalLink and over JoinFS, before the station guide is made
- [ ] station guide for route and tactical formation: your place in the formation, and how far you are from it forward, sideways, and vertically; it is hidden when the position data is too old or not exact enough
- [ ] leader data for the wingmen: heading, speed, and altitude, and also bank over TacticalLink
- [ ] opposing pass timer: when each aircraft reaches the crossing point
- [ ] sequence card: the current and the next maneuver
- [ ] share the display box, show time, and sequence with the group
- [ ] show director view: the whole display without an own aircraft, built on the controller view
- [ ] show debrief: timing, spacing, and crossed lines

### 0.21: deeper simulator integration

VTSD inside MSFS, without a second window or a tablet. It starts with a toolbar panel, because that works in any aircraft and leaves the aircraft's own GPS as it is.

In planned order:

- [ ] test in a live simulator that a panel in MSFS can open the VTSD page from the same computer; the rest depends on this
- [ ] a simple scope page for the simulator's built-in browser: range rings, traffic, V-LARA reservations, and the ADIZ, with large text and few buttons, and without the map background
- [ ] MSFS toolbar panel: the scope in a window inside the simulator that can be moved and resized, in any aircraft
- [ ] test the panel in VR
- [ ] install and remove the panel from the VTSD settings
- [ ] optional: the scope on a cockpit screen, starting with the GPS of the Hawk T1, as a separate package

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
