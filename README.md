![VTSD logo](VTSD.png)

# Virtual Tactical Situation Display

Virtual Tactical Situation Display (VTSD) is a Windows app that shows a simple tactical air picture around your own simulator aircraft.

**Simulator use only. Not for real-world aviation, air traffic control, or operational decision-making.**

![Tactical Situation Display screenshot](TacticalDisplay.App.png)

## Features

- ownship and nearby simulator traffic
- support for MSFS, X-Plane 12, legacy X-Plane/XPUIPC, and Demo mode
- friend, package, support, enemy, and unknown target symbols
- map, trails, declutter, bullseye, and active V-LARA airspace overlays
- VTSD Cloud for synced collections, kneepad pages, and map features
- optional TacticalLink for directly sharing simulator ownship state with nearby, explicitly connected VTSD users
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
3. Use `Demo` first to check that the display works.
4. Open `SET`.
5. Select `MSFS`, `XPlane 12`, or `Xplane Legacy (XPUIPC)`.
6. Click `Apply Source`.

## VTSD Cloud

Open `SET` > `VTSD Cloud` to sign in with VATSIM.

Cloud can sync authorized collections, redeem share codes, cache content for offline use, and show synced kneepad pages or map features in VTSD.

## Main Controls

Press `?` in the display for the in-app guide to setup, scope controls, traffic labels, TacticalLink and AAR, kneepad, tablet display, and settings.

- `RNG +` / `RNG -`: change range
- `N/HDG`: switch north-up / heading-up
- `MAP`: show or hide the map
- `DCLR`: reduce clutter
- `TRAIL`: show or hide trails
- `BE`: show or hide bullseye
- `LARA`: show or hide active V-LARA airspace
- `AREA`: show or hide controlled airspace map style
- `INT`: select or clear an intercept target
- `LBL`: cycle label detail
- `KNEE`: show or hide kneepad
- `WEB`: show or hide tablet web display
- `TAC`: open TacticalLink; Connect starts location sharing and Disconnect stops it
- `SET`: show or hide settings
- `PIN`: keep the window on top

Click a target to cycle its affiliation. Right click a target or label to rename it. Drag a label to move it. Middle click a target or label to hide or show that label.

TacticalLink is opt-in. VTSD Cloud sign-in alone does not connect or share location. TacticalLink uses the active VATSIM callsign to identify a connected simulator participant and sends direct simulator telemetry only to nearby TacticalLink peers. It is a simulator feature and is not a public tracking service.

## Tablet Display

Turn on `WEB`, then open the `Web: http://...:8787/` address shown in the app footer from a tablet or another device on the same local network. The tablet asks once for a code, which VTSD shows under `Settings > Online`. A browser on the same computer needs no code when it is opened through `localhost`.

If the tablet cannot connect, allow VTSD through Windows Firewall for private networks and check that both devices are on the same network.

## Kneepad

Open the kneepad with `KNEE` or `Ctrl+K`.

Kneepad pages can contain mission text, imported images, URL pages, and synced VTSD Cloud kneepad pages. Use `<` / `>` or `Ctrl+PageUp` / `Ctrl+PageDown` to change pages.

## Hotkeys

Open `SET` > `Hotkeys` > `Configure Hotkeys` to change keyboard and XInput gamepad bindings.

Common default keyboard bindings:

- `Ctrl+H`: settings
- `Ctrl+D`: declutter
- `Ctrl+T`: pin window on top
- `Ctrl+K`: kneepad
- `Ctrl+PageUp` / `Ctrl+PageDown`: kneepad pages

## Troubleshooting

If live data does not appear, check that the correct source is selected, the simulator is running, and the required simulator interface is enabled.

For X-Plane 12, check that the local Web API is available at `http://localhost:8086/`. For legacy X-Plane, check that XPUIPC is installed in `X-Plane\Resources\plugins`.

If the map says `Map unavailable`, install or repair Microsoft Edge WebView2 Runtime.

Debug logs are written to `%APPDATA%\VirtualTacticalSituationDisplay\logs\debug.log` when Debug is enabled in settings.

## Roadmap

This is the current plan. It has no fixed dates, and the order can change. Finished changes are listed in the [changelog](CHANGELOG.md).

### 0.16.4: reliability

This version adds no large features. What remains before the final release:

- [ ] ship MSFS AAR Bridge 1.1.10, which no longer empties full tanks when fuel is added
- [ ] test air-to-air refueling (AAR) with two aircraft in a live simulator, including connection loss and breakaway
- [ ] test updates, recovery after crashes, the tablet, and long flights on Windows

### 0.17: air-to-air refueling

In planned order:

- [ ] receiver guidance on the scope and tablet: distance, lateral and vertical offset, closure rate, and contact state
- [ ] rendezvous help: heading and time to the selected tanker
- [ ] sounds for contact, disconnect, breakaway, and completed transfer
- [ ] separate contact areas for boom and drogue refueling, by aircraft type
- [ ] practice mode with a simulated tanker, for training without another pilot

### Under the hood

- [ ] record simulator data from real flights and replay it in automated tests
- [ ] move the tablet page into its own files and test it in a browser on every change
- [ ] alert the maintainers when the TacticalLink server stops responding

### Later

These are not planned for a specific version:

- refueling several receivers from one tanker at the same time
- hose physics and manual boom control

Ideas and bug reports are welcome in [GitHub issues](https://github.com/viille/Virtual-Tactical-Situation-Display/issues).

## License

This project is licensed under the terms in `LICENSE`.
