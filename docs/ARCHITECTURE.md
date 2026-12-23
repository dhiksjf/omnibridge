# OmniBridge Architecture

Three deployables, one protocol:

```
┌─────────────┐   HTTPS/WSS    ┌──────────────┐   WSS (device-initiated)  ┌────────────────────┐
│  AI client  │ ─────────────▶ │ Relay        │ ◀──────────────────────── │ Desktop agent      │
│  (REST/WS)  │ ◀───────────── │ (Node/Fastify)│ ────────────────────────▶ │ (.NET WinForms +   │
└─────────────┘                │ state: JSON   │   task.request etc.       │  Core library)     │
                               └──────────────┘                           └────────────────────┘
                                     ▲ Koyeb (Docker)                            │ workspace only
                                     │                                            ▼
                              GitHub repo dhiksjf/omnibridge              files / processes / apps
```

## Repository layout

```
desktop/                     Windows desktop agent
  src/OmniBridge.Core/       net10.0 library: agent, relay client, policy, operations, security, tasks (no UI deps)
  src/OmniBridge.App/        net10.0-windows WinForms host (GUI + headless runner)
  permissions/default-policy.json   shipped default permission policy
  installer/OmniBridge.iss   Inno Setup script (per-user, no admin)
  windows/OmniBridge.ico     app icon
server/                      Node ≥20 + TypeScript + Fastify 5 relay
  src/routes/                devices, pairing, tasks, tools, audit, health
  src/websocket/hub.ts       device + AI WebSocket protocol
  src/tasks/manager.ts       task lifecycle, delivery, sweeper
  src/store.ts               JSON state store + audit
  src/http/auth.ts, views.ts, errors.ts, config.ts, catalog.ts
shared/protocol/tools.json   canonical tool catalog (23 tools) + permission categories — single source of truth
deployment/                  Dockerfile (Koyeb), koyeb.yaml (declarative reference)
docs/                        AI_INSTRUCTIONS.md, API.md, INSTALLATION.md, SECURITY.md, ARCHITECTURE.md, DEPLOYMENT.md
scripts/                     sync-shared.mjs, build-desktop.ps1, build-installer.ps1, deploy-koyeb.mjs
tests/
  server/                    node:test suites (api, pairing, tasks, persistence)
  desktop/                   zero-dependency .NET test runner (57 tests)
  integration/e2e.mjs        full E2E: real exe + relay over HTTP/WS (local or deployed)
.github/workflows/ci.yml     server (build+test) and desktop (tests+build) jobs
dist/                        build output (gitignored): OmniBridge.exe, installer, AI_INSTRUCTIONS.md copy
```

## Desktop agent (C# / .NET 10)

- **OmniBridge.Core** is UI-free and shared by the GUI and `--headless`:
  - `Agent/OmniBridgeAgent.cs` — lifecycle: identity, registration (with
    recovery: 401/`INVALID_DEVICE_CREDENTIALS`/`UNKNOWN_DEVICE` → re-register;
    `DEVICE_ID_CONFLICT` → reset identity), WS handling, pairing decisions,
    session list, credential rotation/revocation, disconnect handshake.
  - `Communication/RelayClient.cs` — WebSocket client: auth/hello handshake,
    `ping`/`pong` keepalive, capped exponential backoff reconnect
    (1s/2s/5s/10s/20s + jitter). `RelayApi.cs` — REST (register, pairing
    sessions, session list, rotate/revoke) + GitHub release check
    (`GitHubRepo = dhiksjf/omnibridge`).
  - `Security/` — `IdentityStore` (DPAPI via CryptProtectData/UnprotectData,
    entropy `OmniBridge.Identity.v1`, file `identity.bin`), `ConfigStore`
    (`config.json`, atomic writes, relay-URL normalisation: https-only,
    loopback http allowed), `AuditLog`, `Catalog` (embedded copy of the shared
    protocol), `PathGuard` (workspace resolution, sensitive-pattern matching).
  - `Operations/` — `OperationDispatcher` + `.Files`/`.Project` partials
    implement all 23 tools; `CommandPolicy` classifies commands
    (restricted/approval/auto + build/test allowlists); `ProcessRunner`
    executes argv directly (no shell), caps output, kills process trees on
    timeout/cancel; npm `.cmd` shims resolved to `node.exe`.
  - `Tasks/TaskEngine.cs` — receives `task.request`s (single-threaded queue),
    evaluates policy → auto-run / approval-wait / restricted-fail, sends
    `task.status`/`task.progress`/`task.result`/`approval.*`; caches terminal
    results for redelivery without re-execution; honours `task.cancel`
    mid-flight.
- **OmniBridge.App** (WinForms, dark theme): `MainForm` shell (tray icon,
  single-instance mutex per config dir, 500 ms UI refresh), pages
  `DashboardPage`/`TasksPage`/`SecurityPage`/`SettingsPage`,
  `FirstRunWizard` (identity → workspace → relay → connect+pairing code →
  security summary), modal approval + pairing dialogs, and `HeadlessRunner`
  (`@@OMNI@@ {json}` stdout, stdin commands — used by integration tests and
  scripting). Publishes as a single-file self-contained `win-x64` exe
  (`PublishSingleFile`, compression on, embedded debug info).

## Relay (Node / TypeScript / Fastify)

- `src/index.ts` boots Fastify + WebSocket plugin and registers route modules;
  `src/relay.ts` wires store, hub, task manager, limiter, sweeper.
