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
}
