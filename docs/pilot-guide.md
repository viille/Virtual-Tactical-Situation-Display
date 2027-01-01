# VTSD 0.17 pilot guide

What is new in 0.17 and how to use it. For everything else, press `?` in VTSD or read the [README](../README.md).

## Before the first flight

1. Open the settings with the gear or `Ctrl+H`.
2. **`Functions`:** turn off what you do not want. For a simple display, press `ESSENTIAL`.
3. **`Sound`:** press `TEST` and set the volume and the output device.
4. **`Hotkeys`:** give `Acknowledge alert (ACK)` a key or a joystick button.
5. **`Logbook`:** turn on `Record each flight for Tacview` if you want to replay your flights.
6. For refueling in MSFS, install the AAR Bridge once in the settings under `Simulator`. After that, VTSD updates it when it starts. Restart MSFS if it was running.

## Warnings

| You hear or see | Do this |
| --- | --- |
| ADIZ ahead | Turn, or press `CLEARANCE` if you have one |
| `ADIZ - TURN AWAY` | Turn away |
| Russian border | Turn away. There is no clearance for it |
| Area ahead | An active TSA or TRA area is in front of you |
| Area limit, or altitude | You are about to leave the area, at the side or in altitude |
| Area closing | The reservation ends in 15 or 5 minutes |

`ACK` stops the sound until the situation gets worse. VTSD does not know which area is yours: there is no call when you cross from your area into another active one beside it.

## Bingo fuel

1. Press `FUEL` and choose an airport or a tanker.
2. Set the reserve that you want to have left there.
3. Fly about 10 NM, so that VTSD can measure your fuel use.
4. The display shows your bingo fuel and the time left. VTSD calls five minutes before, and at bingo.

It is a straight line without wind, detours, or an approach. Keep a reserve for them.

## QRA (vFiAF)

1. Accept the scramble in Discord as before. VTSD gives no alarm.
2. Press `QRA`. You see the target, `ONLINE` or `OFFLINE`, and its bearing, distance, and altitude.
3. When the target comes into your traffic, `INT` turns on and gives you a heading. If several scrambles are accepted, choose your target with `INT` yourself.
4. Press `QRA` again when you are done. The list is read only when you turn `QRA` on, so turn it off and on to see a newer scramble.

## Push numbers

The number is beside the frequency in the ATC list. Say "push 4", and everyone in the flight who is on TacticalLink selects the same frequency. ATIS has no number.

## Air refueling

This is experimental. Both crews need VTSD 0.17 and a TacticalLink connection.

### Receiver

1. Press `AAR` and choose a tanker. A tanker that is busy with someone else puts you in its queue.
2. Choose `FUEL` or `DRY-HOOKUP`, set the amount, and send the request.
3. Fly to the tanker with the TACAN, about 1000 ft below it.
4. Follow the lights and the large text. The `SAY` line has your radio call.
5. Hold your position in contact. The fuel starts when the tanker passes it.
6. Press `DISCONNECT` when you are done, or `BREAK AWAY` in danger.

**Reading the TACAN**

| Part | Meaning |
| --- | --- |
| Pointer outside the card | Direction to the tanker |
| Arrow and `COURSE` | The track of the tanker, set by VTSD |
| Bar | That track beside you. In the center, you are right behind the tanker. To the right, turn right |
| Triangle | Along the arrow: you are behind the tanker. Against it: you are in front |
| `MILES` | Distance, with tenths on the white drum |
| `OFF` | No position from the tanker |

While the tanker turns, the bar moves all the time. Wait until it is straight again. The TACAN disappears when you are cleared astern: from there you fly by eye.

### Tanker

1. Press `TAC`, sign in with VATSIM if you have not yet, connect, and press `JOIN AS TANKER`. The panel opens.
2. Set the reserve that you keep for yourself under `MORE`, and press `SET AVAILABLE`.
3. Share your track under `MORE`, if you fly one: `USE MY POSITION` fills it in, and `SHARE TRACK` shows it to the receivers. After that, VTSD corrects the track from the holding you fly, in each turn.
4. Accept the request, and then press the large button for each step: clear astern, clear contact, pass fuel.
5. `BREAK AWAY` is at the bottom of the panel, always in the same place.

If the contact is lost, the clearance stays. The contact returns by itself when the receiver is back in position, and so does the fuel if it was flowing. The tanker presses `HOLD` to prevent this.

If the refueling stops, the panel says why. A crew that loses the connection has 60 seconds to come back. Then give the clearances again.

### Several receivers

New, and off until you turn on `Several receivers at the same time` in the settings under `Functions`. Then join as tanker again.

- Two receivers can take fuel on the wing hoses, **or** one on the boom. The queue has no limit.
- Each boom and hose has a tile. Click one to work with its receiver. The buttons then name that receiver.
- Click a free hose to call the next receiver there.
- The map marks your receivers with `L`, `R`, `B` for the boom, or `C` for the center hose, and the voice says the hose first: "Left, contact".
- `BREAK AWAY - ALL` is for everyone behind the tanker.

## After the flight

- **Report:** press `FLIGHT REPORT READY` at the bottom after parking. Click a line to copy it, or press `COPY ALL`. VTSD sends it nowhere.
- **Replay:** settings > `Logbook` > `REPLAY A FLIGHT`. `REPLAY - NOT LIVE` always shows, and `EXIT` brings the live picture back.
- **Tacview:** `OPEN RECORDINGS` shows the files. They have the callsigns and positions of other pilots, so ask before you share them.

## If something goes wrong

| Problem | Do this |
| --- | --- |
| No sound | Settings > `Sound` > `TEST`, and check the output device |
| `AAR` is missing | Connect to TacticalLink, and check that `Air refueling` is on under `Functions` |
| The tanker is not in the list | It must be connected to TacticalLink, nearby, and must have pressed `SET AVAILABLE` |
| `PASS FUEL` cannot be pressed | The fuel link to the simulator is not ready. Press `TAC`, then `CHECK FUEL LINK`, to see what is wrong |
| VTSD has crashed | It asks at the next start whether it may send a short report. You see the text first |
| No push numbers | They need TacticalLink and the updated TacticalLink server |

Report other problems in [GitHub issues](https://github.com/viille/Virtual-Tactical-Situation-Display/issues), with the time of the problem.
