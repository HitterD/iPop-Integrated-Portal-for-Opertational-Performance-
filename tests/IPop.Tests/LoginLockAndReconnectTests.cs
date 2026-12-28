using System.Net;
using System.Net.Http.Json;
using Bunit;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

[Collection(nameof(RefreshRetryDelaysCollection))]
public class LoginLockAndReconnectTests
{
    private sealed class Api(HttpStatusCode login, HttpStatusCode refresh) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => Task.FromResult(
            r.RequestUri!.AbsolutePath switch
            {
                "/api/auth/login" => new HttpResponseMessage(login) { Content = JsonContent.Create(new { code = "locked",
                    message = "This account is temporarily locked after too many wrong passwords. Try again in 14 minutes." }) },
                "/api/auth/refresh" => new HttpResponseMessage(refresh),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
    }

    private static BunitContext Ctx(HttpStatusCode login, HttpStatusCode refresh, string? stored)
    {
        var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.Setup<string>("ipop.fingerprint").SetResult("Chrome|Win32|desktop|en");
        ctx.JSInterop.Setup<string?>("localStorage.getItem", _ => true).SetResult(stored);
        var phone = new PhoneState(ctx.JSInterop.JSRuntime); phone.OnPhoneChanged(false); ctx.Services.AddSingleton(phone);
        ctx.Services.AddSingleton(new AuthState(new HttpClient(new Api(login, refresh)) { BaseAddress = new("http://localhost/") }, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(new OverlayStack());
        return ctx;
    }

    [Fact]
    public void Locked_answer_shows_the_reason_and_leaves_the_form_usable()
    {
        // The form used to latch disabled until a reload, long after the 15-minute lock had ended.
        using var ctx = Ctx((HttpStatusCode)423, HttpStatusCode.Unauthorized, stored: null);
        var cut = ctx.Render<Login>();
        cut.Find("#nik").Change("20140312");
        cut.Find("#pwd").Change("Secret123");
        cut.Find("form").Submit();

        cut.WaitForAssertion(() => Assert.Contains("temporarily locked", cut.Markup));
        Assert.False(cut.Find("#nik").HasAttribute("disabled"));
        Assert.False(cut.Find("button[type=submit]").HasAttribute("disabled"));
    }

    [Fact]
    public void Stored_session_with_the_API_unreachable_says_still_signed_in_instead_of_a_bare_sign_in_form()
    {
        var saved = AuthState.RefreshRetryDelays;
        AuthState.RefreshRetryDelays = [TimeSpan.Zero];
        try
        {
            using var ctx = Ctx(HttpStatusCode.OK, HttpStatusCode.BadGateway, stored: "refresh-token");
            var cut = ctx.Render<Login>();
            cut.WaitForAssertion(() => Assert.Contains("still signed in", cut.Markup));
        }
        finally { AuthState.RefreshRetryDelays = saved; }
    }
}
