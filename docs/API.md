# OmniBridge Relay API Reference

Base URL: `https://omnibridge-relay-v1-e8cfab1d.cloud.mistral.run` (replace with your deployment). Protocol version `1.0`.
All JSON. Every error uses the envelope
`{ "error": { "code": string, "message": string, "details"?: any }, "request_id": string }`.

For AI clients, `AI_INSTRUCTIONS.md` is the operational guide; this document is
the complete surface. HTTP status codes below are the ones the server actually
returns (verified by the test suites in `tests/server/` and `tests/integration/`).

## Authentication actors

| actor | credential | how |
|---|---|---|
| anonymous | — | health, pairing claim/poll (claim secret instead) |
| AI session | session access token (from pairing) | `Authorization: Bearer <token>` |
| device | device token (issued at registration) | `Authorization: Bearer <token>` for device REST; WS `{type:"auth", device_id, device_token}` |

Tokens are random 32-byte values; the relay stores only SHA-256 hashes.
Session tokens live `SESSION_TTL_SECONDS` (default 86400 = 24 h). Device tokens
never expire until rotated/revoked.

## Public / health

### `GET /`
Service info JSON (no auth): `{ service, version, protocol_version, time }`.

### `GET /health`
`{ status: "ok", service: "omnibridge-relay", version, protocol_version, time,
uptime_s, devices_registered, devices_online, tasks_total }`.

## Devices

### `POST /v1/devices/register` — device token: none (local identity is the credential)
Body: `{ device_id (uuid), name, os, agent_version, enrollment_hash (hex sha256) }`.

- New device → `201 { device_id, device_token, registered_at, re_enrolled: false }`
- Same `device_id` + matching `enrollment_hash` → `200 { …, re_enrolled: true,
  revoked_session_ids }` — token rotated, sessions revoked. This is how a device
  recovers automatically after the relay loses state.
- Same `device_id`, different hash → `409 DEVICE_ID_CONFLICT` (desktop resets its
  local identity and registers fresh).

Device token only ever returned here / by rotation.

### `GET /v1/devices` — session
`{ devices: [deviceSummary] }` — a session sees only its own device.
`deviceSummary`: `device_id, name, os, agent_version, online, connected,
connected_since, last_seen_at, registered_at, workspace {name} | null,
tools_count, permissions | null`.

### `GET /v1/devices/{device_id}` — session (own device only, else `403 FORBIDDEN_DEVICE`)
`{ device: deviceSummary, capabilities: { protocol_version, tools_count,
tools_reported_at, workspace, permissions } }`.

### `GET /v1/devices/{device_id}/tools` — session **or** device token (`requireAnyActor`)
`{ device_id, source: "device" | "catalog", tools: [{ name, category, level,
description, arguments }] }`. `source: "device"` once the device has reported its
tool list via `device.hello`; before that the static catalog is returned.

### `GET /v1/devices/{device_id}/sessions` — device token of that device
`{ sessions: [sessionSummary] }` where sessionSummary is
`{ session_id, device_id, client_name, created_at, expires_at, last_used_at,
revoked_at, active }`.

### `POST /v1/devices/token/rotate` — device token
Body `{ revoke_sessions?: boolean }` (default true).
`{ device_token, rotated_at, revoked_session_ids }`. The device reconnects with
the new token; the desktop agent does this transparently.

### `POST /v1/devices/token/revoke` — device token
Revokes all sessions, deletes the device record, disconnects it.
`{ revoked: true, revoked_session_ids }`. The device re-registers (201) on next
connect with the same local identity; old sessions stay dead.

## Pairing

### `POST /v1/pairing/sessions` — device token
Creates a single-use pairing code (one active code per device; new code
invalidates previous unused codes). `201 { pairing_id, code, expires_at,
ttl_seconds }`, code formatted `XXXX-XXXX`, TTL default 300 s.

### `POST /v1/pairing/claim` — anonymous (rate limited: 10 / 5 min per IP)
Body `{ code, client_name }`. Code normalised (dash/case-insensitive).
`202 { claim_id, claim_secret, device_id, device_name, status:
"pending_approval", created_at, expires_at, poll_after_ms: 1000, message }`.
The relay pushes `pairing.request` to the device over its WebSocket; the user
approves in the desktop app.

Errors: `404 PAIRING_CODE_INVALID`, `410 PAIRING_CODE_USED`,
`410 PAIRING_CODE_EXPIRED`, `409 DEVICE_OFFLINE`, `429 RATE_LIMITED`.

