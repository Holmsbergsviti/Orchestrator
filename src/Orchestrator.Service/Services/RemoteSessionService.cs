// =====================================================================================
// FILE PURPOSE (in plain terms):
//   Runs ONE live remote-control session end-to-end: optionally shows the on-screen banner
//   (SessionBanner, only when ShowSessionBanner is on) on a dedicated UI thread, opens an outbound WebSocket to the console's
//   relay, and loops capturing the screen (reusing ScreenCaptureService) and sending each
//   frame while the session is active. This is the interactive, long-running counterpart to
//   ScreenshotService's one-shot capture-and-upload. It runs both directions at once: frames
//   out on the send loop, and the operator's mouse/keyboard events in on the receive loop,
//   fed to RemoteInputInjector. Whatever ends first — the banner being closed, the operator
//   ending the session, the relay disconnecting, or the configured hard timeout — ends the
//   whole session; there's no path that keeps streaming or injecting input after that, and
//   anything still held down is released on the way out.
//
//   Failures are made VISIBLE rather than silent: the banner (when on) comes up before the
//   connection is attempted and, if the session can't start, stays up for a few seconds showing
//   why; the reason also goes to the agent log, which the console shows through its "Log" link.
// =====================================================================================

using System.Diagnostics;             // Stopwatch (frame pacing)
using System.Net.Sockets;             // SocketException (used to explain "couldn't reach the console")
using System.Net.WebSockets;          // ClientWebSocket
using System.Runtime.Versioning;      // [SupportedOSPlatform]
using System.Security.Authentication; // AuthenticationException (TLS/certificate failures)
using System.Text.Json;               // writing the session audit record
using Microsoft.Extensions.Logging;   // logging
using Orchestrator.Service.Models;    // OrchestratorConfig / MachineConfig

namespace Orchestrator.Service.Services;

public interface IRemoteSessionService
{
    /// <summary>Run one remote-control session end-to-end until it ends. Returns a process exit code.
    /// <paramref name="proof"/> is the service's signature over this machine + session (see
    /// RelayIdentity); the relay refuses the connection without it. <paramref name="relayUrl"/> and
    /// <paramref name="relayThumbprint"/> come from the operator's signed relay hint; when absent the
    /// configured Orchestrator:RelayUrl / RelayCertThumbprint are used.</summary>
    Task<int> RunAsync(string sessionId, string? proof, string? relayUrl = null, string? relayThumbprint = null, CancellationToken ct = default, string? relayKey = null);
}

[SupportedOSPlatform("windows")]
public sealed class RemoteSessionService : IRemoteSessionService
{
    // The frame budget, measured from the START of one frame to the start of the next — so
    // capture, encode and send all count against it rather than being added on top of a fixed
    // sleep (which is how a "5 fps" delay used to deliver ~2). A slow link simply stretches a
    // frame past its budget and the loop goes straight on to the next one: each send waits for
    // the previous to finish, so frames never queue up behind the network and the picture
    // never falls behind the real screen.
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(66);    // ~15 fps
    // An unchanged screen isn't re-sent, but one frame goes out at least this often anyway so
    // a viewer never sits on a picture that's wrong for some reason we didn't think of.
    private static readonly TimeSpan UnchangedResend = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ConnectRetryDelay = TimeSpan.FromSeconds(5);      // between connect attempts
    private static readonly TimeSpan ErrorDisplay = TimeSpan.FromSeconds(20);          // how long a failure stays on screen
    private const int ConnectAttempts = 3;   // the console may be restarting right as the task fires

    // The largest WebSocket message the receive loop will reassemble: a sent file is base64 (~4/3)
    // plus JSON and, when sealed, the cipher overhead. One file per message, so this bounds memory.
    private const int MaxReceiveMessageBytes = 16 * 1024 * 1024;

    private static readonly TimeSpan DeadlineBroadcast = TimeSpan.FromSeconds(5);       // how often the viewer is re-told the deadline

    private const string ConnectingText = "Remote control — connecting…";

    private readonly IScreenCaptureService _capture;
    private readonly IRemoteInputInjector _input;
    private readonly IConfigService _configService;
    private readonly ILogger<RemoteSessionService> _log;
    private readonly OrchestratorConfig _config;

