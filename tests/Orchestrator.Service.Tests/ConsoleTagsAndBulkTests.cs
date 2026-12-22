// =====================================================================================
// FILE PURPOSE (in plain terms):
//   Runs the console's two new fleet-management features against REAL git repositories in a
//   temp folder (same style as ConsoleGitTests): per-machine TAGS (saved to fleet.json next to
//   labels) and BULK admin commands (one signed commit that shuts down / restarts / screenshots
//   several machines at once). Proves the files that land on "GitHub" are exactly what the agent
//   and the activity log expect: tags are tidied, the tag section disappears when empty, every
//   selected machine gets its own run-once entry, and the commit subject is one ActivityLog can read.
// =====================================================================================

using System.Diagnostics;                          // running git
using System.Text.Json.Nodes;                      // reading fleet.json / commands.json back
using Microsoft.Extensions.Logging.Abstractions;   // NullLogger
using Orchestrator.Console;                        // ControlRepo / SaveRequest / ActivityLog
using Xunit;                                       // the test framework

namespace Orchestrator.Service.Tests;

public sealed class ConsoleTagsAndBulkTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "console-tags-" + Guid.NewGuid().ToString("N"));
    private string Remote => Path.Combine(_root, "github.git");
    private string Mine => Path.Combine(_root, "mine");   // the operator's clone, the one the console drives

    public ConsoleTagsAndBulkTests()
    {
        Directory.CreateDirectory(_root);
        Git(_root, "init", "-q", "--bare", "-b", "main", Remote);
        Git(_root, "clone", "-q", Remote, Mine);
        Git(Mine, "config", "user.email", "t@example.com");
        Git(Mine, "config", "user.name", "tester");
        Git(Mine, "config", "commit.gpgsign", "false");
        // A manifest the save path needs, plus an empty commands.json.
        File.WriteAllText(Path.Combine(Mine, "manifest.json"), "{\"version\":1,\"programs\":[]}");
        File.WriteAllText(Path.Combine(Mine, "commands.json"), "{}");
        Git(Mine, "add", "-A"); Git(Mine, "commit", "-qm", "init"); Git(Mine, "push", "-q", "origin", "HEAD:main");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* temp cleanup */ }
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

    private ControlRepo Console() => new(
        new ConsoleOptions { ControlRepoPath = Mine, Remote = "origin", MainBranch = "main", SigningKeyPath = Path.Combine(_root, "no-key.pem") },
        new RelayHub(NullLogger<RelayHub>.Instance),
        new RelayKeyStore(Path.Combine(_root, "pins.json"), NullLogger<RelayKeyStore>.Instance),
        new ControlSigning(Path.Combine(_root, "no-key.pem")),
        new DataEncryptionKeys(Path.Combine(_root, "no-data-key.pem")),
        NullLogger<ControlRepo>.Instance);

    private string OnGitHub(string file) => Git(_root, "--git-dir=" + Remote, "show", "main:" + file);
    private string LastSubject() => Git(_root, "--git-dir=" + Remote, "log", "--format=%s", "-1", "main");

    // ---- tags ------------------------------------------------------------------------

    [Fact]
    public async Task Save_WritesTags_IntoFleetJson_TidiedUp()
    {
        var req = new SaveRequest();
        req.Tags["m1"] = new() { " Office ", "canary", "office" };   // messy on purpose
        req.Tags["m2"] = new() { "lab" };

        var result = await Console().SaveAsync(req, default);
        Assert.True(result.Ok, result.Message);

        var tags = JsonNode.Parse(OnGitHub("fleet.json"))!["tags"]!.AsObject();
        var m1 = tags["m1"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { "canary", "Office" }, m1);              // deduped, sorted, trimmed
        Assert.Equal(new[] { "lab" }, tags["m2"]!.AsArray().Select(x => x!.GetValue<string>()));
    }

    [Fact]
    public async Task Save_WithNoTags_LeavesNoTagsSection()
    {
        var req = new SaveRequest();
        req.Labels["m1"] = "Front desk";
        req.Tags["m1"] = new() { "   " };   // only blanks -> nothing

        Assert.True((await Console().SaveAsync(req, default)).Ok);

        var root = JsonNode.Parse(OnGitHub("fleet.json"))!.AsObject();
        Assert.True(root.ContainsKey("labels"));
        Assert.False(root.ContainsKey("tags"));   // the section is omitted when empty, so the file stays tidy
    }

    // ---- bulk commands ---------------------------------------------------------------

    [Fact]
    public async Task BulkShutdown_WritesOneEntryPerMachine_WithDistinctNonces()
    {
        var result = await Console().SendBulkCommandAsync(new() { "m1", "m2", "m3" }, "shutdown", default);
        Assert.True(result.Ok, result.Message);

        var cmds = JsonNode.Parse(OnGitHub("commands.json"))!["commands"]!.AsObject();
        Assert.True(cmds.ContainsKey("m1") && cmds.ContainsKey("m2") && cmds.ContainsKey("m3"));
        foreach (var id in new[] { "m1", "m2", "m3" })
            Assert.Equal("shutdown", cmds[id]!["action"]!.GetValue<string>());
        var nonces = new[] { "m1", "m2", "m3" }.Select(id => cmds[id]!["id"]!.GetValue<string>()).ToHashSet();
        Assert.Equal(3, nonces.Count);   // each machine runs it exactly once

        // The commit subject must be one the activity log understands, with every id.
        var e = ActivityLog.Parse("x", "2026-12-22T00:00:00Z", LastSubject());
        Assert.NotNull(e);
        Assert.Equal("shutdown", e!.Kind);
        Assert.Equal(3, e.MachineIds.Count);
    }

    [Fact]
    public async Task BulkScreenshot_WritesToScreenshotsBucket_WithNoActionField()
    {
        Assert.True((await Console().SendBulkCommandAsync(new() { "m1", "m2" }, "screenshot", default)).Ok);

        var root = JsonNode.Parse(OnGitHub("commands.json"))!.AsObject();
        var shots = root["screenshots"]!.AsObject();
        Assert.True(shots.ContainsKey("m1") && shots.ContainsKey("m2"));
        Assert.False(root.ContainsKey("commands"));                 // screenshots don't land in the commands bucket
        Assert.Null(shots["m1"]!["action"]);                        // a screenshot carries no action
        Assert.NotNull(shots["m1"]!["expiresUtc"]);                 // but it does expire, like the single one
    }

    [Theory]
    [InlineData("reboot")]   // not a supported action
    [InlineData("")]
    public async Task BulkCommand_RejectsBadAction(string action)
    {
        var result = await Console().SendBulkCommandAsync(new() { "m1" }, action, default);
        Assert.False(result.Ok);
    }

    [Fact]
    public async Task BulkCommand_RejectsEmptySelection()
    {
        var result = await Console().SendBulkCommandAsync(new(), "restart", default);
        Assert.False(result.Ok);
        Assert.Contains("No machines", result.Message);
    }

    [Fact]
    public async Task BulkCommand_DeDuplicatesSelectedIds()
    {
        Assert.True((await Console().SendBulkCommandAsync(new() { "m1", "m1", "M1" }, "restart", default)).Ok);
        var cmds = JsonNode.Parse(OnGitHub("commands.json"))!["commands"]!.AsObject();
        Assert.Single(cmds);   // the three spellings collapse to one entry
    }
}
