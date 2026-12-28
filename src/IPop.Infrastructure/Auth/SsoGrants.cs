using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace IPop.Infrastructure.Auth;

/// "Sign in with iPop" (OpenIddict) grants a user holds in other apps (iDesk): their tokens and the
/// authorizations behind them. Revoking both ends every SSO session and refresh, the way an admin password
/// reset already ends every iPop session.
public static class SsoGrants
{
    public static async Task<(int Tokens, int Authorizations)> RevokeForUserAsync(IPopDbContext db, Guid userId, CancellationToken ct)
    {
        var subject = userId.ToString();
        // A fresh concurrency stamp so an OpenIddict manager holding the old row cannot write it back as valid.
        var stamp = Guid.NewGuid().ToString();
        var tokens = await db.Set<OpenIddictEntityFrameworkCoreToken>()
            .Where(t => t.Subject == subject && (t.Status == Statuses.Valid || t.Status == Statuses.Inactive))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, Statuses.Revoked).SetProperty(t => t.ConcurrencyToken, stamp), ct);
        var authorizations = await db.Set<OpenIddictEntityFrameworkCoreAuthorization>()
            .Where(a => a.Subject == subject && a.Status == Statuses.Valid)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, Statuses.Revoked).SetProperty(a => a.ConcurrencyToken, stamp), ct);
        return (tokens, authorizations);
    }
}
