# OmniBridge Security Model

OmniBridge exists so an AI can do useful work on your PC **without** handing
it a shell, your credentials, or implicit trust. This document describes the
controls as implemented (desktop agent + relay), the threats they address, and
the known limits. Keep the threat model in mind when choosing a workspace.

## Architecture in one page

```
AI client ──HTTPS/WSS──▶ Relay (cloud) ──WSS (outbound from PC)──▶ OmniBridge agent ──▶ workspace files / processes
              ▲ pairing: short code + user approval dialog on the PC
              └────────────── no inbound connections to the PC, ever ──────────────┘
```

- The agent connects **outbound only** (TLS/WebSocket) to the relay. There is
  no listening socket on the PC.
- The relay never executes anything; it routes, authenticates, rate-limits,
  and audits. All policy enforcement that touches files/commands happens on
  the device, in the agent.
- Relay state (devices, sessions, tasks, audit) is a JSON file
  (`OMNI_DATA_DIR/omni-state.json`, atomic tmp+rename writes). Only token
  **hashes** are stored — never plaintext tokens.

## Identity and credentials

- **Device identity** is generated on first run: a random `device_id` (UUID)
  and a 256-bit `local_key`. The store file is protected with Windows DPAPI
  (CurrentUser scope, app entropy) — another Windows user profile cannot read
  it. The relay receives only
  `enrollment_hash = SHA256("omnibridge-enrollment-v1:" + base64url(local_key))`,
  which lets the same physical device re-register (recovering from relay state
  loss) without ever exposing the key.
- **Device token**: 32 random bytes issued by the relay at registration,
  stored hashed server-side, DPAPI-protected on the device. Rotated by
  re-enrollment, by `POST /v1/devices/token/rotate`, or on credential revoke.
  Re-enrollment and rotation revoke all AI sessions.
- **Session tokens**: 32 random bytes, SHA-256 hashed at rest, default TTL
  24 h. Revocable by the user (per session or all), by rotation/revocation,
  and automatically void when their device credential dies.
- **Claim secrets** (pairing) are likewise hashed at rest. Codes are hashed
  too — a state-file leak does not reveal usable codes/tokens.
- Nothing is hardcoded: no secret exists in the binary, the repo, or the
  relay image. The only long-lived secret material is per-device/per-session
  randomness generated at runtime.

## Pairing (the only path to a session)

1. Device creates a code (`XXXX-XXXX`, 8 chars from a 32-symbol alphabet,
   5-minute TTL, single use; a new code invalidates the old). Only the hash is
   stored server-side.
2. AI claims it (dash/case-insensitive). Claim attempts are rate-limited
   (10 per 5 min per IP) — the code space plus single-use plus expiry makes
   online guessing impractical, and the relay answers identically-shaped
   errors for invalid/used/expired codes.
3. The relay pushes `pairing.request` to the device; a **modal dialog** shows
   the claimed `client_name`. No session exists until the user clicks Approve.
   Rejecting (or letting it expire) creates no session.
4. On approval the relay mints the session and the access token is handed to
   the claimer **exactly once** (next poll). Losing it means re-pairing.

## Permission levels (enforced on the device)

| level | meaning | examples |
|---|---|---|
| 1 — Automatic | runs without prompting if the category is enabled | read/list/search in workspace, create new file/dir, allowlisted build/test/version commands |
| 2 — Approval required | waits for the user to approve that exact task | edits, overwrites, deletes, renames/moves, outside-workspace reads, inline-eval commands, launching apps |
| 3 — Restricted | refused for remote requests; cannot be enabled or approved remotely | `installation`, `system_config` categories |

Categories: `file_read` L1 · `file_create` L1 · `file_edit` L2 ·
`file_delete` L2 · `project_build` L1 · `project_test` L1 ·
`app_interaction` L2 · `terminal` L1 · `network` L2 · `installation` L3 ·
`system_config` L3. Users can disable L1/L2 categories (tasks then fail with
`PERMISSION_DISABLED`); levels are fixed by design and cannot be lowered via
any API — there is intentionally no protocol message that changes them.

Escalations the agent applies regardless of category level:

- Any path resolving **outside the workspace** → approval (≥ L2), with the
  absolute path shown in the dialog.
- Paths matching **sensitive patterns** (`.env`, `*.pem`, `*.key`, `*.pfx`,
  `id_rsa*`, credential/password/token/secret-looking names, browser/profile
  stores, …) → `RESTRICTED_OPERATION`, no prompt, no content. Sensitive files
  are also filtered out of `fs.search`, `project.report` trees, `dev.inspect`
  listings — contents never leak through metadata tools.
- The **workspace root itself** cannot be deleted
  (`WORKSPACE_ROOT_PROTECTED`), even with approval.

## Command policy (`terminal.exec` / `build.run` / `test.run`)

There is **no shell**. Commands are parsed into argv (CommandLineToArgvW
semantics) and executed directly with `CreateProcess` semantics; metacharacters
are inert. Classification (see `CommandPolicy.cs`):

- **Restricted → `COMMAND_BLOCKED` always**: shell wrappers and system/security
  tools (`cmd`, `powershell`, `pwsh`, `reg`, `sc`, `net`, `netsh`, `winget`,
  `msiexec`, `mshta`, `certutil`, `wsl`, `rundll32`, `schtasks`, … 100+
  entries), and script/installer files by extension
  (`.cmd .bat .ps1 .psm1 .vbs .vbe .wsf .wsh .msi .msp .scr .hta .lnk`).
