# Deploying the OmniBridge Relay

The relay is a stateless-ish Node service: `server/` built by
`deployment/Dockerfile` (build context = repo root). State is one JSON file
in `OMNI_DATA_DIR`. This document covers the Koyeb deployment used for the
public relay, self-hosting alternatives, and configuration.

## Public relay (Koyeb)

- **URL:** `https://omnibridge-relay-v1-e8cfab1d.cloud.mistral.run` — `GET /health` returns
  `{ status: "ok", service: "omnibridge-relay", … }`.
- **GitHub:** `github.com/dhiksjf/omnibridge`, branch `main`.
- **Koyeb shape:** new app `omnibridge` → service `relay` (WEB), git source
  with `deployment/Dockerfile`, region `fra`, free instance, scale
  `min: 0, max: 1` (sleeps when idle; first request wakes it — the device
  agent's reconnect backoff absorbs the cold start), route `/` → port 8000,
  env `PORT=8000`, `NODE_ENV=production`, `OMNI_DATA_DIR=/data`,
  `LOG_LEVEL=info`. Existing apps/services in the account are never touched;
  the deploy script only creates/locates app `omnibridge` + service `relay`.

### (Re)deploy with the script

Requires a Koyeb token (never commit it):

```powershell
$env:KOYEB_TOKEN_FILE = 'C:\path\to\koyeb-token.txt'   # or $env:KOYEB_TOKEN
node scripts/deploy-koyeb.mjs
```

Behaviour: finds or creates the `omnibridge` app and its `relay` service,
pushes the definition above (retries once without explicit `health_checks`
if the API rejects them), waits for the deployment to reach `HEALTHY`
(`KOYEB_WAIT=0` to skip, `KOYEB_TIMEOUT_MS` default 15 min), then prints JSON
with the resolved public `url`/`health_url` (from the app's auto-assigned
domain). On later pushes to `main` Koyeb redeploys automatically
(`no_deploy_on_push: false`). `KOYEB_EXPECT_SHA` can skip a redeploy when the
latest deployment already uses that commit.

### Declarative reference

`deployment/koyeb.yaml` mirrors the same shape for manual dashboard/API
creation. Keep the two in sync.

## Self-hosting

Any Docker host works:

```bash
docker build -f deployment/Dockerfile -t omnibridge-relay .
docker run -d --name omnibridge-relay -p 8000:8000 \
  -v omnibridge-data:/data \
  -e PORT=8000 -e NODE_ENV=production -e OMNI_DATA_DIR=/data \
  omnibridge-relay
curl http://localhost:8000/health
```

Without Docker (Node ≥ 20):

```bash
cd server && npm ci && npm run build && npm start   # PORT/HOST/OMNI_DATA_DIR via env
```

Put it behind a TLS terminator (reverse proxy / platform router) — the
desktop agent requires `https://` relay URLs (loopback `http://` allowed for
development). WebSocket upgrades (`/ws/device`, `/ws/ai`) must pass through.

Point the desktop agent at your relay: first-run wizard → Relay URL, or
Settings → Relay URL, then reconnect. Pairing codes/sessions are per-relay;
switching relays means a new device registration (same local identity →
re-enroll) and re-pairing AI clients.

## Configuration

All via environment (see `docs/API.md` "Relay configuration" for the full
table). Defaults are production-sane; the ones you may actually change:

| env | default | notes |
|---|---|---|
| `PORT` / `HOST` | 8000 / 0.0.0.0 | listen |
| `OMNI_DATA_DIR` | `./data` | `memory` disables persistence (dev only) |
| `SESSION_TTL_SECONDS` | 86400 | pairing session lifetime |
| `PAIRING_TTL_SECONDS` | 300 | pairing code lifetime |
| `TASK_TTL_DEFAULT_MS` / `TASK_TTL_MAX_MS` / `TASK_MAX_TIMEOUT_MS` | 600000 / 3600000 / 1800000 | task bounds |
| `RL_*` | see API docs | rate-limit buckets |

State file: `<OMNI_DATA_DIR>/omni-state.json`, written atomically
(tmp + rename) on every mutation; a corrupt file is quarantined to
`omni-state.json.corrupt-<ts>` and the relay starts fresh (devices
auto-re-enroll; users must re-pair). Back up by copying the file while the
relay is stopped or between requests — it's small and JSON.

## Verifying a deployment

```bash
curl https://<your-relay>/health
# {"status":"ok","service":"omnibridge-relay",…}

# Full end-to-end (needs a built dist/OmniBridge.exe — see README):
OMNI_RELAY_URL=https://<your-relay> node tests/integration/e2e.mjs
```

The E2E run against a deployed relay skips the two local-only steps (relay
restart / state loss) and waits up to 90 s for `/health` (cold start).

## Notes & limits

- File-backed JSON state is deliberate (no database dependency); it suits the
  single-instance scale-to-zero deployment. For multi-instance/high-availability
  you'd replace `RelayStore` — the route/hub code only touches state through it.
- Audit entries and terminal tasks are pruned by the sweeper over time; there
  is no retention guarantee beyond the caps in code.
- The relay image runs as the unprivileged `node` user with a Docker
  `HEALTHCHECK` against `/health`.
