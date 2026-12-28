using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bunit;
using IPop.Web.Components;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

[Collection("AvatarPhotos")]
public class ChristmasPrefsConcurrencyTests
{
    private sealed class RaceApi(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => handler(request, ct);
    }

    private static BunitContext CreateContext(HttpMessageHandler handler, out AuthState auth, out ToastService toasts, out ChristmasPrefsState prefs, out PhoneState phone, string? initialLocalXmas = null)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        if (initialLocalXmas is not null)
        {
            ctx.JSInterop.Setup<string?>("ipopUserStore.get", inv => inv.Arguments.Count >= 2 && Equals(inv.Arguments[1], "xmas"))
                .SetResult(initialLocalXmas);
        }

        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        phone = new PhoneState(ctx.JSInterop.JSRuntime);
        phone.OnPhoneChanged(false);
        toasts = new ToastService();
        prefs = new ChristmasPrefsState(auth, ctx.JSInterop.JSRuntime, toasts);

        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(phone);
        ctx.Services.AddSingleton(new OverlayStack());
        ctx.Services.AddSingleton(toasts);
        ctx.Services.AddSingleton(new NotificationSettingsState());
        ctx.Services.AddSingleton(new ConfirmService());
        ctx.Services.AddSingleton(new TabPrefsState(auth));
        ctx.Services.AddSingleton(prefs);
        return ctx;
    }

    private static string? LastStoredXmas(BunitContext ctx) =>
        ctx.JSInterop.Invocations["ipopUserStore.set"]
            .Where(i => i.Arguments.Count >= 3 && Equals(i.Arguments[1], "xmas"))
            .Select(i => i.Arguments[2]?.ToString())
            .LastOrDefault();

    private static bool? LastJsOptOut(BunitContext ctx) =>
        ctx.JSInterop.Invocations["ipopSeasonal.setOptOut"]
            .Where(i => i.Arguments.Count >= 1 && i.Arguments[0] is bool)
            .Select(i => (bool)i.Arguments[0]!)
            .LastOrDefault();

    private static HttpResponseMessage EmployeeOk() => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new DirectoryEmployeeDto("XM-AS", "Budi", "Eng", "IT", "it", "HO", "ho", "Mgr", "b@e.com", "10", null, "on", []))
    };

    [Fact]
    public async Task ReopeningAccountSheet_DuringDelayedPutOff_IgnoresStaleGet_AndKeepsUiAndCacheOff()
    {
        var putStarted = new TaskCompletionSource<bool>();
        var putGate = new TaskCompletionSource<HttpResponseMessage>();
        var xmasGets = 0;

        var api = new RaceApi(async (r, ct) =>
        {
            if (r.RequestUri!.PathAndQuery == "/api/me/ui-prefs/xmas" && r.Method == HttpMethod.Get)
            {
                Interlocked.Increment(ref xmasGets);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create("on") };
            }
            if (r.RequestUri!.PathAndQuery == "/api/me/ui-prefs/xmas" && r.Method == HttpMethod.Put)
            {
                putStarted.TrySetResult(true);
                return await putGate.Task.WaitAsync(ct);
            }
            if (r.RequestUri!.PathAndQuery == "/api/notifier/installer-version")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { version = "1.0.0" }) };
            return EmployeeOk();
        });

        using var ctx = CreateContext(api, out _, out _, out var prefs, out _, initialLocalXmas: "on");
        var cut = ctx.Render<AccountSheet>(p => p.Add(x => x.IsOpen, true));
        cut.WaitForAssertion(() => Assert.Equal("true", cut.Find("button[aria-label='Christmas theme']").GetAttribute("aria-checked")));
        var getsBeforeToggle = Volatile.Read(ref xmasGets);

        cut.Find("button[aria-label='Christmas theme']").Click();
        await putStarted.Task;
        Assert.False(prefs.Enabled);
        Assert.Equal("off", LastStoredXmas(ctx));
        Assert.True(LastJsOptOut(ctx));

        // Reopen AccountSheet while PUT "off" is still pending (AccountSheet.razor:310 calls LoadAsync).
        cut.Render(p => p.Add(x => x.IsOpen, false));
        cut.Render(p => p.Add(x => x.IsOpen, true));
        cut.WaitForAssertion(() => Assert.Equal("false", cut.Find("button[aria-label='Christmas theme']").GetAttribute("aria-checked")));
        Assert.Equal(getsBeforeToggle, Volatile.Read(ref xmasGets));
        Assert.False(prefs.Enabled);
        Assert.Equal("off", LastStoredXmas(ctx));

        putGate.SetResult(new(HttpStatusCode.NoContent));
        await Task.Delay(50);
        Assert.False(prefs.Enabled);
        Assert.Equal("off", LastStoredXmas(ctx));
        Assert.Equal("false", cut.Find("button[aria-label='Christmas theme']").GetAttribute("aria-checked"));
    }

    [Fact]
    public async Task StaleGet_StartedBeforePut_ResolvesAfterPutCompletes_IsStillIgnored()
    {
        var getStarted = new TaskCompletionSource<bool>();
        var getGate = new TaskCompletionSource<HttpResponseMessage>();
        var api = new RaceApi(async (r, ct) =>
        {
            if (r.RequestUri!.PathAndQuery == "/api/me/ui-prefs/xmas" && r.Method == HttpMethod.Get)
            {
                getStarted.TrySetResult(true);
                return await getGate.Task.WaitAsync(ct);
            }
            if (r.Method == HttpMethod.Put)
                return new(HttpStatusCode.NoContent);
            return EmployeeOk();
        });

        using var ctx = CreateContext(api, out var auth, out _, out var prefs, out _, initialLocalXmas: "on");
        await auth.LoadMeAsync();

        var loadTask = prefs.LoadAsync();
        await getStarted.Task;

        Assert.True(await prefs.SetEnabledAsync(false));
        Assert.False(prefs.Enabled);

        // Stale GET returns "on" AFTER save completed; must not overwrite UI or local store.
        getGate.SetResult(new(HttpStatusCode.OK) { Content = JsonContent.Create("on") });
        await loadTask;

        Assert.False(prefs.Enabled);
        Assert.Equal("off", LastStoredXmas(ctx));
        Assert.True(LastJsOptOut(ctx));
    }

    [Fact]
    public async Task RapidToggles_AreSerializedAndCoalesced_LastIntentWinsOnServerAndUi()
    {
        var put1Started = new TaskCompletionSource<bool>();
        var put1Gate = new TaskCompletionSource<HttpResponseMessage>();
        var sentBodies = new List<string>();
        var inFlight = 0;
        var maxConcurrent = 0;

        var api = new RaceApi(async (r, ct) =>
        {
            if (r.RequestUri!.PathAndQuery == "/api/me/ui-prefs/xmas" && r.Method == HttpMethod.Put)
            {
                var cur = Interlocked.Increment(ref inFlight);
                if (cur > maxConcurrent) maxConcurrent = cur;
                try
                {
                    var raw = await r.Content!.ReadAsStringAsync(ct);
                    var parsed = JsonSerializer.Deserialize<string>(raw)!;
                    lock (sentBodies) sentBodies.Add(parsed);
                    if (sentBodies.Count == 1)
                    {
                        put1Started.TrySetResult(true);
                        return await put1Gate.Task.WaitAsync(ct);
                    }
                    return new(HttpStatusCode.NoContent);
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            }
            return EmployeeOk();
        });

        using var ctx = CreateContext(api, out var auth, out var toasts, out var prefs, out _);
        await auth.LoadMeAsync();

        var t1 = prefs.SetEnabledAsync(false);
        await put1Started.Task;

        // Three rapid toggles while PUT #1 ("off") is in-flight: must serialize and coalesce to final intent "on".
        var t2 = prefs.SetEnabledAsync(true);
        var t3 = prefs.SetEnabledAsync(false);
        var t4 = prefs.SetEnabledAsync(true);

        Assert.Single(sentBodies);
        Assert.True(prefs.Enabled);

        put1Gate.SetResult(new(HttpStatusCode.NoContent));
        var results = await Task.WhenAll(t1, t2, t3, t4);

        Assert.All(results, Assert.True);
        Assert.Equal(1, maxConcurrent);
        Assert.Equal(["off", "on"], sentBodies);
        Assert.True(prefs.Enabled);
        Assert.Equal("on", LastStoredXmas(ctx));
        Assert.Empty(toasts.Active);
    }

    [Fact]
    public async Task SecondPutFailure_RollsBackToFirstCommittedValue_AndShowsErrorToast()
    {
        var put1Started = new TaskCompletionSource<bool>();
        var put1Gate = new TaskCompletionSource<HttpResponseMessage>();
        var puts = 0;

        var api = new RaceApi(async (r, ct) =>
        {
            if (r.Method == HttpMethod.Put)
            {
                var n = Interlocked.Increment(ref puts);
                if (n == 1)
                {
                    put1Started.TrySetResult(true);
                    return await put1Gate.Task.WaitAsync(ct);
                }
                return new(HttpStatusCode.InternalServerError);
            }
            return EmployeeOk();
        });

        using var ctx = CreateContext(api, out var auth, out var toasts, out var prefs, out _);
        await auth.LoadMeAsync();

        var t1 = prefs.SetEnabledAsync(false);
        await put1Started.Task;
        var t2 = prefs.SetEnabledAsync(true);

        // First PUT ("off") succeeds -> server holds "off"; second PUT ("on") fails -> must revert to false ("off").
        put1Gate.SetResult(new(HttpStatusCode.NoContent));
        Assert.True(await t1);
        Assert.False(await t2);

        Assert.False(prefs.Enabled);
        Assert.Equal("off", LastStoredXmas(ctx));
        Assert.Contains(toasts.Active, t => t.Kind == ToastKind.Error && t.Message.Contains("Christmas theme"));
    }
}