### `GET /v1/pairing/claims/{claim_id}` — claim secret (`?secret=` or `X-Claim-Secret`)
`{ claim_id, status, device_id, device_name, created_at, expires_at,
resolved_at, session_id, delivered, poll_after_ms? }` plus, **on the first poll
after approval only**: `access_token, token_type: "Bearer", token_expires_at,
session: sessionSummary`. Statuses: `pending_approval | approved | rejected |
expired`. Errors: `404 CLAIM_NOT_FOUND`, `403 CLAIM_SECRET_INVALID`.

## Sessions (AI)

### `GET /v1/sessions/current` — session
`{ session: sessionSummary }`.

### `POST /v1/sessions/current/revoke` — session
Revokes the caller's own session; `200 { revoked: true, session_id }`. Any
further use → `401 SESSION_REVOKED`.

### `GET /v1/audit?limit=100&offset=0` — session (or device token)
`{ events: [{ event, actor, device_id, session_id, client_name, task_id,
detail, created_at }], total, limit, offset }` — events scoped to the caller's
device/session. `limit` 1–500.

## Tools catalog

### `GET /v1/tools` — session
`{ protocol_version, description, permission_levels, permission_categories,
tools }` — the canonical catalog from `shared/protocol/tools.json`
(23 tools, 11 categories).

### `GET /v1/tools/{name}` — session
`{ tool }` or `404 UNKNOWN_OPERATION`.

Tool argument schemas (canonical):

| tool | arguments |
|---|---|
| `fs.list` | `path?` (default "."), `include_hidden?` |
| `fs.stat` | `path` |
| `fs.read` | `path`, `offset?`, `limit?` |
| `fs.search` | `query`, `path?`, `glob?`, `regex?`, `case_sensitive?`, `max_results?` |
| `fs.write` | `path`, `content`, `create_parents?` (=true) |
| `fs.edit` | `path`, `find`, `replace`, `all?` |
| `fs.mkdir` | `path` |
| `fs.rename` | `path`, `new_path` |
| `fs.copy` | `path`, `destination`, `overwrite?` |
| `fs.move` | `path`, `destination`, `overwrite?` |
| `fs.delete` | `path`, `recursive?` |
| `project.report` | `path?`, `max_depth?` |
| `dev.inspect` | `path?` |
| `dev.logs` | `path`, `lines?` |
| `dev.tools` | — |
| `build.run` | `command`, `cwd?`, `timeout_ms?` |
| `test.run` | `command`, `cwd?`, `timeout_ms?` |
| `terminal.exec` | `command`, `cwd?`, `timeout_ms?`, `max_output_bytes?` |
| `terminal.open` | `path?` |
| `app.list` | — |
| `app.focus` | `pid?`, `title?` |
| `app.launch` | `application`, `arguments?` |
| `app.open` | `path` |

`additionalProperties: false` is not enforced on task arguments by the relay
(the device validates strictly and fails unknown fields with
`INVALID_ARGUMENTS`).

## Tasks

### `POST /v1/tasks` — session
Body: `{ device_id, operation, arguments?, task_id?, workspace?, timeout_ms?,
ttl_ms?, expected_output?, reason?, approval_required? }`.

- `202 { task, deduplicated: false }` + `Location: /v1/tasks/{task_id}`
- Replay of same `task_id` by same session → `200 { task, deduplicated: true }`
  (no re-delivery of terminal tasks; pending tasks redeliver on reconnect)
- Same `task_id`, different session → `409 TASK_ID_CONFLICT`
- Unknown device → `404 DEVICE_NOT_FOUND`; other session's device →
  `403 FORBIDDEN_DEVICE`; unknown operation → `422 UNKNOWN_OPERATION`

`task` record fields: `task_id, device_id, session_id, client_name, operation,
arguments, workspace, timeout_ms, ttl_ms, reason, expected_output,
approval_required, status, progress, progress_message, stage, approval,
result, error, created_at, updated_at, started_at, completed_at, expires_at,
cancel_requested_at, delivery_attempts, last_delivered_at`.

Schema bounds: `task_id` `^[A-Za-z0-9._:-]{1,128}$`, `timeout_ms` 1000–1800000
(default 120000), `ttl_ms` 5000–3600000 (default 600000, server-capped by
`TASK_TTL_MAX_MS`), `workspace` ≤260 chars, `reason`/`expected_output` ≤2000.
Violations → `400 INVALID_REQUEST` with `details.errors[]`.

