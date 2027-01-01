# TacticalLink server deployment

This service keeps connected presence and telemetry in memory. It has no database, Redis dependency, or track persistence.

## Configure

Place a `.env` file beside `docker-compose.yml` on the Hetzner host. Do not commit it. Configure the RS256 public key corresponding to the private key used by VTSD Cloud:

```dotenv
TACTICAL_LINK_JWT_PUBLIC_KEY="-----BEGIN PUBLIC KEY-----\n...\n-----END PUBLIC KEY-----"
TACTICAL_LINK_JWT_ISSUER=https://www.vtsd.app
TACTICAL_LINK_JWT_AUDIENCE=tactical-link
TACTICAL_LINK_JWT_KEY_ID=production-2026-01
TACTICAL_LINK_INTEREST_RADIUS_NM=200
TACTICAL_LINK_MAX_INTEREST_RADIUS_NM=500
```

Set `TACTICAL_LINK_JWT_PRIVATE_KEY` and the same `TACTICAL_LINK_JWT_KEY_ID` in the VTSD Cloud deployment, with matching issuer and audience settings. Cloud issues five-minute tokens only after resolving the authenticated VATSIM CID against the official VATSIM feed.

The service does not start without a valid `TACTICAL_LINK_JWT_PUBLIC_KEY`; the reason is in the container log.

Each refueling has a six-character number, which is also in the log of VTSD in every aircraft. `docker compose logs tactical-link | grep 4F2A9C` shows its steps, the fuel that each aircraft wrote, and refused commands. These lines have no callsigns. An update of the server starts a new log.

## Run behind Caddy

The compose file starts both the internal service and Caddy, with persistent certificate volumes and bounded JSON logs. Point the hostname's DNS records at the host and allow inbound TCP ports 80 and 443. Caddy uses those ports to obtain and serve the TLS certificate. Use the existing production DNS and signer settings when upgrading the production host.

Run these commands from the repository root on the server. Set `TACTICAL_LINK_HOST` in the deployment's `.env` if the public host differs from `link.vtsd.app`.

```sh
docker compose --env-file deploy/tactical-link/.env -f deploy/tactical-link/docker-compose.yml up -d --build
docker compose --env-file deploy/tactical-link/.env -f deploy/tactical-link/docker-compose.yml ps
curl --fail --show-error https://link.vtsd.app/healthz
```

Replace the example hostname in the health URL if using a different one. The TacticalLink container listens only on the Docker network at port 8080. Caddy serves the public WebSocket endpoint at `wss://link.vtsd.app/v1` on TCP 443. The health endpoint checks HTTPS reachability and server liveness. Use the desktop client's TAC connection to check the authenticated WebSocket path.

`docker compose ps` shows the container as `healthy` or `unhealthy`. Docker does not restart an unhealthy container by itself.

To upgrade an existing installation, check out the intended revision and run the same Compose command. Rebuilding the service disconnects active clients and clears in-memory peer state.

## Update with GitHub Actions

The workflow `Update TacticalLink Server` installs a released version. It is started by hand, because the restart disconnects active clients.

1. `ci-deploy.sh` on the server accepts only tags such as `v0.17.0` or `v0.17.0-rc.1` that are on `main`.
2. It builds the new image while the old server still runs, and then restarts.
3. If the build fails or the new server is not healthy within about a minute, it goes back to the previous version, and the workflow fails.

Set it up once, as root on the server:

```sh
cd /opt/tacticallink/app && git fetch origin main && git show origin/main:deploy/tactical-link/ci-setup.sh | bash
```

It makes a new key that can run only `ci-deploy.sh`, and prints the two secrets for the GitHub environment `tacticallink-server`: `TACTICAL_LINK_DEPLOY_KEY` and `TACTICAL_LINK_KNOWN_HOSTS`. In the settings of that environment, allow only the branch `main`. Run the same command again to replace the key, or after a change to `ci-deploy.sh`. To stop the access, remove the line `vtsd-github-deploy` from `/root/.ssh/authorized_keys`.

## Temporary production relay test

The relay test uses `/v1/test-relay` on a separate peer hub. It accepts only the
synthetic identities TEST1 and TEST2, does not enable AAR, and never forwards
test telemetry to the normal `/v1` hub. The endpoint is disabled unless a
separate RSA public key and a UTC expiry are configured.

1. On the test PC, create a dedicated key in your private SSH directory:

   ```powershell
   .\TacticalLink.Tester\TacticalLink.Tester.exe --create-relay-key "$env:USERPROFILE\.ssh\vtsd-relay-test.pem"
   ```

2. Install only the generated `.pem.pub` file's public key in the server's
   deployment `.env`. Replace the inner newlines with literal `\n`, as for
   the production public key. Set the expiry to a UTC timestamp within the next
   24 hours. On Ubuntu, `date -u -d '+30 minutes' +%Y-%m-%dT%H:%M:%SZ` prints a
   suitable value. Leave the existing production signer settings unchanged.

   ```dotenv
   TACTICAL_LINK_TEST_PUBLIC_KEY="-----BEGIN PUBLIC KEY-----\n...\n-----END PUBLIC KEY-----"
   TACTICAL_LINK_TEST_ENABLED_UNTIL=YYYY-MM-DDTHH:MM:SSZ
   ```

3. Rebuild and recreate only the TacticalLink service:

   ```sh
   docker compose --env-file deploy/tactical-link/.env -f deploy/tactical-link/docker-compose.yml up -d --build --no-deps tactical-link
   ```

4. On the test PC, run:

   ```powershell
   .\TacticalLink.Tester\TacticalLink.Tester.exe --remote-relay "$env:USERPROFILE\.ssh\vtsd-relay-test.pem"
   ```

Run with at least two minutes left in the window. The tester checks anonymous
rejection, both callsigns, two-way telemetry, disconnect, and reconnect. The
server stops admitting tests at the configured expiry. To disable it sooner,
remove both test settings and recreate the service.

## Operational limits

Interest defaults to 200 NM and clients may request a radius up to the separately configured safe maximum (1 to 1000 NM, default 500 NM). Reconnect grace is 12 seconds; each authenticated session receives a random public participant ID, retained for reconnect grace, and replacement connections receive a higher generation. Outbound queues are bounded; telemetry coalesces to the newest unsent value per peer. Clients whose queues fill are disconnected. Automated in-process tests cover 50 and 100 participants at 20 frames per second; they are not a measurement of the target VPS. Measure on the 2 vCPU / 4 GB host before making capacity claims.
