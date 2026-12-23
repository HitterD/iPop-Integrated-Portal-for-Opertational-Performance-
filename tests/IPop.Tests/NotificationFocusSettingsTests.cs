using System.Net;
using System.Net.Http.Json;
using Bunit;
using IPop.Web.Components.Notifications;
using IPop.Web.Components.Phone.Notifications;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Preferences: Important only, Hide content and the senders whose URGENT does not count (W2).
public class NotificationFocusSettingsTests
{
    private static readonly Guid Laras = Guid.Parse("cccccccc-0000-0000-0000-000000000001");

    private sealed class Api : HttpMessageHandler
    {
        public bool Important = true, Hide, HideAvailable, FailSave, FailRules;
        public List<Guid> Rules { get; } = [Laras];
        public List<string> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/auth/login") return Ok(new { accessToken = "t", refreshToken = "r", accessTokenExpiresAt = DateTime.UtcNow.AddHours(1), mustChangePassword = false });
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);
            if (req.Method != HttpMethod.Get && path.StartsWith("/api/notifications/")) Sent.Add($"{req.Method.Method} {path} {body}".TrimEnd());
            if (path == "/api/notifications/v1/preferences/focus")
            {
                if (req.Method == HttpMethod.Put)
                {
                    if (FailSave) return new(HttpStatusCode.InternalServerError);
                    if (body.Contains("importantOnly")) Important = body.Contains("true");
                    if (body.Contains("hideContent")) Hide = body.Contains("true");
                }
                return Ok(new { importantOnly = Important, hideContent = Hide, hideContentAvailable = HideAvailable, tagFilter = Array.Empty<string>() });
            }
            if (path == "/api/notifications/v1/sender-rules")
                return FailRules ? new(HttpStatusCode.InternalServerError) : Ok(Rules.Select(id => new { userId = id, name = "Laras Wulandari", department = "Legal" }));
            if (path.StartsWith("/api/notifications/v1/sender-rules/"))
            {
                var id = Guid.Parse(path.Split('/')[^1]);
                if (req.Method == HttpMethod.Delete) Rules.Remove(id); else Rules.Add(id);
                return new(HttpStatusCode.NoContent);
            }
            return new(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Ok(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }

    private static Task<(BunitContext Ctx, ToastService Toasts, IRenderedComponent<NotificationFocusSettings> Cut)> Open(Api api) => Open<NotificationFocusSettings>(api);

    private static async Task<(BunitContext Ctx, ToastService Toasts, IRenderedComponent<T> Cut)> Open<T>(Api api) where T : NotificationFocusBase
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        await auth.LoginAsync("U1", "pw", null);
        var toasts = new ToastService();
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(toasts);
        ctx.Services.AddSingleton(new NotificationState(auth, http, toasts, ctx.JSInterop.JSRuntime));
        var cut = ctx.Render<T>();
        cut.WaitForAssertion(() => Assert.Contains("Important only", cut.Markup));
        return (ctx, toasts, cut);
    }

    private static string? Checked<T>(IRenderedComponent<T> cut, string a) where T : NotificationFocusBase => cut.Find($"[data-a={a}]").GetAttribute("aria-checked");

    [Fact]
    public Task ImportantOnly_is_read_and_saved_and_HideContent_stays_hidden_on_the_desktop() => ImportantOnlyIsSaved<NotificationFocusSettings>();

    [Fact]
    public Task ImportantOnly_is_read_and_saved_and_HideContent_stays_hidden_on_the_phone() => ImportantOnlyIsSaved<NotificationFocusSettingsPhone>();

    private static async Task ImportantOnlyIsSaved<T>() where T : NotificationFocusBase
    {
        var api = new Api();
        var (ctx, _, cut) = await Open<T>(api);
        using var _ctx = ctx;
        cut.WaitForAssertion(() => Assert.Equal("true", Checked(cut, "imp")));
        Assert.Empty(cut.FindAll("[data-a=hide]"));
        Assert.DoesNotContain("Hide content", cut.Markup);
        cut.Find("[data-a=imp]").Click();
        cut.WaitForAssertion(() => Assert.Equal("false", Checked(cut, "imp")));
        Assert.Equal(["""PUT /api/notifications/v1/preferences/focus {"importantOnly":false}"""], api.Sent);
    }

    [Fact]
    public async Task HideContent_appears_once_the_server_offers_it()
    {
        var api = new Api { HideAvailable = true };
        var (ctx, _, cut) = await Open(api);
        using var _ctx = ctx;
        cut.WaitForAssertion(() => Assert.Equal("false", Checked(cut, "hide")));
        cut.Find("[data-a=hide]").Click();
        cut.WaitForAssertion(() => Assert.Equal("true", Checked(cut, "hide")));
        Assert.Equal(["""PUT /api/notifications/v1/preferences/focus {"hideContent":true}"""], api.Sent);
    }

    [Fact]
    public async Task A_switch_that_could_not_be_saved_stays_as_it_was_and_says_so()
    {
        var api = new Api { FailSave = true };
        var (ctx, toasts, cut) = await Open(api);
        using var _ctx = ctx;
        cut.WaitForAssertion(() => Assert.Equal("true", Checked(cut, "imp")));
        cut.Find("[data-a=imp]").Click();
        cut.WaitForAssertion(() => Assert.Contains(toasts.Active, t => t.Message == "Couldn’t save that setting."));
        Assert.Equal("true", Checked(cut, "imp"));
    }

    [Fact]
    public async Task A_sender_can_be_removed_and_the_removal_undone()
    {
        var api = new Api();
        var (ctx, toasts, cut) = await Open(api);
        using var _ctx = ctx;
        cut.WaitForAssertion(() => Assert.Contains("Laras Wulandari", cut.Find(".nf-senders").TextContent));
        cut.Find("[aria-label='Remove Laras Wulandari']").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".nf-senders")));
        var card = toasts.Active.Single(t => t.Undo != null);
        await cut.InvokeAsync(() => toasts.RunUndoAsync(card.Id));
        cut.WaitForAssertion(() => Assert.Contains("Laras Wulandari", cut.Markup));
        Assert.Equal([$"DELETE /api/notifications/v1/sender-rules/{Laras}", $"PUT /api/notifications/v1/sender-rules/{Laras}"], api.Sent);
    }

    [Fact]
    public async Task A_list_that_could_not_be_read_says_so_and_can_be_tried_again()
    {
        var api = new Api { FailRules = true };
        var (ctx, _, cut) = await Open(api);
        using var _ctx = ctx;
        cut.WaitForAssertion(() => Assert.Contains("Couldn’t load this list.", cut.Find("[role=alert]").TextContent));
        api.FailRules = false;
        cut.Find("[data-a=retry]").Click();
        cut.WaitForAssertion(() => Assert.Contains("Laras Wulandari", cut.Markup));
    }
}
