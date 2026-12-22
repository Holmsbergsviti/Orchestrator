// =====================================================================================
// FILE PURPOSE (in plain terms):
//   Decides, once per sync, what to do about a live remote-control session: start it, leave it
//   alone, or relaunch it because the person at the PC switched Windows user and stranded the
//   helper in a session that is no longer on screen.
//
//   Why a separate pure class: the launching, process-killing and Windows session lookups are all
//   OS calls that can't run in a test off Windows. The DECISION — "is this a new session to start?
//   has the user switched? is the session over?" — is just arithmetic on ids, timestamps and a
//   couple of flags, so it lives here on its own and is unit-tested exhaustively. The agent
//   (SyncService) feeds it what it observed and carries out whatever it returns.
//
//   The reconnect is the SAFE design (the operator chose it over a relay-core rewrite): nothing in
//   the console or the relay changes. The agent simply notices the console session id moved and,
//   on the next sync, stops the old helper and starts a fresh one in the session now on screen.
// =====================================================================================

namespace Orchestrator.Service.Services;

/// <summary>What the agent should do with the remote-control session this cycle.</summary>
public enum RemoteSessionAction
{
    None,        // nothing to do
    LaunchNew,   // start a session that isn't running yet
    Relaunch     // stop the stranded helper and start it again in the current console session
}

/// <summary>The decision plus any session id to retire (record as completed and forget), so a
/// finished or superseded session can never be revived — not even after a reboot.</summary>
public readonly record struct RemoteSessionDecision(RemoteSessionAction Action, string? RetireId);

public static class RemoteSessionReconnect
{
    /// <summary>Decide this cycle's action. All inputs are plain values the caller observed:
    /// <paramref name="requestId"/>/<paramref name="requestWellFormed"/>/<paramref name="requestExpiresUtc"/>
    /// describe the session request in commands.json (requestId null when there is none);
    /// the <c>active*</c> values are what the agent remembers about the session it is hosting
    /// (activeId null when none); <paramref name="alreadyCompleted"/> is whether this request's id is
    /// in the completed list; <paramref name="currentConsoleSessionId"/> is the Windows console session
    /// now on screen (null when none can be determined).</summary>
    public static RemoteSessionDecision Decide(
        string? requestId, bool requestWellFormed, string? requestExpiresUtc,
        string? activeId, long activeLaunchedSessionId, string? activeDeadlineUtc,
        bool alreadyCompleted,
        long? currentConsoleSessionId,
        DateTimeOffset now)
    {
        var requestLive = !string.IsNullOrEmpty(requestId) && requestWellFormed && !IsPast(requestExpiresUtc, now);
        var haveActive = !string.IsNullOrEmpty(activeId);
        var sameSession = haveActive && string.Equals(activeId, requestId, StringComparison.Ordinal);

        // We are tracking a session that is no longer live — the request is gone, expired, malformed,
        // or a different session replaced it. Retire the one we tracked; start the new one if there is one.
        if (haveActive && (!requestLive || !sameSession))
        {
            if (requestLive && !alreadyCompleted)
                return new(RemoteSessionAction.LaunchNew, activeId);   // retire the old, launch the new
            return new(RemoteSessionAction.None, activeId);            // just retire the old
        }

        if (!requestLive) return new(RemoteSessionAction.None, null);

        // A live request we aren't tracking yet: start it, unless it already ran to completion before.
        if (!haveActive)
            return alreadyCompleted ? new(RemoteSessionAction.None, null)
                                    : new(RemoteSessionAction.LaunchNew, null);

        // The live request IS the session we're hosting. Relaunch only if the user switched.
        if (IsPast(activeDeadlineUtc, now))
            return new(RemoteSessionAction.None, activeId);            // relaunch window over → retire it
        if (currentConsoleSessionId is null)
            return new(RemoteSessionAction.None, null);               // nowhere on screen to launch into right now
        if (currentConsoleSessionId.Value != activeLaunchedSessionId)
            return new(RemoteSessionAction.Relaunch, null);           // console session moved → reconnect
        return new(RemoteSessionAction.None, null);                   // same session, still running — leave it
    }

    /// <summary>True only when <paramref name="utc"/> parses AND is at or before <paramref name="now"/>.
    /// An unparseable or empty value is treated as "not past" — same rule the request handler uses, so a
    /// missing timestamp never silently cancels a session.</summary>
    private static bool IsPast(string? utc, DateTimeOffset now)
        => DateTimeOffset.TryParse(utc, out var t) && t <= now;
}
