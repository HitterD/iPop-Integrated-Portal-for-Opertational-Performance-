using IPop.Application.Files;

namespace IPop.Infrastructure.Files;

/// <summary>
/// Works out one site's <see cref="SiteStatus"/> from what this API process actually saw: the brake, the
/// unreachable mark, the user's last sign-in/call outcome and a live session. The stored credential row
/// only says whether the user signed in at all, or whose password was refused (BIGIS #55 F, B11).
/// </summary>
public static class NasSiteStatus
{
    public static SiteStatus Compute(string server, bool hasCredential, bool isInvalid, string? username,
        Guid userId, SynologySessionCache cache)
    {
        if (!hasCredential) return Make(server, NasFailure.NoCredential, null, null);
        if (isInvalid) return Make(server, NasFailure.BadCredentials, username, null);
        if (cache.Brake.IsHeld(server, out var reason, out _)) return Make(server, reason, username, null);
        if (cache.Brake.IsActorHeld(server, userId.ToString())) return Make(server, NasFailure.Held, username, null);

        var known = cache.TryGetOutcome(userId, server, out var outcome, out var at, out var cause);
        // "Blocked"/"paused" last only as long as the brake hold: once it ends, they are no longer true.
        if (known && outcome is NasFailure.IpBlocked or NasFailure.Held) known = false;
        if (known && outcome != NasFailure.None) return Make(server, outcome, username, at, cause);
        // Another user's failure in the last 30 s marks the NAS for everyone (a retry would only wait for the
        // connect timeout again). It is shown with the time iPop checked, so it is not passed off as this user's
        // own fresh check.
        if (cache.TryGetUnreachable(server, DateTime.UtcNow, out var markCause, out var markedAt))
            return Make(server, NasCause.IsHttp(markCause) ? NasFailure.Other : NasFailure.Unreachable, username, markedAt, markCause);
        if (known || cache.TryGet(userId, server, out _)) return Make(server, NasFailure.None, username, known ? at : null);
        return new SiteStatus(server, SiteStates.Unchecked, username, null, null);
    }

    private static SiteStatus Make(string server, NasFailure f, string? username, DateTime? at, string? cause = null) =>
        new(server, SiteStates.FromFailure(f), username, f == NasFailure.None ? null : f.Message(), at, f == NasFailure.None ? null : cause);
}
