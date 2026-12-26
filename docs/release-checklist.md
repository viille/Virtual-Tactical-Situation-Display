# Release checklist

Tests and CI do not cover these. Go through them on Windows with a release candidate before the final release.

## Before the tag
- `docs/release-notes/<version>.md` tells users what changes for them; it becomes the release text. A final release needs its own file that sums up its release candidates.
- `CHANGELOG.md` has a section for the version with the technical changes.
- The TacticalLink server is updated separately if `src/TacticalLink.Server` or `src/TacticalLink.Contracts` has changed.

## App
- The update window shows the release notes to the end, and Later leaves VTSD running.
- `Check for Updates` in the settings offers a newer version, says when there is none, and reports a missing network connection.
- An update succeeds, and a damaged file leaves the installed version in place without a Windows error window.
- The beta setting is remembered after a restart. Turning it off in a candidate build offers the final version, and going back works.
- Changing a setting while `display.json` is locked shows a warning and does not close the app.
- The app closes cleanly while the simulator is running.
- The demo marking, connection guidance, tooltips, and help look right. Starting MSFS after VTSD opens no diagnostics dialog.
- Hotkeys work, also after several minutes and while the app is busy.
- Debug logging does not slow the simulator, and turns itself off after 30 minutes.

## Map and tablet
- Turn the display off and on while VTSD is open: the picture moves again within a few seconds, and the aircraft are in their current places.
- The map and compass rose turn smoothly together in slow and fast turns. The memory of the WebView2 processes stays level during a long flight.
- The map and a kneepad web page return after their WebView2 browser processes are ended.
- A tablet pairs with the code and keeps working after VTSD restarts.
- `ATC` outlines open area control with a thicker blue line, gives open approach areas a thin line with a wide soft inner edge, and marks open airports with a blue dot and letters for the open services. Its list is beside the map, never on it, and scrolls and folds; the map gets narrower and wider with it.
- The ADIZ is red at full strength at once after the start, also without a network, with `LARA` off, with any `MAP` choice, and with the lowest area opacity.
- Reserved airspace shows its altitude block. Active reservations are filled yellow; upcoming ones have a dashed yellow outline and the start time.
- The buttons are in the same places on the desktop and the tablet, and all fit when the window is at its smallest.

## Traffic
- MSFS traffic shows, and formation members get the right callsigns. The debug log has the `atcId` and `model` of aircraft drawn by other programs.
- The own aircraft does not show as a target in MSFS, on the ground or in fast flight, and a wingman in close formation does. Other players show in MSFS multiplayer and on VATSIM.
- Right-clicking a target lists the pilots nearby. A corrected callsign moves from the aircraft that had it, stays, and reaches another TacticalLink member.
- Clicking a target goes through friend, enemy, package, support, and unknown, and the tablet follows. Right-clicking it offers the same symbols.
- A tight formation that VTSD cannot tell apart shows the name of the flight.
- With an older bridge installed, the notice shows and UPDATE BRIDGE installs the new one.

## Refueling, before 0.17
Until these pass, refueling stays marked as experimental.
- Two aircraft can refuel in MSFS with the engines running and with one tank full. Connection loss and breakaway stop the transfer.
- DISCONNECT during a transfer ends the refueling normally within a few seconds, without RECONCILE.
- The transfer ends without an error when the tanker reaches its reserve and when the receiver is full.
- `JOIN AS TANKER` changes to leaving the tanker mode at once, and the tanker can be set available.
- The selected tanker, receiver, and request stay selected while the refueling panel updates.
