<!--
  FILE PURPOSE (in plain terms): How to run the operator console — the small program you
  run on your own PC that shows the whole fleet and lets you control each machine
  individually, then commits your changes back to GitHub.
-->
# Operator Console

The console is a **local web UI** you run on your own machine. It shows every machine that
has reported in, lets you rename them and choose (with a checkbox grid) which machines run
which program, then **commits and pushes** those changes to your control repo. The agents
pick them up on their next sync.

Nothing is hosted anywhere — it drives a **local git clone** of your control repo using the
`git` you already have installed, so it uses your existing GitHub login.

## How it fits together
```
   your PC                          GitHub (control repo)            each fleet machine
┌───────────────┐   push edits    ┌─────────────────────┐  pull    ┌──────────────────┐
│ orchestrator- │ ──────────────▶ │ main: manifest.json │ ───────▶ │ orchestrator-    │
│ console (web) │                 │       fleet.json    │          │ service (agent)  │
│               │ ◀────────────── │ fleet-state:        │ ◀─────── │ writes heartbeat │
└───────────────┘   read fleet    │   state/<id>.json   │  report  └──────────────────┘
```
- **main** — `manifest.json` (programs + `target`) and `fleet.json` (friendly names). The
  console reads and writes these.
- **fleet-state** — `state/<machineId>.json` heartbeats. Agents write them; the console only
  reads them. See [heartbeats](#how-machines-appear).

## Prerequisites
- **git** installed and on your PATH.
- A **local clone** of your control repo, checked out on `main`:
  ```bash
  git clone https://github.com/<you>/<control-repo>.git
  ```
  Make sure `git fetch` / `git push` work in that clone without prompting (use a credential
  helper or an SSH remote). The console runs whatever push auth your clone already has.
- The **.NET 8 SDK** to run it (`dotnet run`), or a published build.
- At least one machine must have **reported a heartbeat** before it can be targeted
  individually — see below.

## Run it
```bash
cd src/Orchestrator.Console
dotnet run -- /path/to/your/control-repo
# or set Console:ControlRepoPath in appsettings.json and just: dotnet run
```
It prints the local URL (default `http://localhost:5080`) and opens your browser.

### Settings (`appsettings.json`)
| Key | Meaning | Default |
|-----|---------|---------|
| `Console:ControlRepoPath` | Local path to your cloned control repo (**required**) | — |
| `Console:Remote` | Git remote to fetch/push | `origin` |
| `Console:MainBranch` | Branch with `manifest.json` + `fleet.json` | `main` |
| `Console:FleetStateBranch` | Branch with the heartbeats | `fleet-state` |
| `Console:OpenBrowser` | Open the browser on start | `true` |
| `Console:SigningKeyPath` | Your private signing key for [signed control files](SETUP.md#3a-sign-the-control-files-strongly-recommended) | *(your user profile; made by `-- signing-key`)* |
| `Console:DataKeyPath` | Your private key for [encrypted fleet data](SETUP.md#3b-encrypt-fleet-data-strongly-recommended) — heartbeats, logs, screenshots | *(your user profile; made by `-- data-key`)* |
| `Console:RelayAdvertiseUrl` | The `ws(s)://` address PCs should dial for live screen sessions, if not this computer's name + the port in `Urls` | *(worked out)* |
| `Console:Tunnel` | Start a free Cloudflare quick tunnel so PCs on **other networks** can reach the live screen relay without your address being shared ([details](SETUP.md#b-tell-the-agents-where-it-is)) | `false` |
| `Console:TunnelCommand` | The `cloudflared` program, as a full path if it isn't on `PATH` | `cloudflared` |
| `Console:TunnelPort` | Private loopback-only port the tunnel points at; it serves the agent relay and nothing else | `5081` |
| `Console:CodeRepoPath` | The clone of the *code* repo the console runs from, for [updating](#updating-the-console) | *(found automatically by walking up from where it runs)* |
| `Urls` | Address the UI listens on | `http://localhost:5080` |

## Using it

The page has four tabs under the header: **Machines**, **Activity**, **Targeting** and **Add program**.
The tab you were on is remembered across reloads, and a link such as `http://localhost:5080/#activity` opens it directly.
- **Machines** — every machine that has reported, with an online/offline dot, OS, agent
  version, last-seen, how many programs it's running, and last sync status. Type a **label**
  to give a machine a friendly name, and **tags** (comma-separated, e.g. `office, canary`) to
  group machines — both stored in `fleet.json` and saved with the **Save** button.
  - **Filter** — the box above the table narrows the list to machines whose label, hostname or
    any tag contains what you type, so a tag like `office` acts as a group.
  - **Bulk actions** — tick the checkbox on one or more rows (or the header box to pick every
    machine currently shown) and use **Shut down / Restart / Screenshot selected**. All the
    picked machines are written in a single signed commit and act on their own next sync; it
    shows as one entry in the Activity log. (Combine with the filter to, say, screenshot only
    the `canary` machines.)
  When a PC reports any antivirus or its Windows Firewall state, an **AV (N)** (or **Security**, if
  there's no antivirus to count) button appears next to its other actions; it opens a read-only
  dialog with both — antivirus other than Windows' own Defender is highlighted, handy on
  second-hand PCs that still carry the previous owner's antivirus, and the button itself turns
  yellow if any firewall profile is off. The dialog also links to the machine's **Log**, where its
  full installed-programs list (refreshed roughly every 6 hours, broader than antivirus-only —
  catches firewalls, VPN/proxy clients and other software that never registers as antivirus) can be
  found when diagnosing a machine that's intermittently unreachable. Older agents don't report any of this.
- **Targeting** — a grid of programs (rows) × machines (columns). Tick a box to run that
  program on that machine. The **All** toggle per program means "every machine, including
  ones that report in later" (it clears the program's `target`); turn it off to pick an
  explicit set.
- **Delete program** (in a program's Settings) — removes the entry from the manifest
  entirely (and its file from the repo) and pushes. Every machine that has it uninstalls
  it on the next sync; machines that never had it are unaffected. This is the hard delete —
  different from unticking all machines, which just deactivates it but keeps a `deleted` row.
- **Run now** (in Settings) — runs the program once on each targeted machine's next sync, in
  the logged-in user's session.
- **Shut down / Restart** (Machines table, Power column) — sends a one-off power command to a
  machine. The agent runs it forced (`/f`) on its next sync, after a 5-second warning. Written
  to `commands.json` with a nonce so it runs exactly once and never loops after reboot.
  It expires after 24 hours: a machine that first sees it later (it was off for days, or was
  reinstalled and forgot what it already ran) skips it instead of rebooting out of the blue.
- **Wake / Wake all** (Machines table) — Wake-on-LAN. The agent can't power a machine on (it's
  off), so a designated **waker** does it: install one always-on machine per network segment
  with `-IsWaker` (or `"IsWaker": true` in its appsettings), enable WoL in each target's
  BIOS/NIC, and the waker broadcasts magic packets to the targets' MACs (reported in their
  heartbeats). Machines with no reported MAC yet are skipped. Wake and screenshot requests
  expire after an hour, so a newly installed waker doesn't replay old ones.
- **Screenshot** (Machines table, Power column) — requests a screen capture on that machine's
  next sync. Written to `commands.json` with a nonce, same one-shot pattern as shutdown/restart.
  The service itself runs in Windows session 0 (no desktop), so it starts the actual capture on
  the **console screen** (the signed-in user's desktop, or the login screen when nobody is signed in). Once uploaded (to `screenshots/<machineId>/` on the `fleet-state` branch,
  alongside the heartbeats), a **View** link appears next to the button to open the latest one.
- **Remote** (Machines table, Power column) — starts a **live remote-control session**: opens a
  viewer tab that shows that machine's screen at up to ~15 fps. Needs one-time setup on both
  ends first (`Console:AccessToken` + a certificate here; PCs learn this console's address from a
  signed, throwaway hint when you press Remote, or from `Orchestrator:RelayUrl` on older agents) —
  see [SETUP.md](SETUP.md#7-optional-live-remote-control). Requirements and behaviour:
  - The session starts on the machine's **next sync**, so the viewer waits (with a countdown)
    for up to 15 minutes. Lower that machine's `SyncIntervalMinutes` for a faster start.
  - Someone must be **signed in** on the target — the capture runs in their desktop session.
  - Only the **real** machine can take its session. Every machine can read `commands.json`, so
    the session id alone isn't proof of anything: each agent has its own signing key (kept in
    `cache\relay-key.pem`, readable by SYSTEM and Administrators only) and signs the session,
    and the console checks that signature against the key it **pinned** the first time it saw
    that machine. Pins live on the console's computer, not in git
    (`%LOCALAPPDATA%\OrchestratorConsole\relay-keys.json`, or `~/.local/share/…` on macOS/Linux).
  - If a machine's key changes, Remote is refused for it and a red **Trust new key** button
    appears. That's expected after a **reinstall** (or if its `cache` folder was wiped) — press
    it. If you didn't reinstall that machine, don't: a changed key is also exactly what another
    machine posing as it looks like.
  - **Clipboard** and **Files** panels (buttons in the viewer header) cover what a screen share
    can't. Clipboard sends text to paste on the remote PC, or copies the remote clipboard back.
    Files **sends** a file (up to 10 MB) to the remote PC — it lands in an `Orchestrator Transfers`
    folder on that user's desktop — or **pulls** a file back by typing its full path, which then
    downloads to your own PC. Both need Input **on** (same gate as the clipboard).
  - A machine whose agent predates signing says so and can't take sessions until it updates.
  - By default **nothing is drawn on the target PC** during a session (`ShowSessionBanner: false` in
    its appsettings; failures go to the agent log instead). Set it to `true` for a PC that other people
    use and a red **"Remote control active — click to end"** banner appears for the whole session;
    clicking it ends the session immediately. It is **left out of the picture you receive**, and the
    operator's own clicks on it are ignored (Windows 10 2004 or newer; on an older Windows it stays in the picture).
  - Sessions run in **grants** of `RemoteSessionMaxMinutes` (default 30). The viewer shows the
    time left, and a **Renew** button appears in the last five minutes. Nothing ever extends
    itself — renewing is always a click, and the machine's banner shows the new end time so the
    person sitting there sees the window move. After 4 grants (2 hours by default) renewal is
    refused, the button disappears, and the session ends on schedule regardless of the console.
  - Every session is recorded on the target machine in `logs\remote-sessions.json`: session id,
    machine, start/end, duration, how it ended, how many input events were injected, and how
    many times it was renewed. Sessions that failed to connect are recorded too — "someone tried
    to open a session here" is worth knowing. Kept separate from `sync-history.json` because a
    different process writes it (see below).
  - Pending sessions live in the console's memory, so **restarting the console cancels them**;
    just press Remote again.
  - Pressing Remote again on a machine that already has a session reopens **that** viewer
    rather than starting a second one.
  - **Mouse and keyboard drive the remote machine.** Click, drag, scroll and type on the
    canvas and it happens over there. While **Input: on**, this tab also swallows your own
    browser shortcuts (Ctrl+W, F5, Ctrl+T) so they go to the remote machine instead — switch
    to **Input: off** to get your browser back without ending the session.
  - **Full screen** makes the viewer full screen and, in Chrome or Edge, hands it your whole
    keyboard (Ctrl+W, Ctrl+T, Alt+Tab and so on), which the page can't otherwise keep from the
    browser. Hold **Esc** to leave. Keys the operating system keeps for itself (on a Mac, Cmd+Tab and
    Cmd+Q) still can't be captured by any web page.
  - The session follows the screen onto the **login screen, the lock screen and UAC prompts**: the
    picture shows them and typing/clicking works there, because the helper runs as SYSTEM and
    attaches to whichever desktop is showing (`InputDesktop`). The red banner moves along with it.
    Ctrl+Alt+Del itself can't be sent (Windows only accepts it from the real keyboard).
  - **Clipboard** opens a small panel: type or paste text there and press **Send & paste** to type
    it into whatever has focus on the remote machine (it sets that machine's clipboard and sends
    Ctrl+V), or press **Copy from remote** to pull its clipboard text back into yours. Ctrl+C/Ctrl+V
    on the canvas itself are just forwarded as keystrokes like any other key — they work *within*
    the remote machine, but don't move anything between your computer's clipboard and its, which is
    what this panel is for. Typing in the panel's own text box stays on this page and is never sent
    as remote keystrokes.
  - Anything still held down (a modifier, a mouse button) is released automatically when the
    session ends, however it ends.
- **Save & push** — writes `manifest.json` + `fleet.json`, commits, and pushes to `main`.
  The button enables only when you've changed something. The page reloads from GitHub after
  a successful save.

Targets are written as **hostnames**, so `manifest.json` stays human-readable
(`"target": ["olegs-laptop", "desktop-abc123"]`). The grid shows your friendly labels; the
manifest stores the machine's real hostname. (Note: if two machines share a hostname, a
hostname target hits both — rename one to disambiguate.)

## Machine log

Each row has a **Log** link. It opens the end of that PC's agent log (the last 400 lines of the newest file in
`logs\`), which the agent uploads to the `fleet-state` branch (`logs/<machineId>.txt`) every `LogUploadMinutes` (default 2,
at most once per sync). That is one small commit per PC per interval; raise it if the repo grows too fast. It includes the lines written by screenshot and remote-session runs, which is the first
place to look when a request seems ignored. Turn it off per machine with `UploadLogs: false` in `appsettings.json`.
The log can contain host names and file paths, so keep the control repo private.

## Activity log

The **Activity** card under *Machines* lists what you have done from the console, newest first: shut down,
restart, uninstall, wake, screenshot and remote-session requests, run-now, program add/delete, saved
targeting and removed machines. Pick a machine in the drop-down to see only its history; **Show more**
reaches further back.

It needs nothing extra: every action is already a signed commit in the control repo (`console: restart
<machine> (...)`), and the card reads that history back, so it is exact, keeps the same timestamps GitHub
has, and survives moving or reinstalling the console. It records what you **asked for**. Whether a PC
carried it out, and whether a live session actually connected, is in that PC's own log
(`<install folder>\logs`, `remote-sessions.json` for live sessions). Actions made before this card
existed show too, except wakes, which didn't name their machines then.

## Removing a machine
**Remove…** (bottom of a machine's Power buttons) asks which of two things you mean:
- **Uninstall the agent from this PC and remove it.** Sends a signed `uninstall` command. On its next
  sync the agent schedules a one-time SYSTEM task that deletes its Windows service, the scheduled
  tasks and startup entries it made, and its install folder (`C:\Windows\Orch`), takes its own
  heartbeat off GitHub (so it leaves this list) and stops reporting or updating. The PC has to be
  switched on within **an hour**: the command is deliberately short-lived, so a PC you reinstall later
  can't find an old one waiting for it. For the same reason the agent only obeys an uninstall that was
  made while its service was already running: if the PC restarted (or was reinstalled) after you pressed
  it, the agent ignores it and logs why. If it was missed, the machine is still listed; press it again.
  Programs the agent installed *outside* its own folder are not touched; take the PC out of their
  targeting first (and let it sync) if you want them gone too.
- **Only remove it from this list.** Deletes that machine's heartbeat and screenshots from the
  `fleet-state` branch and forgets its remote-control key. Nothing happens on the PC: for machines
  that are gone for good (a wiped VM, a duplicate left by a reinstall). An agent that is still
  running reports again and comes back.

## Updating the console
The console checks GitHub for newer console code when the page loads and every few minutes
after. When there is some, a **red bar** runs across the top and a **full-screen "New version
available" overlay** lists what changed and asks you to upgrade before you carry on. Press
**Update now** (or the **Update** button in the header any time) and it pulls for you.

- It only ever **fast-forwards** to `origin/main`. If your code clone has uncommitted changes,
  or commits that never reached GitHub, it **refuses and leaves them alone**, saying how to
  sort it out (`git status`, or `git pull --rebase origin main`).
- If the update fails, the overlay offers **Keep using the old version for now**, so a broken
  clone can't lock you out of your fleet; the red bar stays until you do upgrade.
- The overlay waits while you have unsaved edits (the red bar shows meanwhile), so it never
  eats your work.
- It tells you what comes next: a change to the page alone reloads it for you; a change to the
  console's own code shows **Restart required** (stop it with Ctrl+C and start it again) and
  stays until you have. That doesn't depend on the page: pulling by hand with `git pull` shows
  it too.
- This is the *console's* update. Agents update themselves from the published build; nothing
  here touches the control repo. Not running from a git clone (a copied folder)? There is
  nothing to pull, and the flag never shows.

## How machines appear
Each agent commits `state/<machineId>.json` to the `fleet-state` branch when its situation
changes (and at least every few hours so "last seen" stays fresh). A machine shows up in the
console only **after its first heartbeat**, which requires:
- the agent's GitHub token to have **write** access to the repo, and
- `ReportState` left at its default (`true`) on that machine.

If the fleet-state branch is empty, the console says "No machines have reported yet."

## Safety & conflicts
- The console **only** changes each program's `target` field and `fleet.json` — every other
  manifest field is preserved exactly (edits go through a JSON DOM, not a re-serialize).
- Before saving it fetches and **fast-forwards** `main` to the remote. If your clone has
  uncommitted changes, or `main` has diverged, it refuses and tells you — fix the clone and
  retry. If a push is rejected because the remote moved, reload (which re-fetches) and save
  again.
