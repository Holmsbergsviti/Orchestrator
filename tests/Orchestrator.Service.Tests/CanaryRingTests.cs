// =====================================================================================
// FILE PURPOSE (in plain terms):
//   Checks for the canary-ring resolution in AgentRelease: given agent.json with a
//   stable build (sha256), a canary build (canarySha256) and a list of canary machines,
//   each machine must resolve to the RIGHT build and only update when its own build
//   differs. The whole point is that a new build reaches a few named machines first and
//   everyone else stays put until it's promoted — so these tests pin exactly that.
// =====================================================================================

using Orchestrator.Service.Models;   // the code being tested
using Xunit;                          // the test framework

namespace Orchestrator.Service.Tests;

public sealed class CanaryRingTests
{
    private const string Stable = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
    private const string Canary = "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff";

    private static AgentRelease WithCanary(params string[] canaryMachines)
        => new()
        {
            Sha256 = Stable,
            CanarySha256 = Canary,
            ExeUrl = "https://example.invalid/agent.exe",
            Enabled = true,
            CanaryMachines = canaryMachines.ToList()
        };

    [Fact]
    public void NoCanaryList_EveryoneResolvesToStable()
    {
        var r = new AgentRelease { Sha256 = Stable, CanarySha256 = Canary, ExeUrl = "https://x", Enabled = true };
        Assert.Equal(Stable, r.ResolveSha256For("m1", "host1"));
        Assert.False(r.IsCanaryMachine("m1", "host1"));
    }

    [Fact]
    public void CanaryMachine_ResolvesToCanaryBuild_ByHostname()
    {
        var r = WithCanary("lab-pc");
        Assert.True(r.IsCanaryMachine("some-id", "lab-pc"));
        Assert.Equal(Canary, r.ResolveSha256For("some-id", "lab-pc"));
    }

    [Fact]
    public void CanaryMachine_ResolvesToCanaryBuild_ByMachineId()
    {
        var r = WithCanary("MACHINE-42");
        Assert.True(r.IsCanaryMachine("machine-42", "whatever-host"));   // case-insensitive, matches id
        Assert.Equal(Canary, r.ResolveSha256For("machine-42", "whatever-host"));
    }

    [Fact]
    public void NonCanaryMachine_StaysOnStable_WhileCanaryIsInFlight()
    {
        var r = WithCanary("lab-pc");
        Assert.False(r.IsCanaryMachine("prod-1", "prod-host"));
        Assert.Equal(Stable, r.ResolveSha256For("prod-1", "prod-host"));

        // A prod machine already on stable should NOT update just because a canary exists.
        Assert.False(r.ShouldUpdate(Stable, "prod-1", "prod-host"));
        // A canary machine still on the old stable SHOULD update to the canary build.
        Assert.True(r.ShouldUpdate(Stable, "lab-pc-id", "lab-pc"));
    }

    [Fact]
    public void CanaryMachine_AlreadyOnCanary_DoesNotUpdate()
    {
        var r = WithCanary("lab-pc");
        Assert.False(r.ShouldUpdate(Canary, "lab-pc-id", "lab-pc"));
    }

    [Fact]
    public void CanaryListPresentButNoCanaryBuild_FallsBackToStable()
    {
        var r = new AgentRelease
        {
            Sha256 = Stable, CanarySha256 = "", ExeUrl = "https://x", Enabled = true,
            CanaryMachines = new() { "lab-pc" }
        };
        Assert.False(r.IsCanaryMachine("lab-pc-id", "lab-pc"));   // no usable canary build -> not a canary
        Assert.Equal(Stable, r.ResolveSha256For("lab-pc-id", "lab-pc"));
    }

    [Fact]
    public void KillSwitch_StopsCanaryUpdatesToo()
    {
        var r = WithCanary("lab-pc");
        r.Enabled = false;
        Assert.False(r.IsUsableFor("lab-pc-id", "lab-pc"));
        Assert.False(r.ShouldUpdate(Stable, "lab-pc-id", "lab-pc"));
    }

    [Fact]
    public void BlankEntriesInCanaryList_AreIgnored()
    {
        var r = WithCanary("", "   ", "lab-pc");
        Assert.True(r.IsCanaryMachine("x", "lab-pc"));
        Assert.False(r.IsCanaryMachine("", ""));   // a blank machine identity never matches a blank list entry
    }
}