Tasks submitted while the device is offline are `QUEUED` with
`delivery_attempts: 0` and delivered once on the device's next `device.hello`.
Duplicate delivery after a reconnect never re-executes a terminal task and
never re-runs a completed destructive operation (idempotency + terminal replay
guards on both relay and device).

### `GET /v1/tasks?status=&limit=50&offset=0` — session
`{ tasks, total, limit, offset }` — own session's tasks only, newest first
(default limit 50, max 200).

### `GET /v1/tasks/{task_id}` — session (own only, else `404 TASK_NOT_FOUND`)
`{ task }`.

### `GET /v1/tasks/{task_id}/result` — session (own only)
- Pending → `202 { task_id, status, done: false, progress, progress_message,
  approval, retry_after_ms: 1000 }`
- Terminal → `200 { task_id, status, done: true, ok, output, error, approval,
  result, started_at, completed_at, duration_ms, operation, cancel_requested }`

`approval` (when present): `{ required, state: "pending" | "approved" |
"rejected", decided_at?, reason?, permission_level, category, what, why,
affected[], consequences, reversible }` — device-supplied decision context.

### `POST /v1/tasks/{task_id}/cancel` — session (own only)
`200 { task }`. QUEUED/WAITING → CANCELLED now (+ `task.cancel` pushed);
RUNNING+online → `cancel_requested_at` set, device kills the work and reports
`CANCELLED` (relay force-cancels after 15 s grace); RUNNING+offline →
CANCELLED now. Terminal → unchanged task returned.

## WebSockets

All messages are JSON text frames. Pre-auth messages other than the documented
first message are rejected.

### `GET /ws/device` — the desktop agent
First message within 5 s: `{ "type": "auth", "device_id", "device_token" }`.
Close `4001` on bad credentials (`auth.error` codes `UNKNOWN_DEVICE`,
`INVALID_DEVICE_CREDENTIALS`, `AUTH_TIMEOUT`, `UNAUTHENTICATED`); another
connection authenticating for the same device closes the old one with `4002`
(`error` code `REPLACED`).

Device → relay: `auth`, then
`device.hello { name, agent_version, os, workspace:{name}, tools:[…],
permissions:{category:{enabled,level}} }` (triggers pending-task delivery),
`ping` → `pong {ts}`,
`task.status { task_id, status: "RUNNING" | "WAITING_FOR_APPROVAL", stage? }`,
`task.progress { task_id, progress?, message?, stage? }`,
`task.result { task_id, ok, output?, error?{code,message,details?},
duration_ms?, started_at?, completed_at? }` (answered by `task.result.ack
{ task_id, accepted, reason? }`),
`approval.request { task_id, approval:{…} }`,
`approval.result { task_id, approved, reason? }` (rejection of a
QUEUED/WAITING task finalises it as `FAILED`/`APPROVAL_REJECTED` server-side —
the device must not also send `task.result` for that path),
`pairing.decision { claim_id, approved }`,
`session.revoke { session_id? | all: true, reason? }`,
`device.disconnect { revoke_sessions? }` → `device.disconnect.ack
{ revoked_session_ids }` then close `1000`.

Relay → device: `auth.ok { device_id, heartbeat_interval_ms, server_time }`,
`auth.error`, `pairing.request { claim_id, client_name, requested_at,
expires_at }`, `pairing.result { claim_id, approved, session?, status?,
error? }`, `pairing.expired { claim_id }`, `session.created { session_id,
client_name, created_at, expires_at }`, `session.revoked { session_ids[],
reason }` (or per-socket `{ session_id, reason }` on direct revoke),
`task.request { task: DeviceTaskView }`, `task.cancel { task_id, reason }`,
`task.result.ack`, `pong`, `error { error:{code,message} }`.

`DeviceTaskView`: `task_id, device_id, client_name, operation, arguments,
workspace, timeout_ms, ttl_ms, reason, expected_output, approval_required,
created_at, expires_at`.

### `GET /ws/ai` — AI clients (optional; REST polling is sufficient)
First message `{ "type": "auth", "token" }` within 5 s or `Authorization`
header on upgrade; then `hello { session_id, device_id, device_name,
device_online, client_name, server_time }`. Events: `hello`, `device.connected`,
`device.disconnected`, `task.received`, `task.status`, `task.progress`,
`task.completed`, `task.failed`, `task.cancelled`, `task.expired`,
`approval.requested`, `approval.completed`, `session.revoked`, `pong`
(answer to `{type:"ping"}`).

## Errors

Envelope: `{ error: { code, message, details? }, request_id }`.

