# OmniBridge

**A secure bridge between an AI client and your Windows PC.**

OmniBridge lets an AI agent (Claude, a coding assistant, your own script…)
read files, run builds/tests, and work in one folder you choose on your PC —
through a small cloud relay, with your explicit approval for anything
sensitive. The PC connects **outbound only**; there is no shell access, no
open ports, and no way for the AI to approve its own requests.

- **Relay:** `https://omnibridge-relay-v1-e8cfab1d.cloud.mistral.run` (`GET /health` → `status: "ok"`)
- **Downloads:** https://github.com/dhiksjf/omnibridge/releases/tag/v1.0.0
  — `OmniBridge.exe` (portable) and `OmniBridge-Setup-1.0.0.exe` (per-user installer)
- **For AI clients:** [`docs/AI_INSTRUCTIONS.md`](docs/AI_INSTRUCTIONS.md) → also shipped as the root `AI_INSTRUCTIONS.md` and as a release asset. Give that file to your AI; it contains the full pairing flow, API, tools, and rules.

## Quick start (user)

1. Download and run `OmniBridge-Setup-1.0.0.exe` (or `OmniBridge.exe`). No
   admin rights, no Python/Node/.NET needed.
2. First-run wizard: name the device, pick **one workspace folder**, keep the
   default relay URL, click **Connect**. A pairing code appears.
3. Give the code + [`AI_INSTRUCTIONS.md`](docs/AI_INSTRUCTIONS.md) to your AI.
   It claims the code; you **Approve** the dialog in the app. Done — the AI
   can now work in your workspace under the permission levels below.
4. Watch Dashboard/Tasks, approve or reject sensitive actions as they pop up,
   revoke sessions any time in Security.

## How it works

```
AI client ──HTTPS/WSS──▶ Relay (Koyeb, Node/Fastify) ──WSS──▶ OmniBridge.exe on your PC ──▶ your workspace
```

- **Desktop agent** (C#/.NET 10 WinForms, `desktop/src/`): tray app with
  Dashboard / Tasks / Security / Settings, first-run wizard, approval and
  pairing dialogs, DPAPI-protected identity, audit log, `--headless` mode for
  tests/automation.
- **Relay** (Node/TypeScript/Fastify, `server/`): device registry, pairing,
  sessions, task routing, WebSocket hub, rate limiting, audit. JSON-file
  state; deployed on Koyeb via `deployment/Dockerfile`.
- **Protocol** (`shared/protocol/tools.json`): 23 tools, 11 permission
  categories — the single source of truth synced into the server catalog and
  the desktop agent.

### Permission levels (enforced on your PC, not in the cloud)

| level | meaning |
|---|---|
| 1 Automatic | reads, new files, allowlisted builds/tests, version queries |
| 2 Approval required | edits, overwrites, deletes, moves, outside-workspace access, inline-eval commands, app launching — you approve each one on screen |
| 3 Restricted | installation & system configuration — refused, cannot be enabled remotely |

Sensitive files (`.env`, keys, credential stores…) are refused outright, and
there is **no shell**: commands are parsed and run directly, shell wrappers
(`cmd`/`powershell`/scripts) are blocked, build/test commands are allowlisted.
See [`docs/SECURITY.md`](docs/SECURITY.md) for the full model and its limits.

## Tools (23)

`fs.list/stat/read/search/write/edit/mkdir/rename/copy/move/delete` ·
`project.report` · `dev.inspect/logs/tools` · `build.run` · `test.run` ·
`terminal.exec/open` · `app.list/focus/launch/open` — with argument schemas in
[`docs/API.md`](docs/API.md) and live discovery via
`GET /v1/devices/{id}/tools`.

## Documentation

| doc | contents |
|---|---|
| [`docs/AI_INSTRUCTIONS.md`](docs/AI_INSTRUCTIONS.md) | self-contained instructions for AI clients (pairing, auth, tasks, approvals, errors, examples) |
| [`docs/API.md`](docs/API.md) | full REST + WebSocket reference |
| [`docs/INSTALLATION.md`](docs/INSTALLATION.md) | install, first run, headless mode, troubleshooting |
| [`docs/SECURITY.md`](docs/SECURITY.md) | trust model, identity, command policy, limits |
| [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) | codebase tour and protocol flows |
| [`docs/DEPLOYMENT.md`](docs/DEPLOYMENT.md) | Koyeb deploy, self-hosting, configuration |

## Development

Prerequisites: .NET 10 SDK (desktop), Node ≥ 20 (relay), Inno Setup 6
(installer only, optional), Git.

```powershell
# Desktop (single-file exe -> dist\OmniBridge.exe)
powershell -File scripts\build-desktop.ps1

# Installer (-> dist\OmniBridge-Setup-1.0.0.exe)
powershell -File scripts\build-installer.ps1

# Relay (build + test)
cd server; npm ci; npm run build; npm test

# Desktop tests
dotnet run --project tests\desktop\OmniBridge.Tests -c Release

# End-to-end: real exe (dist\) against a local relay, or a deployed one
node tests\integration\e2e.mjs
$env:OMNI_RELAY_URL = 'https://<your-relay>'; node tests\integration\e2e.mjs

# Deploy / redeploy the Koyeb relay (token via env, never committed)
$env:KOYEB_TOKEN_FILE = '<path-to-token-file>'; node scripts\deploy-koyeb.mjs
```

Verified test state (2026-12-23): server suites **36/36**, desktop tests
**57/57**, local integration E2E **29/29** steps PASS against the built
`OmniBridge.exe` + local relay (pairing, all tool families, approvals,
cancellation, credential rotation/revocation, relay restart and state-loss
recovery). The same E2E runs against the deployed relay URL above.

## Repository layout

```
desktop/      C# agent (Core library + WinForms app + headless) and Inno Setup installer
server/       TypeScript/Fastify relay
shared/       canonical protocol (tools.json)
deployment/   Dockerfile + koyeb.yaml
docs/         AI_INSTRUCTIONS, API, installation, security, architecture, deployment
scripts/      build-desktop.ps1 · build-installer.ps1 · sync-shared.mjs · deploy-koyeb.mjs
tests/        server · desktop · integration
```

## License

MIT — see `LICENSE`. Builds are unsigned; SmartScreen may warn on first run
(“More info → Run anyway”). SHA-256 hashes are printed by the build scripts
and attached to GitHub releases.
