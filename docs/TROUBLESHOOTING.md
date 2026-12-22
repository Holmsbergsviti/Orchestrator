<!--
  FILE PURPOSE (in plain terms): A problem-solving guide. For each common symptom
  (service won't start, checksum mismatch, 401/403, program not launching, etc.) it
  explains the likely cause and the exact commands to diagnose and fix it.
-->
# Troubleshooting

Logs: `C:\Windows\Orch\logs\log-YYYY-MM-DD.txt` (one per day; files older than `LogRetentionDays`, default 1, and the oldest beyond `LogMaxTotalMegabytes`, default 5, are deleted automatically). The service and any interactive
process it launches (run-now, screenshot, remote session) all write here, tagged by process id.
Structured history: `C:\Windows\Orch\logs\sync-history.json`.
Remote-control audit trail: `C:\Windows\Orch\logs\remote-sessions.json`.
Last-applied manifest: `C:\Windows\Orch\cache\local-manifest.json`.

## Service won't start
```powershell
Get-Service GitHubOrchestrator
Get-EventLog -LogName Application -Source GitHubOrchestrator -Newest 20   # if present
Get-Content C:\Windows\Orch\logs\log-*.txt -Tail 50
```
- Bad `appsettings.json` (invalid JSON) → the host logs a fatal on startup. Fix and
  `Restart-Service GitHubOrchestrator`.

## `Checksum mismatch. expected=... actual=...`
The downloaded bytes don't match the manifest hash.
- Wrong or stale checksum in `manifest.json`. Recompute:
  `.\scripts\gen-checksum.ps1 -Path <file>` and update the manifest.
- File replaced in the repo without bumping the checksum.
The install is skipped and retried next cycle; nothing corrupt is written.

## `Manifest refused: ...` / `Refusing commands.json` / `Refusing agent.json`
Signed control files are on, and the file isn't signed by your key. The reason says which case:
- *"isn't signed"* / *"doesn't match its signature"* — it was edited outside the console. Open
  the console: it lists the file and who changed it last. If that was you, press **Sign**. If it
  wasn't, someone with a fleet machine's token is editing your repo — revert their commit and
  rotate the machines' token.
- *"signed with another key"* — the console's key and the `AGENT_SIGNING_KEY` secret differ
  (e.g. you made a new key on another computer). Put the same key in both, then Sign.
- *"older than the ... version already applied here"* — an old, genuinely signed file was put
  back. The machine keeps the newer one it has; sign the file you actually want.
- *"has no checksum ... signed mode requires one"* — re-add the program from the console, or
  add `"checksum"` (see ADDING-PROGRAMS.md) and Sign.

## `Manifest v… rejected (not applied): …`
The agent downloaded the manifest fine but refused to apply it because it's structurally
broken, and kept the last good state instead (so the fleet doesn't act on a bad edit). The
reason says what's wrong — a **duplicate program id**, an **active program with no
`installPath`/`fileName`**, or an **active program with neither `url` nor `path`**. Fix the
offending entry in the control repo and the next sync applies it. The console generates unique
ids and fills in `installPath`/`fileName` for you, so this almost always comes from a **hand-edit
made straight on GitHub** — the control repo's **Validate control files** workflow flags exactly
these on push, so watch for that red check. Either way the agent refuses the manifest whole, not
half-applied, so one bad edit can't take the fleet down.

## A machine's screenshot/log is missing, or the Machines tab shows a warning about "Fleet data isn't encrypted"
If the console warns that it has no data key, run `dotnet run --project src/Orchestrator.Console
-- data-key` once (see SETUP.md, "Encrypt fleet data") — without it, newly-built agents still
send plain data and this console can still read it, but nothing is being encrypted yet.

If encryption IS set up and a specific machine's screenshot, log, or row just won't load, check
the console's own log for "is encrypted but didn't open with this console's key" — that means a
heartbeat/log/screenshot was sealed to a DIFFERENT data key than the one this console now holds
(you replaced the key file, or two consoles are pointed at the same control repo with different
keys). It is dropped rather than shown as garbage; nothing is lost on GitHub, it's just unreadable
until this console has the matching private key.

## A machine is intermittently unreachable (heartbeat/log stop coming in, then resume on their own)
Open the machine's **AV / Security** dialog (next to its other actions on the Machines tab) and
check Windows Firewall's state per profile — a profile showing OFF when you expect it ON (or vice
versa) is worth investigating first. Then check its **Log** link: every ~6 hours the agent re-logs
its FULL installed-programs list (broader than the antivirus dialog — this also catches firewalls,
VPN/proxy clients, parental-control suites and other software that never registers with Windows
Security Center, which is often what's actually blocking outbound connections on a second-hand PC).
Both are read-only diagnostics; neither changes anything on the machine.

Once you've identified a leftover program that's getting in the way, the same **AV / Security**
dialog has an **Uninstall a blocker** box: type the program's name *exactly* as the Log /
"Programs and Features" shows it and press Uninstall. The agent finds that entry and runs its own
uninstaller as SYSTEM on the machine's next sync, preferring a silent/quiet uninstall so nothing
hangs on a dialog in the service's session. It removes an **exact name match only** (never a
partial one), so if nothing happens, check the name against the Log. Use it only on machines you
own — it's a real uninstall, not a diagnostic.

If a machine can't reach GitHub at all for several sync cycles in a row (`LanRelayFailureThreshold`,
default 5), and `LanRelayEnabled` is on for both it and at least one other machine on the same
physical network, it broadcasts a request for help on UDP port `lanRelayPort` (defaults.json,
51900) and a reachable peer forwards its heartbeat to GitHub for it — you'll see "LAN relay:
forwarded ... heartbeat ... on its behalf" in the HELPING machine's own log. This only ever
relays the heartbeat itself (never logs or screenshots), is fire-and-forget (no confirmation it
actually reached GitHub), and only works within one broadcast domain — same limit as
Wake-on-LAN. It needs no setup: it's on by default for every machine unless you passed
`-LanRelayEnabled $false` at install time. A machine with genuinely no network path at all
(not even to other machines on its LAN) can't be reached by any of this — that needs physical
access or a LAN-relay-capable neighbor.

