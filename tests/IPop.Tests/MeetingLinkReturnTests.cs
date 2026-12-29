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

/// Meeting rooms 10, PR A2 (Platform-approved change to App.razor, Login.razor, ForceChangePassword.razor): a signed-out
/// person opening a meeting link signs in and comes back to it; the forced password change keeps it too. Only /calls
/// or /calls/... local paths ever come back (no open redirect), and no URL ever carries the passcode.
public class MeetingLinkReturnTests
{
    private sealed class Api(bool mustChange) : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.AbsolutePath;
            lock (Calls) Calls.Add(path);
            if (path is "/api/auth/refresh" or "/api/auth/login")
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

    private static List<string> Hold(BunitContext ctx)
    {
        var asked = new List<string>();
        ctx.Services.GetRequiredService<NavigationManager>().RegisterLocationChangingHandler(c =>
        {
            lock (asked) asked.Add(new Uri(new Uri("http://localhost/"), c.TargetLocation).PathAndQuery);
            c.PreventNavigation();
            return ValueTask.CompletedTask;
        });
        return asked;
    }

    /// Runs the Router guard for <paramref name="url"/> and returns where it asked to go. The redirect is held, so the
    /// Router then renders the page itself, which needs the whole shell: that render is not what these tests are about.
    private static List<string> GuardAt(BunitContext ctx, string url)
    {
        ctx.Services.GetRequiredService<BunitNavigationManager>().NavigateTo(url);
        var asked = Hold(ctx);
        try { ctx.Render<IPop.Web.App>(); }
        catch (Exception e) when (e is InvalidOperationException or NullReferenceException) { }
        var until = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < until) { lock (asked) if (asked.Count > 0) break; Thread.Sleep(20); }
        return asked;
    }

    [Theory]
    [InlineData("/calls/j/482193706", "/calls/j/482193706")]
    [InlineData("/calls?tab=scheduled&meeting=1&join=1", "/calls?tab=scheduled&meeting=1&join=1")]   // Join on an invitation, before signing in
    [InlineData("/calls/m/77777777-7777-4777-8777-777777777777", "/calls/m/77777777-7777-4777-8777-777777777777")]
    [InlineData("/calls", "/calls")]
    [InlineData("/calls?tab=rooms&join=kalosi", "/calls?tab=rooms&join=kalosi")]
    [InlineData("/CALLS/j/482193706", "/CALLS/j/482193706")]
    [InlineData("/callsxyz", null)]
    [InlineData("/callsxyz/j/1", null)]
    [InlineData("/notes", null)]
    [InlineData("//evil.example/calls", null)]
    [InlineData("/\\evil.example/calls", null)]
    [InlineData("https://evil.example/calls/j/482193706", null)]
    [InlineData("/calls/j/482193706#p=483920", null)]
    [InlineData("calls/j/482193706", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("/calls/j/482193706\t", null)]
    [InlineData("/calls?x=\n", null)]
    public void Only_local_calls_paths_come_back(string? url, string? expected) =>
        Assert.Equal(expected, IPop.Web.App.CallsReturn(url));

    /// The URL parser drops tab/CR/LF, so "/\t/evil.example" would be read as "//evil.example" (another site).
    [Theory]
    [InlineData("/\t/evil.example")]
    [InlineData("/\n/evil.example")]
    [InlineData("/\r/evil.example")]
    [InlineData("/\u0000/evil.example")]
    [InlineData("/sso/authorize?req=a\tb")]
    public void Control_characters_never_come_back(string url)
    {
        Assert.Null(IPop.Web.App.SafeReturn(url));
        Assert.Null(IPop.Web.App.CallsReturn(url));
    }

    [Theory]
    [InlineData("/sso/authorize?req=abc")]
    [InlineData("/notifier/connect?c=1")]
    [InlineData("/calls/j/482193706?x=1")]
    public void Real_return_paths_still_pass(string url) => Assert.Equal(url, IPop.Web.App.SafeReturn(url));

    /// After the query is decoded: %09 %0A %0D in returnUrl never send the signed-in user anywhere but the Dashboard.
    [Theory]
    [InlineData("%2F%09%2Fevil.example")]
    [InlineData("%2F%0A%2Fevil.example")]
    [InlineData("%2F%0D%2Fevil.example")]
    public void Login_with_a_control_character_return_goes_to_the_dashboard(string encoded)
    {
        using var ctx = Ctx(new Api(false), storedRefresh: null);
        ctx.Services.GetRequiredService<BunitNavigationManager>().NavigateTo("/login?returnUrl=" + encoded);
        var asked = Hold(ctx);
        var cut = ctx.Render<Login>();
        cut.Find("#nik").Change("20140312");
        cut.Find("#pwd").Change("1234");
        cut.Find("form").Submit();
        cut.WaitForAssertion(() => Assert.Contains("/dashboard", asked));
        Assert.DoesNotContain(asked, a => a.Contains("evil"));
    }

    [Theory]
    [InlineData("/calls/j/482193706", "/login?returnUrl=%2Fcalls%2Fj%2F482193706")]
    [InlineData("/calls?tab=rooms&join=kalosi", "/login?returnUrl=%2Fcalls%3Ftab%3Drooms%26join%3Dkalosi")]
    [InlineData("/callsxyz", "/login")]
    [InlineData("/notes", "/login")]
    public void Signed_out_meeting_link_goes_to_login_and_names_the_way_back(string url, string expected)
    {
        using var ctx = Ctx(new Api(false), storedRefresh: null);
        var asked = GuardAt(ctx, url);
        Assert.Contains(expected, asked);
        Assert.DoesNotContain(asked, a => a.Contains("483920") || a.Contains("%23"));
    }

    [Fact]
    public void Sign_in_with_iPop_return_is_unchanged()
    {
        using var ctx = Ctx(new Api(false), storedRefresh: null);
        Assert.Contains("/login?returnUrl=%2Fsso%2Fauthorize%3Freq%3Dabc", GuardAt(ctx, "/sso/authorize?req=abc"));
    }

    [Theory]
    [InlineData("/calls/j/482193706", "/set-password?returnUrl=%2Fcalls%2Fj%2F482193706")]
    [InlineData("/dashboard", "/set-password")]
    public void Default_password_still_goes_to_set_password_and_a_meeting_link_comes_along(string url, string expected)
    {
        using var ctx = Ctx(new Api(true), storedRefresh: "stored-refresh");
        Assert.Contains(expected, GuardAt(ctx, url));
    }

    [Theory]
    [InlineData("/calls/j/482193706", "/set-password?returnUrl=%2Fcalls%2Fj%2F482193706")]
    [InlineData("https://evil.example/calls", "/set-password")]
    [InlineData("/sso/authorize?req=abc", "/set-password")]
    public void Login_with_the_default_password_keeps_only_a_calls_link(string returnUrl, string expected)
    {
        using var ctx = Ctx(new Api(true), storedRefresh: null);
        ctx.Services.GetRequiredService<BunitNavigationManager>().NavigateTo("/login?returnUrl=" + Uri.EscapeDataString(returnUrl));
        var asked = Hold(ctx);
        var cut = ctx.Render<Login>();
        cut.Find("#nik").Change("20140312");
        cut.Find("#pwd").Change("1234");
        cut.Find("form").Submit();
        cut.WaitForAssertion(() => Assert.Contains(expected, asked));
    }

    [Theory]
    [InlineData("/calls/j/482193706", "/login?changed=1&returnUrl=%2Fcalls%2Fj%2F482193706")]
    [InlineData("//evil.example/calls", "/login?changed=1")]
    [InlineData("/notes", "/login?changed=1")]
    public void After_the_new_password_the_sign_in_page_still_knows_the_meeting_link(string returnUrl, string expected)
    {
        using var ctx = Ctx(new Api(true), storedRefresh: null);
        ctx.Services.GetRequiredService<BunitNavigationManager>().NavigateTo("/set-password?returnUrl=" + Uri.EscapeDataString(returnUrl));
        var nav = ctx.Services.GetRequiredService<BunitNavigationManager>();
        var cut = ctx.Render<ForceChangePassword>();
        cut.Find("#np").Input("NewPass123");
        cut.Find("#cp").Input("NewPass123");
        cut.Find("form").Submit();
        cut.WaitForAssertion(() => Assert.Equal(expected, new Uri(nav.Uri).PathAndQuery));
    }
}