    // Session state shared between the frame loop and the receive loop. Deadline is stored as
    // ticks so it can be read and written atomically without a lock on the hot frame path.
    private long _deadlineTicks;
    private int _deadlineChanged;   // 0/1 flag: tells the frame loop to re-broadcast promptly
    private int _grantsUsed;        // 1 after the initial grant; each renewal adds one
    private long _injectedEvents;   // for the audit record: was this session actually driven?

    // A clipboard-request answer crosses from the receive loop to the frame loop the same way
    // the deadline does (a flag plus a field read right after it): only the frame loop may write
    // to the socket, so the receive loop can't just send the reply itself.
    private int _clipboardResponsePending;
    private string? _clipboardResponseText;

    // A file reply (the bytes of a pulled file, or a one-line ack for a sent one) crosses from the
    // receive loop to the frame loop exactly like the clipboard reply: the receive loop builds the
    // whole JSON message and raises the flag, and the frame loop — the only writer — sends it.
    private int _fileResponsePending;
    private string? _fileResponseJson;

    public RemoteSessionService(IScreenCaptureService capture, IRemoteInputInjector input, IConfigService configService, ILogger<RemoteSessionService> log)
    {
        _capture = capture;
        _input = input;
        _configService = configService;
        _config = configService.Config;
        _log = log;
    }

