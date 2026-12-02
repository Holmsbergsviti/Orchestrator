// =====================================================================================
// FILE PURPOSE (in plain terms):
//   Runs the console's git handling against REAL git repositories in a temp folder: a bare
//   "GitHub", the operator's clone, and a second clone standing in for CI or another machine
//   pushing in the meantime. Covers what went wrong in practice: a push that GitHub rejects
//   because the repo moved (CI publishes agent.json there on every agent build) used to leave
//   a commit stranded on local main, after which every save was refused as "diverged".
//   Now a failed save puts the clone back, retries once on a fresh fetch, and two writes at
//   once take turns instead of colliding.
// =====================================================================================

using System.Diagnostics;                          // running git
using System.Net;                                  // IPEndPoint for the hang-simulation listener
using System.Net.Sockets;                          // TcpListener for the hang-simulation listener
using System.Text.Json.Nodes;                      // reading commands.json back
using Microsoft.Extensions.Logging.Abstractions;   // NullLogger
using Orchestrator.Console;                        // ControlRepo / GitRepo
using Xunit;                                       // the test framework

namespace Orchestrator.Service.Tests;

public sealed class ConsoleGitTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "console-git-" + Guid.NewGuid().ToString("N"));
    private string Remote => Path.Combine(_root, "github.git");
    private string Mine => Path.Combine(_root, "mine");      // the operator's clone, the one the console drives
    private string Other => Path.Combine(_root, "other");    // CI / another machine pushing to the same repo

    public ConsoleGitTests()
    {
        Directory.CreateDirectory(_root);
        Git(_root, "init", "-q", "--bare", "-b", "main", Remote);
        Git(_root, "clone", "-q", Remote, Mine);
        Configure(Mine);
        File.WriteAllText(Path.Combine(Mine, "commands.json"), "{}");
        Git(Mine, "add", "-A"); Git(Mine, "commit", "-qm", "init"); Git(Mine, "push", "-q", "origin", "HEAD:main");
        Git(_root, "clone", "-q", Remote, Other);
        Configure(Other);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* temp cleanup */ }
    }

    private static void Configure(string repo)
    {
        Git(repo, "config", "user.email", "t@example.com");
        Git(repo, "config", "user.name", "tester");
        Git(repo, "config", "commit.gpgsign", "false");
    }

    private static string Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd(); var e = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new Exception($"git {string.Join(' ', args)}: {e}");
        return o.Trim();
    }

    /// <summary>CI (or another machine) lands a commit on GitHub.</summary>
    private void RemoteMovesOn(string file = "agent.json")
    {
        Git(Other, "pull", "-q", "--ff-only", "origin", "main");
        File.WriteAllText(Path.Combine(Other, file), Guid.NewGuid().ToString());
        Git(Other, "add", "-A"); Git(Other, "commit", "-qm", "ci: " + file); Git(Other, "push", "-q", "origin", "HEAD:main");
    }

    /// <summary>A pre-push hook that makes GitHub move on right before the first <paramref name="times"/>
    /// pushes go out — i.e. after the console has fetched and edited, which is the race that matters.</summary>
    private void InstallRacingHook(int times)
    {
        var hook = Path.Combine(Mine, ".git", "hooks", "pre-push");
        var counter = Path.Combine(_root, "pushes");
        File.WriteAllText(counter, "0");
        File.WriteAllText(hook, $@"#!/bin/sh
n=$(cat '{counter}'); n=$((n+1)); echo $n > '{counter}'
if [ $n -le {times} ]; then
  cd '{Other}' && git pull -q --ff-only origin main && echo $n-$(date +%s%N) > ci-$n.txt \
    && git add -A && git commit -qm ci-$n && git push -q origin HEAD:main
fi
exit 0
");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private ControlRepo Console() => new(
        new ConsoleOptions { ControlRepoPath = Mine, Remote = "origin", MainBranch = "main", SigningKeyPath = Path.Combine(_root, "no-key.pem") },
        new RelayHub(NullLogger<RelayHub>.Instance),
        new RelayKeyStore(Path.Combine(_root, "pins.json"), NullLogger<RelayKeyStore>.Instance),
        new ControlSigning(Path.Combine(_root, "no-key.pem")),
        new DataEncryptionKeys(Path.Combine(_root, "no-data-key.pem")),
        NullLogger<ControlRepo>.Instance);

    private string OnGitHub(string file) { Git(_root, "--git-dir=" + Remote, "rev-parse", "main"); return Git(_root, "--git-dir=" + Remote, "show", "main:" + file); }

    [Fact]
    public async Task RejectedPush_PutsTheCloneBack_SoNothingIsStranded()
    {
        var git = new GitRepo(Mine);
        var start = await git.HeadAsync(default);
        RemoteMovesOn();   // GitHub is now ahead of our clone
        File.WriteAllText(Path.Combine(Mine, "commands.json"), "{\"edited\":true}");
        File.WriteAllText(Path.Combine(Mine, "brand-new.txt"), "x");

        await Assert.ThrowsAsync<PushRejectedException>(() =>
            git.CommitAndPushAsync("origin", "main", "edit", new[] { "commands.json", "brand-new.txt" }, default));

        Assert.Equal(start, await git.HeadAsync(default));   // the failed commit is gone
        Assert.True(git.IsClean());                          // edited file restored, new file removed
        Assert.False(File.Exists(Path.Combine(Mine, "brand-new.txt")));
        await git.FetchAsync("origin", default);
        await git.SyncBranchToRemoteAsync("origin", "main", default);   // and the next save can fast-forward, which is the point
    }

    [Fact]
    public async Task SaveRacingWithCi_RetriesOnceAndLandsOnTopOfIt()
    {
        InstallRacingHook(times: 1);
        var result = await Console().SendCommandAsync("m1", "restart", default);

        Assert.True(result.Ok, result.Message);
        var cmds = JsonNode.Parse(OnGitHub("commands.json"))!["commands"]!.AsObject();
        Assert.True(cmds.ContainsKey("m1"));                       // our change is on GitHub...
        Assert.Contains("ci-1", Git(_root, "--git-dir=" + Remote, "log", "--format=%s", "main"));   // ...on top of CI's, not instead of it
        Assert.True(new GitRepo(Mine).IsClean());
    }

    [Fact]
    public async Task SaveThatKeepsLosingTheRace_ReportsItAndLeavesTheCloneUsable()
    {
        InstallRacingHook(times: 5);
        var console = Console();
        var result = await console.SendCommandAsync("m1", "restart", default);

        Assert.False(result.Ok);
        Assert.Contains("try again", result.Message);
        Assert.True(new GitRepo(Mine).IsClean());
        Assert.DoesNotContain("m1", OnGitHub("commands.json"));    // nothing half-applied

        // Once the race stops, the very next save works: no manual repair needed.
        File.Delete(Path.Combine(Mine, ".git", "hooks", "pre-push"));
        Assert.True((await console.SendCommandAsync("m1", "restart", default)).Ok);
    }

    [Fact]
    public async Task TwoWritesAtOnce_TakeTurnsAndBothLand()
    {
        var console = Console();
        var results = await Task.WhenAll(
            console.SendCommandAsync("m1", "restart", default),
            console.SendCommandAsync("m2", "shutdown", default));

        Assert.All(results, r => Assert.True(r.Ok, r.Message));
        var cmds = JsonNode.Parse(OnGitHub("commands.json"))!["commands"]!.AsObject();
        Assert.True(cmds.ContainsKey("m1") && cmds.ContainsKey("m2"));
    }

    [Fact]
    public async Task LocalCommitNeverPushedPlusNewerGitHub_GivesTheCommandThatFixesIt()
    {
        // Exactly what happened on the operator's Mac: an own commit that never reached GitHub,
        // and CI publishing on top of the old tip.
        File.WriteAllText(Path.Combine(Mine, "notes.txt"), "mine");
        Git(Mine, "add", "-A"); Git(Mine, "commit", "-qm", "local only");
        RemoteMovesOn();

        var result = await Console().SendCommandAsync("m1", "restart", default);

        Assert.False(result.Ok);
        Assert.Contains("git pull --rebase origin main", result.Message);
        Assert.Contains("local only", Git(Mine, "log", "--format=%s", "-1"));   // the user's own commit is untouched
    }

    /// <summary>Reproduces the actual failure this was built for: GitHub accepts the TCP connection
    /// and then never answers. A listener that accepts and goes silent stands in for that — without
    /// the bounded timeout in GitRepo.FetchAsync, this would hang forever instead of failing fast.</summary>
    [Fact]
    public async Task FetchTimesOut_WhenRemoteAcceptsButNeverAnswers()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        // Held here, not disposed, for the test's whole lifetime: accepted and then ignored, so the
        // socket stays open with no response ever written. A field reference (rather than a "using"
        // whose Dispose only runs once the accept loop unwinds) rules out an accepted connection being
        // torn down early by anything short of the listener itself stopping.
        var accepted = new List<TcpClient>();
        var acceptLoop = Task.Run(async () =>
        {
            try { while (true) accepted.Add(await listener.AcceptTcpClientAsync()); }
            catch { /* listener stopped at test end */ }
        });

        try
        {
            Git(Mine, "remote", "add", "hang", $"git://127.0.0.1:{port}/x.git");
            var git = new GitRepo(Mine, TimeSpan.FromSeconds(1));
            var sw = Stopwatch.StartNew();

            var ex = await Assert.ThrowsAsync<GitException>(() => git.FetchAsync("hang", default));

            sw.Stop();
            Assert.Contains("timed out", ex.Message);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}: the timeout, not the hang, should have ended this");

            // The killed process must not be left holding any lock: a normal fetch right after has to work.
            await git.FetchAsync("origin", default);
        }
        finally
        {
            listener.Stop();
            await acceptLoop;   // let the accept loop observe the stop and exit before we move on
            foreach (var c in accepted) c.Dispose();
        }
    }

    /// <summary>Several fetches fired at once on one clone used to corrupt each other's refs
    /// ("cannot lock ref 'HEAD'") — this is exactly what the console's own simultaneous page-load
    /// calls (state, activity, update-status) do on every load. FetchAsync's gate must make them
    /// take turns instead.</summary>
    [Fact]
    public async Task ConcurrentFetches_TakeTurns_NoneFail()
    {
        var git = new GitRepo(Mine);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => git.FetchAsync("origin", default)));   // throws if any of the 8 failed

        Assert.True(git.IsValid());
    }

    /// <summary>When the remote can't be reached at all, the page must still load with whatever
    /// this clone already has, plus a warning saying why — not a blank/broken page.</summary>
    [Fact]
    public async Task LoadState_FallsBackToLastKnownData_WhenGitHubUnreachable()
    {
        // origin/main is already fetched from the constructor's setup; now make the remote itself
        // unreachable, the way a lost network connection or a revoked remote would.
        Git(Mine, "remote", "set-url", "origin", Path.Combine(_root, "does-not-exist.git"));

        var resp = await Console().LoadStateAsync(default);

        Assert.Contains(resp.Warnings, w => w.Contains("Couldn't reach GitHub"));
        Assert.NotNull(resp);   // the call didn't throw, and...
        Assert.True(new GitRepo(Mine).IsClean());   // ...the clone is untouched by the failed attempt
    }

    /// <summary>What actually happened on the operator's Mac: a remote-session request wrote its
    /// entry into commands.json, then something past that point failed — here, the request itself
    /// getting cancelled (closing the tab, navigating away) mid-commit, same as a tunnel hiccup or
    /// a rejected push. ControlRepo used to only undo that write for a plain GitException; anything
    /// else left commands.json dirty, and every later save then failed as "uncommitted changes"
    /// until someone noticed and cleaned the clone by hand. A pre-commit hook here stands in for
    /// "still running when cancelled": it blocks the real git commit until the test says so, so the
    /// cancellation is guaranteed to land while that process is still up, no timing race involved.</summary>
    [Fact]
    public async Task CancelledMidCommit_StillLeavesTheCloneClean()
    {
        var started = Path.Combine(_root, "commit-started");
        var proceed = Path.Combine(_root, "commit-proceed");
        var hook = Path.Combine(Mine, ".git", "hooks", "pre-commit");
        File.WriteAllText(hook, $@"#!/bin/sh
touch '{started}'
i=0
while [ ! -f '{proceed}' ] && [ $i -lt 100 ]; do sleep 0.05; i=$((i+1)); done
exit 0
");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var console = Console();
        using var cts = new CancellationTokenSource();
        var task = console.SendCommandAsync("m1", "restart", cts.Token);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!File.Exists(started) && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.True(File.Exists(started), "the commit never reached the hook — test setup is broken, not the fix");

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);   // Process.WaitForExitAsync throws the TaskCanceledException subclass

        File.WriteAllText(proceed, "");   // let the (now pointless) hook process exit if it's somehow still alive
        Assert.True(new GitRepo(Mine).IsClean());
        Assert.DoesNotContain("m1", OnGitHub("commands.json"));
    }

    /// <summary>Publishing a second remote-session request while the relay-hint branch already
    /// carries one used to throw "The node already has a parent": RewriteRelayHintAsync parsed the
    /// hint, kept its "sessions" object (still a child of the parsed root), then tried to put that
    /// same object into a brand-new JsonObject — System.Text.Json refuses to reparent a node that's
    /// still attached elsewhere. The request never got there from ActivityAsync/LoadStateAsync in any
    /// existing test because those don't sign or advertise a relay address; this one gives the repo a
    /// real signing key and a fake advert so PublishRelayHintAsync actually reaches that code, the
    /// way it does for a console with signing + a tunnel configured (i.e. this operator's).</summary>
    [Fact]
    public async Task SecondRemoteSessionWhileHintAlreadyPublished_DoesNotThrow()
    {
        var signingKeyPath = Path.Combine(_root, "relay-test-signing-key.pem");
        new ControlSigning(signingKeyPath).LoadOrCreate();

        PushHeartbeat("m1", "relaykey-m1");
        PushHeartbeat("m2", "relaykey-m2");

        var opt = new ConsoleOptions
        {
            ControlRepoPath = Mine, Remote = "origin", MainBranch = "main", FleetStateBranch = "fleet-state",
            SigningKeyPath = signingKeyPath
        };
        var repo = new ControlRepo(opt,
            new RelayHub(NullLogger<RelayHub>.Instance),
            new RelayKeyStore(Path.Combine(_root, "relay-test-pins.json"), NullLogger<RelayKeyStore>.Instance),
            new ControlSigning(signingKeyPath),
            new DataEncryptionKeys(Path.Combine(_root, "relay-test-no-data-key.pem")),
            NullLogger<ControlRepo>.Instance,
            advert: new RelayAdvert("wss://test.invalid/relay", "deadbeef"));

        // Give commands.json a valid signature first: PrepareCleanMainAsync refuses an unsigned
        // control file once a signing key is present, and the fixture's commands.json predates one.
        var signed = await repo.SignNowAsync(default);
        Assert.True(signed.Ok, signed.Message);

        var r1 = await repo.StartRemoteSessionAsync("m1", default);
        Assert.True(r1.Ok, r1.Message);   // publishes the relay hint with m1's entry

        var r2 = await repo.StartRemoteSessionAsync("m2", default);   // used to throw here
        Assert.True(r2.Ok, r2.Message);
    }

    /// <summary>Pushes a one-file heartbeat to the fleet-state branch on the bare "GitHub", reusing
    /// a single scratch clone across calls so a second heartbeat lands alongside the first instead
    /// of replacing it.</summary>
    private string? _heartbeatScratch;
    private void PushHeartbeat(string machineId, string relayKey)
    {
        if (_heartbeatScratch is null)
        {
            _heartbeatScratch = Path.Combine(_root, "hb-scratch");
            Git(_root, "clone", "-q", Remote, _heartbeatScratch);
            Configure(_heartbeatScratch);
            if (Git(_heartbeatScratch, "ls-remote", "--heads", Remote, "fleet-state").Length == 0)
            {
                Git(_heartbeatScratch, "checkout", "-q", "--orphan", "fleet-state");
                Git(_heartbeatScratch, "rm", "-rf", "-q", ".");   // --orphan keeps main's files checked out; start this branch empty
            }
            else
            {
                // "origin" (the clone's configured remote), not the raw path: fetching a bare path
                // instead of a remote name only updates FETCH_HEAD, never origin/fleet-state.
                Git(_heartbeatScratch, "fetch", "-q", "origin", "fleet-state");
                Git(_heartbeatScratch, "checkout", "-q", "-B", "fleet-state", "FETCH_HEAD");
            }
        }
        else
        {
            Git(_heartbeatScratch, "fetch", "-q", "origin", "fleet-state");
            Git(_heartbeatScratch, "checkout", "-q", "fleet-state");
            Git(_heartbeatScratch, "merge", "-q", "--ff-only", "FETCH_HEAD");
        }

        Directory.CreateDirectory(Path.Combine(_heartbeatScratch, "state"));
        File.WriteAllText(Path.Combine(_heartbeatScratch, "state", machineId + ".json"),
            $$"""{"machineId":"{{machineId}}","hostname":"{{machineId}}-host","relayPublicKey":"{{relayKey}}"}""");
        Git(_heartbeatScratch, "add", "-A");
        Git(_heartbeatScratch, "commit", "-qm", "test heartbeat " + machineId);
        Git(_heartbeatScratch, "push", "-q", "origin", "fleet-state");
    }
}
