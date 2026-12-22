// =====================================================================================
// FILE PURPOSE (in plain terms):
//   The "doer" that carries out one full sync. Each cycle it: fetches the manifest,
//   asks ManifestService for a to-do list, then walks that list — downloading and
//   verifying each new/changed file, installing it, registering startup, running any
//   run-once programs, and deleting programs that should go away. It records what
//   happened into sync-history.json and is careful never to crash the whole loop.
// =====================================================================================

using System.Diagnostics;             // for Stopwatch (timing) and launching run-once programs
using System.Runtime.Versioning;      // for the [SupportedOSPlatform] Windows-only marker
using System.Text.Json;               // for reading/writing sync-history.json
using Microsoft.Extensions.Logging;   // for logging
using Orchestrator.Service.Models;    // for the manifest/plan/history model classes

namespace Orchestrator.Service.Services;   // groups this with the other services

public interface ISyncService   // the contract for running a sync
{
    /// <summary>Run one full sync cycle. Never throws; failures are logged and recorded.</summary>
    Task<SyncRecord> RunSyncAsync(CancellationToken ct = default);
}

public sealed class SyncService : ISyncService   // the actual implementation
{
    private const int MaxHistoryRecords = 200;   // keep at most this many past sync records

    private readonly IGitHubClient _github;             // downloads the manifest and files
    private readonly IManifestService _manifests;       // loads state and builds the plan
    private readonly IChecksumService _checksums;       // verifies downloaded files
    private readonly IStartupManager _startup;          // handles startup registration
    private readonly IScheduledTaskService _scheduledTasks;  // schedules interactive one-time runs (run-now, screenshot capture)
    private readonly ISelfUpdateService _selfUpdate;    // keeps the agent's own binary current
    private readonly IConfigService _configService;     // config + machine state
    /// <summary>When this run of the service (or verb) started; see <see cref="UninstallAgentAsync"/>.</summary>
    private static readonly DateTimeOffset ServiceStartedUtc = DateTimeOffset.UtcNow;
    private bool _uninstalling;                          // set once an uninstall is scheduled: stop reporting and updating
    private readonly IFleetReporter _fleetReporter;     // reports this machine's state back to GitHub
    private readonly IRelayIdentity _relayIdentity;     // signs remote sessions so the relay knows it's really us
    private readonly IControlFileVerifier _verifier;    // whether signed mode (mandatory checksums) is on
    private readonly ILogger<SyncService> _log;         // logger
    private readonly OrchestratorConfig _config;        // our settings

    public SyncService(
        IGitHubClient github,
        IManifestService manifests,
        IChecksumService checksums,
        IStartupManager startup,
        IScheduledTaskService scheduledTasks,
        ISelfUpdateService selfUpdate,
        IConfigService configService,
        IFleetReporter fleetReporter,
        IRelayIdentity relayIdentity,
        IControlFileVerifier verifier,
        ILogger<SyncService> log)   // all dependencies handed in by DI
    {
        _github = github;                   // store each collaborator
        _manifests = manifests;
        _checksums = checksums;
        _startup = startup;
        _scheduledTasks = scheduledTasks;
        _selfUpdate = selfUpdate;
        _configService = configService;
        _fleetReporter = fleetReporter;
        _relayIdentity = relayIdentity;
        _verifier = verifier;
        _config = configService.Config;     // grab the settings for convenience
        _log = log;
    }

