using IPop.Application.Auth;
using IPop.Infrastructure.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IPop.Tests;

/// "Suddenly signed out": a refresh whose answer never arrived (proxy 502 / pod restart after the commit, a
/// laptop dropping Wi-Fi), or a second tab / duplicated tab holding the same token, presented the token the
/// server had just rotated away. That came back 401 and the client ended the session.
public class AuthRefreshGraceTests
{
    private static readonly Argon2PasswordHasher Hasher = new();
    private static readonly JwtTokenService Tokens = new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:Key"] = new string('k', 64) }).Build());

    private static AuthWorkflow Wf(TestDb t) => new(t.Verify(), Hasher, Tokens);

    private static async Task<(LoginResponse Login, RefreshResponse Rotated)> SignInAndRotate(TestDb t)
    {
        t.AddUser("20140312");
        var login = (await Wf(t).LoginAsync(new LoginRequest("20140312", "1234", "dev"), null, default)).Item1!;
        var rotated = (await Wf(t).RefreshAsync(new RefreshRequest(login.RefreshToken), null, default)).Item1!;
        return (login, rotated);
    }

    [Fact]
    public async Task Token_rotated_moments_ago_is_accepted_again_and_both_holders_stay_signed_in()
    {
        using var t = new TestDb();
        var (login, rotated) = await SignInAndRotate(t);

        var again = await Wf(t).RefreshAsync(new RefreshRequest(login.RefreshToken), null, default);
        Assert.Equal(200, again.Item3);

        // Whoever received the first answer keeps working too, in the same session family.
        Assert.Equal(200, (await Wf(t).RefreshAsync(new RefreshRequest(rotated.RefreshToken), null, default)).Item3);
        Assert.Equal(200, (await Wf(t).RefreshAsync(new RefreshRequest(again.Item1!.RefreshToken), null, default)).Item3);
        Assert.Single(await t.Verify().AuthSessions.Select(s => s.FamilyId).Distinct().ToListAsync());
    }

    [Fact]
    public async Task Token_rotated_longer_ago_than_the_grace_window_is_refused()
    {
        using var t = new TestDb();
        var (login, _) = await SignInAndRotate(t);
        var hash = Tokens.HashRefreshToken(login.RefreshToken);
        var past = DateTime.UtcNow - AuthWorkflow.RotationGrace - TimeSpan.FromSeconds(5);
        await t.Verify().AuthSessions.Where(s => s.RefreshTokenHash == hash)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, past));

        Assert.Equal(401, (await Wf(t).RefreshAsync(new RefreshRequest(login.RefreshToken), null, default)).Item3);
    }

    [Fact]
    public async Task Signing_out_ends_the_session_even_for_a_token_rotated_moments_ago()
    {
        using var t = new TestDb();
        var (login, rotated) = await SignInAndRotate(t);
        await Wf(t).LogoutAsync(new LogoutRequest(rotated.RefreshToken), default);

        Assert.Equal(401, (await Wf(t).RefreshAsync(new RefreshRequest(login.RefreshToken), null, default)).Item3);
    }

    [Fact]
    public async Task Password_change_ends_the_session_even_for_a_token_rotated_moments_ago()
    {
        using var t = new TestDb();
        var (login, _) = await SignInAndRotate(t);
        Assert.Equal(200, (await Wf(t).ChangePasswordAsync("20140312", new ChangePasswordRequest("MySecure9", "MySecure9"), null, default)).Item2);

        Assert.Equal(401, (await Wf(t).RefreshAsync(new RefreshRequest(login.RefreshToken), null, default)).Item3);
    }
}
