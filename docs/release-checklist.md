# Release checklist

Tests and CI do not cover these. Go through them on Windows with a release candidate before the final release.

## Before the tag
- `docs/release-notes/<version>.md` tells users what changes for them; it becomes the release text. A final release needs its own file that sums up its release candidates.
- `CHANGELOG.md` has a section for the version with the technical changes.
- The TacticalLink server is updated separately if `src/TacticalLink.Server` or `src/TacticalLink.Contracts` has changed.

## App
- The update window shows the release notes to the end, with those of every skipped version under its own heading, and Later leaves VTSD running.
- `Check for Updates` in the settings offers a newer version, says when there is none, and reports a missing network connection.
- An update succeeds, and a damaged file leaves the installed version in place without a Windows error window.
- The beta setting is remembered after a restart. Turning it off in a candidate build offers the final version, and going back works.
- Changing a setting while `display.json` is locked shows a warning and does not close the app.
- The app closes cleanly while the simulator is running.
- On a computer without VTSD settings, the first-start guide opens once and ends with the question about technical information, with no separate box after it. It marks a running simulator, the VATSIM sign-in returns from the browser, and the test turns to "Connected" when the simulator starts. An update from an older version does not open it.
- The demo marking, connection guidance, tooltips, and help look right. Starting MSFS after VTSD opens no diagnostics dialog.
- Hotkeys work, also after several minutes and while the app is busy. A key, a gamepad button, and a joystick button can be set and removed in the settings; Esc keeps the old one without closing the window.
- Clicking a target goes through friend, enemy, package, support, and unknown on the desktop and the tablet view follows. Right-clicking it offers the same symbols. Callsigns listed under Traffic get their symbol.
- Debug logging does not slow the simulator, and turns itself off after 30 minutes. With it off, the log still gets warnings, and it hardly grows while the simulator is not running.

## Map and tablet
- Turn the display off and on while VTSD is open: the picture moves again within a few seconds, and the aircraft are in their current places.
- The map and compass rose turn smoothly together in slow and fast turns. The memory of the WebView2 processes stays level during a long flight.
- A briefing PDF opens in the kneepad on the desktop and the tablet: sharp when enlarged, turned with the buttons and the hotkeys, and open at the same page after a restart. A missing file and one with a password give a clear message.
- The map and a kneepad web page return after their WebView2 browser processes are ended.
- Rendezvous with two aircraft: the TACAN pointer and miles are to the tanker itself, the arrow and the bar follow the track of the tanker, the bar is in the center right behind it and moves to the side where the track is, and the tanker sees the arrival time of the receiver, which settles again after the tanker turns.
- Push numbers with two aircraft, after the server has been updated: both see the same number for the same station, also with different ranges, and ATIS has none. Without TacticalLink the list has no numbers.
- Tanker track with two aircraft, after the server has been updated: `MORE` > `SHARE TRACK` draws the same track for both, `TURN IN` counts to the real turn, and the arrival time stays about the same through a turn. With the old server the tanker sees `ONLY YOU SEE THE TRACK`.
- Tanker track from a holding: share a track that is a few miles wrong, and fly an A332 in a holding from its flight management system. In the second turn the track moves to the holding for both aircraft, and then stays still.
- `JOIN AS TANKER` opens the tanker panel at once.
- The refueling panel on the tablet shows the same as the computer for the tanker and the receiver. A clearance, an accepted request, and `BREAK AWAY` from the tablet reach the other crew, and a double tap gives only one clearance. Without Wi-Fi it says `NO CONNECTION TO VTSD`.
- A tablet pairs with the code and keeps working after VTSD restarts.
- `ATC` outlines open area control with a thicker blue line, gives open approach areas a thin line with a wide soft inner edge, and marks open airports with a blue dot and letters for the open services. Its list is beside the map, never on it, and scrolls and folds; the map gets narrower and wider with it.
- The end of the ATC list has the QNH of the airports within the range in the settings (100 NM at first), from the nearest, on the scope and tablet, with the same values as the ATIS. A click or tap on it changes all of them between hPa (`Q 0990`) and inHg (`A 2923`). No small airfields are in it, and it is not shown in a replay.
- The ADIZ is red at full strength at once after the start, also without a network, with `LARA` off, with any `MAP` choice, and with the lowest area opacity.
- Flying towards the ADIZ shows a warning on the desktop and the tablet, and `ADIZ - TURN AWAY` inside it, also over the kneepad and its web pages. It is at the bottom of the display and never covers the heading; in the desktop kneepad it has its own row.
- `CLEARANCE` in the warning silences the ADIZ and leaves `ADIZ CLEARED` on the display, on the desktop, the tablet, and over the desktop kneepad. A double click does not turn it off again. The Russian border still warns, without the button. The clearance is gone after a restart.
- The alerts sound in the chosen device, over the sound of the simulator, and TEST plays one. ACK stops the sound from the hotkey, and from its button on the desktop and the tablet, which then shows ACKED. `ACK HOTKEY NOT SET` in the status bar opens the hotkeys and goes away when a key is set. An unplugged headset does not stop the app, and the sound then comes from the Windows default device.
- In a refueling with two aircraft, the tanker hears a new request, contact, disconnect, and refueling complete, each once. The receiver hears only a breakaway, and the tanker hears that too.
- `BE` > `CLICK ON MAP` sets the bullseye exactly where the map is clicked, with `MAP` on and off, north-up and heading-up, and also between symbols. The same with a tap on the tablet.
- `ESSENTIAL` and `ALL` change the buttons at once on the computer and the tablet, without leftover lines between them. With `DCLR` hidden, its hotkey brings the button back until declutter is off.
- Each switch in the `Functions` tab takes effect at once, also on the tablet, and is kept after a restart. `Air refueling` cannot be turned off as a joined tanker or during a refueling.
- Fly from parking to parking in MSFS and in X-Plane 12 with `Record each flight for Tacview` on. `FLIGHT REPORT READY` appears about two minutes after parking, or when the simulator closes. The times match the flight, a touch-and-go does not start a new report, a click on a line puts its value on the clipboard, and the flights are still there after a restart.
- The recording opens in Tacview. In a right turn, your aircraft and another one bank to the right, and in a climb the nose is up. The airspeed, Mach, G-force, and angle of attack of your aircraft match the simulator. Warnings, takeoff, landing, and refueling steps are in the event list.
- Replay that recording: aircraft, symbols, trails, and speeds match the flight, also after a jump and at 16x. While connected to TacticalLink, others do not see the replayed aircraft. `EXIT` brings the simulator back, and the own target marks are unchanged.
- `FUEL` opens its panel in the small window too, Enter chooses an airport, and a click outside closes it. In MSFS without the bridge and in X-Plane 12, the fuel matches the aircraft, bingo appears after about 10 NM, and arriving after leaving at bingo leaves about the reserve. A tanker as the destination works on its track.
- An active TSA or TRA calls before it is entered, before it is left at the side and at the altitude limit, and 15 and 5 minutes before its reservation ends. With the altimeter at 1013 hPa and weather far from the standard, the altitude call matches the altimeter in MSFS and X-Plane 12. Turning inside it does not cause calls all the time, and neither does crossing between areas booked side by side.
- The gear opens the settings in their own window and brings them to the front when pressed again; `Ctrl+H` also closes them. The window stays above VTSD, above the simulator only with the pin on, comes back in the same place, and is visible after its screen has been removed. Hotkeys, Cloud, and the debug report open over it, and all changes are still there after a restart.
- New map colors, also from the sliders of the rainbow button while they move, show at once in the preview, on the scope, in the ATC list, and on the tablet, stay after a restart, and `DEFAULT COLORS` brings yellow and blue back. The ADIZ stays red.
- Reserved airspace shows its altitude block. Active reservations are filled yellow; upcoming ones have a dashed yellow outline and the start time.
- The buttons are in the same places on the desktop and the tablet, and all fit when the window is at its smallest.

