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
        // The brake answers for a paused NAS without touching it (BIGIS #55 C). The service account has its
        // own brake key, so user failures never stop chat attachments.
        var key = NasLoginBrake.KeyFor(server, kind == Kind.Service);
        ThrowIfHeld(key, server, userId);
        if (kind == Kind.Stored)
        {
            await sessions.LoginJitterAsync(ct);
            ThrowIfHeld(key, server, userId);   // another user's failure may have tripped it meanwhile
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
            log.LogWarning("NAS sign-in refused: server {Server}, DSM code {DsmCode}, cause {Failure}, user {UserId}, kind {Kind}",
                server, ex.Code, failure, userId, kind);
            // A typo in the sign-in dialog says nothing about the stored password or the live session, so it
            // does not change the site's status; server-wide facts (blocked) still do.
            if (userId is { } u && (kind != Kind.Interactive || failure == NasFailure.IpBlocked))
                sessions.RecordOutcome(u, server, failure);
            sessions.Brake.RecordFailure(key, failure, userId?.ToString() ?? "service");
            throw new SynoException(failure.Message(), ex.Code, failure: failure);
        }
        catch (Exception ex) when (IsTransport(ex, ct))
        {
            // The NAS did not answer at all (not a refused password): remember it briefly so the next
            // requests fail at once, and report a NAS error (502) rather than a 500.
            log.LogWarning("NAS sign-in got no answer: server {Server}, error {Error}, user {UserId}, kind {Kind}",
                server, ex.GetType().Name, userId, kind);
            sessions.MarkUnreachable(server, DateTime.UtcNow);
            if (userId is { } u) sessions.RecordOutcome(u, server, NasFailure.Unreachable);
            throw Unreachable(server);
        }
    }

    /// <summary>Wraps a call that already holds a sid: a timeout or transport error becomes a structured
    /// <see cref="NasFailure.Unreachable"/> (502) instead of an unhandled 500 (B6).</summary>
    public static async Task<T> GuardAsync<T>(string server, Func<Task<T>> call, CancellationToken ct)
    {
        try { return await call(); }
        catch (Exception ex) when (IsTransport(ex, ct)) { throw Unreachable(server); }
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

    public static SynoException Unreachable(string server) =>
        new($"The file server '{server}' is not reachable right now.", failure: NasFailure.Unreachable);

    /// <summary>A transport failure (timeout, refused, TLS, HTTP), not the caller cancelling.</summary>
    public static bool IsTransport(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or TimeoutException
            or System.Net.Sockets.SocketException or IOException;
}
