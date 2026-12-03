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

## Production smoke check

```powershell
dotnet run --project src/TacticalLink.Tester -- --production
```

This checks production HTTPS, AAR registry status, and that the WebSocket endpoint
rejects an anonymous connection. For an authenticated handshake, supply a
short-lived server-issued token via the process environment variable
`VTSD_TEST_PRODUCTION_TOKEN`. Use a dedicated test identity with no concurrent
desktop session because the server replaces connections for the same identity.
The tester does not send `CONNECT` or telemetry in production mode.

Use `--remote-relay <private-pem>` for the two-client live relay check. It uses
the dedicated production test endpoint. Follow the [deployment guide](../../deploy/tactical-link/README.md#temporary-production-relay-test)
to generate the test key and enable the server's temporary test window.