- **Store** (`store.ts`): in-memory state
  `{ devices, pairings, claims, sessions, tasks, audit[] }` persisted to
  `OMNI_DATA_DIR/omni-state.json` with atomic tmp+rename on every mutation;
  corrupt files are quarantined (`*.corrupt-<ts>`) and state restarts empty —
  devices then re-enroll automatically (same `device_id` + `enrollment_hash`
  → new token, sessions revoked), which is the designed recovery path for
  ephemeral hosts like Koyeb free instances.
- **Hub** (`websocket/hub.ts`): `/ws/device` and `/ws/ai` endpoints,
  first-message auth (5 s), device hello (records name/os/workspace/tools/
  permissions, then `deliverPending`), pairing request/result plumbing,
  approval/task forwarding, session revoke fan-out, `isOnline` (live socket
  check), duplicate-connection replacement (`4002`).
- **TaskManager** (`tasks/manager.ts`): creation (device/operation checks,
  per-session idempotency, TTL/timeout clamping), delivery to online device,
  result finalisation (device-reported errors mapped to statuses; `CANCELLED`
  code → CANCELLED), cancel semantics (queued/waiting immediate; running →
  request + 15 s grace force-cancel), sweeper (expire undelivered past TTL,
  fail running tasks past `timeout_ms + STREAMING_GRACE_MS` as
  `DEVICE_TIMEOUT`, prune terminal records), audit + WS event emission.
- **Catalog** (`catalog.ts`) imports the generated copy of
  `shared/protocol/tools.json`; `scripts/sync-shared.mjs` (also the server
  `prebuild`) copies `shared/protocol/tools.json → server/src/generated/tools.json`
  and `docs/AI_INSTRUCTIONS.md → AI_INSTRUCTIONS.md` so one source of truth
  feeds server, desktop (embedded catalog generated from the same JSON
  shape), docs, and the release asset.
- HTTP layer: central error handler rendering the
  `{error:{code,message,details?}, request_id}` envelope (Fastify validation →
  `400 INVALID_REQUEST`, bad JSON → `400 INVALID_JSON`, unknown route →
  `404 NOT_FOUND`, oversize → `413 PAYLOAD_TOO_LARGE`, non-JSON → `415`);
  in-memory fixed-window rate limiter per bucket; auth helpers
  (`requireSession`, `requireDevice`, `requireAnyActor`) and view mappers.

## Protocol flows

**Pairing:** device `POST /v1/pairing/sessions` → code shown to user → AI
`POST /v1/pairing/claim` → relay WS `pairing.request` → user approves in app →
device WS `pairing.decision` → relay mints session, replies device
`pairing.result` + `session.created` → AI polls claim → token delivered once.

**Task:** AI `POST /v1/tasks` (202, QUEUED) → relay `task.request` → agent
evaluates: auto → `task.status RUNNING` → run → `task.result` →
`task.result.ack`; approval → `approval.request` → relay marks
`WAITING_FOR_APPROVAL` + emits `approval.requested` → user decides →
`approval.result {approved:true}` then RUNNING, or `{approved:false}` only
(relay finalises `FAILED/APPROVAL_REJECTED`); restricted → `task.result`
error immediately. AI polls `/result` (202 pending / 200 terminal) or watches
`/ws/ai` events. Cancel: AI → relay `task.cancel` → agent aborts (queued:
drop; running: kill tree, report `CANCELLED`).

**Reconnect:** device auth + `device.hello` → relay redelivers QUEUED and
WAITING_FOR_APPROVAL tasks (approval reset to pending). Terminal tasks are
never redelivered; the agent additionally caches terminal results locally.

## Deployment

Relay runs as a Docker image (`deployment/Dockerfile`, build context = repo
root; multi-stage node:22-alpine build → pruned runtime, non-root `node`
user, `HEALTHCHECK` on `/health`). Koyeb app/service created by
`scripts/deploy-koyeb.mjs` (new app `omnibridge`, service `relay` only —
existing account apps untouched). Free instance scales to zero; first request
wakes it (the E2E runner waits up to 90 s for `/health`). State dir
`OMNI_DATA_DIR=/data` is ephemeral on the free plan — by design the agent
re-enrolls and the user re-pairs after a wipe.

## Testing

- `tests/server/*.test.ts` — node:test against an in-process relay with fake
  WS devices (36 tests): API/envelope/rate limits, pairing lifecycle, task
  lifecycle/idempotency/cancel/sweeper, persistence + corrupt-state recovery +
  re-enrollment.
- `tests/desktop/OmniBridge.Tests` — zero-dependency console runner (57 tests):
  security (DPAPI round-trip, sensitive patterns, path guard), command policy
  (denylist/allowlists/shim parsing), operations, task engine.
- `tests/integration/e2e.mjs` — the real `dist/OmniBridge.exe --headless`
  against a real relay (local `server/dist` or `OMNI_RELAY_URL` deployed):
  29 steps covering pairing approve/reject, every tool family, approvals,
  sensitive-file refusal, command blocking, idempotency, cancellation
  (waiting + running), AI WebSocket events, session revoke, credential
  rotate/revoke, disconnect/reconnect semantics, offline queueing, relay
  restart and relay state-loss recovery.
- CI (`.github/workflows/ci.yml`): server build+test on Ubuntu, desktop tests
  + Release build on Windows.
