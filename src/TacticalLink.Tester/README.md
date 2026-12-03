# TacticalLink traffic tester

From the repository root, run:

```powershell
dotnet run --project src/TacticalLink.Tester
```

The console program feeds synthetic peer telemetry through the same traffic repository
used by the desktop display. It checks peer appearance and movement with an idle
simulator feed, disconnect, reconnect, telemetry expiry, and preservation of the
simulator track. A failed check exits with an error.

The harness runs locally without MSFS or credentials. For an end-to-end smoke test,
use two connected VTSD clients and check that a remote peer moves while the receiving
simulator feed is idle, disappears on disconnect, and returns after reconnect.
Resume the simulator feed and confirm the peer appears once on the desktop and tablet.

## Local server relay

Point the tester at a published TacticalLink server executable:

```powershell
dotnet run --project src/TacticalLink.Tester -- --relay <path-to-server-exe>
```

The tester starts a temporary server bound to localhost and generates a signing
key for two short-lived test identities. It checks authenticated peer discovery,
telemetry delivery, disconnect, and reconnect over WebSockets, then stops the
server it started. No simulator, VATSIM sign-in, or production credentials are
needed.