## Console: "Your local copy of 'main' and GitHub have each moved on"
Your clone has a commit that was never pushed, and GitHub has newer ones too (the auto-publish adds a
commit to the control repo for every agent build). The console never merges for you. In a terminal in the
control-repo folder run what the message says: `git pull --rebase origin main && git push origin main`.
Failed console saves no longer cause this themselves; they undo their own commit and retry once.

## `GitHub path not found`
The `path`/`url` in the manifest doesn't resolve.
- Check the repo-relative `path` is exact (case-sensitive).
- Confirm `Branch` in `appsettings.json` matches where the file lives.

## 401 / 403 from GitHub
- Token missing, expired, or lacks **Contents: Read** on the control repo.
- Rate limited: anonymous (public) = 60 req/hr; authenticated = 5000 req/hr. Add a token
  or raise `SyncIntervalMinutes`.

## Program not launching at boot
Startup registration depends on `runAsAdmin`:
- **`runAsAdmin: false`** → an `HKLM\...\Run` value. Confirm it exists:
  ```powershell
  Get-ItemProperty "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run" | Select Orch_*
  ```
  Run entries fire at **user logon** in that user's non-elevated context — headless/no-login
  boxes won't run them. Use `runAsAdmin: true` for those.
- **`runAsAdmin: true`** → a Scheduled Task running as SYSTEM with highest privilege, at boot.
  Confirm it exists:
  ```powershell
  schtasks /Query /TN Orch_my-app /V /FO LIST
  ```
  This fires at boot even with no user logged in.