    public async Task<int> RunAsync(string sessionId, string? proof, string? relayUrl = null, string? relayThumbprint = null, CancellationToken ct = default, string? relayKey = null)
    {
        _proof = proof;
        // A session key means the traffic crosses a tunnel whose operator must not read it: seal
        // everything, both ways. It only ever comes from the signed hint, together with the address.
        _cipher = !string.IsNullOrEmpty(relayKey) && RelayCipher.IsWellFormedKey(relayKey)
            ? new RelayCipher(relayKey, sessionId, isAgent: true)
            : null;
        // The hint (when there is one) wins over the installed settings. Neither is ever written
        // to the log: where the console lives shouldn't outlast the session.
        _addressFromHint = !string.IsNullOrWhiteSpace(relayUrl);
        _relayUrl = _addressFromHint ? relayUrl : _config.RelayUrl;
        _relayThumbprint = _addressFromHint ? relayThumbprint : _config.RelayCertThumbprint;
        if (!OperatingSystem.IsWindows())
        {
            _log.LogWarning("remote-session: not supported on this platform");
            return 1;
        }

        var machine = _configService.LoadOrCreateMachineConfig();
        var startedUtc = DateTimeOffset.UtcNow;
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        GrantTime(sessionCts);   // the first grant; the operator can renew a bounded number of times

        // The banner goes up FIRST, before anything can fail, so that "nothing happened at all"
        // is never one of the outcomes someone at this machine has to interpret.
        using var banner = new SessionBanner(ConnectingText, SessionBanner.ColorPending,
            () => { SetEndReason("banner"); SafeCancel(sessionCts); }, _config.ShowSessionBanner);
        var uiThread = new Thread(banner.RunMessageLoop) { IsBackground = true };
        uiThread.SetApartmentState(ApartmentState.STA);   // conventional for a Win32 message-loop thread
        uiThread.Start();

        var outcome = "failed";
        try
        {
            if (string.IsNullOrWhiteSpace(_relayUrl))
            {
                _log.LogWarning("remote-session {Id}: no console address (no relay hint, and 'Orchestrator:RelayUrl' is not configured) — nothing to connect to", sessionId);
                // sessionCts (not ct): clicking the banner cancels THAT, and dismissing the
                // message should stop the wait rather than leave the process hanging around.
                await ShowFailureAsync(banner, "Remote control couldn't start: this PC wasn't told where the console is. Update the agent so it can read the console's address from GitHub, or set 'Orchestrator:RelayUrl' in appsettings.json.", sessionCts.Token);
                return 1;
            }

            _log.LogInformation("remote-session {Id}: started ({Grant} per grant, up to {Max} in total)",
                sessionId, _config.RemoteSessionGrant, _config.RemoteSessionAbsoluteMax);

            var exit = await RunSessionLoopAsync(machine, sessionId, banner, sessionCts);
            if (exit == 0) outcome = _endReason ?? "disconnected";
            return exit;
        }
        finally
        {
            // Always leave a record, including for sessions that never connected — "someone tried
            // to open a session on this machine" is exactly what an audit trail exists to answer.
            AppendAudit(machine, sessionId, startedUtc, outcome);

            // RequestClose() only reaches an already-created window; if the session ends
            // before the banner has finished being created on its own thread (e.g. an
            // immediate relay connect failure), the first request would land too early and
            // never get retried. Poll briefly instead of a single fire-and-forget call.
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && !banner.WaitForClose(TimeSpan.FromMilliseconds(100)))
                banner.RequestClose();
            uiThread.Join(TimeSpan.FromSeconds(2));
        }
    }

    private static void SafeCancel(CancellationTokenSource cts)
    {
        try { cts.Cancel(); } catch (ObjectDisposedException) { /* session already finishing */ }
    }

    /// <summary>Record how the session ended. First writer wins: several paths can race to end a
    /// session (banner click, operator, timeout) and the one that actually got there first is the
    /// one worth auditing.</summary>
    private void SetEndReason(string reason) => Interlocked.CompareExchange(ref _endReason, reason, null);

    private string? _endReason;
    private string? _proof;   // the service's signature for this session, presented to the relay
    private RelayCipher? _cipher;   // set when this session is sealed end to end; null = plain, as before
    private string? _relayUrl;          // where to dial: from the signed relay hint, else the installed setting
    private string? _relayThumbprint;   // the certificate to pin for it
    private bool _addressFromHint;      // true: keep the address out of logs and messages

    /// <summary>Give the session another grant of time and push the hard deadline out. Returns
    /// false when the ceiling is reached — at that point the session ends on schedule no matter
    /// what the console asks for, which is the whole point of having a hard timeout.</summary>
    private bool GrantTime(CancellationTokenSource sessionCts)
    {
        if (_grantsUsed >= OrchestratorConfig.MaxSessionGrants) return false;
        _grantsUsed++;

        var deadline = DateTimeOffset.UtcNow + _config.RemoteSessionGrant;
        Interlocked.Exchange(ref _deadlineTicks, deadline.UtcTicks);
        Interlocked.Exchange(ref _deadlineChanged, 1);
        try { sessionCts.CancelAfter(_config.RemoteSessionGrant); }   // re-arms the timer, it doesn't stack
        catch (ObjectDisposedException) { return false; }
        return true;
    }

    private DateTimeOffset Deadline => new(Interlocked.Read(ref _deadlineTicks), TimeSpan.Zero);

    /// <summary>The banner always says when the session is due to end, so whoever is at the
    /// machine can see the window they're inside — and sees it move if the operator renews.</summary>
    private string ActiveBannerText()
        => $"Remote control active until {Deadline.ToLocalTime():HH:mm} — click to end";

    private void AppendAudit(MachineConfig machine, string sessionId, DateTimeOffset startedUtc, string outcome)
    {
        var endedUtc = DateTimeOffset.UtcNow;
        var record = new RemoteSessionRecord
        {
            SessionId = sessionId,
            MachineId = machine.MachineId,
            Hostname = Environment.MachineName,
            StartedUtc = startedUtc.ToString("O"),
            EndedUtc = endedUtc.ToString("O"),
            DurationSeconds = Math.Round((endedUtc - startedUtc).TotalSeconds, 2),
            Outcome = outcome,
            InputEvents = Interlocked.Read(ref _injectedEvents),
            Renewals = Math.Max(0, _grantsUsed - 1)
        };

        try
        {
            Directory.CreateDirectory(_config.LogsPath);
            var audit = new RemoteSessionAudit();
            if (File.Exists(_config.RemoteSessionAuditPath))
            {
                // A truncated or corrupt file must not cost us THIS record — start a fresh log
                // rather than throwing away the session we're in the middle of writing down.
                try { audit = JsonSerializer.Deserialize<RemoteSessionAudit>(File.ReadAllText(_config.RemoteSessionAuditPath)) ?? new(); }
                catch (Exception ex) { _log.LogWarning(ex, "remote-sessions.json unreadable; starting a new audit log"); audit = new(); }
            }
            audit.Append(record);
            File.WriteAllText(_config.RemoteSessionAuditPath,
                JsonSerializer.Serialize(audit, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not write remote-sessions.json");   // best-effort, like sync history
        }

        _log.LogInformation("remote-session {Id}: {Outcome} after {Seconds}s ({Events} input events, {Renewals} renewal(s))",
            sessionId, outcome, record.DurationSeconds, record.InputEvents, record.Renewals);
    }

    /// <summary>Leave a failure reason on screen long enough to be read (or until whoever is at
    /// the machine clicks the banner away). This is the only place a person ever finds out why
    /// a requested session didn't start.</summary>
    private async Task ShowFailureAsync(SessionBanner banner, string reason, CancellationToken ct)
    {
        if (!banner.Enabled)
        {
            _log.LogWarning("remote-session: {Reason}", reason);   // no banner on this PC: the log is the only place it shows
            return;
        }
        banner.SetState(reason, SessionBanner.ColorPending);
        try { await Task.Delay(ErrorDisplay, ct); } catch (OperationCanceledException) { /* dismissed or shutting down */ }
    }

    private async Task<int> RunSessionLoopAsync(MachineConfig machine, string sessionId, SessionBanner banner, CancellationTokenSource sessionCts)
    {
        var ct = sessionCts.Token;
        var uri = new Uri(_relayUrl!.TrimEnd('/') + $"/relay/agent?machineId={Uri.EscapeDataString(machine.MachineId)}");

        var (ws, error) = await ConnectWithRetriesAsync(uri, sessionId, ct);
        if (ws is null)
        {
            await ShowFailureAsync(banner, $"Remote control couldn't start: {error}", ct);
            return 1;
        }

        using (ws)
        {
            _log.LogInformation("remote-session {Id}: connected to the console's relay", sessionId);
            banner.SetState(ActiveBannerText(), SessionBanner.ColorActive);
            if (banner.Enabled && !banner.ExcludedFromCapture)
                _log.LogInformation("remote-session {Id}: this Windows can't hide the banner from the screen capture (needs Windows 10 2004+), so it appears in the operator's view", sessionId);

            var receiveTask = ReceiveLoopAsync(ws, sessionId, banner, sessionCts);
            var nextDeadlineBroadcast = DateTimeOffset.MinValue;
            byte[]? lastSent = null;                 // the last frame the viewer received
            var lastSentAt = DateTimeOffset.MinValue;
            try
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    var frameStarted = Stopwatch.GetTimestamp();
                    // The deadline goes out from THIS loop and nowhere else. A WebSocket tolerates
                    // one concurrent writer, and the frame loop is it — the receive loop only ever
                    // updates the deadline and flags it, never writes to the socket itself.
                    var now = DateTimeOffset.UtcNow;
                    if (now >= nextDeadlineBroadcast || Interlocked.Exchange(ref _deadlineChanged, 0) == 1)
                    {
                        nextDeadlineBroadcast = now + DeadlineBroadcast;
                        var canRenew = _grantsUsed < OrchestratorConfig.MaxSessionGrants;
                        var json = $"{{\"t\":\"deadline\",\"untilUtc\":\"{Deadline.UtcDateTime:O}\",\"canRenew\":{(canRenew ? "true" : "false")}}}";
                        try { await SendAsync(ws, System.Text.Encoding.UTF8.GetBytes(json), isText: true, ct); }
                        catch (Exception ex) { _log.LogDebug(ex, "remote-session {Id}: deadline broadcast failed", sessionId); break; }
                    }

                    if (Interlocked.Exchange(ref _clipboardResponsePending, 0) == 1)
                    {
                        var reply = JsonSerializer.Serialize(new { t = "clipboard", text = _clipboardResponseText });
                        try { await SendAsync(ws, System.Text.Encoding.UTF8.GetBytes(reply), isText: true, ct); }
                        catch (Exception ex) { _log.LogDebug(ex, "remote-session {Id}: clipboard reply failed", sessionId); }
                    }

                    if (Interlocked.Exchange(ref _fileResponsePending, 0) == 1 && _fileResponseJson is { } fileReply)
                    {
                        try { await SendAsync(ws, System.Text.Encoding.UTF8.GetBytes(fileReply), isText: true, ct); }
                        catch (Exception ex) { _log.LogDebug(ex, "remote-session {Id}: file reply failed", sessionId); }
                    }

                    var jpeg = _capture.CaptureFrame();
                    // JPEG encoding is deterministic, so identical bytes mean an identical
                    // screen. Skipping those keeps an idle desktop from saturating the link for
                    // nothing — and leaves that bandwidth free for when the screen does move.
                    var unchanged = jpeg is not null && lastSent is not null
                        && jpeg.AsSpan().SequenceEqual(lastSent) && now - lastSentAt < UnchangedResend;
                    if (jpeg is null)
                    {
                        // A null capture means no desktop to grab right now (locked workstation,
                        // RDP disconnect, secure desktop). Keep the session up — it usually comes back.
                        _log.LogDebug("remote-session {Id}: screen capture unavailable this frame", sessionId);
                    }
                    else if (!unchanged)
                    {
                        try
                        {
                            // .AsMemory() (not a bare byte[]) to pick the Memory<byte> overload
                            // unambiguously — WebSocket exposes both an ArraySegment<byte> and a
                            // Memory<byte> overload, and byte[] converts implicitly to either.
                            await SendAsync(ws, jpeg, isText: false, ct);
                            lastSent = jpeg;
                            lastSentAt = now;
                        }
                        catch (Exception ex)
                        {
                            _log.LogWarning(ex, "remote-session {Id}: frame send failed", sessionId);
                            break;
                        }
                    }
                    // Sleep only for whatever is left of this frame's budget (see FrameInterval).
                    var remaining = FrameInterval - Stopwatch.GetElapsedTime(frameStarted);
                    if (remaining <= TimeSpan.Zero) continue;
                    try { await Task.Delay(remaining, ct); }
                    catch (OperationCanceledException) { break; }
                }
            }
            finally
            {
                try
                {
                    if (ws.State == WebSocketState.Open)
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "session ended", CancellationToken.None);
                }
                catch { /* best effort — the connection may already be gone */ }
                await receiveTask;
            }
        }

        _log.LogInformation("remote-session {Id}: ended", sessionId);
        return 0;
    }

    /// <summary>The one way anything is written to the relay: sealed when the session is encrypted
    /// (as a single binary message whatever it carries), as itself otherwise.</summary>
    private Task SendAsync(ClientWebSocket ws, byte[] payload, bool isText, CancellationToken ct)
    {
        if (_cipher is null)
            return ws.SendAsync(payload.AsMemory(), isText ? WebSocketMessageType.Text : WebSocketMessageType.Binary, endOfMessage: true, ct).AsTask();
        return ws.SendAsync(_cipher.Seal(isText, payload).AsMemory(), WebSocketMessageType.Binary, endOfMessage: true, ct).AsTask();
    }

    /// <summary>Try to reach the relay a few times before giving up. Returns the live socket, or
    /// null plus a short human-readable reason suitable for showing on the banner.</summary>
    private async Task<(ClientWebSocket? Socket, string? Error)> ConnectWithRetriesAsync(Uri uri, string sessionId, CancellationToken ct)
    {
        string? lastError = null;
        for (var attempt = 1; attempt <= ConnectAttempts; attempt++)
        {
            if (ct.IsCancellationRequested) return (null, "the session was ended before it connected.");

            var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("Authorization", $"Bearer {sessionId}");
            if (!string.IsNullOrEmpty(_proof)) ws.Options.SetRequestHeader(RelayProof.HeaderName, _proof);
            ApplyCertificatePinning(ws);
            try
            {
                await ws.ConnectAsync(uri, ct);
                return (ws, null);
            }
            catch (Exception ex)
            {
                ws.Dispose();
                lastError = Explain(ex, uri);
                // An address that came from the relay hint stays out of the log (exception messages
                // quote the host), so what's left is the kind of failure and the plain-language reason.
                if (_addressFromHint)
                    _log.LogWarning("remote-session {Id}: connect attempt {Attempt}/{Total} failed ({Kind}): {Reason}",
                        sessionId, attempt, ConnectAttempts, ex.GetType().Name, lastError);
                else
                    _log.LogWarning(ex, "remote-session {Id}: connect attempt {Attempt}/{Total} to {Url} failed",
                        sessionId, attempt, ConnectAttempts, uri);
                if (attempt == ConnectAttempts) break;
                try { await Task.Delay(ConnectRetryDelay, ct); }
                catch (OperationCanceledException) { break; }
            }
        }
        return (null, lastError ?? "the console couldn't be reached.");
    }

    /// <summary>When a thumbprint is configured, accept exactly that certificate and nothing else.
    /// Pinning is how a self-signed console certificate is supported without weakening anything —
    /// it's stricter than normal CA trust, since only the one pinned certificate is ever valid.</summary>
    private void ApplyCertificatePinning(ClientWebSocket ws)
    {
        var pinned = NormalizeThumbprint(_relayThumbprint);
        if (pinned.Length == 0) return;   // no pin -> normal certificate-chain validation applies

        ws.Options.RemoteCertificateValidationCallback = (_, cert, _, _) =>
            cert is not null && string.Equals(NormalizeThumbprint(cert.GetCertHashString()), pinned, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Strip everything that isn't a hex digit, so thumbprints copied from the Windows
    /// certificate dialog (spaces, colons, and its invisible left-to-right marks) still match.</summary>
    private static string NormalizeThumbprint(string? value)
        => string.IsNullOrWhiteSpace(value) ? "" : new string(value.Where(Uri.IsHexDigit).ToArray());

    /// <summary>Turn a connect exception into one sentence that names the actual fix. The full
    /// exception still goes to the log; this is what fits on a banner.</summary>
    private string Explain(Exception ex, Uri uri)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is AuthenticationException)
                return NormalizeThumbprint(_relayThumbprint).Length == 0
                    ? $"the console's HTTPS certificate isn't trusted by this PC. If it's self-signed, set 'Orchestrator:RelayCertThumbprint' to the thumbprint the console prints at startup."
                    : $"the console's certificate didn't match 'Orchestrator:RelayCertThumbprint'. Re-copy the thumbprint the console prints at startup.";
            if (e is SocketException)
                return _addressFromHint
                    ? "couldn't reach the console. Is it running on the same network, and is its port allowed through the firewall?"
                    : $"couldn't reach the console at {uri.Host}:{uri.Port}. Is it running, bound beyond localhost, and allowed through the firewall?";
        }
        if (ex.Message.Contains("401", StringComparison.Ordinal) || ex.Message.Contains("403", StringComparison.Ordinal))
            return string.IsNullOrEmpty(_proof)
                ? "this PC has no remote-control signing key, so the console refused it. Check the agent log for \"relay identity\"."
                : "the console rejected this session. Either it was restarted (it forgets pending sessions — start the session again), or it doesn't recognise this PC's signing key (after a reinstall, press \"Trust new key\" in the console).";
        return _addressFromHint ? ex.Message.Replace(uri.Host, "the console", StringComparison.OrdinalIgnoreCase) : ex.Message;
    }

    /// <summary>Reads input events from the relay and injects them on this machine, until the
    /// session ends. Anything unparseable is dropped — see RemoteInputEvent.TryParse. Whatever
    /// ends the loop, every key and button still held is released on the way out.</summary>
    private async Task ReceiveLoopAsync(ClientWebSocket ws, string sessionId, SessionBanner banner, CancellationTokenSource sessionCts)
    {
        var ct = sessionCts.Token;
        var buffer = new byte[4096];
        var message = new List<byte>(4096);   // reassembles a message split across frames
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await ws.ReceiveAsync(buffer.AsMemory(), ct);
                if (result.MessageType == WebSocketMessageType.Close) break;
                // Plain sessions carry text; encrypted ones carry only sealed binary messages.
                var expected = _cipher is null ? WebSocketMessageType.Text : WebSocketMessageType.Binary;
                if (result.MessageType != expected)
                {
                    message.Clear();   // the viewer never sends the other kind; ignore it entirely
                    continue;
                }

                message.AddRange(buffer.AsSpan(0, result.Count));
                if (!result.EndOfMessage)
                {
                    // Mouse/keyboard events are tiny; the one large message is a sent file (base64),
                    // so the cap is the file limit plus headroom for the JSON wrapper and (when the
                    // session is sealed) the cipher frame. Beyond that, something is misbehaving —
                    // drop it rather than let a peer grow this list without bound.
                    if (message.Count > MaxReceiveMessageBytes) message.Clear();
                    continue;
                }

                string text;
                if (_cipher is null)
                    text = System.Text.Encoding.UTF8.GetString(message.ToArray());
                else
                {
                    try
                    {
                        var (isText, payload) = _cipher.Open(message.ToArray());
                        if (!isText) { message.Clear(); continue; }   // input is always text
                        text = System.Text.Encoding.UTF8.GetString(payload);
                    }
                    catch (System.Security.Cryptography.CryptographicException)
                    {
                        // Altered, replayed or out of sequence: whatever is on the other end is not the
                        // console we were given the key for. Nothing from it is injected as input.
                        _log.LogWarning("remote-session {Id}: a message failed to decrypt; ending the session", sessionId);
                        SetEndReason("decrypt-failed");
                        SafeCancel(sessionCts);
                        break;
                    }
                    finally { message.Clear(); }
                }
                message.Clear();

                if (!RemoteInputEvent.TryParse(text, out var evt))
                {
                    _log.LogDebug("remote-session {Id}: ignoring unrecognized input message", sessionId);
                    continue;
                }
                if (evt.Kind == RemoteInputKind.End)
                {
                    _log.LogInformation("remote-session {Id}: operator ended the session", sessionId);
                    SetEndReason("operator");
                    SafeCancel(sessionCts);
                    break;
                }
                if (evt.Kind == RemoteInputKind.Renew)
                {
                    // Nothing renews itself. The operator asked, and the person at the machine
                    // sees the new end time appear on the banner.
                    if (GrantTime(sessionCts))
                    {
                        banner.SetState(ActiveBannerText(), SessionBanner.ColorActive);
                        _log.LogInformation("remote-session {Id}: extended to {Deadline:u} (grant {Used}/{Max})",
                            sessionId, Deadline, _grantsUsed, OrchestratorConfig.MaxSessionGrants);
                    }
                    else
                    {
                        _log.LogInformation("remote-session {Id}: renewal refused — already at the {Max}-grant ceiling",
                            sessionId, OrchestratorConfig.MaxSessionGrants);
                        Interlocked.Exchange(ref _deadlineChanged, 1);   // re-tell the viewer, which will hide its Renew button
                    }
                    continue;
                }
                if (evt.Kind == RemoteInputKind.PasteText)
                {
                    _input.SetClipboardAndPaste(evt.Text);
                    Interlocked.Increment(ref _injectedEvents);
                    continue;
                }
                if (evt.Kind == RemoteInputKind.ClipboardRequest)
                {
                    // Read here (off the socket), hand to the frame loop to actually send —
                    // see the comment on _clipboardResponsePending.
                    _clipboardResponseText = _input.GetClipboardText();
                    Interlocked.Exchange(ref _clipboardResponsePending, 1);
                    continue;
                }
                if (evt.Kind == RemoteInputKind.FilePut)
                {
                    // Drop the file into the signed-in user's "Orchestrator Transfers" folder and
                    // report back (saved path, or why not). The receive loop builds the reply; the
                    // frame loop sends it — same single-writer rule as the clipboard.
                    var (saved, err) = RemoteFileTransfer.SaveUpload(RemoteFileTransfer.ResolveDownloadRoot(), evt.FileName, evt.FileBytes);
                    _fileResponseJson = err is null
                        ? JsonSerializer.Serialize(new { t = "file-status", ok = true, message = "Saved to " + saved })
                        : JsonSerializer.Serialize(new { t = "file-status", ok = false, message = err });
                    Interlocked.Exchange(ref _fileResponsePending, 1);
                    continue;
                }
                if (evt.Kind == RemoteInputKind.FileGet)
                {
                    // Read the file the operator named by full path (size-capped) and hand the bytes
                    // back base64-encoded, or a one-line reason it couldn't.
                    var (fname, bytes, err) = RemoteFileTransfer.ReadForDownload(evt.FileName);
                    _fileResponseJson = err is null
                        ? JsonSerializer.Serialize(new { t = "file", name = fname, data = Convert.ToBase64String(bytes!) })
                        : JsonSerializer.Serialize(new { t = "file-status", ok = false, message = err });
                    Interlocked.Exchange(ref _fileResponsePending, 1);
                    continue;
                }
                _input.Inject(evt);
                Interlocked.Increment(ref _injectedEvents);
            }
        }
        catch (OperationCanceledException) { /* session ending */ }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "remote-session {Id}: receive loop ended", sessionId);
        }
        finally
        {
            // The session can end mid-gesture — banner clicked, relay dropped, hard timeout.
            // Anything still pressed has to be let go, or it stays stuck down on the desktop.
            _input.ReleaseAll();
        }
    }
}