## Traffic
- MSFS traffic shows, and formation members get the right callsigns. The debug log has the `atcId` and `model` of aircraft drawn by other programs.
- The own aircraft does not show as a target in MSFS, on the ground or in fast flight, and a wingman in close formation does. Other players show in MSFS multiplayer and on VATSIM.
- Right-clicking a target lists the pilots nearby. A corrected callsign moves from the aircraft that had it, stays, and reaches another TacticalLink member.
- A tight formation that VTSD cannot tell apart shows the name of the flight.
- With an older bridge installed, VTSD installs the new one at the start, also while MSFS runs, and then asks for a restart of MSFS. Without a bridge, it installs nothing.

## Refueling, before 0.17
Until these pass, refueling stays marked as experimental.
- Two aircraft can refuel in MSFS with the engines running and with one tank full. Connection loss and breakaway stop the transfer.
- DISCONNECT during a transfer ends the refueling normally within a few seconds, without a button.
- After a lost connection of up to a minute, the refueling continues by itself when both crews are back, and the tanker gives the clearances again.
- The transfer ends without an error when the tanker reaches its reserve and when the receiver is full.
- `JOIN AS TANKER` changes to leaving the tanker mode at once, and the tanker can be set available.
- The selected tanker, receiver, and request stay selected while the refueling panel updates.
- The voice says when the fuel starts to flow, when the refueling stops, and when it continues, for both crews.
- Without a warning, the ACK hotkey presses the large refueling button. It never stops the fuel or disconnects, and does nothing right after a warning.
- With `Several receivers` on: two receivers take fuel on the hoses at once, each button names its receiver, and one BREAK AWAY does not end the other refueling. With it off, the panel is as before. The map of the tanker has the right letter beside each receiver, and the voice says the right hose.
- The refueling panel opens with JOIN AS TANKER and when a refueling starts. Its lights, large button, and radio calls follow each phase for both crews, also in a dry-hookup, where no fuel moves.
- With the panel closed during a refueling, BREAKAWAY is beside the scope. The ATC list folds while the panel is open and comes back after it. Nothing is cut off at the smallest window size.