    public async Task<SyncRecord> RunSyncAsync(CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();   // start timing this cycle
        var record = new SyncRecord();   // the result we'll fill in and return
        _log.LogDebug("========== SYNC CYCLE STARTED ==========");

        try
        {
            _configService.EnsureDirectories();   // make sure our working folders exist

            _log.LogDebug("Fetching manifest from GitHub...");
            var remote = await _github.GetManifestAsync(ct);   // download the latest manifest
            if (remote is null)   // download/parse failed?
            {
                record.Success = false;                                             // mark this cycle as failed
                // Say WHY when it's a signature refusal: that's the one the operator has to act on.
                record.Errors.Add(_github.LastRejection is { } why
                    ? $"Manifest refused: {why}"
                    : "Manifest fetch failed; keeping current state.");
                _log.LogWarning("Manifest unavailable — skipping cycle, will retry next interval");
                // Fall through to reporting/Finish so the heartbeat still shows this machine is alive.
            }
            else if (ManifestValidator.Validate(remote) is { Count: > 0 } manifestErrors)
            {
                // A structurally broken manifest (duplicate ids, an active program with no
                // installPath/fileName/source, ...) is refused WHOLE: we keep the last good
                // state rather than apply a half-formed edit on every machine. The console and
                // the control repo's CI run the same checks, so this is the backstop for a
                // hand-edit that bypassed both. Fall through to the heartbeat so we still report in.
                record.ManifestVersion = remote.Version;                               // note which version we refused
                record.Success = false;                                                // this cycle didn't apply anything
                var joined = string.Join("; ", manifestErrors);                        // all reasons on one line
                record.Errors.Add($"Manifest v{remote.Version} rejected (not applied): {joined}");
                _log.LogWarning("Manifest v{Version} rejected, keeping current state: {Errors}", remote.Version, joined);
            }
            else
            {
                record.ManifestVersion = remote.Version;   // remember which manifest version we're applying

                // Reduce the manifest to THIS machine's view: programs not targeted here are
                // presented as deleted so they get uninstalled locally (per-machine targeting).
                var machine = _configService.LoadOrCreateMachineConfig();   // this machine's id + hostname
                var effective = _manifests.FilterForMachine(remote, machine.MachineId, machine.Hostname);
                _log.LogInformation("Manifest v{Version}: {Active} active in manifest, {Mine} apply to this machine ({Host})",
                    remote.Version, remote.ActivePrograms.Count(), effective.ActivePrograms.Count(), machine.Hostname);  // log a summary

                var local = _manifests.LoadLocalManifest();          // the manifest we applied last time (or null)
                var checksumCache = _manifests.LoadChecksumCache();  // remembered file fingerprints
                var plan = _manifests.BuildPlan(effective, local, checksumCache);   // work out the to-do list for this machine

                if (!plan.HasWork)   // nothing to install/update/delete?
                    _log.LogDebug("Everything up to date.");

                // Folders that still hold an active program's files: a delete must never remove them.
                var inUsePaths = effective.ActivePrograms.Select(p => p.InstallPath).ToList();

                foreach (var action in plan.Actions)   // carry out each planned action
                {
                    ct.ThrowIfCancellationRequested();   // bail out promptly if the service is stopping
                    try
                    {
                        switch (action.Type)   // what should we do for this program?
                        {
                            case SyncActionType.Install:
                            case SyncActionType.Update:
                                await InstallAsync(action, checksumCache, ct);   // download + install (same code for both)
                                (action.Type == SyncActionType.Install ? record.Installed : record.Updated)  // record it under...
                                    .Add($"{action.Program.Name} v{action.Program.Version}");                // ...installed or updated
                                break;
                            case SyncActionType.Delete:
                                DeleteProgram(action.Program, checksumCache, inUsePaths);   // uninstall it
                                record.Deleted.Add(action.Program.Name);        // record the deletion
                                break;
                            case SyncActionType.UpToDate:
                                // Startup flags changed without a version bump -> re-apply the entry.
                                if (OperatingSystem.IsWindows() && action.StartupConfigChanged)
                                {
                                    if (action.Program.RunAtStartup) _startup.Register(action.Program);
                                    else _startup.Remove(action.Program);
                                    _log.LogInformation("Updated startup registration for {Name} (flags changed)", action.Program.Name);
                                }
                                break;   // otherwise nothing to do
                        }
                    }
                    catch (Exception ex)
                    {
                        var msg = $"{action.Type} {action.Program.Name}: {ex.Message}";   // build an error message
                        record.Errors.Add(msg);                                           // record it...
                        _log.LogError(ex, "Action failed: {Action}", action);             // ...and log it, but keep going with the next action
                    }
                }

                // Persist new state so next cycle diffs correctly.
                _manifests.SaveChecksumCache(checksumCache);   // save the updated fingerprints
                _manifests.SaveLocalManifest(effective);       // remember THIS machine's applied view as the new baseline

                // Honor any pending "run now" requests for programs active on this machine.
                foreach (var p in effective.ActivePrograms)
                    MaybeRunRequest(p);

                // Execute any pending admin command (shutdown/restart) targeted at this machine.
                await HandleCommandsAsync(machine, ct);

                record.Success = record.Errors.Count == 0;     // success only if nothing errored
            }
        }
        catch (OperationCanceledException)
        {
            throw;   // service is stopping -> let the caller handle it
        }
        catch (Exception ex)
        {
            record.Success = false;          // unexpected failure -> mark the cycle failed
            record.Errors.Add(ex.Message);   // record the error
            _log.LogError(ex, "Sync cycle failed");
        }

        // (Not when this agent has just been told to uninstall itself: its heartbeat was removed on purpose.)
        if (!_uninstalling) await _fleetReporter.ReportAsync(record, ct);   // tell GitHub our state (best-effort; never throws)

        // Update the agent itself LAST: this can schedule a task that stops this very service,
        // so everything above (programs applied, commands run, heartbeat sent) needs to have
        // finished first. Never allowed to fail the cycle — a broken update must not stop a
        // machine from syncing programs.
        try { if (!_uninstalling) await _selfUpdate.CheckAndUpdateAsync(ct); }
        catch (Exception ex) { _log.LogWarning(ex, "Self-update check failed"); }

        return Finish(record, sw);   // wrap up (timing, history, logs) and return the record
    }