## A deleted program didn't get removed
- Prefer `status: deleted`; it must stay in the manifest long enough for the machine to
  sync it once. (Removing the entry outright also uninstalls, using the last-known local
  `installPath`, but leaves no `reason` in the logs.)
- Deletion keys off `installPath`; make sure it matches what was installed.
- `Not deleting folder ... : <reason>` in the log means the agent refused to delete the whole
  `installPath` because it isn't plainly the program's own folder: a drive root, a Windows,
  Program Files, ProgramData or user-profile folder (or a parent of one), the agent's own
  folder, or a folder another active program on that machine still uses. It removes only the
  program's own file instead. Give each program its own folder (the console's default,
  `C:\Windows\Orch\programs\<name>`, always qualifies).
- Cleanup removes both startup mechanisms (Run value and Scheduled Task), so a program that
  had `runAsAdmin` toggled still gets fully unregistered.

## Remote control: the viewer never shows a picture
The viewer tab says what stage it's stuck at — read that first, then match it below. The
target machine logs the reason to `logs\log-*.txt` there (and shows it on a banner when `ShowSessionBanner` is on).

**"Waiting for … to pick up the request"** — the agent hasn't connected yet.
- It only starts on that machine's **next sync**. Wait one `SyncIntervalMinutes`.
- Nobody signed in on that machine? That is fine: it starts on the login screen
  (`started on (login screen) desktop` in the log). It only can't run when the PC has no console
  session at all yet, i.e. very early in boot.
- Current builds start the helper from the service (`started on <user>'s desktop` in the log). If it
  can't, the log says `could not start it on the user's desktop` with the reason. (Older agents used a
  scheduled task run as the signed-in user, which failed with 0x80070005 for accounts not allowed to
  run the agent from its locked folder: update the agent.)

**Agent log says `remote-session '...' request expired before this sync; skipping`** — the
request sat unclaimed for more than 10 minutes, so the agent discarded it rather than starting
a session long after you asked for one. Just press **Remote** again.
- If it happens *every* time, that machine's `SyncIntervalMinutes` is too close to (or past)
  the 10-minute window, so it can never notice a request in time. Reinstall it with a smaller
  `-IntervalMinutes`; a few minutes is a good value for machines you want to reach.

**No banner ever appears on the target** — the session process quit immediately.
- On an up-to-date agent with signing on, the console's address comes from the signed relay hint;
  check the agent log for "no relay hint for this session" (the console wasn't started with a
  non-localhost `Urls`, or has no signing key). Otherwise, almost always `Orchestrator:RelayUrl` is empty there. Check it:
  ```powershell
  Get-Content C:\Windows\Orch\appsettings.json | Select-String Relay
  ```
  Fix by re-running `install.ps1` with `-RelayUrl` ([SETUP.md](SETUP.md#7-optional-live-remote-control)).
  Editing the file by hand works until the next install rewrites it.

**The banner appears, turns grey, and names a reason** — that reason is the fix:
- *"certificate isn't trusted"* → the console's cert is self-signed; set
  `-RelayCertThumbprint` to the value the console prints at startup.
- *"didn't match RelayCertThumbprint"* → the certificate changed (a regenerated PFX makes a
  new thumbprint). Re-copy it.
- *"couldn't reach the console"* → the console isn't running, is still bound to `localhost`,
  or the port is blocked. `Urls` must be `https://0.0.0.0:<port>`, not `localhost`.
- *"rejected this session"* → either the console restarted after you pressed Remote (press it
  again), or it doesn't recognise this machine's signing key — see the next item.

**Remote says the machine's key "has changed" / shows "Trust new key"** — the machine reports a
different remote-control key than the one the console pinned. After a reinstall, or if
`C:\Windows\Orch\cache` was cleared, that's expected: press **Trust new key**. If neither
happened, treat it as a machine trying to impersonate another and check the console log for
`relay: refused agent connection`.

