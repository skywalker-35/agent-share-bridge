# AgentShareBridge

[![Release](https://img.shields.io/github/v/release/skywalker-35/agent-share-bridge)](https://github.com/skywalker-35/agent-share-bridge/releases/latest)
[![Build](https://github.com/skywalker-35/agent-share-bridge/actions/workflows/build.yml/badge.svg)](https://github.com/skywalker-35/agent-share-bridge/actions/workflows/build.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![Platform](https://img.shields.io/badge/platform-Windows%2010%2B-0078D4)
![WinUI 3](https://img.shields.io/badge/WinUI%203-MSIX-512BD4)
![.NET 8](https://img.shields.io/badge/.NET-8-512BD4)

[中文](README.md) | **English**

A Windows Share Target bridge that puts itself into WeChat PC 4.0's
"Forward → Forward to other apps" list (and Windows Explorer's right-click "Share" menu),
so you can hand chat history and files to **OpenCode (v2)**, **Kimi Code**, or any other AI agent
(Claude Code / Codex / Cursor via "Copy only") in one click.

> **Privacy & Safety**: Uses the standard Windows `windows.shareTarget` contract only — **no WeChat process injection, no database reading, no network upload**. Everything stays local, with zero account-ban risk.
>
> **Note**: The desktop UI is currently in Chinese (PRs for English/i18n are welcome). The OpenCode channel targets **OpenCode v2** (`opencode service`).

## Screenshots

<p align="center">
  <img src="docs/screenshots/demo.gif" width="680" alt="Demo: Forward from WeChat PC to AI Agent"><br>
  <sub>End-to-end flow: WeChat Forward → "Forward to AI Agent" → auto-extract &amp; confirm prompt → send directly to OpenCode service</sub>
</p>

<br>

---

<br>

<p align="center">
  <img src="docs/screenshots/main-window.png" width="560" alt="Main window"><br>
  <sub>Main window: received content → target (agent / directory / session / model) → prompt. Three steps and send.</sub>
</p>

<br>

---

<br>

<p align="center">
  <img src="docs/screenshots/model-search.png" width="560" alt="Model search flyout"><br>
  <sub>Session &amp; model picker: instant search filter, fast even with 30+ models</sub>
</p>

## Why this exists

In daily work, tasks, spreadsheets, and photos constantly arrive through WeChat. Handing them to a local CLI agent used to mean saving files manually, creating a folder, copying paths, and rewriting the same prompt. WeChat PC 4.0 adopted the standard Windows Share Target contract, which CLI tools cannot register directly — so this lightweight WinUI 3 MSIX bridge turns "Forward" into a one-click dispatch to your local AI agent.

## How it works

- WeChat PC 4.0's "Forward to other apps" uses the Windows system-level
  Share Target contract: any MSIX-packaged app that declares
  `windows.shareTarget` shows up in the list (WorkBuddy 5.5.0 and Copilot
  hook in the same way).
- This app is a WinUI 3 single-project MSIX package declaring
  `windows.shareTarget` (accepts Text and any file type).
- On receive: text lands as `chat.txt`; files (WeChat always sends a zip)
  are auto-extracted. A `聊天记录.txt` inside the zip that only contains
  sender names, timestamps and attachment indexes is skipped; real chat
  text is always kept. If nothing usable remains, the send is blocked with
  a clear message.
- Everything is stored under `%USERPROFILE%\AgentShares\<timestamp>\`
  (not AppData — MSIX packaged processes get their AppData writes
  virtualized into a private Packages directory that unpackaged agent CLI
  processes cannot see). A small window pops up to confirm the working
  directory, prompt, and agent before sending.
- The share-activation process only writes files and exits right away; the
  confirmation window runs in a separate desktop process, outside the Share
  Host's lifecycle (so it can't be reaped while it is still on screen).

### OpenCode channel (v2 service API)

> Requires **OpenCode v2** (resident `opencode service`). For OpenCode v1 or other agents, use the "Copy only" button at the bottom left.

OpenCode v2 runs as a resident background service that both the TUI and CLI
connect to. This app talks to the HTTP API directly instead of spawning a
terminal:

1. Discovery: read `~\.local\state\opencode\service.json` (url + Basic auth
   password), `GET /api/info` health check; auto-starts
   `opencode service start` and polls readiness when not running
2. Sessions: `GET /api/session?archived=false&parentID=null`, filtered
   client-side by normalized working directory, with busy/idle state
   (purple pause icon = running, green check icon = idle in the picker)
3. Models: `GET /api/model` + `GET /api/model/default`
4. Send: new session `POST /api/session` (title/directory/model in one go)
   → `POST /api/session/{id}/prompt`; existing sessions can switch model
   first via `POST …/model`
5. "Auto-approve permissions": new sessions are created with
   `permissions: [{action:"*", resource:"*", effect:"allow"}]` (the API
   equivalent of CLI `--auto`), with automatic fallback to default
   permissions if the server rejects it
6. "Open session window after send": spawns Windows Terminal running
   `opencode --server <url> -s <ses_id>` to watch the agent live

### Kimi Code channel (CLI)

Kimi Code has no service API, so it stays CLI two-stage:
`kimi -p <prompt> -S <id>` for the first answer, then `kimi -S <id>` to
re-attach to the same session interactively. The session list is read
directly from `sessions/wd_*/session_*/state.json` under `KIMI_CODE_HOME`
(millisecond-fast), and the model list is parsed from `config.toml`.

### Other Agents (Claude Code / Codex / Cursor, etc.)

Click **"Copy only"** (`仅复制`) to extract files, strip redundant WeChat indexes, and copy the rendered prompt (including local directory and relative file list) straight to your clipboard — ready to paste into any running AI agent. Vote for the next native integration in [Discussions](https://github.com/skywalker-35/agent-share-bridge/discussions).

## Download & install (no build)

Grab the latest `.msix` and `.cer` from
[Releases](https://github.com/skywalker-35/agent-share-bridge/releases/latest).
MSIX sideloading requires the signing certificate to be trusted, so import
it first (admin PowerShell):

```powershell
Import-Certificate -FilePath .\AgentShareBridge_<version>_x64.cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople
Add-AppxPackage .\AgentShareBridge_<version>_x64.msix
```

Later upgrades only need the new msix — same certificate, no re-import.

> **Why import `.cer`? Is it safe?**
> - Windows requires all MSIX packages to carry a trusted signature. Importing into `LocalMachine\TrustedPeople` **only** trusts package signing for this MSIX — it does **not** add a Root CA and does not affect browser HTTPS/TLS trust.
> - Source builds are continuously verified in [GitHub Actions](https://github.com/skywalker-35/agent-share-bridge/actions/workflows/build.yml), and each Release includes `SHA256SUMS.txt`. If you prefer not to trust a third-party self-signed cert, build and sign locally with your own certificate in ~1 minute using the script below.

## Build & install

Requires: Windows 10 17763+, .NET 8 SDK, Windows SDK 10.0.22621+
(makeappx / signtool included).

```powershell
# Admin PowerShell (first run imports the self-signed cert into Trusted People)
pwsh -ExecutionPolicy Bypass -File scripts\build-and-install.ps1
```

The script: creates/reuses a `CN=AgentShareBridge` self-signed certificate
→ imports it into `LocalMachine\TrustedPeople` → `dotnet publish` produces
the MSIX → installs/overwrites.

Notes:

- MSIX sideloading requires the package to be signed with a trusted
  certificate, so the first build needs admin rights; later builds reuse
  the same certificate and run as a normal user.
- The certificate lives in your local cert store. The pfx is exported
  temporarily into `build/` during builds (git-ignored), with a random
  password generated per build — nothing to remember.
- Optional flags: `-SkipInstall` (build only), `-PfxPassword <pwd>` (fixed
  pfx password), `-NugetPackages <dir>` (custom NuGet cache).
- No admin rights? Try `scripts\sign-and-install-user.ps1`, which uses
  `CurrentUser\TrustedPeople` (experimental; default Windows policy on some machines may still require admin rights).

## Usage

1. In WeChat PC: multi-select chat messages → Forward → Forward to other
   apps → "转发到 AI Agent" (or right-click any file in Explorer → Share)
2. The file list shows sizes, supports select-all/none, and summarizes
   count + total size. Chat-text shares get a summarization prompt;
   attachment-only shares switch to a file-processing prompt automatically.
3. In the popup you can change the working directory (defaults to the
   share folder; recent choices are remembered), pick a target session
   (OpenCode lists sessions live via the service API; Kimi Code reads
   state.json directly) and a model. Prompt placeholders: `{dir}` = share
   directory, `{files}` = relative file list (extracted files keep their
   `_extracted` subdirectory, so the agent can read them by joining
   `{dir}`).
4. OpenCode-only options: "open session window after send" and
   "auto-approve permissions (new sessions only)".
5. Hit Send: OpenCode goes straight to the service (the agent starts
   immediately; any open TUI shows it live); Kimi Code opens a terminal
   with the first answer, then drops into interactive mode. The exact
   payload is also saved as `prompt.txt`.
6. While sending, a progress line below the Send button shows a spinner and
   the current step (connect service → create session → deliver task), with
   a reason hint if it takes longer than 2 seconds; validation messages
   ("working directory does not exist", "select at least one file") appear
   there too. On success it shows "已发送 ✓" and the window closes itself.

Your choices persist in `%USERPROFILE%\.agent-share-bridge.json`.

Uninstall:

```powershell
Get-AppxPackage -Name AgentShareBridge | Remove-AppxPackage
```

## Automatic cleanup

Share folders older than **7 days** under `%USERPROFILE%\AgentShares\` are
deleted on every forward (folders only grow when you forward, so
"clean on use" is equivalent to a scheduled task). The retention days are
the `retentionDays` constant in `App.xaml.cs` — change it and re-run the
build script.

## References

- Implementation pattern inspired by
  [felipec84/SimpleMailShareHelper](https://github.com/felipec84/SimpleMailShareHelper)
  (WinUI 3 single-project MSIX + Share Target forwarding to Thunderbird)
- [Microsoft Learn: Receive shared content in your app](https://learn.microsoft.com/en-us/windows/apps/develop/windows-integration/integrate-sharesheet-receive)

## License

[MIT](LICENSE)
