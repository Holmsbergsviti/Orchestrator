// =====================================================================================
// FILE PURPOSE (in plain terms):
//   Checks for ActivityLog.Parse — the console's activity log is just the "console: ..."
//   commit subjects read back, so a new console action is invisible unless Parse understands
//   its subject. This pins the new "uninstall-program" action (and a couple of existing ones,
//   so a refactor can't silently drop them).
// =====================================================================================

using Orchestrator.Console;   // ActivityLog lives in the console project (referenced by the test project)
using Xunit;                  // the test framework

namespace Orchestrator.Service.Tests;

public sealed class ActivityLogTests
{
    [Fact]
    public void Parses_UninstallProgram_WithNameAndMachine()
    {
        var e = ActivityLog.Parse("abc1234", "2026-12-22T00:00:00Z",
            "console: uninstall-program machine-42: Old Antivirus (2026-12-22 00:00:00Z)");
        Assert.NotNull(e);
        Assert.Equal("uninstall-program", e!.Kind);
        Assert.Equal(new[] { "machine-42" }, e.MachineIds);
        Assert.Equal("Old Antivirus", e.Detail);
    }

    [Fact]
    public void Parses_UninstallProgram_WithoutTrailingTimestamp()
    {
        var e = ActivityLog.Parse("abc1234", "2026-12-22T00:00:00Z",
            "console: uninstall-program m1: Some Program With Spaces");
        Assert.NotNull(e);
        Assert.Equal("uninstall-program", e!.Kind);
        Assert.Equal("Some Program With Spaces", e.Detail);
    }

    [Fact]
    public void StillParses_Restart_AndRejectsHousekeeping()
    {
        var restart = ActivityLog.Parse("c", "u", "console: restart m1 (2026-12-22 00:00:00Z)");
        Assert.Equal("restart", restart!.Kind);

        Assert.Null(ActivityLog.Parse("c", "u", "console: relay hint"));
        Assert.Null(ActivityLog.Parse("c", "u", "agent: publish build abc123"));
    }

    [Theory]
    [InlineData("console: shutdown 3 machine(s): m1,m2,m3 (2026-12-22 00:00:00Z)", "shutdown", 3)]
    [InlineData("console: restart 2 machine(s): a,b", "restart", 2)]
    [InlineData("console: screenshot 1 machine(s): only", "screenshot", 1)]
    public void Parses_BulkCommand_WithAllMachineIds(string subject, string kind, int count)
    {
        var e = ActivityLog.Parse("abc1234", "2026-12-22T00:00:00Z", subject);
        Assert.NotNull(e);
        Assert.Equal(kind, e!.Kind);
        Assert.Equal(count, e.MachineIds.Count);
    }

    [Fact]
    public void BulkCommand_DoesNotCollide_WithSingleCommandParsing()
    {
        // A single "shutdown <id>" and a bulk "shutdown N machine(s): ..." must both parse,
        // and the bulk one must carry every id, not just the first.
        var single = ActivityLog.Parse("c", "u", "console: shutdown m1 (2026-12-22 00:00:00Z)");
        Assert.Equal(new[] { "m1" }, single!.MachineIds);
        var bulk = ActivityLog.Parse("c", "u", "console: shutdown 2 machine(s): m1,m2");
        Assert.Equal(new[] { "m1", "m2" }, bulk!.MachineIds);
    }

    [Fact]
    public void NormalizeTags_Trims_Dedupes_CaseInsensitively_AndSorts()
    {
        var result = ControlRepo.NormalizeTags(new[] { " Office ", "canary", "office", "", "  ", "Canary" });
        Assert.Equal(new[] { "canary", "Office" }, result);   // first spelling kept, sorted, blanks dropped
    }
}
