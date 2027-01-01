# Plan: several receivers for one tanker

Status: the server part (step 1) and its tests are built. No app uses it yet: a tanker app asks for it with `severalReceivers` in `JOIN_AS_TANKER`. The rest starts after the refueling test with one tanker and one receiver.

## Rules
1. The queue has no limit. Every receiver nearby can have one request in it.
2. At the same time, either two receivers take fuel from the wing hoses, or one from the boom or the center hose. Each has its own steps, fuel, and light.
3. The others wait, in an order that the tanker can change. When a station can be used, the first in the queue that fits it is proposed. The boom can be used when both hoses are clear, and the hoses when the boom is clear. The tanker decides; nothing is cleared by itself.
4. `BREAK AWAY` of the tanker ends the refueling of every receiver that is astern or in contact. The queue stays. `BREAK AWAY` of a receiver ends only its own; the tanker sees and hears it.

| Tanker systems in the registry | Stations | Fuel at the same time |
|---|---|---|
| Boom or center hose | `BOOM` or `CENTER` | 1 |
| Wing hoses | `LEFT`, `RIGHT` | 2 |
| A330 MRTT | `LEFT`, `BOOM`, `RIGHT` | 2 on the hoses, or 1 on the boom |

A receiver with a probe gets a hose, and one with a receptacle gets the boom. Only the software decides this, from the aircraft types in the registry. VTSD does not read whether the boom or the hoses of the tanker model are out, because each model controls them in its own way, so the rules are the same for every tanker model. A tanker without a known system keeps one station, as now.

## Server
- **Station of an operation.** `ACCEPT_REQUEST` and a new `SET_STATION` take `Left`, `Center`, `Right`, or `Boom`. Without one, the server gives the first free station that fits. It can change until `CLEAR_CONTACT`.
- **Queue.** The limit of eight requests for a tanker goes away. A request stays in the queue until a station is free for it, so there is no separate `CommittedNext` place for a tanker with this version.
- **Places.** Up to two operations are `Active`: one at each wing hose, or a single one at the boom or the center hose. The server refuses a station that does not fit the receiver or cannot be used now, at `ACCEPT_REQUEST` and `SET_STATION`, and gives the reason. A receiver that no station fits is refused when it asks for fuel. The panel offers only the stations that are allowed.
- **Contact area.** Each station has its own: 10 to 28 m to its side for a wing hose, up to 9 m to each side for the center hose, and up to 11 m for the boom. Each hose is outside the areas of the other places, so a receiver behind the wrong hose gets no contact. They are around the drogues and the boom of the A330 MRTT add-on: a drogue is 35 m behind, 19.7 m to the side, and 4 m below the tanker's reference point, and the tip of the boom is 38 m behind and 9 m below. The KC-135R add-on is close to this. A receiver behind a wing hose may also be level with the tanker. How far behind contact is accepted, 12 to 160 m and up to 200 m for the boom, stays wide until the first live test, because it depends on how late each pilot sees the other aircraft.
- **Fuel.** The tanker has one account. Its reserve and the fuel promised to the receivers at the stations are checked together before each portion. The queue promises nothing: its requests are added up and shown, and the tanker is told when the fuel is not enough for all. Portions go out in turn, one at a time, since a simulator writes one at a time. Each covers the time since the previous one of the same receiver, so the rate stays the same.
- **Unreported fuel.** Fuel that was given to one receiver but is not yet in the tanker's fuel report counts for the others too. Today only the same operation is counted.
- **Lost connection.** A lost receiver stops only its own refueling. A lost tanker stops all of them. Stopping one must not clear the tanker's positions, as it does today, because the others need them.
- **Recovery.** The last fuel of each receiver is kept separately. The app reports the total of each one in `appliedOperations` of `FUEL_STATUS`.
- **Older versions.** The app says at `JOIN_AS_TANKER` that it can handle several receivers. Version 0.16.4 does not, and gets one active and one next, as now. A receiver with 0.16.4 can use a new tanker, but does not see its station.

## Tanker panel
- The tanker is drawn from above with a tile for each station: callsign, light, and fuel given. An empty tile says `FREE`, or `HOSES IN USE` or `BOOM IN USE` when it has to wait for the others.
- Pressing a tile selects that receiver. The panel below shows it as now: light, `SAY` line, fuel, and the large button.
- The large button always names the receiver, for example `CLEAR CONTACT VIPER2`. A clearance for the wrong aircraft is the worst mistake here.
- A tile that needs the tanker blinks. The selection never changes by itself.
- `QUEUE` lists everyone who waits, with the number of receivers and the fuel they ask for together. The list scrolls. Each row has the amount and the distance, and can be moved up or down.
- When a station is free, the first row that fits it has a button with the station, for example `CALL TO LEFT`.
- `BREAK AWAY` stays at the bottom and is for everyone. The one for a single receiver is beside its `DISCONNECT`.
- With one receiver the panel looks as it does today.

## Receiver panel
- As now, with the station in the lights: `CLEARED ASTERN` and `LEFT HOSE`.
- While waiting: the place in the queue, for example `NUMBER 4 IN THE QUEUE`. The first ones wait at Echelon Left.
- When the tanker or a neighbour breaks away, everyone behind the tanker gets the light and the call.

## Map, tablet, and sound
- The map marks each receiver with its station: `L`, `R`, `B`, or `C` for the center hose. Only the tanker sees the marks.
- The tablet has the same tiles. On a phone they are one row.
- The tanker hears the station first: "Left, contact". A breakaway has no station, so that it is heard at once.
- The flight report and the recording already keep fuel for each operation.

## Order of work
1. Server: stations, contact areas, common fuel account, and separate recovery, with 0.16.4 behaving as before.
2. Tests: twenty simulated receivers with two taking fuel, a change from the hoses to the boom and back, one lost connection, a breakaway, the reserve reached by both at once, and an app of 0.16.4 on each side.
3. Tanker and receiver panels on the computer.
4. Tablet, map, and sounds.
5. Live: two receivers at once, then a queue behind them.

A switch `Several receivers` in the `Functions` tab is off until step 5 has passed.

## Open
- Whether a receiver should also break away when its neighbour does.
- The real distance of the hoses from the middle of the tanker, and their fuel rate.
