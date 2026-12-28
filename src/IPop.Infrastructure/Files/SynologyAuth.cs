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
        if (pause) await sessions.LoginJitterAsync(ct);

        // Sign-ins the NAS has not answered yet may all be refused, so they count too: a stored sign-in waits for
        // room, a typed-in one takes its place at once. The place is given back however the sign-in ends.
        using var place = kind switch
        {
            Kind.Stored => await sessions.Brake.WaitForPlaceAsync(key, ct),
            Kind.Interactive => sessions.Brake.TakePlace(key),
            _ => null,   // the service account signs in one at a time, on its own key
        };
        if (kind == Kind.Stored && place is null)
        {
            log.LogWarning("NAS sign-in not sent: server {Server}, no room within {Seconds} s, user {UserId}",
                server, NasLoginBrake.MaxWait.TotalSeconds, userId);
            if (userId is { } waited) sessions.RecordOutcome(waited, server, NasFailure.Unreachable, NasCause.Timeout);
            throw Unreachable(server, NasCause.Timeout);
        }
        if (pause || place is { Waited: true })
        {
            ThrowIfHeld(key, server, userId);   // another user's failure may have tripped it meanwhile
            if (sessions.TryGetUnreachable(server, DateTime.UtcNow, out var markCause, out _)) throw Unreachable(server, markCause);
        }

        try
        {
            var sid = await gateway.AuthAsync(server, username, password, ct);
            sessions.MarkReachable(server);
            if (userId is { } u) sessions.RecordOutcome(u, server, NasFailure.None);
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
            // does not change the site's status; server-wide facts (blocked, an HTTP error) still do.
            if (userId is { } u && (kind != Kind.Interactive || failure == NasFailure.IpBlocked || httpAnswer))
                sessions.RecordOutcome(u, server, failure, ex.Cause);
            if (httpAnswer) sessions.MarkUnreachable(server, DateTime.UtcNow, ex.Cause);
            else sessions.Brake.RecordFailure(key, failure, userId?.ToString() ?? "service");
            throw new SynoException(httpAnswer ? NasCause.Describe(ex.Cause)! : failure.Message(), ex.Code, failure: failure) { Cause = ex.Cause };
        }
        catch (Exception ex) when (IsTransport(ex, ct))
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
        if (userId is { } u) sessions.RecordOutcome(u, server, reason);
        throw new SynoException(reason.Message(), failure: reason);
    }

    public static SynoException Unreachable(string server, string? cause = null, bool noConnection = false) =>
        new($"The file server '{server}' is not reachable right now.", failure: NasFailure.Unreachable) { Cause = cause, NoConnection = noConnection };

    /// <summary>A transport failure (timeout, refused, TLS, HTTP), not the caller cancelling.</summary>
    public static bool IsTransport(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or TimeoutException
            or System.Net.Sockets.SocketException or IOException;
}