- **`build.run` / `test.run`**: strict allowlists (dotnet build/test, npm/pnpm/
  yarn build/test scripts, cargo, go, cmake, tsc/vite, pytest, node --test,
  vitest/jest/mocha, mvn/gradle goals, compilers…). Anything else →
  `COMMAND_NOT_ALLOWED`. `dotnet run` / `npm start` are deliberately excluded.
- **`terminal.exec`**: allowlisted read-only dev commands (version queries,
  `git status/log/diff`, …) run automatically; installs, network commands,
  inline evaluation (`-e`/`-c`/`--eval`), arbitrary scripts → L2 approval;
  restricted set above → blocked. npm/npx `.cmd` shims are resolved by parsing
  the shim to `node.exe` + JS entry — never by invoking `cmd.exe`.
- Working directory must resolve **inside the workspace**
  (`CWD_OUTSIDE_WORKSPACE` otherwise). Bare command names resolve only from
  `node_modules\.bin` and `PATH`. Output is byte-capped; timeouts and
  cancellation kill the whole process tree.

Known residual risk in command policy: any allowlisted interpreter flag that
executes code (e.g. `node -e`) is treated as approval-required, and
build/test allowlists execute project code by design (a build *is* code
execution) — which is why `project_build`/`project_test` are user-toggleable
categories and why task `reason` text is shown in approval dialogs.

## Tasks, idempotency, audit

- Statuses `QUEUED → RUNNING / WAITING_FOR_APPROVAL → COMPLETED | FAILED |
  CANCELLED | EXPIRED`. Approvals carry `permission_level, category, what,
  why, affected[], consequences, reversible` from the device into the relay
  record and audit log.
- Idempotency: client `task_id`s are deduplicated per session (replay →
  `200 deduplicated: true`); cross-session reuse → `409`. On reconnect the
  relay redelivers only non-terminal tasks; the agent caches terminal failure
  results and resends them without re-executing. Destructive operations are
  therefore safe to retry with the same `task_id`.
- Cancellation: queued/waiting cancel instantly; running tasks are killed by
  the device (process tree) and reported `CANCELLED`; a 15 s relay grace
  force-cancels unacknowledged running tasks; stale running tasks past
  `timeout_ms + 90 s` fail as `DEVICE_TIMEOUT`.
- **Audit**: every security-relevant event (registration, pairing lifecycle,
  session create/revoke, task create/approve/reject/finish, credential
  rotation/revocation, disconnect handshake) is appended to both the relay
  audit log (queryable via `GET /v1/audit`, scoped to your session/device) and
  the on-device audit file. Secrets never appear in audit entries.

## Relay hardening

- TLS everywhere (Koyeb terminates HTTPS; the device refuses plain `http://`
  relay URLs except loopback). The agent validates certificates normally.
- Fastify schema validation on every endpoint (`additionalProperties: false`
  on control bodies; strict bounds on ids/TTLs), payload cap (1 MiB → `413`),
  JSON-only bodies (`415`/`400 INVALID_JSON` otherwise).
- Rate limits per bucket with `429` + `Retry-After` (registration 30/h,
  pairing 20/min, claims 10/5min, tasks 240/min/session, reads 600/min).
- Auth: constant-time token comparisons (`safeEqual`), hashed-at-rest tokens,
  per-session task scoping (another session's tasks are `404`), device
  endpoints require the device's own token (`403 FORBIDDEN_DEVICE` otherwise).
- WebSockets: first-message auth within 5 s; bad credentials close `4001`;
  duplicate device connections replace the old socket (`4002`); AI sockets
  bound to their session and closed (`4004`) on revocation.
- Corrupt state file handling: an unreadable `omni-state.json` is quarantined
  to `omni-state.json.corrupt-<ts>` and the relay starts fresh (devices
  re-enroll automatically; sessions must re-pair — fail-closed, not open).

## What OmniBridge does NOT protect against

Be honest about the boundary:

- **A malicious or compromised AI client you paired.** Pairing is trust: a
  paired session can do everything level 1 allows, and will correctly ask for
  level-2 approvals with plausible reasons. Review dialogs; revoke sessions
  you don't recognise (Security page lists client names + timestamps).
- **Code you build/run.** `build.run` executes project build scripts — that's
  inherent to building. Don't point the workspace at untrusted repos you
  wouldn't build yourself, or disable `project_build`/`project_test`.
- **Prompt injection via task content.** An AI reading files can be steered by
  text in those files. The agent's policy still applies (approvals, blocks),
  but approval *reasons* come from the AI — read the `what/affected` fields,
  not just the reason.
- **Physical access / same-user malware.** DPAPI protects identity at rest
  from other users, not from code already running as you. The agent is a
  policy boundary for the relay/AI path, not a sandbox for local malware.
- **Relay compromise.** The relay sees task arguments/results in transit
  (that's its job) and holds only hashes of credentials. A compromised relay
  could lie to both sides — self-host (`docs/DEPLOYMENT.md`) if that matters,
  and note the agent still enforces local policy for every operation.

## Operational guidance

- Pick the **smallest workspace** that fits the work (one repo, not `$HOME`).
- Keep `installation`/`system_config` restricted (they cannot be enabled
  remotely — that is the point).
- Rotate the device credential if you suspect exposure: Security → Rotate.
  Revoke the credential entirely before giving/selling the PC.
- Sessions expire in 24 h by default; the user can also disconnect (keeps
  sessions) or disconnect-with-revoke (default headless `disconnect`) from
  the dashboard.
- Review the audit log after suspicious activity; entries carry actor,
  client name, task id, and error codes.
