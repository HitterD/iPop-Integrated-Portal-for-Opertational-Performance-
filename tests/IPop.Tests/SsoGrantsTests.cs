using IPop.Infrastructure.Auth;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;
using Xunit;

namespace IPop.Tests;

/// An admin password reset also ends the user's "Sign in with iPop" (iDesk) tokens and authorizations.
public class SsoGrantsTests
{
    private static OpenIddictEntityFrameworkCoreToken Token(Guid user, string status) =>
        new() { Id = Guid.NewGuid().ToString(), Subject = user.ToString(), Status = status, Type = "refresh_token", ConcurrencyToken = "c0" };

    private static OpenIddictEntityFrameworkCoreAuthorization Authorization(Guid user, string status) =>
        new() { Id = Guid.NewGuid().ToString(), Subject = user.ToString(), Status = status, Type = "permanent", ConcurrencyToken = "c0" };

    [Fact]
    public async Task Revokes_only_the_users_live_tokens_and_authorizations()
    {
        using var t = new TestDb();
        var user = t.AddUser("20140312");
        var other = t.AddUser("20080115");
        t.Db.Set<OpenIddictEntityFrameworkCoreToken>().AddRange(
            Token(user.Id, "valid"), Token(user.Id, "inactive"), Token(user.Id, "redeemed"), Token(other.Id, "valid"));
        t.Db.Set<OpenIddictEntityFrameworkCoreAuthorization>().AddRange(
            Authorization(user.Id, "valid"), Authorization(other.Id, "valid"));
        await t.Db.SaveChangesAsync();

        var (tokens, authorizations) = await SsoGrants.RevokeForUserAsync(t.Verify(), user.Id, default);

        Assert.Equal(2, tokens);
        Assert.Equal(1, authorizations);
        var db = t.Verify();
        var mine = await db.Set<OpenIddictEntityFrameworkCoreToken>().Where(x => x.Subject == user.Id.ToString()).ToListAsync();
        Assert.Equal(2, mine.Count(x => x.Status == "revoked"));
        Assert.All(mine.Where(x => x.Status == "revoked"), x => Assert.NotEqual("c0", x.ConcurrencyToken));
        Assert.Contains(mine, x => x.Status == "redeemed");   // already spent: left as it was
        Assert.Equal("valid", (await db.Set<OpenIddictEntityFrameworkCoreToken>().SingleAsync(x => x.Subject == other.Id.ToString())).Status);
        Assert.Equal("revoked", (await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().SingleAsync(x => x.Subject == user.Id.ToString())).Status);
        Assert.Equal("valid", (await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().SingleAsync(x => x.Subject == other.Id.ToString())).Status);
    }

    [Fact]
    public void Admin_password_reset_revokes_sessions_and_sso_grants()
    {
        var src = File.ReadAllText(Path.Combine(NotifierLinkTests.RepoRoot(), "src", "IPop.Api", "Endpoints", "AdminEndpoints.cs"));
        var start = src.IndexOf("\"/{nik}/reset-password\"", StringComparison.Ordinal);
        Assert.True(start > 0);
        var block = src[start..src.IndexOf("return Results.Ok();", start, StringComparison.Ordinal)];
        Assert.Contains("RevokeSessions(db, user.Id", block);
        Assert.Contains("SsoGrants.RevokeForUserAsync(db, user.Id", block);
    }
}
