# Iceghost

See and control your coding agent sessions (Claude Code, Codex, pi) from anywhere.

You start a long agent session on a PC and walk away. It finishes, or it stops to ask you something, or it hangs, or the PC reboots. You find out hours later, and only by sitting at that machine. Iceghost fixes that across Windows, macOS and Linux:

- **See state.** A list of recent sessions from all your machines, each marked `working`, `needsInput`, `done` or `stalled`.
- **Send a message.** Type into the web app, PWA or desktop app; the session continues on its own machine.
- **Start a session.** Pick a machine, an agent and a folder, and type the first message.
- **Allow or deny.** Answer Claude Code's permission prompts from your phone.
- **Resume.** A session that stopped, hung or lost its process to a reboot is resumed headlessly by the same message.

A small runner on each PC reads the transcript files the CLIs already write. Hooks it installs for Claude Code and Codex make their state exact.

[![Watch the 2-minute IceGhost demo on YouTube](docs/images/demo-video.png)](https://youtu.be/xbVnO8AEsHw)

| Sessions across your machines | One session: reply, follow progress |
| --- | --- |
| ![Session list: sessions that need you as cards with an inline reply, then active sessions, with done collapsed](docs/images/screenshot-sessions.png) | ![Session page: message box pinned on top, a pending message with its status, then the transcript newest first](docs/images/screenshot-session.png) |

<sub>Screenshots use sample data.</sub>

## How it works

```mermaid
flowchart LR
  subgraph PC["each PC"]
    TX["transcripts (JSONL)"] --> SC[SessionScanner]
    SC --> RL[RunnerLoop]
    RL --> AD["claude / codex / pi (headless)"]
  end
  RL -- "report, long-poll commands, result" --> API["Iceghost.Api + SQLite"]
  UI["web app / PWA / Electron"] -- "login cookie" --> API
```

1. The runner rescans transcripts every 15 s and reports the session list (a full list when something changed, and at least every 5 min).
2. You send a message in the UI. The server queues it as a command for that machine.
3. The runner long-polls for commands, runs the CLI headlessly in the session's working directory, posts the reply, then rescans and reports again. Commands run one at a time.

The prompt goes to the CLI on stdin, never on the command line (the one exception is the constant `/compact`, see Context and cache). These are the exact commands (`EXTRA` is your `extraArgs` for that runtime, `ID` the session id):

| CLI | Command |
|---|---|
| Claude Code | `claude --print --output-format json EXTRA --resume ID` |
| Codex | `codex exec resume --json --skip-git-repo-check EXTRA ID -` |
| pi | `pi --mode json --print --no-extensions EXTRA --session-id ID` |

### New sessions

**New session** on the Sessions page starts one on any online machine with an up-to-date runner:

| CLI | Command |
|---|---|
| Claude Code | `claude --print --output-format json EXTRA --session-id ID` |
| Codex | `codex exec --json --skip-git-repo-check EXTRA -` |
| pi | `pi --mode json --print --no-extensions EXTRA --session-id ID` (creates the session when the id is new) |

- Folders are limited to those the machine already has a listed session in. Both the server and the runner check this.
- **Permissions** keeps the agent's own settings unless you pick another mode. Modes that skip every check are not offered. Codex cannot ask for permission headlessly: what its sandbox does not allow is refused.
- Codex picks its own session id once it runs; the link you were on follows it.

### Queued messages

There is no limit on how many messages you can queue. One session runs one message at a time; up to `maxParallel` sessions run at once. Messages that have not begun survive a runner restart. The one that was running fails instead of running twice, since it may have done half its work. A failed message stays on the session page until you dismiss it.

You can attach a screenshot to a message (Screenshot button, phone gallery or camera, or paste into the message box). It is resized to 2400 px, kept on the server only until the message finishes, saved on the PC under the runner's state dir `attachments/` (files are deleted after 7 days), and its path is appended to the prompt. Claude gets `--add-dir` for that folder.

The web app is a Vue SPA served by the API. The same SPA is the PWA and the Electron window.

## Session states

The runner classifies each session from the tail of its transcript:

| State | Rule |
|---|---|
| `working` | The turn has not ended and the last write was under 10 minutes ago (a pending tool call counts as working for its first 2 minutes). |
| `needsInput` | The turn ended and the last assistant message ends with `?`; or a tool call has been pending for 2 minutes up to 12 hours (usually a permission prompt). With hooks: at once when the agent asks for permission or asks a question, shown as **Needs your permission** or **Has a question**. |
| `done` | The turn ended and the last assistant message does not end with `?`. |
| `stalled` | The turn has not ended and nothing was written for more than 10 minutes; or a tool call has been pending for 12 hours or more. Hung, killed or rebooted all look the same, and the remedy is the same: send a message to resume. |

While the runner executes a command for a session, that session shows `working`.

### Hooks (Claude Code, Codex)

The runner installs these at every start; there is nothing to run. It adds one command hook for `SessionStart`, `PermissionRequest` and `PreToolUse` (only `AskUserQuestion|request_user_input`) to `~/.claude/settings.json` and `~/.codex/hooks.json` (`CLAUDE_CONFIG_DIR` / `CODEX_HOME` respected), next to any hooks already there. A file is only written when something changed (first start, or the binary or `--state-dir` moved); the first write keeps a `.iceghost.bak` copy. It skips an agent whose folder does not exist and leaves a file it cannot parse alone. The startup log shows what it did. Codex may ask you to trust the new hooks once. To opt out, set `"hooks": false` in `config.json`: the next start removes them.

Each hook writes a small status file under the state dir `hooks/` and prints nothing, except to pass on your answer to a permission prompt (below). The runner then knows:

- a session is waiting on a permission prompt or a question right away, with what it wants to run or the question itself;
- a tool call pending for a long time is a running tool, not a prompt: it shows `working`, and `stalled` after 1 hour.

A hook event counts until the transcript moves past it. Sessions started before the runner first installed the hooks use the rules above until they are resumed. An approved tool that runs for a long time keeps showing **Needs your permission** until it finishes.

### Allow or deny from anywhere (Claude Code)

When Claude Code asks for permission, the session page shows everything the tool would do, with **Allow once** and **Deny**. It works for sessions in a terminal and for turns IceGhost runs. In a terminal the normal prompt stays usable, and the first answer wins.

- The hook waits up to 6 hours, only while the runner is running and connected to a server that supports this. If a prompt in an IceGhost turn is not answered, it is denied.
- A turn that waits for you keeps its `maxParallel` slot.
- Your own scripts that run `claude -p` are not affected: they never wait.
- A request too long to show in full (20 000 characters) can only be denied remotely.
- After you allow something at the PC, the request can stay on the page until that command finishes. Answering it then does nothing.
- Codex and pi: answer at the PC. Codex shows its own prompt only after the hook returns, so waiting would freeze it.
- Sessions that were open before the runner was updated need a restart (or resume) to pick up the new hook.

## Context and cache

Each session shows how much context its last turn read, from the usage the CLIs write into their transcripts: Claude Code as a token count (its transcripts do not name the window), Codex as tokens of its window with a percentage, in the warning colour from 80%. pi shows nothing.

Every message resumes the whole conversation. Within the prompt-cache lifetime that context is a cheap cache read; after it, all of it is processed again at full price. For Claude the transcript says which lifetime applies (5 minutes or 1 hour), and once it has passed on a session of 20k tokens or more, the reply box warns: `Cache expired (last turn 3h ago): the next message re-reads ~194k tokens at full price.` Codex does not record its cache lifetime, so it gets no warning.

**Compact** (Claude Code only, in Session info) asks the session to summarize itself, so later messages re-read less. The runner passes `/compact` on the command line, the one prompt that does not go through stdin, because headless Claude only runs slash commands from there. Compacting a cold session re-reads it once more; after that each message is cheaper. Codex has no headless compact (`codex exec resume` takes `/compact` as an ordinary prompt), so there is no button.

## Limits

- Without hooks, states are heuristics read from the transcript, not from the process. A question that does not end in `?` shows as `done`; a slow tool call shows as `needsInput` after 2 minutes. Hooks fix the second (see Hooks); the first stays (the agent ends its turn either way).
- A Codex turn that ends with an error is shown as an assistant entry `error: ...`, and the session is `done`.
- Iceghost never kills a process. If a TUI is hung, resume the session from Iceghost (both append to the same transcript) and close the old TUI yourself.
- When a tool needs permission in a headless Claude turn, it waits for your answer (see Allow or deny from anywhere). To avoid the prompts, pass a permission flag through `extraArgs` (see Enroll a machine), for example `--permission-mode acceptEdits`.
- The runner only acts on sessions in its own latest scan. A message for a session it has not listed fails with `unknown session on this machine`; the runtime and working directory always come from the scan, not from the server.
- Only the newest 50 transcripts modified in the last 14 days are listed. Each session shows its last 40 messages (tool calls between them included, shortened), each cut to 1000 characters (the newest reply to 16 000, tool entries to 300; about 60 000 characters per session). Subagent transcripts are skipped.
- One admin password. No invites, no push notifications.
- A command times out after `timeoutMinutes` (default 30).

## Where sessions are found

The runner prints every root it scans at startup, with `(missing)` for ones that do not exist. Defaults and overrides:

| CLI | Default root | Overrides |
|---|---|---|
| Claude Code | `~/.claude/projects` | `CLAUDE_CONFIG_DIR` (uses `$CLAUDE_CONFIG_DIR/projects`) |
| Codex | `~/.codex/sessions` | `CODEX_HOME` (uses `$CODEX_HOME/sessions`) |
| pi | `~/.pi/agent/sessions` | `PI_CODING_AGENT_DIR` (the agent dir; sessions are under it); `PI_CODING_AGENT_SESSION_DIR` (the sessions dir itself); and a `sessionDir` string in `settings.json` in the agent dir is scanned in addition |
| any | | `roots` in the runner's `config.json`: a non-empty list for a CLI replaces that CLI's default. A leading `~/` is expanded |

Environment variables are read from the runner process. A service started by Task Scheduler, systemd or launchd does not inherit variables you set in your shell profile. If you use `CLAUDE_CONFIG_DIR` and friends, set them in the service definition, or put the paths in `roots` in `config.json`, which always works.

## Quick start (Docker Compose)

```
cp .env.example .env
# edit .env: set ICEGHOST_ADMIN_PASSWORD (12+ characters)
docker compose up -d
```

Open http://localhost:8080 (change the port with `ICEGHOST_PORT` in `.env`). The login cookie is Secure, so for anything beyond localhost put it behind HTTPS (see Deploy). Logging in from another device over plain http (e.g. http://192.168.x.x:8080) needs HTTPS in front or `ICEGHOST_DEV=1` in `.env`; localhost and 127.0.0.1 work as is. A runner on another PC also needs `--allow-http` at enrollment for a plain-http server (see Security). Data lives in the `iceghost-data` volume. Then enroll a machine (below).

## Run from source

Needs the .NET SDK from `global.json`, and Node 22 with pnpm.

```
cp .env.example .env                     # set ICEGHOST_ADMIN_PASSWORD; set ICEGHOST_DEV=1 to allow http cookies
dotnet run --project src/Iceghost.Api    # http://localhost:5000
pnpm --dir web install
pnpm --dir web dev                       # Vite dev server, proxies /api to localhost:5000
```

Without `ICEGHOST_DEV=1` the auth cookie is `Secure` and browsers will not keep it over plain http. `pnpm --dir web build` writes the SPA into `src/Iceghost.Api/wwwroot`, so the API can serve it on its own.

## Configuration

Server environment variables. Real environment variables override `.env`; `.env` is looked up in the working directory, or at the path in `ICEGHOST_ENV_FILE`.

| Variable | Default | Meaning |
|---|---|---|
| `ICEGHOST_ADMIN_PASSWORD` | none, required | Admin login password, 12+ characters. The API refuses to start without it. |
| `ICEGHOST_DATA` | `./data` (`/data` in the image) | Directory for the SQLite database `iceghost.db`. |
| `ICEGHOST_DEV` | `0` | `1` allows the auth cookie over http. Leave `0` in production. |
| `ICEGHOST_PORT` | `8080` | Docker Compose only: host port to publish. |
| `ASPNETCORE_URLS` | `http://localhost:5000` in `.env.example` | Listen address when run from source. The image listens on 8080. |
| `ICEGHOST_ENV_FILE` | unset | Explicit path of the env file to load. |
| `ICEGHOST_TELEGRAM_KEY` | unset | Telegram bot token for notifications (see Telegram notifications). |
| `ICEGHOST_TELEGRAM_ID` | unset | Telegram chat id that receives them. |
| `ICEGHOST_PUBLIC_URL` | unset | Public base URL of this server (no trailing slash); adds a link to each Telegram message. |

The desktop app reads `ICEGHOST_URL` (see Desktop app).

## Deploy

1. Image: a push to `main` runs `.github/workflows/pipeline.yml`, which builds and pushes `skidvis/iceghost:latest`. By hand: `docker build -t skidvis/iceghost:latest . && docker push skidvis/iceghost:latest`. Use your own image name if you fork.
2. Kubernetes: `deploy/kubernetes.yaml` holds a Secret, a 1 Gi PersistentVolumeClaim for the SQLite file, a single-replica Deployment (strategy `Recreate`: one SQLite file, never two pods), a Service, a NetworkPolicy that admits only the ingress-nginx controller (needs a CNI that enforces it), and an nginx Ingress. If you use flux-gitops, copy the file into your cluster's deployments directory. Edit the PVC `storageClassName`, the `TZ` value and the Ingress host to match your cluster.
3. Set the admin password: replace `REPLACE_ME` in the `iceghost-secrets` Secret with a password of at least 12 characters. Do not commit the real value.
4. Public hostname: the manifest's Ingress uses `example.com` as its example host; change it to your domain. With a Cloudflare tunnel, go to **Cloudflare Zero Trust > Networks > Tunnels >** your tunnel **> Public Hostnames** and add:

   | Field | Value |
   |---|---|
   | Subdomain | `iceghost` |
   | Domain | your domain |
   | Service | the same in-cluster address your other site hostnames already use |

   Cloudflare creates the DNS record and terminates TLS at its edge. The domain must be in the same Cloudflare account as the tunnel. Any other HTTPS reverse proxy works too.

## Enroll a machine

1. Open your server (for example `https://example.com`), log in with the admin password, go to Machines and add this PC by name. Copy the token it gives you; it is shown once.
2. Get the runner for your OS and architecture (`win-x64`, `win-arm64`, `osx-x64`, `osx-arm64`, `linux-x64`, `linux-arm64`):
   - **Release:** download `iceghost-runner-<tag>-<rid>.zip` (Windows) or `.tar.gz` (others) from GitHub Releases (published on `v*` tags) and check it against `SHA256SUMS`.
   - **CI build:** every push and pull request uploads `iceghost-runner-<rid>` artifacts to the Actions run (kept 14 days).

   Put the binary at `%LOCALAPPDATA%\Programs\IceghostRunner\iceghost-runner.exe` on Windows, or `~/.local/bin/iceghost-runner` on Linux and macOS (`chmod +x` it; a downloaded macOS binary may also need `xattr -d com.apple.quarantine`).
3. Run it once with the server and token. This saves `config.json` to the state dir and starts the loop:

   ```
   ICEGHOST_TOKEN=TOKEN iceghost-runner run --server https://example.com
   ```

   On Windows PowerShell: `$env:ICEGHOST_TOKEN='TOKEN'; .\iceghost-runner.exe run --server https://example.com`. The runner reads the token from the environment and removes it from its own environment. `--token TOKEN` still works but is visible to other local users in process listings; prefer the environment form.

   `--state-dir PATH` overrides the state dir. After this, `iceghost-runner run` alone reuses the saved config.

   To upgrade, replace the binary with the latest release and restart it. The runner prints its version at startup, and the homepage flags runners older than the server.

State dir: `%LOCALAPPDATA%\Iceghost Runner` on Windows, `~/Library/Application Support/Iceghost Runner` on macOS, `$XDG_STATE_HOME/iceghost-runner` or `~/.local/state/iceghost-runner` on Linux. The file is `config.json`, mode 0600 on Unix. It holds the token, so keep it private.

`config.json` (camelCase; runtime keys are `claude`, `codex`, `pi`):

```json
{
  "server": "https://example.com",
  "token": "TOKEN",
  "extraArgs": { "claude": ["--permission-mode", "acceptEdits"] },
  "timeoutMinutes": 30,
  "roots": { "pi": ["~/work/pi-sessions"] },
  "exe": { "claude": "C:\\Users\\me\\.local\\bin\\claude.exe" }
}
```

`extraArgs` are inserted before the session flag; `hooks` (default `true`) installs the state hooks (see Hooks); `roots` replace a CLI's default roots (see Where sessions are found); `exe` pins a CLI to an absolute path (no PATH search; the file must exist). Edit the file and restart the runner to apply.

## Run at startup

Each command below runs `iceghost-runner run` with the config saved by the enroll step.

Services start with a minimal `PATH`. After `PATH`, the runner also looks in `~/.local/bin`, `~/.claude/local`, `~/.npm-global/bin`, `~/.bun/bin`, `~/.volta/bin`, the newest `~/.nvm/versions/node/*/bin`, `/opt/homebrew/bin`, `/usr/local/bin` and `/usr/bin` (on Windows: `%USERPROFILE%\.local\bin`, `%APPDATA%\npm`, `%USERPROFILE%\.bun\bin`, `%USERPROFILE%\.volta\bin`). The startup log shows what it found. Otherwise set the full path in `config.json`, for example `"exe": { "claude": "/opt/tools/claude" }`.

**Windows** (Task Scheduler, at logon):

```
schtasks /create /tn iceghost-runner /sc onlogon /tr "\"%LOCALAPPDATA%\Programs\IceghostRunner\iceghost-runner.exe\" run --headless"
```

`--headless` closes the console window and logs to `%LOCALAPPDATA%\Iceghost Runner\runner.log`. Windows may flash the window for a moment at logon before it closes. For no window at all, either create the task with "Run whether user is logged on or not" (`schtasks ... /ru %USERNAME% /rp *` prompts for your password), or start it through `conhost.exe --headless "...\iceghost-runner.exe" run --headless`.

**Linux** (systemd user unit). Save as `~/.config/systemd/user/iceghost-runner.service`:

```ini
[Unit]
Description=Iceghost runner

[Service]
ExecStart=%h/.local/bin/iceghost-runner run --headless
Restart=always

[Install]
WantedBy=default.target
```

Then start it and keep user services running without a login session:

```
systemctl --user enable --now iceghost-runner
loginctl enable-linger $USER
```

**macOS** (LaunchAgent). Save as `~/Library/LaunchAgents/com.sharkjets.iceghost-runner.plist`, replacing `YOUR_USER`:

```xml
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key>
  <string>com.sharkjets.iceghost-runner</string>
  <key>ProgramArguments</key>
  <array>
    <string>/Users/YOUR_USER/.local/bin/iceghost-runner</string>
    <string>run</string>
    <string>--headless</string>
  </array>
  <key>RunAtLoad</key>
  <true/>
  <key>KeepAlive</key>
  <true/>
</dict>
</plist>
```

Then load it:

```
launchctl load ~/Library/LaunchAgents/com.sharkjets.iceghost-runner.plist
```

`--headless` is optional on Linux and macOS (launchd and systemd have no window), but it writes a log file: `~/.local/state/iceghost-runner/runner.log` or `~/Library/Application Support/Iceghost Runner/runner.log`. The log rotates to `runner.log.1` past 10 MiB.

From a terminal on Linux or macOS, `iceghost-runner run --headless` starts the runner in the background, prints its pid and log path, and returns. Stop it with `pkill -f "iceghost-runner run"` (or kill the printed pid). Add `--foreground` to keep it attached. The units above don't detach: systemd and launchd are detected, and neither runs from a terminal.

## Desktop app

The Electron shell is a thin window around the web app. Other origins open in the system browser.

```
cd electron
pnpm install
pnpm dist
```

Installers land in `electron/dist` (NSIS on Windows, DMG on macOS, AppImage on Linux). The server URL is `ICEGHOST_URL` if set, else the contents of `url.txt` in the app's user-data directory, else the built-in default (`https://example.com`, the example host; set yours). `pnpm start` runs it unpackaged.

## Phone

Open your server's URL in the phone's browser, log in, and install it:

- **iOS (Safari):** Share, then Add to Home Screen.
- **Android (Chrome):** menu, then Install app (or Add to Home screen).

The manifest installs it as a standalone app. It needs HTTPS to be installable and to keep the login cookie.

## Notifications

The bell in the header turns on browser notifications for sessions that need you. They fire only while the app is open but not in use (background tab, minimized or unfocused window), and need HTTPS or localhost. Closed tabs are not notified. Turning the bell on shows a test notification; if it doesn't appear, the OS is blocking the browser (Windows: Settings → System → Notifications → enable the browser; macOS: System Settings → Notifications). Do Not Disturb / Focus also hides them.

## Telegram notifications

Get a Telegram message when a session changes to **Needs you** or **Done**, per machine.

1. Create a bot with @BotFather; its token is `ICEGHOST_TELEGRAM_KEY`.
2. Get your chat id and set it as `ICEGHOST_TELEGRAM_ID`: message your bot, then open `https://api.telegram.org/bot<token>/getUpdates` and read `chat.id`, or ask @userinfobot.
3. Optional: set `ICEGHOST_PUBLIC_URL` (for example `https://example.com`) so each message links to the session.
4. Restart the server, open the Machines page and switch on **Needs input** and/or **Done** for each machine.

Only state changes notify; a session first seen already in that state, and a restarted server, send nothing. Keep the token secret: it is never logged or shown by the server.

## Security

- The server can make an enrolled PC run `claude`, `codex` or `pi` with any prompt the logged-in admin types, in the working directory of a session the runner reported. With a permissive `extraArgs` flag that is remote code execution on that PC as that user. Guard the admin password and machine tokens accordingly.
- Machine tokens are 32 random bytes (base64url), shown once and stored only as a SHA-256 hash. Deleting a machine revokes its token.
- The admin password is compared as SHA-256 digests in fixed time. Login allows 5 attempts a minute per client, plus 60 a minute in total. The client is the `X-Real-IP` header (ingress-nginx sets it from `CF-Connecting-IP`), else the connection address. Anyone who reaches the app without going through the proxy can forge that header and only hits the shared 60, so in Kubernetes keep the NetworkPolicy from `deploy/kubernetes.yaml`, which lets only the ingress controller reach the pod.
- The runner refuses plain `http://` to anything but this PC (localhost, 127.0.0.1, ::1), since the machine token, transcripts and commands travel on it. `--allow-http` at enrollment (saved as `"allowHttp": true`) overrides this for a network you trust.
- A runner report only ever changes its own machine's sessions. A PC enrolled twice leaves its old machine entry behind; delete that entry on the Machines page to drop its sessions.
- Auth cookie `ig_auth`: HttpOnly, Secure (unless `ICEGHOST_DEV=1`), SameSite Lax, 30 days sliding. Changing `ICEGHOST_ADMIN_PASSWORD` and restarting signs out every session; logout only signs out the current browser.
- CSRF: on top of SameSite, non-GET requests to `/api` are rejected with 403 when `Sec-Fetch-Site` is present and is not `same-origin` or `none`.
- Whoever can log in can start sessions in known folders and allow Claude Code's permission prompts. `"hooks": false` in the runner's `config.json` turns remote answers off for that machine.
- The prompt is written to the CLI's stdin, so it never appears in process listings. The session id must match `[A-Za-z0-9][A-Za-z0-9._-]{0,127}`. Messages are 1 to 100000 characters (16000 when Codex is busy and the message has to go through `codex queue`). CLI error output sent back is redacted for bearer tokens and keys.
- Never commit `.env` (it is gitignored) or a real `config.json`.

## Development

| Path | What |
|---|---|
| `src/Iceghost.Contracts` | Shared types and JSON options |
| `src/Iceghost.Api` | ASP.NET minimal API, SQLite store, serves the SPA |
| `src/Iceghost.Runner` | The runner: scanner, loop, CLI adapters (self-contained single file per RID) |
| `web` | Vue 3 + Vite + Tailwind SPA, also the PWA |
| `electron` | Desktop shell |
| `deploy` | Kubernetes manifest |
| `tests/Iceghost.Tests` | xunit tests for all the .NET code |
| `docs/plans` | Design and plan notes |

```
dotnet test Iceghost.slnx
pnpm --dir web test
node --test electron/url.test.js
```

CI (`.github/workflows/ci.yml`) runs on every push and pull request: the .NET tests on Ubuntu, macOS and Windows, the web tests and build, and a runner build for all six RIDs uploaded as artifacts. `runner-release.yml` tests, builds and publishes a GitHub Release with archives and `SHA256SUMS` on `v*` tags. `pipeline.yml` builds the server image on pull requests and pushes it on `main`.

## Troubleshooting

- **`'pi' not found on PATH`** (or `claude`, `codex`): the runner's own environment, not your shell, must find the CLI. The runner also checks the usual install folders (see Run at startup); otherwise set `"exe"` in `config.json`, or `PATH` in the unit or plist. On Windows, npm `.cmd` shims are found through `PATHEXT`.
- **Where are the runner's logs?** With `--headless`, in `runner.log` in the state dir (see Enroll a machine). Without it, on the console.
- **`token rejected: re-enroll this machine`** (exit 3): the machine was deleted or the token is wrong. Add the machine again in the UI and run `ICEGHOST_TOKEN=... iceghost-runner run --server ...`.
- **`config.json is invalid`** (exit 2): fix or delete the file named in the message. **`run with --server and --token first`** (exit 2): there is no saved config yet.
- **Session not listed:** check the roots the runner printed at startup (`(missing)` means the directory does not exist; see Where sessions are found). Only the 50 newest transcripts touched in the last 14 days appear.
- **`unknown session on this machine`:** the session was not in the runner's latest scan; wait for the next scan (15 s) or see the point above.
- **`working directory not found`:** the session's recorded directory no longer exists.
- **`timed out after N min`:** raise `timeoutMinutes` in `config.json`.
- **Login works on localhost but not elsewhere:** the cookie is Secure; serve over HTTPS, or set `ICEGHOST_DEV=1` for local http only.
- **`thread-store conflict ... already has an active writer` (Codex):** Codex keeps a task running in its background daemon after you leave the TUI, and `codex exec resume` cannot open a thread that is still held. When the runner can launch `codex.exe` directly (it looks for it next to the npm `.cmd` shim), it falls back to `codex queue` and the message runs after the current turn. With only the shim it reports that the session is busy instead. If it persists, close the session in Codex (or the Codex app) and send again.
- **Headless Claude does nothing useful:** it is probably waiting on a permission; add a flag in `extraArgs`.
- **Hooks installed but states still guessed:** only sessions started or resumed after the runner installed the hooks report (see the `hooks:` lines in its log). Check the state dir `hooks/` for files; for Codex, check that the hooks are trusted.

## License

MIT. See [LICENSE](LICENSE).