    private SyncRecord Finish(SyncRecord record, Stopwatch sw)
    {
        sw.Stop();                                                     // stop the timer
        record.DurationSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2);   // record how long it took
        AppendHistory(record);                                         // save this record to sync-history.json
        _log.LogInformation("Sync {Status} in {Seconds}s (installed {I}, updated {U}, deleted {D}, errors {E})",
            record.Success ? "completed" : "completed with errors",
            record.DurationSeconds, record.Installed.Count, record.Updated.Count,
            record.Deleted.Count, record.Errors.Count);   // log the summary line
        _log.LogDebug("========== SYNC CYCLE COMPLETED ==========");
        return record;   // return the finished record
    }

    private async Task InstallAsync(SyncAction action, Dictionary<string, string> checksumCache, CancellationToken ct)
    {
        var p = action.Program;   // the program to install/update
        var verb = action.Type == SyncActionType.Update
            ? $"Updating {p.Name} v{action.PreviousVersion} -> v{p.Version}"   // nicer wording for updates
            : $"Installing {p.Name} v{p.Version}";                            // vs. fresh installs
        _log.LogInformation("{Verb}", verb);

        // With signing on, the manifest's checksum is the ONLY thing vouching for the file: the
        // binary itself sits in the repo, where a copied token could replace it.
        if (_verifier.Enforced && p.NormalizedChecksum is null)
            throw new InvalidOperationException(
                $"{p.Name} has no checksum in the manifest, and signed mode requires one. Re-add it from the console (it computes one).");

        var bytes = await _github.DownloadFileAsync(p, ct);   // download the file from GitHub
        _log.LogInformation("Downloaded {Kb:N1} KB", bytes.Length / 1024.0);

        if (!_checksums.Verify(bytes, p.NormalizedChecksum))   // does it match the expected fingerprint?
        {
            var actual = _checksums.ComputeSha256(bytes);      // compute the real one for the error message
            throw new InvalidOperationException(
                $"Checksum mismatch. expected={p.NormalizedChecksum} actual={actual}");   // refuse to install a mismatched file
        }

        if (p.NormalizedChecksum is not null)
            _log.LogInformation("Checksum verified");   // good, it matched
        else
            _log.LogWarning("No checksum in manifest for {Name} — installing unverified", p.Name);   // no checksum -> warn but proceed

        Directory.CreateDirectory(p.InstallPath);   // make sure the install folder exists
        var target = p.FullFilePath;                // the final file path
        // Write to temp then move to make replacement atomic-ish and avoid partial files.
        var tmp = target + ".tmp";                          // write to a temp name first...
        await File.WriteAllBytesAsync(tmp, bytes, ct);      // ...write all the bytes there...
        File.Move(tmp, target, overwrite: true);            // ...then swap it into place in one step
        _log.LogInformation("Installed to {Path}", p.InstallPath);

        checksumCache[p.Id] = _checksums.ComputeSha256(bytes);   // remember this file's fingerprint for next time

        if (OperatingSystem.IsWindows())   // startup registration is Windows-only
        {
            // Register when startup is requested; otherwise clear any prior registration
            // (handles a program that had runAtStartup flipped off in a later manifest).
            if (p.RunAtStartup)
                _startup.Register(p);   // set it to launch at startup
            else
                _startup.Remove(p);     // make sure it's NOT set to launch at startup
        }

        if (p.RunOnceInstalled)     // marked run-once-on-install?
            MaybeRunOnceInstalled(p);   // run it now if it hasn't run on this machine yet
    }

    private void DeleteProgram(ProgramEntry p, Dictionary<string, string> checksumCache, IEnumerable<string> inUsePaths)
    {
        _log.LogInformation("Deleting {Name}{Reason}", p.Name,
            string.IsNullOrWhiteSpace(p.Reason) ? "" : $" ({p.Reason})");   // log the name and reason (if given)

        if (OperatingSystem.IsWindows())
        {
            _startup.Remove(p);   // remove any startup registration first
            var killed = ProcessTerminator.KillByFilePath(p.FullFilePath, _log);   // stop it now if it's still running
            if (killed > 0) _log.LogInformation("Terminated {Count} running instance(s) of {Name}", killed, p.Name);
        }

        if (!string.IsNullOrWhiteSpace(p.InstallPath) && Directory.Exists(p.InstallPath))   // if its folder exists...
        {
            // The path comes from the manifest and we run as SYSTEM: refuse to recurse into a
            // folder that isn't plainly this program's own (system folders, shared folders...).
            var unsafeReason = InstallPathGuard.WhyUnsafeToDelete(p.InstallPath, _config.RootPath, inUsePaths);
            if (unsafeReason is null)
            {
                try
                {
                    Directory.Delete(p.InstallPath, recursive: true);   // delete the whole install folder
                    _log.LogInformation("Removed {Path}", p.InstallPath);
                }
                catch (Exception ex) { _log.LogWarning(ex, "Could not delete {Path}", p.InstallPath); }   // warn if we can't
            }
            else
            {
                _log.LogWarning("Not deleting folder {Path} for {Name}: {Reason}. Only the program's own file is removed.",
                    p.InstallPath, p.Name, unsafeReason);
                // Remove just the file we installed — and only if we did install it here
                // (a remembered fingerprint is our proof), so we never delete a file we didn't write.
                if (checksumCache.ContainsKey(p.Id) && File.Exists(p.FullFilePath))
                {
                    try { File.Delete(p.FullFilePath); _log.LogInformation("Removed {File}", p.FullFilePath); }
                    catch (Exception ex) { _log.LogWarning(ex, "Could not delete {File}", p.FullFilePath); }
                }
            }
        }

        checksumCache.Remove(p.Id);   // forget its remembered fingerprint
    }

    [SupportedOSPlatform("windows")]   // this method uses Windows-only process launching
    private void MaybeRunOnceInstalled(ProgramEntry p)
    {
        if (!OperatingSystem.IsWindows()) return;   // safety guard: do nothing off Windows

        var machine = _configService.LoadOrCreateMachineConfig();   // load this machine's state
        if (machine.CompletedRunOnce.Contains(p.Id)) return;        // already ran here? -> skip

        try
        {
            var cmd = LaunchCommandBuilder.Build(p);   // proper interpreter per type (.ps1 -> powershell, .bat -> cmd, ...)
            var psi = new ProcessStartInfo   // set up how to launch the program
            {
                FileName = cmd.Executable,                 // the interpreter (or the exe itself)
                Arguments = cmd.Arguments,                 // the file + its arguments
                UseShellExecute = false,                   // run it directly (ShellExecute can't "run" a .ps1)
                CreateNoWindow = true,                     // no console window
                WorkingDirectory = Directory.Exists(p.InstallPath) ? p.InstallPath : string.Empty  // run from its folder if present
            };
            Process.Start(psi);                            // launch it (runs as SYSTEM; non-interactive)
            machine.CompletedRunOnce.Add(p.Id);            // mark it as done on this machine...
            _configService.SaveMachineConfig(machine);     // ...and persist that so it won't run again
            _log.LogInformation("Executed runOnceInstalled program {Name}", p.Name);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "runOnceInstalled launch failed for {Name}", p.Name);   // log a launch failure
        }
    }

    /// <summary>Honor a "run now" request: if the program's runRequest token is new for this
    /// machine, run it once in the interactive user's session, then remember the token.</summary>
    private void MaybeRunRequest(ProgramEntry p)
    {
        if (string.IsNullOrEmpty(p.RunRequest)) return;   // no pending request
        if (!OperatingSystem.IsWindows()) return;          // interactive run is Windows-only
        if (!File.Exists(p.FullFilePath)) return;          // not installed yet -> nothing to run

        var machine = _configService.LoadOrCreateMachineConfig();
        if (machine.CompletedRunRequests.TryGetValue(p.Id, out var done) && done == p.RunRequest)
            return;   // this exact request already ran here

        try
        {
            _startup.RunInteractiveOnce(p);                              // schedule the interactive one-time run
            machine.CompletedRunRequests[p.Id] = p.RunRequest;          // remember this token...
            _configService.SaveMachineConfig(machine);                  // ...so it runs only once
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "run-now failed for {Name}", p.Name);
        }
    }

    /// <summary>Run a pending admin command for this machine, plus any Wake-on-LAN requests if this is the waker.</summary>
    private async Task HandleCommandsAsync(MachineConfig machine, CancellationToken ct)
    {
        var file = await _github.GetCommandsAsync(ct);   // commands.json (optional)
        if (file is null) return;

        // This machine's own shutdown/restart command.
        if (file.Commands.TryGetValue(machine.MachineId, out var cmd)
            && !string.IsNullOrEmpty(cmd.Id) && !machine.CompletedCommands.Contains(cmd.Id))
        {
            // Record the id BEFORE acting so a delayed shutdown can't re-trigger after the machine reboots.
            machine.CompletedCommands.Add(cmd.Id);
            Trim(machine.CompletedCommands, 100);
            _configService.SaveMachineConfig(machine);
            if (OneShotExpiry.IsExpired(cmd.ExpiresUtc, cmd.RequestedUtc, OneShotExpiry.CommandMaxAge, DateTimeOffset.UtcNow))
                _log.LogWarning("Skipping {Action} command (id {Id}): requested {Requested}, too old to act on now",
                    cmd.Action, cmd.Id, cmd.RequestedUtc ?? "?");   // consumed, never run
            else if (string.Equals(cmd.Action?.Trim(), "uninstall", StringComparison.OrdinalIgnoreCase))
                await UninstallAgentAsync(cmd, machine, ct);
            else if (string.Equals(cmd.Action?.Trim(), "uninstall-program", StringComparison.OrdinalIgnoreCase))
                UninstallProgram(cmd);
            else
                ExecuteCommand(cmd);
        }

        // A pending screenshot capture request for this machine. The service itself has no
        // desktop (session 0), so this only schedules the actual capture into the logged-on
        // user's interactive session; that one-time run uploads the image itself.
        if (OperatingSystem.IsWindows()
            && file.Screenshots.TryGetValue(machine.MachineId, out var shot)
            && !string.IsNullOrEmpty(shot.Id) && !machine.CompletedScreenshots.Contains(shot.Id))
        {
            // Record the id BEFORE scheduling so a retried cycle can't schedule it twice.
            machine.CompletedScreenshots.Add(shot.Id);
            Trim(machine.CompletedScreenshots, 100);
            _configService.SaveMachineConfig(machine);
            if (OneShotExpiry.IsExpired(shot.ExpiresUtc, shot.RequestedUtc, OneShotExpiry.InteractiveMaxAge, DateTimeOffset.UtcNow))
                _log.LogWarning("Skipping screenshot request {Id}: requested {Requested}, too old to act on now",
                    shot.Id, shot.RequestedUtc ?? "?");
            else
                _scheduledTasks.RunInteractiveScreenshotOnce(shot.Id);
        }

        // A live remote-control session for this machine. Unlike the other one-shot actions, this one
        // isn't just "fire once and mark done": while it's running the agent keeps watching so that if
        // the person switches Windows user (stranding the helper in a now-background session), the next
        // sync stops the stale helper and relaunches it in the session now on screen. RemoteSessionReconnect
        // decides; this block carries out LaunchNew / Relaunch / retire. (All Windows-only.)
        if (OperatingSystem.IsWindows())
        {
            file.RemoteSessions.TryGetValue(machine.MachineId, out var session);
            var reqId = session?.Id;
            // The id lands on a scheduled task's command line and came from the repo, so it must look
            // exactly like what the console generates, or it's dropped.
            var wellFormed = !string.IsNullOrEmpty(reqId) && RelayProof.IsWellFormedSessionId(reqId);
            if (!string.IsNullOrEmpty(reqId) && !wellFormed)
                _log.LogWarning("remote-session request with a malformed id ignored");

            var active = machine.ActiveRemoteSession;
            var decision = RemoteSessionReconnect.Decide(
                reqId, wellFormed, session?.ExpiresUtc,
                active?.Id, active?.LaunchedSessionId ?? -1, active?.DeadlineUtc,
                reqId is not null && machine.CompletedRemoteSessions.Contains(reqId),
                UserSessionLauncher.ActiveConsoleSessionId(),
                DateTimeOffset.UtcNow);

            var changed = false;

            // Retire a finished or superseded session: record it so it can never be revived (even after
            // a reboot) and stop tracking it.
            if (decision.RetireId is { } retire)
            {
                if (!machine.CompletedRemoteSessions.Contains(retire)) { machine.CompletedRemoteSessions.Add(retire); Trim(machine.CompletedRemoteSessions, 100); }
                if (active?.Id == retire) { machine.ActiveRemoteSession = null; active = null; }
                changed = true;
            }

            if (decision.Action is RemoteSessionAction.LaunchNew or RemoteSessionAction.Relaunch && session is not null)
            {
                // On a relaunch, stop the stranded helper first so its still-open relay socket frees the
                // session — otherwise the fresh helper can't take it over.
                if (decision.Action == RemoteSessionAction.Relaunch && active is not null)
                    UserSessionLauncher.TryKill(active.LaunchedPid, _log);

                // Signed HERE, by the service, because only SYSTEM can read the key. The session process
                // just carries the signature to the relay (see RelayIdentity).
                var proof = _relayIdentity.Sign(machine.MachineId, session.Id);
                if (proof is null)
                    _log.LogWarning("remote-session '{Id}': no relay signing key on this machine; the console will refuse the session", session.Id);
                // Where to dial. A signing build takes it from the operator's signed, throwaway relay
                // hint (so the console can run from anywhere and its address never has to be installed
                // here). A build that doesn't verify signatures must NOT: with a copied token anyone
                // could write that file and point this PC's screen at their server, so it keeps using
                // Orchestrator:RelayUrl.
                string? relayUrl = null, relayThumbprint = null, relayKey = null;
                if (_verifier.Enforced)
                {
                    var hintFile = await _github.GetRelayHintAsync(ct);
                    var hint = RelayHint.Pick(hintFile, machine.MachineId, session.Id);
                    if (hint is { } h) { relayUrl = h.Url; relayThumbprint = h.Thumbprint; relayKey = RelayHint.PickKey(hintFile, machine.MachineId, session.Id); }
                    else _log.LogInformation("remote-session '{Id}': no relay hint for this session; using the configured address, if any", session.Id);
                }
                // Size the task's kill-switch for a fully renewed session, not a single grant — otherwise
                // Task Scheduler would terminate a session the operator legitimately extended.
                var result = _scheduledTasks.RunInteractiveRemoteSessionOnce(session.Id, proof, _config.RemoteSessionAbsoluteMax, relayUrl, relayThumbprint, relayKey);
                if (result.Started)
                {
                    // Keep the original relaunch window on a reconnect; start a fresh one for a new session.
                    var deadline = decision.Action == RemoteSessionAction.Relaunch && !string.IsNullOrEmpty(active?.DeadlineUtc)
                        ? active!.DeadlineUtc
                        : DateTimeOffset.UtcNow.Add(_config.RemoteSessionAbsoluteMax).ToString("O");
                    machine.ActiveRemoteSession = new ActiveRemoteSession
                    {
                        Id = session.Id,
                        LaunchedSessionId = result.SessionId ?? -1,
                        LaunchedPid = result.Pid ?? 0,
                        DeadlineUtc = deadline
                    };
                    if (decision.Action == RemoteSessionAction.Relaunch)
                        _log.LogInformation("remote-session '{Id}': reconnected into console session {Session} after a user switch", session.Id, result.SessionId);
                    changed = true;
                }
            }

            if (changed) _configService.SaveMachineConfig(machine);
        }

        // Wake-on-LAN requests are sent by the designated always-on waker (targets are powered off).
        if (_config.IsWaker && file.Wake.Count > 0)
        {
            var changed = false;   // did the completed-wakes list grow?
            foreach (var wr in file.Wake)
            {
                if (string.IsNullOrEmpty(wr.Id) || machine.CompletedWakes.Contains(wr.Id)) continue;
                if (OneShotExpiry.IsExpired(wr.ExpiresUtc, wr.RequestedUtc, OneShotExpiry.InteractiveMaxAge, DateTimeOffset.UtcNow))
                {
                    machine.CompletedWakes.Add(wr.Id);   // consume it so it isn't re-checked every cycle
                    changed = true;                      // (persist the list below)
                    _log.LogInformation("Skipping wake request {Id} for {Machine}: too old to act on now", wr.Id, wr.MachineId ?? wr.Mac);
                    continue;
                }
                if (WakeSender.SendMagicPacket(wr.Mac, _log))
                {
                    machine.CompletedWakes.Add(wr.Id);
                    changed = true;
                }
            }
            if (changed)
            {
                Trim(machine.CompletedWakes, 1000);
                _configService.SaveMachineConfig(machine);
            }
        }
    }

    private static void Trim(List<string> list, int max)
    {
        if (list.Count > max) list.RemoveRange(0, list.Count - max);
    }

    /// <summary>The operator removed this machine in the console and asked for the agent to go too.
    /// Schedules the uninstall script as a one-time SYSTEM task (the service can't delete its own
    /// folder or service entry while running), then takes this machine's heartbeat off GitHub so it
    /// leaves the console's list, and stops reporting. Order matters: if the uninstall can't be
    /// scheduled, the heartbeat stays, so the machine doesn't vanish while still installed.</summary>
    private async Task UninstallAgentAsync(MachineCommand cmd, MachineConfig machine, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        // Only a command made while THIS run of the service was up counts. Otherwise a machine installed
        // again soon after the operator pressed Uninstall (same folder, so same machine id) would find the
        // old command waiting and remove its brand-new agent.
        if (OneShotExpiry.RequestedBefore(cmd.RequestedUtc, ServiceStartedUtc))
        {
            _log.LogWarning("Ignoring uninstall command {Id} requested {Requested}: it predates this service's start ({Started:u}). " +
                            "If you meant it, press Uninstall in the console again.", cmd.Id, cmd.RequestedUtc ?? "?", ServiceStartedUtc);
            return;
        }
        string? script = null;
        try
        {
            script = InstalledScripts.ExtractToTemp("uninstall-agent.ps1")
                ?? throw new FileNotFoundException("uninstall-agent.ps1 isn't embedded in this build.");
            _log.LogWarning("Uninstalling this agent as the operator asked (command id {Id})", cmd.Id);
            _scheduledTasks.RunSystemOnce(
                taskName: _config.RegistryEntryPrefix + "uninstall",
                command: "powershell.exe",
                arguments: $"-ExecutionPolicy Bypass -NoProfile -File \"{script}\" -ServiceName \"{OrchestratorDefaults.Instance.ServiceName}\" " +
                           $"-InstallRoot \"{_config.RootPath}\" -RunKey \"{_config.StartupRegistryKey}\" -EntryPrefix \"{_config.RegistryEntryPrefix}\"",
                delay: TimeSpan.FromSeconds(30));   // long enough for this cycle to finish and the heartbeat to go
            script = null;   // the script deletes itself once it has run
            _uninstalling = true;   // no heartbeat or self-update from here on
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not schedule the uninstall; leaving this agent installed");
            if (script is not null) try { File.Delete(script); } catch { /* temp cleanup */ }
            return;
        }

        try
        {
            await _github.DeleteFileAsync($"state/{machine.MachineId}.json", _config.FleetStateBranch,
                $"agent uninstalled: {machine.Hostname} ({machine.MachineId})", ct);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Uninstall is scheduled, but this machine's heartbeat couldn't be removed; use Forget in the console once it is gone");
        }
    }

    private void ExecuteCommand(MachineCommand cmd)
    {
        if (!OperatingSystem.IsWindows()) return;   // shutdown.exe is Windows-only

        // /f force-closes apps so an open program can't block/cancel it (unattended fleet use);
        // a short delay lets this sync cycle finish cleanly.
        var args = cmd.Action.Trim().ToLowerInvariant() switch
        {
            "shutdown" => "/s /f /t 5 /c \"Remote shutdown requested via Orchestrator\"",
            "restart"  => "/r /f /t 5 /c \"Remote restart requested via Orchestrator\"",
            _ => null
        };
        if (args is null)
        {
            _log.LogWarning("Ignoring unknown command action '{Action}' (id {Id})", cmd.Action, cmd.Id);
            return;
        }

        try
        {
            _log.LogWarning("Executing remote {Action} command (id {Id}) in 15s", cmd.Action, cmd.Id);
            Process.Start(new ProcessStartInfo("shutdown.exe", args) { UseShellExecute = false, CreateNoWindow = true });
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Failed to execute {Action} command", cmd.Action);
        }
    }

    /// <summary>Remove a named program from this machine (the "uninstall the blocker" helper). The
    /// operator names the program in the console; the agent finds its "Programs and Features" entry
    /// and runs its uninstall command as SYSTEM. Only an exact display-name match is removed, and a
    /// silent command is preferred so nothing hangs waiting for a dialog in the windowless service
    /// session. Everything failure-mode logs and returns; it never throws into the sync loop.</summary>
    private void UninstallProgram(MachineCommand cmd)
    {
        if (!OperatingSystem.IsWindows()) return;   // the registry + uninstallers are Windows-only

        var target = cmd.Target?.Trim();
        if (string.IsNullOrWhiteSpace(target))
        {
            _log.LogWarning("uninstall-program command (id {Id}) has no target program name; ignoring", cmd.Id);
            return;
        }

        try
        {
            var entries = SecurityInventory.GetUninstallEntries();
            var command = ProgramUninstaller.Resolve(entries, target, out var reason);
            if (command is null)
            {
                _log.LogWarning("uninstall-program '{Target}' (id {Id}): {Reason}", target, cmd.Id, reason);
                return;
            }

            if (!command.IsSilent)
                _log.LogWarning("uninstall-program '{Target}': no silent uninstall is available; running '{Exe}' may need a desktop and could do nothing from the service session",
                    target, command.Executable);

            _log.LogWarning("uninstall-program '{Target}' (id {Id}): running {Exe} {Args}", target, cmd.Id, command.Executable, command.Arguments);
            Process.Start(new ProcessStartInfo(command.Executable, command.Arguments) { UseShellExecute = false, CreateNoWindow = true });
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "uninstall-program '{Target}' (id {Id}) failed", target, cmd.Id);
        }
    }

    private void AppendHistory(SyncRecord record)
    {
        try
        {
            SyncHistory history = new();   // start with an empty history...
            if (File.Exists(_config.SyncHistoryPath))   // ...but load the existing one if present
            {
                // A corrupt/partial file (e.g. null bytes from an unclean shutdown) shouldn't
                // break history forever — just start fresh and overwrite it this cycle.
                try { history = JsonSerializer.Deserialize<SyncHistory>(File.ReadAllText(_config.SyncHistoryPath)) ?? new(); }
                catch (Exception ex) { _log.LogWarning(ex, "sync-history.json unreadable; resetting it"); history = new(); }
            }
            history.Records.Add(record);   // add this cycle's record
            if (history.Records.Count > MaxHistoryRecords)   // too many records?
                history.Records.RemoveRange(0, history.Records.Count - MaxHistoryRecords);   // drop the oldest ones

            File.WriteAllText(_config.SyncHistoryPath,   // write the updated history back to disk...
                JsonSerializer.Serialize(history, new JsonSerializerOptions { WriteIndented = true }));  // ...pretty-printed
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not write sync-history.json");   // history is best-effort; just warn on failure
        }
    }
}
