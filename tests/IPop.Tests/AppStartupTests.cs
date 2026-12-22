using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Bunit;
using IPop.Web;
using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// What the first page waits for (BIGIS 411): the token, the profile + permissions side by side, then phone/desktop.
/// Never the realtime hub.
public class AppStartupTests
{
    private sealed class Api : HttpMessageHandler
    {
        public readonly ConcurrentQueue<string> Paths = new();
        public TaskCompletionSource? HoldMe;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Enqueue(path);
            object body = path switch
            {
                "/api/auth/refresh" => new { accessToken = "a", refreshToken = "r2", accessTokenExpiresAt = DateTime.UtcNow.AddMinutes(15), mustChangePassword = false },
                "/api/directory/me" => new { userId = Guid.NewGuid(), nik = "T1", name = "Test One", roles = Array.Empty<string>() },
                "/api/me/permissions" => new[] { "hub.use" },
                _ => new { },
            };
            if (path == "/api/directory/me" && HoldMe is { } hold) await hold.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
        }
    }

    private static async Task<(BunitContext Ctx, Api Api, AuthState Auth, PhoneState Phone)> SignedInAsync()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.Setup<string?>("localStorage.getItem", "ipop.refresh").SetResult("r1");
        ctx.JSInterop.Setup<bool>("ipop.mobile.watch", _ => true).SetResult(true);
        var api = new Api();
        var auth = new AuthState(new HttpClient(api) { BaseAddress = new Uri("http://localhost") }, ctx.JSInterop.JSRuntime);
        Assert.True(await auth.TryRestoreAsync(startPresence: false));
        return (ctx, api, auth, new PhoneState(ctx.JSInterop.JSRuntime));
    }

    [Fact]
    public async Task Restore_without_presence_makes_only_the_refresh_call()
    {
        var (ctx, api, _, _) = await SignedInAsync();
        await using var __ = ctx;
        Assert.Equal(["/api/auth/refresh"], api.Paths);
    }

    [Fact]
    public async Task Permissions_do_not_wait_for_the_profile()
    {
        var (ctx, api, auth, _) = await SignedInAsync();
        await using var __ = ctx;
        api.HoldMe = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var load = auth.LoadMeAsync();
        await WaitFor(() => api.Paths.Contains("/api/me/permissions"));
        Assert.False(load.IsCompleted);
        api.HoldMe.SetResult();
        Assert.Equal("T1", (await load)?.Nik);
        Assert.True(auth.Can("hub.use"));   // both are there when LoadMeAsync returns
    }

    [Fact]
    public async Task Phone_is_known_before_the_first_page_and_only_after_the_profile()
    {
        var (ctx, api, auth, phone) = await SignedInAsync();
        await using var __ = ctx;
        // Pages load their phone lists as soon as IsPhone is true and drop the answer when Me changed meanwhile.
        phone.Changed += () => Assert.NotNull(auth.Me);
        await App.LoadShellFactsAsync(auth, phone, TimeSpan.FromSeconds(5));
        Assert.True(phone.IsPhone);
        Assert.Contains("/api/presence/beat", api.Paths);         // online before the first page asks who is
        Assert.DoesNotContain("/api/presence/config", api.Paths); // the hub start comes later
        Assert.NotNull(auth.Me);
    }

    [Fact]
    public async Task A_slow_profile_releases_the_first_page_and_leaves_phone_to_the_layout()
    {
        var (ctx, api, auth, phone) = await SignedInAsync();
        await using var __ = ctx;
        api.HoldMe = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await App.LoadShellFactsAsync(auth, phone, TimeSpan.FromMilliseconds(50));
        Assert.False(phone.IsInitialized);
        api.HoldMe.SetResult();
    }

    private static async Task WaitFor(Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++) await Task.Delay(20);
        Assert.True(done());
    }
}