| HTTP | code | when |
|---|---|---|
| 400 | `INVALID_REQUEST` | schema validation |
| 400 | `INVALID_JSON` | malformed JSON body |
| 401 | `UNAUTHENTICATED` | no bearer token |
| 401 | `INVALID_TOKEN` | unknown token |
| 401 | `SESSION_EXPIRED` | session past TTL |
| 401 | `SESSION_REVOKED` | session revoked |
| 403 | `FORBIDDEN_DEVICE` | acting on another device |
| 403 | `CLAIM_SECRET_INVALID` | bad claim secret |
| 404 | `NOT_FOUND` | unknown route |
| 404 | `DEVICE_NOT_FOUND` / `TASK_NOT_FOUND` / `CLAIM_NOT_FOUND` | unknown resource |
| 409 | `DEVICE_OFFLINE` | pairing claim while device offline |
| 409 | `DEVICE_ID_CONFLICT` | device_id registered under a different enrollment key |
| 409 | `TASK_ID_CONFLICT` | task_id owned by another session |
| 410 | `PAIRING_CODE_USED` / `PAIRING_CODE_EXPIRED` | pairing code lifecycle |
| 413 | `PAYLOAD_TOO_LARGE` | body over limit |
| 415 | `UNSUPPORTED_MEDIA_TYPE` | non-JSON body on JSON endpoints |
| 422 | `UNKNOWN_OPERATION` | operation not in catalog (also `GET /v1/tools/{name}`) |
| 429 | `RATE_LIMITED` | rate limit; includes `Retry-After` header + `details.retry_after_seconds` |
| 500 | `INTERNAL_ERROR` | unexpected server error |

Device-side task error codes (inside task `error.code` on the result):
`APPROVAL_REJECTED`, `RESTRICTED_OPERATION`, `PERMISSION_DISABLED`,
`COMMAND_BLOCKED`, `COMMAND_NOT_ALLOWED`, `CWD_OUTSIDE_WORKSPACE`,
`PATH_OUTSIDE_WORKSPACE`, `WORKSPACE_ROOT_PROTECTED`, `FILE_NOT_FOUND`,
`DIRECTORY_NOT_FOUND`, `IS_A_DIRECTORY`, `BINARY_FILE`, `INVALID_ARGUMENTS`,
`TASK_TIMEOUT`, `DEVICE_TIMEOUT`, `CANCELLED`, `EXPIRED`, `DEVICE_ERROR`.

## Rate limits

Per-IP buckets (configurable via `RL_*` env, see `docs/DEPLOYMENT.md`):
registration 30/h · pairing-session 20/min · claim attempts 10/5min ·
public 600/min · session 600/min · device 600/min · task submission
240/min per session. Exceeding → `429 RATE_LIMITED` + `Retry-After`.

## Relay configuration (env)

| env | default | meaning |
|---|---|---|
| `PORT` | 8000 | listen port |
| `HOST` | 0.0.0.0 | listen host |
| `OMNI_DATA_DIR` | `./data` | state dir (`omni-state.json` inside); `memory` = RAM only |
| `NODE_ENV` | — | `production` recommended |
| `LOG_LEVEL` | info | pino level |
| `SESSION_TTL_SECONDS` | 86400 | session lifetime |
| `PAIRING_TTL_SECONDS` | 300 | pairing code TTL |
| `CLAIM_TTL_SECONDS` | 300 | claim TTL cap |
| `TASK_TTL_DEFAULT_MS` | 600000 | default task TTL |
| `TASK_TTL_MAX_MS` | 3600000 | task TTL cap |
| `TASK_MAX_TIMEOUT_MS` | 1800000 | execution timeout cap |
| `HEARTBEAT_INTERVAL_MS` | 20000 | device heartbeat interval hint |
| `OFFLINE_AFTER_MS` | 75000 | silence after which a device is offline |
| `CANCEL_ACK_GRACE_MS` | 15000 | force-cancel grace after cancel request |
| `STREAMING_GRACE_MS` | 90000 | RUNNING task timeout grace past `timeout_ms` |
| `RL_REGISTER_PER_HOUR` | 30 | registration limit |
| `RL_PAIRING_SESSION_PER_MINUTE` | 20 | pairing-code creation limit |
| `RL_CLAIM_ATTEMPTS` / `RL_CLAIM_WINDOW_MS` | 10 / 300000 | claim attempt limit |
| `RL_PUBLIC_PER_MINUTE` | 600 | public/claim-poll reads |
| `RL_SESSION_PER_MINUTE` | 600 | authenticated session reads |
| `RL_DEVICE_PER_MINUTE` | 600 | device-token calls |
