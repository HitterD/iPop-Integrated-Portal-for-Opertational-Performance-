using System.Net;
using System.Net.Http.Json;
using Bunit;
using Bunit.TestDoubles;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Behaviour behind the prod report of 2026-12-17 (PR #66): a browser that still holds a session opened the reset
/// email's link, the Router guard restored that session and sent the page to /dashboard, so the form never showed.
public class PasswordResetGuardTests
{
    /// Stands in for the API: refresh accepts the stored token, reset succeeds, every call is recorded.
    private sealed class Api(bool mustChange = false) : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.AbsolutePath;
            lock (Calls) Calls.Add(path);
            if (path == "/api/auth/refresh")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        accessToken = "access-1", refreshToken = "refresh-2",
                        accessTokenExpiresAt = DateTime.UtcNow.AddMinutes(15), mustChangePassword = mustChange,
                    }),
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { }) });
        }
    }

    /// Port 9 (discard) on loopback: the presence hub the restored session starts fails at once, never leaves the PC.
    private static BunitContext Ctx(Api api, string? storedRefresh)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.Setup<string?>("localStorage.getItem", "ipop.refresh").SetResult(storedRefresh);
        ctx.JSInterop.Setup<string?>("sessionStorage.getItem", "ipop.refresh").SetResult(null);
        ctx.Services.AddSingleton(new AuthState(new HttpClient(api) { BaseAddress = new("http://127.0.0.1:9/") }, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(new OverlayStack());
        var phone = new PhoneState(ctx.JSInterop.JSRuntime);
        phone.OnPhoneChanged(false);
        ctx.Services.AddSingleton(phone);
        return ctx;
    }

    /// Records where the guard sends the page without rendering the target (Dashboard needs the whole shell).
    private static List<string> HoldNavigation(BunitContext ctx)
    {
        var asked = new List<string>();
        var nav = ctx.Services.GetRequiredService<NavigationManager>();
        nav.RegisterLocationChangingHandler(c =>
        {
            lock (asked) asked.Add(new Uri(new Uri("http://localhost/"), c.TargetLocation).PathAndQuery);
            c.PreventNavigation();
            return ValueTask.CompletedTask;
        });
        return asked;
    }

    /// Opens the URL first, then holds every redirect the guard asks for while App renders.
    private static (IRenderedComponent<IPop.Web.App> Cut, List<string> Asked) RenderAppAt(BunitContext ctx, string url)
    {
        ctx.Services.GetRequiredService<BunitNavigationManager>().NavigateTo(url);
        var asked = HoldNavigation(ctx);
        return (ctx.Render<IPop.Web.App>(), asked);
    }

    [Fact]
    public void Signed_in_browser_opening_the_reset_link_gets_the_form_not_the_dashboard()
    {
        var api = new Api();
        using var ctx = Ctx(api, storedRefresh: "stored-refresh");
        var (cut, asked) = RenderAppAt(ctx, "/reset-password?token=abc");

        cut.WaitForAssertion(() => Assert.Contains("Choose a new password", cut.Markup));
        Assert.True(ctx.Services.GetRequiredService<AuthState>().IsAuthenticated);
        Assert.Contains("/api/auth/refresh", api.Calls);
        Assert.Single(cut.FindAll("#np"));
        Assert.Single(cut.FindAll("#cp"));
        Assert.DoesNotContain(asked, u => u.StartsWith("/dashboard") || u.StartsWith("/set-password"));
    }

    [Fact]
    public void Reset_link_is_not_sent_to_set_password_while_the_default_password_is_still_set()
    {
        using var ctx = Ctx(new Api(mustChange: true), storedRefresh: "stored-refresh");
        var (cut, asked) = RenderAppAt(ctx, "/reset-password?token=abc");

        cut.WaitForAssertion(() => Assert.Contains("Choose a new password", cut.Markup));
        Assert.DoesNotContain(asked, u => u.StartsWith("/set-password") || u.StartsWith("/dashboard"));
    }

    [Theory]
    [InlineData("/reset-password")]
    [InlineData("/forgot-password")]
    [InlineData("/login")]
    public void Signed_in_browser_on_an_auth_page_without_a_token_still_goes_to_the_dashboard(string url)
    {
        using var ctx = Ctx(new Api(), storedRefresh: "stored-refresh");
        var (cut, asked) = RenderAppAt(ctx, url);

        cut.WaitForAssertion(() => Assert.Contains("/dashboard", asked), TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void Signed_out_browser_opens_the_reset_link_without_any_redirect()
    {
        var api = new Api();
        using var ctx = Ctx(api, storedRefresh: null);
        var (cut, asked) = RenderAppAt(ctx, "/reset-password?token=abc");

        cut.WaitForAssertion(() => Assert.Contains("Choose a new password", cut.Markup));
        Assert.Empty(asked);
        Assert.DoesNotContain("/api/auth/refresh", api.Calls);
    }

    [Fact]
    public void Successful_reset_signs_this_browser_out_too()
    {
        var api = new Api();
        using var ctx = Ctx(api, storedRefresh: "stored-refresh");
        ctx.Services.GetRequiredService<BunitNavigationManager>().NavigateTo("/reset-password?token=abc");
        var cut = ctx.Render<ResetPassword>();

        cut.Find("#np").Input("NewPass123");
        cut.Find("#cp").Input("NewPass123");
        cut.Find("form").Submit();

        cut.WaitForAssertion(() => Assert.Contains("Password updated", cut.Markup));
        // SignOutAsync runs after "done" is set: wait for it rather than racing it. The stored refresh token goes to
        // /api/auth/logout and is removed from both storages.
        cut.WaitForAssertion(() =>
        {
            lock (api.Calls)
            {
                Assert.Contains("/api/auth/reset-password", api.Calls);
                Assert.Contains("/api/auth/logout", api.Calls);
            }
            Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "localStorage.removeItem" && i.Arguments.Contains("ipop.refresh"));
            Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "sessionStorage.removeItem" && i.Arguments.Contains("ipop.refresh"));
        });
    }

    [Fact]
    public void Refused_token_shows_the_error_and_does_not_sign_out()
    {
        var api = new FailingReset();
        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(new AuthState(new HttpClient(api) { BaseAddress = new("http://127.0.0.1:9/") }, ctx.JSInterop.JSRuntime));
        ctx.Services.GetRequiredService<BunitNavigationManager>().NavigateTo("/reset-password?token=old");
        var cut = ctx.Render<ResetPassword>();

        cut.Find("#np").Input("NewPass123");
        cut.Find("#cp").Input("NewPass123");
        cut.Find("form").Submit();

        cut.WaitForAssertion(() => Assert.Contains("replaced by a newer email", cut.Markup));
        Assert.DoesNotContain("/api/auth/logout", api.Calls);
        Assert.DoesNotContain(ctx.JSInterop.Invocations, i => i.Identifier == "localStorage.removeItem");
    }

    private sealed class FailingReset : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            lock (Calls) Calls.Add(r.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = JsonContent.Create(new
                {
                    code = "invalid_token",
                    message = "This reset link has expired, was already used, or was replaced by a newer email. Request a new link and use the newest email.",
                }),
            });
        }
    }
}
