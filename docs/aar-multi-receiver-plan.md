# Plan: one to three receivers for one tanker

Status: plan, nothing is built. It starts after the refueling test with one tanker and one receiver.

## Rules
1. A tanker handles up to three receivers. Each has its own steps, fuel, and light.
2. At most two are astern or in contact, one on each wing hose. The third waits at Echelon Left. The boom or the center hose is used alone.
3. The next receiver is called astern when a hose is free. The tanker decides; nothing is cleared by itself.
4. `BREAK AWAY` of the tanker ends the refueling of every receiver that is astern or in contact. A receiver that waits stays in line. `BREAK AWAY` of a receiver ends only its own; the tanker sees and hears it.

| Tanker systems in the registry | Stations | Behind the tanker at once |
|---|---|---|
| Boom | `BOOM` | 1 |
| Center hose | `CENTER` | 1 |
| Wing hoses | `LEFT`, `RIGHT` | 2 |
| A330 MRTT | `LEFT`, `BOOM`, `RIGHT` | 2 on the hoses, or 1 on the boom |

A receiver with a probe gets a hose, and one with a receptacle gets the boom. A tanker without a known system keeps one station, as now.

## Server
- **Station of an operation.** `ACCEPT_REQUEST` and a new `SET_STATION` take `LEFT`, `CENTER`, `RIGHT`, or `BOOM`. Without one, the server gives the first free station that fits. It can change until `CLEAR_CONTACT`.
- **Places.** An operation waits (`CommittedNext`) or is in turn (`Active`). `CLEAR_ASTERN` checks that the station is free and that rule 2 holds.
- **Contact area.** Each station has its own: 10 to 28 m to its side for a wing hose, and up to 9 m to each side for the boom and the center hose. The areas do not overlap, so a receiver behind the wrong hose gets no contact. The numbers are estimates until the first live test.
- **Fuel.** The tanker has one account. Its reserve and all promised fuel are checked together before each portion. Portions go out in turn, one at a time, since a simulator writes one at a time. Each covers the time since the previous one of the same receiver, so the rate stays the same.
- **Unreported fuel.** Fuel that was given to one receiver but is not yet in the tanker's fuel report counts for the others too. Today only the same operation is counted.
- **Lost connection.** A lost receiver stops only its own refueling. A lost tanker stops all of them. Stopping one must not clear the tanker's positions, as it does today, because the others need them.
- **Recovery.** The last fuel of each receiver is kept separately. Today a client reports only its latest operation.
- **Older versions.** The app says at `JOIN_AS_TANKER` how many receivers it can handle. Version 0.16.4 does not, and gets one active and one next, as now. A receiver with 0.16.4 can use a new tanker, but does not see its station.

## Tanker panel
- The tanker is drawn from above with a tile for each station: callsign, light, and fuel given. An empty tile says `FREE`.
- Pressing a tile selects that receiver. The panel below shows it as now: light, `SAY` line, fuel, and the large button.
- The large button always names the receiver, for example `CLEAR CONTACT VIPER2`. A clearance for the wrong aircraft is the worst mistake here.
- A tile that needs the tanker blinks. The selection never changes by itself.
- `WAITING` lists the receivers at Echelon Left and the requests. `ACCEPT` proposes a station.
- `BREAK AWAY` stays at the bottom and is for everyone. The one for a single receiver is beside its `DISCONNECT`.
- With one receiver the panel looks as it does today.

## Receiver panel
- As now, with the station in the lights: `CLEARED ASTERN` and `LEFT HOSE`.
- While waiting: `WAIT AT ECHELON LEFT`, and how many are ahead.
- When the tanker or a neighbour breaks away, everyone behind the tanker gets the light and the call.

## Map, tablet, and sound
- The map marks each receiver with its station: `L`, `R`, or `B`.
- The tablet has the same tiles. On a phone they are one row.
- The tanker hears the station first: "Left, contact". That needs new clips.
- The flight report and the recording already keep fuel for each operation.

## Order of work
1. Server: stations, contact areas, common fuel account, and separate recovery, with 0.16.4 behaving as before.
2. Tests: three simulated receivers with two in contact, one lost connection, a breakaway, the reserve reached by both at once, and an app of 0.16.4 on each side.
3. Tanker and receiver panels on the computer.
4. Tablet, map, and sounds.
5. Live: two receivers at once, then the third one waiting.

A switch `Several receivers` in the `Functions` tab is off until step 5 has passed.

## Open
- Whether a receiver should also break away when its neighbour does.
- The real distance of the hoses from the middle of the tanker, and their fuel rate.
