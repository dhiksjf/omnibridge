# Installing OmniBridge

OmniBridge has two parts: the **desktop agent** (runs on the Windows PC; the
only thing a normal user installs) and the **relay** (a small cloud service;
see `docs/DEPLOYMENT.md` to self-host). The public relay is preconfigured in
the desktop app; if you self-host one, enter its URL in the first-run wizard
or Settings.

## Requirements

- Windows 10 22H2 or Windows 11, 64-bit.
- No admin rights required. No Python/Node/.NET needed at runtime — the agent
  is a single self-contained `OmniBridge.exe` (~47 MB).
- Internet access to the relay (outbound HTTPS/WebSocket 443 only). The agent
  never listens on inbound ports.

## Option A — Installer (recommended)

1. Download `OmniBridge-Setup-1.0.0.exe` from
   https://github.com/dhiksjf/omnibridge/releases/download/v1.0.0/OmniBridge-Setup-1.0.0.exe
   (or `OmniBridge.exe` for the portable build).
2. Run it. It installs per-user to
   `%LOCALAPPDATA%\Programs\OmniBridge`, adds Start-menu and optional desktop
   shortcuts, and optionally registers "start with Windows" (HKCU `Run` key:
   `OmniBridge = "<exe>" --minimized`). No elevation prompt.
3. On first launch the **setup wizard** opens:
   - **Identity** — device name (defaults to your PC name). A cryptographic
     device identity is generated locally (device id + 256-bit local key,
     stored DPAPI-protected; nothing secret leaves the PC except a SHA-256
     enrollment hash).
   - **Workspace** — pick the one folder the AI is allowed to work in. Pick a
     project folder, not your whole home directory.
   - **Relay** — default public relay URL is prefilled; replace it only if you
     self-host. `https://` required (plain `http://` only for localhost).
   - **Connect** — the agent registers, connects, and shows a **pairing code**.
     Hand that code to your AI client (see `AI_INSTRUCTIONS.md`); approve the
     pairing dialog when it appears. The AI gets a session only after you
     approve.
   - **Security summary** — review permission levels, then Finish.

The app starts minimised to the notification-area tray; double-click the tray
icon (or the desktop shortcut) for the dashboard.

## Option B — Portable exe

Download `OmniBridge.exe` from the same release page and run it anywhere —
no installation. State (config, identity, audit log) lives in
`%LOCALAPPDATA%\OmniBridge` (`LocalApplicationData\OmniBridge`; override with
`--config-dir`). Delete that folder to fully reset the agent (identity
included) — the relay will treat the next registration as a brand-new device.

Command line:

```
OmniBridge.exe [--minimized] [--config-dir <dir>]
OmniBridge.exe --headless --config-dir <dir> --relay <url> --workspace <dir> [--name <name>]
OmniBridge.exe --version | --help
```

`--headless` runs the same agent without a window, printing structured
`@@OMNI@@ {json}` lines on stdout and accepting plain-text commands on stdin
(`approve-pairing <id>`, `reject-pairing`, `approve-task`, `reject-task`,
`new-pairing-code`, `disconnect [keep]`, `reconnect`, `rotate [keep]`,
`sessions`, `revoke-sessions [id]`, `revoke-credential`, `status`, `quit`).
This is what the integration tests use.

## Using the app

- **Dashboard** — connection state, device name, workspace, online sessions,
  pairing-code button, terminal open button, disconnect.
- **Tasks** — live task list (QUEUED → WAITING_FOR_APPROVAL → RUNNING →
  COMPLETED/FAILED/CANCELLED/EXPIRED) with progress and error details.
- **Security** — the 11 permission categories (level 1 automatic / level 2
  approval / level 3 restricted-locked), connected AI sessions with
  per-session revoke, credential rotation/revocation, pairing.
- **Settings** — device name, workspace folder, relay URL, start-with-Windows
  toggle, update check, audit log viewer.

Approval dialogs appear on top of whatever you are doing for level-2 work and
for new pairings. They show client name, what/why, affected paths, and
reversibility. Approving runs exactly that one task once.

## Uninstall

Run the installer uninstaller (Settings → Apps → OmniBridge), or delete the
folder for the portable build. The Inno Setup uninstall removes the program
files (`{app}`) but deliberately leaves `%LOCALAPPDATA%\OmniBridge` (config,
identity, audit) so a reinstall keeps the same device and pairings. For a
clean slate, revoke the device credential from Security first (so the relay
forgets it immediately), then delete that folder manually.

## Updating

The app can check GitHub releases (`dhiksjf/omnibridge`) from Settings →
Check for updates. Updates are manual: download the new exe/installer from the
release page and run it over the old install. Your identity, config, and
sessions survive (same relay state); sessions are only invalidated by expiry,
revocation, credential rotation, or relay state loss.

## Troubleshooting

| symptom | check |
|---|---|
| "Could not connect" | relay URL reachable? `GET <relay>/health` in a browser should return JSON. Corporate proxies must allow WebSocket upgrade on 443. |
| Pairing claim says `DEVICE_OFFLINE` | app shows Disconnected — reconnect from Dashboard, then generate a fresh code. |
| AI tasks stay QUEUED | device offline, or task TTL expired — check Dashboard state; tasks queued offline deliver on reconnect. |
| Every edit asks approval | normal: `file_edit`/`file_delete` are level 2. You may lower protection only in the sense of disabling categories entirely — levels are fixed by design. |
| `RESTRICTED_OPERATION` on a file | the path matches sensitive patterns (`.env`, `*.pem`, `*.key`, credential stores). By design; no override. |
| Windows SmartScreen warning | builds are unsigned; choose "More info → Run anyway". Verify the SHA-256 printed by `scripts/build-desktop.ps1` against the release asset hash if you build from source. |
| Two instances | a second launch focuses the existing instance (single-instance mutex per config dir). |

## Building from source

See the repository README ("Development") — .NET 10 SDK for the desktop,
Node ≥ 20 for the relay, Inno Setup 6 for the installer.
