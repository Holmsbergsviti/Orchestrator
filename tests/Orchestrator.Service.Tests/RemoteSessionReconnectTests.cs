// =====================================================================================
// FILE PURPOSE (in plain terms):
//   Checks for RemoteSessionReconnect.Decide — the pure brain behind "reconnect a remote session
//   after the person switches Windows user". It gets no Windows calls, just ids, timestamps and
//   flags, so every branch is pinned here: start a new session, leave a running one alone, relaunch
//   when the console session moved, and retire a session that ended, expired or was replaced (so it
//   can never be revived, even after a reboot).
// =====================================================================================

using Orchestrator.Service.Services;   // the code being tested
using Xunit;                           // the test framework

namespace Orchestrator.Service.Tests;

public sealed class RemoteSessionReconnectTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-22T12:00:00Z");
    private static string Future => Now.AddHours(1).ToString("O");
    private static string Past => Now.AddHours(-1).ToString("O");

    // Convenience wrapper with the common-case defaults.
    private static RemoteSessionDecision Decide(
        string? reqId, string? reqExpires = null, bool wellFormed = true,
        string? activeId = null, long activeSession = -1, string? activeDeadline = null,
        bool completed = false, long? consoleSession = 1)
        => RemoteSessionReconnect.Decide(reqId, wellFormed, reqExpires ?? Future,
            activeId, activeSession, activeDeadline ?? Future, completed, consoleSession, Now);

    [Fact]
    public void NoRequest_NoActive_DoesNothing()
    {
        var d = Decide(reqId: null);
        Assert.Equal(RemoteSessionAction.None, d.Action);
        Assert.Null(d.RetireId);
    }

    [Fact]
    public void NewLiveRequest_NotYetTracked_LaunchesNew()
    {
        var d = Decide(reqId: "s1");
        Assert.Equal(RemoteSessionAction.LaunchNew, d.Action);
        Assert.Null(d.RetireId);
    }

    [Fact]
    public void NewRequest_AlreadyCompleted_DoesNotRestart()
    {
        var d = Decide(reqId: "s1", completed: true);
        Assert.Equal(RemoteSessionAction.None, d.Action);
    }

    [Fact]
    public void MalformedId_IsNotLaunched()
    {
        var d = Decide(reqId: "bad id", wellFormed: false);
        Assert.Equal(RemoteSessionAction.None, d.Action);
    }

    [Fact]
    public void RunningSession_SameConsoleSession_IsLeftAlone()
    {
        var d = Decide(reqId: "s1", activeId: "s1", activeSession: 2, consoleSession: 2);
        Assert.Equal(RemoteSessionAction.None, d.Action);
        Assert.Null(d.RetireId);
    }

    [Fact]
    public void RunningSession_ConsoleSessionChanged_Relaunches()
    {
        // The person switched Windows user: console session moved from 2 to 5.
        var d = Decide(reqId: "s1", activeId: "s1", activeSession: 2, consoleSession: 5);
        Assert.Equal(RemoteSessionAction.Relaunch, d.Action);
        Assert.Null(d.RetireId);
    }

    [Fact]
    public void RunningSession_NoConsoleSessionRightNow_Waits()
    {
        var d = Decide(reqId: "s1", activeId: "s1", activeSession: 2, consoleSession: null);
        Assert.Equal(RemoteSessionAction.None, d.Action);
        Assert.Null(d.RetireId);
    }

    [Fact]
    public void RunningSession_PastRelaunchWindow_IsRetired()
    {
        var d = Decide(reqId: "s1", activeId: "s1", activeSession: 2, activeDeadline: Past, consoleSession: 5);
        Assert.Equal(RemoteSessionAction.None, d.Action);
        Assert.Equal("s1", d.RetireId);   // stop relaunching and record it done
    }

    [Fact]
    public void ActiveSession_RequestGone_IsRetired()
    {
        var d = Decide(reqId: null, activeId: "s1", activeSession: 2);
        Assert.Equal(RemoteSessionAction.None, d.Action);
        Assert.Equal("s1", d.RetireId);
    }

    [Fact]
    public void ActiveSession_RequestExpired_IsRetired()
    {
        var d = Decide(reqId: "s1", reqExpires: Past, activeId: "s1", activeSession: 2);
        Assert.Equal(RemoteSessionAction.None, d.Action);
        Assert.Equal("s1", d.RetireId);
    }

    [Fact]
    public void DifferentLiveRequest_RetiresOldAndLaunchesNew()
    {
        var d = Decide(reqId: "s2", activeId: "s1", activeSession: 2);
        Assert.Equal(RemoteSessionAction.LaunchNew, d.Action);
        Assert.Equal("s1", d.RetireId);   // the superseded session is finalized
    }

    [Fact]
    public void UnparseableExpiry_IsTreatedAsLive()
    {
        var d = Decide(reqId: "s1", reqExpires: "not a date");
        Assert.Equal(RemoteSessionAction.LaunchNew, d.Action);
    }

    [Fact]
    public void ExpiredRequest_NoActive_DoesNothing()
    {
        var d = Decide(reqId: "s1", reqExpires: Past);
        Assert.Equal(RemoteSessionAction.None, d.Action);
        Assert.Null(d.RetireId);
    }
}
