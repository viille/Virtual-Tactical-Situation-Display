![VTSD logo](VTSD.png)

# Virtual Tactical Situation Display

VTSD is a Windows app that shows a simple tactical air picture around your own aircraft in the simulator. It is the official tactical display of vFiAF, and anyone can use it.

**Simulator use only. Not for real-world aviation, air traffic control, or operational decision-making.**

![VTSD in Demo mode with traffic, open ATC, an active training area, and the ADIZ in red](TacticalDisplay.App.png)

**[Download the latest version](https://github.com/viille/Virtual-Tactical-Situation-Display/releases/latest)** · [Quick start](#quick-start) · [Controls](#main-controls) · [Troubleshooting](#troubleshooting) · [Roadmap](#roadmap) · [Changelog](CHANGELOG.md)

## Quick Start

You need Windows and the [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/). You can try VTSD without a simulator.

1. Download `TacticalDisplay.App.exe` from the [latest release](https://github.com/viille/Virtual-Tactical-Situation-Display/releases/latest) and start it.
2. The first-start guide opens by itself. Choose your simulator, or `No simulator now` to see made-up traffic.
3. Sign in with VATSIM if you want TacticalLink and shared maps. You can skip this.
4. Choose all buttons, or only the essential ones for a simpler display.
5. The connection test shows what works and what to do next. VTSD connects by itself when the simulator is ready.
6. Choose whether VTSD may also share technical information. It is never about your flight.

You can open the guide again in the settings under `Simulator`, or choose the simulator there yourself and click `CONNECT`.

| Simulator | Select | What it needs |
| --- | --- | --- |
| Microsoft Flight Simulator | `MSFS` | Nothing extra, SimConnect is included |
| X-Plane 12 | `XPlane 12` | The local Web API of X-Plane |
| Older X-Plane | `Xplane Legacy (XPUIPC)` | The XPUIPC plugin |

Press `?` in VTSD at any time to open the built-in guide. The [pilot guide](docs/pilot-guide.md) explains the new functions of 0.17.

## Features

**Air picture**
- your own aircraft and the traffic around it
- symbols for friend, package, support, enemy, and unknown targets
- trails, declutter, and bullseye

**Map**
- V-LARA airspace reservations, both active and upcoming
- the ADIZ, always visible
- open VATSIM ATC with its frequencies, and the QNH of the airports nearby
- spoken warnings for the ADIZ, the Russian border, and active training areas

**Flying together**
- TacticalLink (optional): share your position directly with nearby VTSD users who have also connected
- air-to-air refueling (AAR) between TacticalLink users in MSFS (experimental)
- VTSD Cloud: synced collections, kneepad pages, and map features

**In the cockpit**
- kneepad for mission text, images, briefing PDFs, URL pages, and Cloud pages
- tablet display in a web browser on your local network
- keyboard and gamepad hotkeys that work while the simulator is in front

## Main Controls

The buttons are around the scope. The tablet has the same ones in the same places, without `TAC`, `WEB`, `FUEL`, `QRA`, settings, and pin, which belong to the computer.

**Left: range and traffic**
- `RNG` + and −: see farther or closer
- `TGT` + and −: larger or smaller target symbols
- `LBL`: change how much is shown next to each target
- `TRAIL`: show or hide trails
- `DCLR`: show only the nearest traffic
- `INT`: select or clear an intercept target

**Right: what the map shows**
- `MAP`: standard map (`STD`), tactical map with controlled airspace (`TAC`), or no map (`OFF`)
- `LARA`: reserved military airspace from V-LARA. Active reservations are filled in yellow, and upcoming ones have a dashed yellow outline. The ADIZ is always shown in red, also when `LARA` is off. You can choose other colors than yellow, and than blue for ATC, in the settings under `Colors`: six ready ones, or any color except red with the rainbow button
- `ATC`: open VATSIM ATC and its frequencies
- `BE`: set the bullseye by coordinates or by a click on the map, or clear it
- `FUEL`: bingo fuel for an airport or a tanker
- `QRA`: the target of a scramble that vFiAF pilots have accepted

**Bingo fuel:** press `FUEL` and choose an airport or an available tanker. The scope and the tablet then show the fuel at which you must leave, and how long you can stay. VTSD calls five minutes before that and at bingo fuel, and warns when the destination is out of reach. Bingo fuel is the way in a straight line, at the fuel use measured on this flight, plus your reserve. It does not know the wind on the way, a detour, or an approach, so keep a reserve for them. VTSD needs about 10 NM of flight to measure the fuel use. It works in MSFS and X-Plane 12.

**QRA (vFiAF):** when a scramble has been accepted in Discord, press `QRA`. The scope and the tablet show the callsign and type of the target, whether it is still online on VATSIM, and its bearing, distance, and altitude. When the target comes into your traffic, `INT` turns on by itself, unless you already have another target or several scrambles are accepted. VTSD gives no alarm, does not show scrambles that nobody has accepted, and cannot tell who accepted one. VTSD reads the list of vFiAF once, when you turn `QRA` on, and keeps it until you turn it off. A scramble disappears two hours after it was started. To see a scramble that was accepted later, turn `QRA` off and on. The position and online state keep updating from VATSIM.

A warning appears at the bottom before you reach the ADIZ and inside it. If you have a clearance, press `CLEARANCE` in the warning. `ADIZ CLEARED` then stays on the display; press it to turn the warnings on again. The Russian border has no clearance: it warns until you turn away.

The warnings also sound on the computer, not on the tablet. Press `ACK` in the warning to acknowledge it: the sound stops until the situation gets worse. You can also set an `Acknowledge alert (ACK)` hotkey. When there is no warning and the refueling panel is open, the same hotkey presses its large button if that takes the refueling further, such as `CLEAR CONTACT` or `CONTINUE REFUELING`. It never stops the fuel or disconnects, and you can turn this off under `Sound`. Until it has a key or button, `ACK HOTKEY NOT SET` at the bottom of the window reminds you; click it to choose one, or to turn the reminder off. Active TSA and TRA areas give a single call before you fly into one, before you leave it, and before its reservation ends. VTSD does not know which area is yours: active areas side by side count as one, so there is no call when you cross into an area that someone else has reserved beside yours. The volume and the output device are in the settings under `Sound`.

**Flight report:** VTSD notices your takeoff and landing by itself. After you have parked, `FLIGHT REPORT READY` appears at the bottom until you open it. Earlier reports are in the settings under `Logbook`. The report has the times, your VATSIM flight plan, the fuel used, given, and received, and the time in TSA and TRA areas, and a click on a line copies it. `COPY ALL` copies everything. You paste it into the report of your group yourself; VTSD sends the report nowhere. For the flight plan, sign in with VATSIM or set your callsign. VTSD keeps the last 30 flights on your computer.

**Record flights for Tacview:** turn it on in the settings under `Logbook`. VTSD then records each flight from taxi to parking: your aircraft, the traffic you see with its symbols, bank and pitch where the simulator gives them, the airspeed, Mach, G-force, and angle of attack of your own aircraft, warnings, and refueling steps. `OPEN RECORDINGS` shows the files, which open in Tacview. They have the callsigns and positions of other pilots and stay on your computer, so ask before you share them.

**Replay a flight:** press `REPLAY A FLIGHT` in the settings under `Logbook`, or `REPLAY` in a flight report. VTSD shows the recorded flight on the scope and the tablet, always marked `REPLAY - NOT LIVE`. You can pause, jump along the time line, go from event to event, and play up to 16 times faster. ADIZ and border warnings are worked out again and sound only at normal speed. Bookings and open ATC are not in the recording, so they are not shown. Nothing of a replay goes to TacticalLink. `EXIT` brings the live picture back. A replay cannot start while you are flying or refueling.

**Several receivers (new, not flown yet):** turn on `Several receivers at the same time` in the settings under `Functions`, then join as tanker. Two receivers can take fuel on the wing hoses, or one on the boom, and any number can wait in the queue. Click a tile to choose the receiver that the panel shows; each button names it. Click a free hose to call the next one there. The map marks each receiver with `L`, `R`, `B` for the boom, or `C` for the center hose, and the voice says the hose first. `BREAK AWAY - ALL` ends the refueling of everyone behind the tanker.

**Choose your functions:** the settings have a `Functions` tab, where you can turn off the ADIZ and border warnings, the TSA and TRA calls, bingo fuel, push numbers, and air refueling with its voice calls, TACAN, tanker tracks, and several receivers. Everything is on at first except several receivers. The flight report and the Tacview recording have their switches under `Logbook`; the recording is off at first.

The same tab has a list of the buttons beside the radar. Hide the ones you do not use, or press `ESSENTIAL` for a simple display and `ALL` to bring everything back. Hidden buttons keep their hotkeys. `RNG`, `N/HDG`, `MAP`, warnings, and `BREAK AWAY` always stay, and `DCLR`, `INT`, `KNEE`, and `TAC` come back while they are on. The tablet follows the same choice.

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
- Pin: keep VTSD on top of other windows, with its settings
- Gear: settings, in their own window. Changes apply at once and are saved automatically
- `?`: help
- Minimize, fullscreen, and close, in the usual Windows order

### Targets and labels

| Mouse | What it does |
| --- | --- |
| Click a target | Change its symbol: friend, enemy, package, support, unknown |
| Right click a target or label | Choose its symbol, correct its callsign, or give it a name of your own |
| Middle click a target or label | Hide or show the label |
| Drag a label | Move it |

To give the same callsigns the same symbol on every flight, list them in the settings under `Traffic`.

A name such as `HAWK 1-4` means that the flight is known, but not which member the aircraft is.

### Hotkeys

| Default key | What it does |
| --- | --- |
| `Ctrl+H` | Settings |
| `Ctrl+D` | Declutter |
| `Ctrl+T` | Pin the window on top |
| `Ctrl+K` | Kneepad |
| `Ctrl+PageUp` / `Ctrl+PageDown` | Previous / next kneepad page |

To change a key, or a gamepad or joystick button, open the settings > `Hotkeys`, click it, and press the new one.

## TacticalLink

TacticalLink shares your simulator position directly with nearby VTSD users. It is a simulator feature, not a public tracking service.

- **Nothing is shared until you connect.** Signing in to VTSD Cloud does not connect you or share your location.
- Press `TAC` and then Connect to start sharing. The first time, press `SIGN IN WITH VATSIM` there. Disconnect stops it.
- Only nearby users who are connected to TacticalLink receive your data.
- Your active VATSIM callsign identifies you to them.

## VTSD Cloud

Open the settings > `Online` > `VATSIM account` to sign in with VATSIM. `DISCONNECT VATSIM` in the same place signs you out on this computer. It does not delete your VTSD Cloud account.

A sign-in lasts 30 days. When it has expired, the status bar shows `VATSIM SIGN-IN EXPIRED`. Click it to sign in again.

Use the `VTSD Cloud` tab in the settings to:

- sync the collections you have access to, and redeem share codes for more
- see synced kneepad pages and map features in VTSD
- keep content for offline use

## VATSIM ATC

`ATC` shows open VATSIM ATC in blue:

- **Area control:** a thicker line around the sector
- **Approach:** a thin line with a wide soft inner edge
- **Airports:** a dot, with letters for what is open: `D` delivery, `G` ground, `T` tower, and `A` approach

A column beside the scope lists the frequencies: UNICOM first, then the sector you are in, the airports in range from the nearest, and the other sectors. Click its header to fold it.

**QNH:** at the end of the same list is the QNH of the airports near your aircraft, from the nearest, for example `EFHK 12 NM  Q 1013`. Click it, or tap it on the tablet, to change between hPa (`Q 1013`) and inHg (`A 2991`, which is 29.91). It reaches 100 NM, and you can choose 20 to 300 NM in the settings under `Functions`. It comes from the VATSIM METAR service, so small airfields without a weather report are not listed, and neither are reports older than two hours.

**Push numbers:** while you are connected to TacticalLink, each frequency has a short number, for example `EFHK_TWR  4  118.600`. Everyone on TacticalLink has the same numbers, so a flight can call "push 4". ATIS has no number. A number stays with its station, also when the controller reconnects within 15 minutes. The list then always reaches 100 NM, so that a called number is not missing because of a shorter range. You can turn the numbers off in the settings under `Functions`.

Sectors are found from the controller's callsign, so the drawn area can differ from the one the controller really covers. Altitude limits are not shown, and positions without a known location are listed under `Settings`.

Sector boundaries come from the [VAT-Spy Data Project](https://github.com/vatsimnetwork/vatspy-data-project), licensed under [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/). Approach areas come from the [SimAware TRACON Project](https://github.com/vatsimnetwork/simaware-tracon-project).

The alert voice was made with [Kokoro-82M](https://github.com/hexgrad/kokoro), licensed under Apache 2.0.

## Tablet Display

1. Connect the tablet to the same local network as the computer.
2. Press `WEB` in VTSD.
3. On the tablet, open the `Web: http://...:8787/` address shown at the bottom of the VTSD window.
4. Enter the code that VTSD shows under `Settings > Online`. The tablet asks for it only once.

A browser on the same computer needs no code when it is opened through `localhost`.

## Kneepad

Open the kneepad with `KNEE` or `Ctrl+K`.

Kneepad pages can contain mission text, imported images, briefing PDFs, URL pages, and synced VTSD Cloud kneepad pages. Use `<` / `>` or `Ctrl+PageUp` / `Ctrl+PageDown` to change pages.

On a PDF page, the hotkeys turn the pages of the PDF first. Enlarge it with the mouse wheel, `+`, or two fingers on the tablet, drag to move it, and press `FIT` to see the whole page. The PDF stays on your computer and is sent only to your paired tablet. Local pages, also PDFs, are hidden on the desktop while a VTSD Cloud collection with kneepad pages is active.

## Troubleshooting

| Problem | What to do |
| --- | --- |
| No live traffic | Check that the simulator is running and that the right source is selected and applied. |
| No live traffic in X-Plane 12 | Check that the local Web API is available at `http://localhost:8086/`. |
| No live traffic in older X-Plane | Check that XPUIPC is installed in `X-Plane\Resources\plugins`. |
| The map says `Map unavailable` | Install or repair the [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/). |
| The tablet cannot connect | Allow VTSD through Windows Firewall for private networks, and check that both devices are on the same network. |
| The picture stops | VTSD restarts itself. If it does not, close VTSD and start it again. |

**Still stuck?** Turn on the debug log in the settings under `Support`, repeat the problem, and report it in [GitHub issues](https://github.com/viille/Virtual-Tactical-Situation-Display/issues). The log is in `%APPDATA%\VirtualTacticalSituationDisplay\logs\debug.log`. The log turns itself off after 30 minutes.

## Roadmap

The goal is one tool for vFiAF and other groups that fly together. VTSD works alongside the tools that are already in use: a planning dashboard with PDF briefings, JoinFS for shared traffic, and Tacview for the debrief.

- **0.16.4:** reliability
- **0.17:** air-to-air refueling, briefings, and an easier start
- **0.18:** shared tactical picture
- **0.19:** from plan to debrief

This is the current plan. It has no fixed dates, and the order can change. Finished changes are listed in the [changelog](CHANGELOG.md).

<details>
<summary><b>Show the full roadmap</b></summary>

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
- [x] smooth fuel flow in MSFS that continues by itself after a short interruption, for more aircraft, with MSFS AAR Bridge 1.2.2
- [ ] test air-to-air refueling (AAR) with two aircraft in a live simulator, including connection loss and breakaway; until then it is marked as experimental
- [x] `FULL` fills the tanks to the end, also when the receiver has used fuel on the way to contact
- [x] receivers can join the queue of a tanker that is already refueling
- [x] refueling panel beside the radar for the tanker: the receiver's distance and closure rate, the queue, fuel left to give, and one large button for the next step, with `BREAK AWAY` always in the same place
- [x] refueling panel for the receiver: signal lights, received fuel, rate, and space left, and a request form with fuel or dry-hookup; both panels show the radio call for each phase
- [x] the same refueling panels on the tablet, which open and close separately from the computer
- [x] rendezvous help for both: an air-to-air TACAN to the selected tanker, with a needle and bar for its track, and the altitude difference for the receiver, and the distance and arrival time of each receiver for the tanker
- [x] tanker track on the map, shared with the receivers, with altitude, speed, and time to the next turn
- [x] sounds for a new request, contact, fuel flow, disconnect, breakaway, completed transfer, and when a refueling stops or continues
- [ ] several receivers at the same time, two on the hoses or one on the boom: built, and off at first until it has been flown with three aircraft
- [x] separate contact areas for boom and drogue refueling, from the measurements of the A330 MRTT and KC-135R add-ons
- [x] bingo fuel: when to leave for the selected airport or tanker
- [x] settings in their own window, so that the scope keeps its size
- [x] your own colors for active reservations, upcoming reservations, and open ATC, with a button that brings the defaults back; red stays the same for everyone
- [x] first-start guide in three steps: simulator, sign-in, and connection test
- [x] push numbers for the open ATC frequencies around the aircraft on TacticalLink, anywhere in the world, given out by the server so that everyone in the group has the same ones and a flight can call "push 4" instead of a frequency; ATIS is listed without a number
- [x] flight report after landing: times, VATSIM flight plan, fuel, and time in training areas, to copy field by field into the report of your group
- [x] record the flight as a Tacview file, with callsigns, target classifications, bank and pitch, warnings, and refueling events
- [x] replay a recorded flight on the scope, always marked as not live
- [x] choose which buttons you see, with a quick choice of only the essential ones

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
- [ ] practice mode for refueling with a simulated tanker or receiver, for training either role without another pilot; the tanker can also appear in the simulator through a JoinFS recording

### 0.19: from plan to debrief

- [ ] pick coordinates, times, and frequencies from the briefing, and draw them on the scope after the pilot has checked them
- [ ] share the mission points with the group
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

- [ ] replay recorded flights in automated tests, from the same Tacview files and with the callsigns replaced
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

</details>

Ideas and bug reports are welcome in [GitHub issues](https://github.com/viille/Virtual-Tactical-Situation-Display/issues).

## License

VTSD is licensed under the [GNU General Public License v3.0](LICENSE).
