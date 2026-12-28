using IPop.Application.Files;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Files;

/// <summary>
/// Every DSM sign-in iPop makes goes through here (BIGIS #55): it maps the DSM error code to a
/// <see cref="NasFailure"/>, logs each refusal (server, DSM code, user id; never the account name or
/// password) and turns "no answer" into <see cref="NasFailure.Unreachable"/> instead of a 500.
/// </summary>
public sealed class SynologyAuth(ISynologyGateway gateway, SynologySessionCache sessions, ILogger log)
{
    /// <summary>Who the sign-in is for: an interactive check, a stored credential, or the service account.</summary>
    public enum Kind { Interactive, Stored, Service }

    public async Task<string> LoginAsync(string server, string username, string password, Guid? userId, Kind kind, CancellationToken ct)
    {
        if (kind != Kind.Stored) return await LoginAsync(server, username, password, userId, kind, pause: false, ct);
        var rush = sessions.BeginStoredSignIn(server);
        try { return await LoginAsync(server, username, password, userId, kind, pause: rush, ct); }
        finally { sessions.EndStoredSignIn(server); }
    }

    private async Task<string> LoginAsync(string server, string username, string password, Guid? userId, Kind kind, bool pause, CancellationToken ct)
    {
        // The brake answers for a paused NAS without touching it (BIGIS #55 C). The service account has its
        // own brake key, so user failures never stop chat attachments.
        var key = NasLoginBrake.KeyFor(server, kind == Kind.Service);
        ThrowIfHeld(key, server, userId);
        // The same sign-in may still be on its way for someone who stopped waiting: wait for that answer, don't ask twice.
        if (kind != Kind.Interactive && sessions.TryJoinSignInUnderWay(userId, key, username, password, out var running))
            return await running.WaitAsync(ct);
        // The NAS refused exactly this password when nobody was waiting any more: say so now instead of sending it again.
        if (kind == Kind.Stored && userId is { } known && sessions.WasRefused(known, server, username, password, out var refusal))
            throw new SynoException(NasFailures.FromAuthCode(refusal).Message(), refusal, authFailure: true);
        if (kind == Kind.Stored && userId is { } again && sessions.QueueWasFull(again, server))
            throw Unreachable(server, NasCause.Timeout);
        if (pause) await sessions.LoginJitterAsync(ct);

        // Sign-ins the NAS has not answered yet may all be refused, so they count too: a stored sign-in waits for
        // room, a typed-in one takes its place at once. The place is given back however the sign-in ends.
        var place = kind switch
        {
            Kind.Stored => await sessions.Brake.WaitForPlaceAsync(key, ct),
            Kind.Interactive => sessions.Brake.TakePlace(key),
            _ => null,   // the service account signs in one at a time, on its own key
        };
        if (kind == Kind.Stored && place is null)
        {
            log.LogWarning("NAS sign-in not sent: server {Server}, no room within {Seconds} s, user {UserId}",
                server, NasLoginBrake.MaxWait.TotalSeconds, userId);
            if (userId is { } waited)
            {
                sessions.RecordOutcome(waited, server, NasFailure.Unreachable, NasCause.Timeout);
                sessions.RecordQueueFull(waited, server);
            }
            throw Unreachable(server, NasCause.Timeout);
        }

        Task<string> sending;
        try
        {
            if (pause || place is { Waited: true })
            {
                ThrowIfHeld(key, server, userId);   // another user's failure may have tripped it meanwhile
                if (sessions.TryGetUnreachable(server, DateTime.UtcNow, out var markCause, out _)) throw Unreachable(server, markCause);
            }
            if (kind == Kind.Stored && sessions.Brake.IsFull(key)) throw Held(server, userId, NasFailure.Held);
            ct.ThrowIfCancellationRequested();
            sending = SendAsync(place, key, server, username, password, userId, kind);
        }
        catch { place?.Dispose(); throw; }

        var signIn = new NasSignIn(sending, sid => { if (kind != Kind.Service) Close(server, sid, userId); });
        if (kind != Kind.Interactive) sessions.RememberSignInUnderWay(userId, key, username, password, signIn);
        // Nobody may be left to see a late refusal; it is logged and counted all the same.
        _ = sending.ContinueWith(t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return await signIn.WaitAsync(ct);
    }

    /// <summary>
    /// Asks the NAS and takes in its answer. Once sent, DSM counts the password whether or not anyone still waits, so
    /// this never stops for a caller who left: it ends with the answer or the gateway's own 20 s limit, and keeps its
    /// place until then.
    /// </summary>
    private async Task<string> SendAsync(NasLoginBrake.Place? place, string key, string server, string username, string password, Guid? userId, Kind kind)
    {
        using var _ = place;
        try
        {
            var sid = await gateway.AuthAsync(server, username, password, CancellationToken.None);
            sessions.MarkReachable(server);
            if (userId is { } u)
            {
                sessions.RecordOutcome(u, server, NasFailure.None);
                sessions.ForgetRefused(u, server);
            }
            return sid;
        }
        catch (SynoException ex)
        {
            var failure = ex.Failure == NasFailure.None ? NasFailure.Other : ex.Failure;
            // The NAS (or a proxy/firewall in front of it) answered with an HTTP error: DSM never saw a password,
            // so it is not a refusal for the brake, but it still pauses the site briefly like any dead end (audit C-1).
            var httpAnswer = NasCause.IsHttp(ex.Cause);
            log.LogWarning("NAS sign-in refused: server {Server}, DSM code {DsmCode}, cause {Failure}, detail {Cause}, user {UserId}, kind {Kind}",
                server, ex.Code, failure, ex.Cause, userId, kind);
            // A typo in the sign-in dialog says nothing about the stored password or the live session, so it
            // does not change the site's status; server-wide facts (blocked, an HTTP error) still do. The same goes for
            // a stored password that was replaced meanwhile: a live session now means a newer sign-in was accepted.
            if (userId is { } u && (kind == Kind.Stored && !sessions.TryGet(u, server, out var _) || failure == NasFailure.IpBlocked || httpAnswer))
                sessions.RecordOutcome(u, server, failure, ex.Cause);
            if (kind == Kind.Stored && failure.InvalidatesCredential() && ex.Code is { } code && userId is { } owner)
                sessions.RememberRefused(owner, server, username, password, code);
            if (httpAnswer) sessions.MarkUnreachable(server, DateTime.UtcNow, ex.Cause);
            else sessions.Brake.RecordFailure(key, failure, userId?.ToString() ?? "service");
            throw new SynoException(httpAnswer ? NasCause.Describe(ex.Cause)! : failure.Message(), ex.Code, failure: failure) { Cause = ex.Cause };
        }
        catch (Exception ex) when (IsTransport(ex, CancellationToken.None))
        {
            // The NAS did not answer at all (not a refused password): remember it briefly so the next
            // requests fail at once, and report a NAS error (502) rather than a 500.
            var cause = NasCause.From(ex);
            log.LogWarning("NAS sign-in got no answer: server {Server}, error {Error}, cause {Cause}, user {UserId}, kind {Kind}",
                server, ex.GetType().Name, cause, userId, kind);
            sessions.MarkUnreachable(server, DateTime.UtcNow, cause, NasCause.IsNoConnection(ex));
            if (userId is { } u) sessions.RecordOutcome(u, server, NasFailure.Unreachable, cause);
            throw Unreachable(server, cause);
        }
    }

    /// <summary>
    /// Signs out a personal session iPop does not use, so it does not stay open on the NAS. Nobody waits for it; when the
    /// NAS does not answer, DSM ends the session itself in time.
    /// </summary>
    public void Close(string server, string sid, Guid? userId) => _ = CloseAsync(server, sid, userId);

    private async Task CloseAsync(string server, string sid, Guid? userId)
    {
        if (userId is { } u && sessions.TryGet(u, server, out var live) && live == sid) return;
        try { await gateway.LogoutAsync(server, sid, CancellationToken.None); }
        catch (Exception ex)
        {
            log.LogInformation("NAS session not closed: server {Server}, error {Error}, user {UserId}", server, ex.GetType().Name, userId);
        }
    }

    /// <summary>Wraps a call that already holds a sid: a timeout or transport error becomes a structured
    /// <see cref="NasFailure.Unreachable"/> (502) instead of an unhandled 500 (B6).</summary>
    public static async Task<T> GuardAsync<T>(string server, Func<Task<T>> call, CancellationToken ct)
    {
        try { return await call(); }
        catch (Exception ex) when (IsTransport(ex, ct)) { throw Unreachable(server, NasCause.From(ex), NasCause.IsNoConnection(ex)); }
    }

    private void ThrowIfHeld(string key, string server, Guid? userId)
    {
        if (!sessions.Brake.IsHeld(key, out var reason, out _))
        {
            if (!sessions.Brake.IsActorHeld(key, userId?.ToString() ?? "service")) return;
            reason = NasFailure.Held;   // only this user is paused on this NAS
        }
        throw Held(server, userId, reason);
    }

    private SynoException Held(string server, Guid? userId, NasFailure reason)
    {
        if (userId is { } u) sessions.RecordOutcome(u, server, reason);
        return new SynoException(reason.Message(), failure: reason);
    }

    public static SynoException Unreachable(string server, string? cause = null, bool noConnection = false) =>
        new($"The file server '{server}' is not reachable right now.", failure: NasFailure.Unreachable) { Cause = cause, NoConnection = noConnection };

    /// <summary>A transport failure (timeout, refused, TLS, HTTP), not the caller cancelling.</summary>
    public static bool IsTransport(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or TimeoutException
            or System.Net.Sockets.SocketException or IOException;
}
