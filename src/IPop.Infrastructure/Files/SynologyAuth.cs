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
            if (userId is { } u) sessions.RecordOutcome(u, server, failure);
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

    public static SynoException Unreachable(string server) =>
        new($"The file server '{server}' is not reachable right now.", failure: NasFailure.Unreachable);

    /// <summary>A transport failure (timeout, refused, TLS, HTTP), not the caller cancelling.</summary>
    public static bool IsTransport(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or TimeoutException
            or System.Net.Sockets.SocketException or IOException;
}
