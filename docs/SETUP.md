<!--
  FILE PURPOSE (in plain terms): A step-by-step guide for getting the Orchestrator
  running for the first time — building the service, preparing your control repo,
  creating a GitHub token, installing on target machines, and verifying it works.
-->
# Setup Guide

## 0. Prerequisites
- A dev/build machine with the **.NET 8 SDK**.
- A **private GitHub repo** to act as the control plane.
- A **Personal Access Token** (fine-grained or classic) for repo contents:
  - **Read and write** if you want machines to report heartbeats (the default — this is what
    makes the [operator console](CONSOLE.md) and per-machine control usable).
  - **Read-only** is enough if you only push the same programs to every machine and don't
    need heartbeats; in that case set `ReportState: false` in `appsettings.json` (otherwise
    each agent logs one warning that it can't write, and keeps syncing).

## 1. Build the service
```powershell
cd scripts
.\publish.ps1
```
Output: `scripts\publish\` containing `orchestrator-service.exe` (self-contained) and
`appsettings.json`.

## 2. Prepare the control repo
```powershell
git clone https://github.com/<you>/control-repo.git
cd control-repo
# copy the template
cp -r <this-repo>/repo-template/* .
mkdir -p programs/my-app/v1.0
cp my-app.exe programs/my-app/v1.0/
```
Generate a checksum and add an entry to `manifest.json`:
```powershell
.\scripts\gen-checksum.ps1 -Path programs/my-app/v1.0/my-app.exe
```
Commit + push.

## 3. Create a GitHub token
GitHub → Settings → Developer settings → Personal access tokens.
- Fine-grained: grant the control repo **Contents: Read and write** (Read-only if you've set
  `ReportState: false`).
- Classic: `repo` scope.

On its first heartbeat each agent auto-creates the **`fleet-state`** branch and writes
`state/<machineId>.json` to it. You don't need to create that branch yourself.

## 3a. Sign the control files (strongly recommended)
Every machine stores its token in plain text, and a token that can write heartbeats can also
push to `main`. Without signing, one token copied off one machine could rewrite
`manifest.json`, `commands.json` or `agent.json` and have **every** machine run something as
SYSTEM. With signing, machines ignore any of those files that you didn't sign, so a stolen
token can at most fake a heartbeat.

How it works: your console holds a private key (on your computer, never in git) and signs
`manifest.json` and `commands.json` whenever it saves them. The publish workflow signs
`agent.json` with the same key, and bakes the **public** key into every agent build — so
machines learn it through the normal self-update, with nothing to reinstall.

Set it up once, **before** merging the change that introduces it (or any later agent build):

1. On the computer you run the console on:
   ```bash
   dotnet run --project src/Orchestrator.Console -- signing-key
   ```
   It creates the key (in your user profile) and prints it.
2. In the **code** repo → Settings → Secrets and variables → Actions → **New repository
   secret**: name `AGENT_SIGNING_KEY`, value = the printed key, including the
   `BEGIN`/`END` lines.
3. Start the console. It shows a **Sign manifest.json + commands.json** button: press it once
   to sign what's there today.
4. Push/merge to `main` as usual. The workflow summary says "Signed control files:
   **enforced**", and machines pick that build up on their next sync.

Back up the key file it printed the path of. If you lose it, run step 1 on a new computer,
replace the secret, sign again, and let the fleet update. Anyone who has it can command your
fleet, so treat it like a password.

**After this, edit through the console.** If you hand-edit `manifest.json` or `commands.json`,
machines ignore it until you open the console and press **Sign** (it shows who changed the
file, so you can tell your own edit from someone else's). The console also refuses to save on
top of an unsigned change, because saving signs the whole file. Programs need a `checksum`
in signed mode; the console's **Add a program** computes it for you.

## 3b. Encrypt fleet data (strongly recommended)
Signing (above) stops anyone from *commanding* your fleet with a stolen token. It does nothing
about *reading* it: without this, every heartbeat (hostname, OS, antivirus list, MAC addresses),
every uploaded log, and every screenshot sits as plain text/JPEG in your private control repo —
readable by anyone who can read that repo, or that repo's token.

How it works: your console holds a private key (on your computer, never in git, and a
**separate** key from the signing one above — one key, one job). Its public half is baked into
every agent build, the same way the signing key's public half is. From then on, an agent
encrypts its heartbeat, its log upload and any screenshot to that public key before it ever
reaches GitHub; only the private key on your computer can open them back up. An agent build
without the key keeps sending plain data, so this rolls out gradually as machines update —
nothing breaks on the way.

Set it up once, whenever you like (unlike signing, there's no ordering requirement — it only
affects what a build sends FROM THEN ON):

1. On the computer you run the console on:
   ```bash
   dotnet run --project src/Orchestrator.Console -- data-key
   ```
   It creates the key (in your user profile, next to but separate from the signing key) and
   prints its **public** half.
2. In the **code** repo → Settings → Secrets and variables → Actions → **Variables** tab → **New
   repository variable**: name `AGENT_DATA_PUBLIC_KEY`, value = the printed base64 (it's a
   public key, so a repo *variable* is fine — it doesn't need to be a secret).
3. Push/merge to `main` as usual. The workflow summary says "Fleet data: **encrypted**", and
   machines encrypt to it from their next update onward.

Back up the key file it printed the path of, same as the signing key — if you lose it, old
encrypted heartbeats/logs/screenshots are unrecoverable (there's no way around that: nothing
but this key can open them, including a replacement key). Losing it is NOT a fleet-wide
emergency the way losing the signing key is, though: run step 1 on a new computer, repeat step
2, and newly-uploaded data is readable again.

## 4. Install on each target (Administrator PowerShell)
```powershell
.\scripts\install.ps1 `
    -RepoOwner  <you> `
    -RepoName   control-repo `
    -Token      ghp_xxx `
    -IntervalMinutes 60
```
The installer:
- copies binaries to `C:\Windows\Orch`,
- writes `appsettings.json` with your repo + token,
- locks the folder to SYSTEM + Administrators,
- creates the `GitHubOrchestrator` service (Automatic start, auto-restart on failure),
- starts it (first sync runs immediately).

## 5. Verify
```powershell
Get-Service GitHubOrchestrator
Get-Content C:\Windows\Orch\logs\log-*.txt -Tail 40
```

## 6. (Optional) Run the operator console
On your own PC, drive the fleet from a local web UI instead of hand-editing `manifest.json`:
```bash
cd src/Orchestrator.Console
dotnet run -- /path/to/your/control-repo   # a local clone, checked out on main
```
It opens `http://localhost:5080`, shows every machine that has reported, and lets you rename
them and pick which machines run which program — then commits and pushes for you. Full guide:
[docs/CONSOLE.md](CONSOLE.md).

## 7. (Optional) Live remote control

Screenshots and commands travel through GitHub, but a live screen can't — it needs a direct
connection. The console itself hosts the relay, and each agent dials **out** to it, so the
fleet machines need no inbound ports. Only the console's own port has to be reachable.

Nothing here is auto-discovered: an agent that doesn't know the relay address simply never
starts a session. Configure both ends.

### a. Expose the console

Bound to `localhost` (the default) the console can only relay for an agent on the *same* PC.
To control other machines, bind it wider — which requires an access token **and** HTTPS, and
the console refuses to start otherwise:

```json
{
  "Console": {
    "AccessToken": "<a long random string — this is your fleet's password>",
    "CertPfxPath": "C:\\path\\to\\console.pfx",
    "CertPfxPassword": "<pfx password>"
  },
  "Urls": "https://0.0.0.0:5080"
}
```

No certificate yet? A self-signed one is fine — the agents pin it by thumbprint (see below),
which is stricter than ordinary CA trust:

```bash
openssl req -x509 -newkey rsa:2048 -keyout key.pem -out cert.pem -days 825 -nodes \
  -subj "/CN=orchestrator-console"
```

```bash
openssl pkcs12 -export -out console.pfx -inkey key.pem -in cert.pem
```

Your **browser** will warn about a self-signed certificate the first time; accept it once.
Open the firewall for the port, and if you're reaching the console from outside your LAN,
forward that port to it.

### b. Tell the agents where it is

**Nothing to install on the PCs.** When you press **Remote**, the console tells that PC where to
dial: its own *name* and port (on a Mac, `<name>.local`, which Windows finds on the same
network), plus the certificate thumbprint to expect. It does this through the control repo, but
only for as long as the session can start: the address is published on a throwaway branch
(`relay-hint`) holding a single parentless commit, signed with your key like the other control
files, and the branch is **deleted again** once the session ends (or if it never starts). It never
enters `main`'s history, and PCs don't store or log it. So the console can run from any computer
on the same network (or VPN) with no reinstall, and you never type an address anywhere.

- Needs PCs on an agent that includes this, **and** [signed control files](#3a-sign-the-control-files-strongly-recommended)
  turned on: an agent that doesn't verify signatures ignores the hint (anyone holding a copied
  token could otherwise point a PC's screen at their own server) and uses the manual setting below.
- To advertise something other than "this computer's name + the port in `Urls`" (a VPN name, say),
  set `Console:RelayAdvertiseUrl` (for example `wss://ops.example.net:5080`).
- A console bound to `localhost` advertises nothing; PCs then use the manual setting below (unless the tunnel is on).
- **PCs on other networks (the tunnel).** The console's name only resolves on its own network. To reach
  PCs anywhere without sharing or opening your address, install `cloudflared` on the console's computer
  (`brew install cloudflared`, or `winget install Cloudflare.cloudflared`) and set `Console:Tunnel` to
  `true`. The console then starts a free Cloudflare quick tunnel itself: it dials out to Cloudflare,
  gets a random `https://….trycloudflare.com` name (new on every start), and that name replaces the
  console's own name in the hint. No account, no open port, no change on the PCs, and the console can
  stay bound to `localhost`. Things to know:
  - Only the **agent relay path** is reachable through the tunnel: it points at its own loopback
    listener (`Console:TunnelPort`) that answers 404 to everything else, so your pages and API are never
    on the internet. A session still needs its single-use token and the PC's signature.
  - **The stream is encrypted end to end**, so Cloudflare only carries scrambled bytes. For each session
    that goes through the tunnel the console makes a one-off 256-bit key and puts it in the signed hint
    (so it reaches the PC over GitHub, never over the tunnel); screen frames and your input are sealed
    with AES-256-GCM, each message numbered so it can't be altered, replayed or reordered. Cloudflare
    still sees that a session exists, when, and how many bytes (and your Mac's address, as the tunnel's
    origin — the PCs never do). A PC whose agent predates this can't take part: the console ends the session and the
    viewer says the PC's messages couldn't be decrypted. It fixes itself when the agent self-updates. No forward secrecy: someone who later read the
    hint commit from GitHub *and* had recorded the traffic could decrypt it, which is why the hint branch
    is deleted the moment the session ends.
  - The console logs `tunnel: up` once it works. If `cloudflared` is missing or the tunnel is down,
    PCs are told the console's own name as before.
- GitHub itself keeps unreachable commits for a while after a branch is deleted; they are not
  visible on the repo and can only be fetched by their exact id.

**Manual setting (older agents, or no signing).** Start the console and it prints exactly what to use:

```text
Remote control — settings for the agents (see docs/SETUP.md):
  Orchestrator:RelayUrl            = wss://<this-pc-ip-or-hostname>:5080
  Orchestrator:RelayCertThumbprint = THUMBPRINT-OF-YOUR-OWN-CERT-40-HEX-CHARS
```

> Use **your** console's output. The thumbprint identifies one specific certificate — the
> one you generated above — so a value copied from any example (including this page) will be
> rejected by the agent, which is exactly what pinning is for.

Pass both when installing each machine you want to control (substitute the real address for
the placeholder — only you know whether agents reach this PC by LAN IP, hostname, or a public
name):

```powershell
.\scripts\install.ps1 -RepoOwner <you> -RepoName control-repo -Token ghp_xxx `
    -RelayUrl wss://192.168.1.20:5080 -RelayCertThumbprint THUMBPRINT-OF-YOUR-OWN-CERT
```

Drop `-RelayCertThumbprint` if the console uses a certificate from a real CA. Pass these as
parameters rather than hand-editing `appsettings.json` — the installer rewrites that file.

**Changing a setting later** doesn't need any of this again. The installer leaves a copy of
itself and `defaults.json` in the install folder, and preserves every setting you don't pass:

```powershell
powershell -ExecutionPolicy Bypass -File C:\Windows\Orch\install.ps1 -RelayCertThumbprint <new value>
```

That re-pins a regenerated certificate and restarts the service, keeping the repo, token,
interval and relay address exactly as they were. Only a *first* install needs the full list.

Then use **Remote** in the console (see [CONSOLE.md](CONSOLE.md)). A session starts on that
machine's next sync, so lower `-IntervalMinutes` on machines you want to reach quickly.

## 8. (Optional) Automatic agent updates

With this set up, pushing to `main` rebuilds the agent and every machine installs it within one
sync interval — no visiting machines, no reinstall commands.

**How the trust works.** The binary is published to the **public** code repo's `dist` branch,
but its SHA-256 is written to `agent.json` in your **private control repo**. An agent installs a
download only if it hashes to that value. So getting code onto every machine as SYSTEM requires
both repos, not just the public one. An agent that can't verify a build refuses it.

### Set it up (once)

The workflow needs to write to your control repo, which it can't do with its own token:

1. Create a fine-grained PAT with **Contents: Read and write** on the control repo only.
2. In the **code** repo → Settings → Secrets and variables → Actions:
   - **Secret** `CONTROL_REPO_TOKEN` = that PAT.
   - **Variable** `CONTROL_REPO` = `<you>/<control-repo>`, e.g. `acme/orchestrator-control`.

That's it. Every push to `main` that touches `src/`, `defaults.json` or the solution now runs
the tests, cross-builds the win-x64 exe, force-pushes it to `dist`, and records it in
`agent.json`. Agents pick it up on their next sync and restart themselves into the new build.

Machines need **one** normal install first (§7) — self-update replaces the binary in place, so
something has to put it there to begin with.

### If a build is bad

Updates are supervised. Each machine keeps the binary it's replacing, installs the new one, and
waits for it to complete a real sync cycle — not merely to start. If that doesn't happen within
five minutes, it puts the old binary back, restarts the service, and records the rejected build
in `cache\failed-updates.json` so it is never retried on that machine. A broken build therefore
costs you one sync interval of downtime, not a visit to every machine.

That covers a build that won't run. It does **not** cover a build that runs fine and does the
wrong thing — for that you still need the brakes:

- **`"enabled": false` in `agent.json`** — set it in the control repo and every machine stops
  updating on its next sync, without unpublishing anything. (With signed control files, any
  hand edit to `agent.json` invalidates its signature, which stops updates just the same.)
- **`-AutoUpdate $false`** at install time pins one machine to its current build. Useful to keep
  one known-good machine out of an update while you check a new build on another.

To recover from a bad build that's already out: push a fix and the fleet takes it the same way
it took the bad one. Machines that rolled back are already on their previous build and will
accept the fix (only the rejected hash is quarantined, not updating in general).

### Staged rollout (canary ring)

By default every push to `main` goes to the whole fleet at once. To try a build on a few
machines first, name them as **canary machines**: those get new builds immediately, everyone
else stays on the current **stable** build until you promote.

Set it from the **Publish agent** workflow in the code repo (Actions → Publish agent → Run
workflow):

- **`canary_machines`** — a comma-separated list of hostnames or machine ids (e.g.
  `lab-pc, test-laptop`). Blank leaves the list as it is; `none` clears it (back to whole-fleet).
  Once set, it sticks: later pushes keep going to just those machines.
- **`promote`** — tick this and run the workflow to make the build your canaries have been
  running the stable build for everyone. It does **not** rebuild, so the fleet gets the exact
  binary the canaries validated.

Under the hood this is two hashes in `agent.json`: `sha256` (stable, what most machines run)
and `canarySha256` (the build the canary machines run), plus `canaryMachines`. Older agents that
don't understand the canary fields simply follow `sha256`, so they never land on a canary build.
A machine that isn't yet on the stable build won't self-update while a canary is in flight (the
`dist` branch only holds the newest binary) — it catches up as soon as you promote. The kill
switch (`"enabled": false`) and per-machine `-AutoUpdate $false` still apply to both rings.

## Public repos
Omit `-Token`. The service calls the GitHub API anonymously (lower rate limit, 60/hr).
Heartbeats need a writable token, so with a public/anonymous setup set `ReportState: false`.

## Updating the service itself
Re-run `publish.ps1`, then `install.ps1` again — it stops the service, overwrites the
binaries, and restarts.