**Remote says the machine "hasn't reported a remote-control key yet"** — its agent is older than
the console. It updates itself on a coming sync; if it doesn't, check its log for `self-update:`
and `relay identity:`.

**"This console doesn't recognise the session"** — same cause: pending sessions are held in
memory only, so a console restart cancels them.

**The picture is live but frozen or black** — the lock screen, the login screen and UAC prompts
are followed automatically. Capture can still return nothing for a moment while Windows switches
desktops or after an RDP disconnect; it resumes on its own. On an agent older than this feature
it stays frozen on those screens (update the agent).

**The picture is live but clicks and typing do nothing**
- Check the viewer's **Input: on/off** button — off means view-only.
- The agent logs `Windows blocked injected input` once per session when `SendInput` is refused.
  The helper runs as SYSTEM, so elevated windows and the UAC / lock / login screens normally accept
  input; Ctrl+Alt+Del is the exception (Windows takes it only from the real keyboard).
- Keyboard goes to the whole page, not the canvas, so you don't need to click first — but the
  browser tab does need focus.

**My own browser shortcuts stopped working** — that's the point: while **Input: on**, this tab
forwards Ctrl+W, F5 and friends to the remote machine instead of acting on itself. Press
**Input: off** to get them back; the session keeps running.

**The session ended while I was still using it** — sessions run in grants of
`RemoteSessionMaxMinutes`. Click **Renew** (it appears in the last five minutes) before the
countdown runs out. After 4 grants renewal is refused by design; start a new session.
`logs\remote-sessions.json` on that machine records `"outcome": "timeout"` for these.

## The fleet isn't picking up a new agent build
The agent logs its decision each sync; look for lines starting `self-update:`.

- **Nothing logged at all** → `AutoUpdate` is false in that machine's `appsettings.json`, or
  there's no `agent.json` in the control repo (the workflow never wrote one — check the
  Actions run, and that `CONTROL_REPO_TOKEN` / `CONTROL_REPO` are set).
- **`agent.json is present but not usable`** → `enabled` is false (the deliberate brake), or the
  entry has no valid 64-character `sha256`. An unverifiable release is refused on purpose.
- **`Downloaded agent does not match the checksum`** → what `dist` serves isn't what `agent.json`
  vouches for. Usually the workflow published the binary but failed before writing `agent.json`
  (or vice versa); re-run it. Treat it as suspicious if the two repos should be in step.
- **`install.ps1 is missing`** → that machine predates the local-installer copy. Re-run the
  bootstrap command once (SETUP §7) and self-update is self-sufficient from then on.
- **`build ... was rolled back on this machine; not retrying it`** → that build was installed,
  failed to complete a sync within the health window, and the previous binary was restored.
  The machine is running fine on its old build. Check `cache\failed-updates.json` for the
  reason, fix the build, and push again — only that one hash is quarantined, not updating
  in general.
- **It updated but the service didn't come back** → the swap is a scheduled task; check it ran:
  ```powershell
  Get-ScheduledTask -TaskName 'Orch_selfupdate' | Select TaskName, State, LastRunTime, LastTaskResult
  ```
  Rollback should have handled this automatically. If you see `ROLLBACK FAILED` in the log, the
  new build failed *and* the restore failed — that machine genuinely needs hands. The previous
  binary is still in `C:\Windows\Orch\backup\`; copy it over the installed one and
  `Start-Service GitHubOrchestrator`.

## Force an immediate sync
```powershell
Restart-Service GitHubOrchestrator   # first cycle runs on start
```

## Nothing happens / no logs
- Verify outbound HTTPS to `api.github.com` (proxy/firewall).
- Check the folder is writable by SYSTEM (installer sets ACLs; don't tighten further).

## Reset local state (re-sync from scratch)
```powershell
Stop-Service GitHubOrchestrator
Remove-Item C:\Windows\Orch\cache\*.json
Start-Service GitHubOrchestrator
```
This re-installs every active program (checksums re-verified).
