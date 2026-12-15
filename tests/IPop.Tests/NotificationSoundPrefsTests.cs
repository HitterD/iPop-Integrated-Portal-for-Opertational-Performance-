using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bunit;
using IPop.Api.Endpoints;
using IPop.Application.Notifications;
using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// BIGIS 71: the per-module notification sound is a setting of the account (ui-prefs "sounds"): the web app and every
/// PC's Notifier play the same pick; the default is today's mapping.
public class NotificationSoundPrefsTests
{
    [Fact]
    public void Defaults_keep_todays_sound_per_module_and_the_louder_variants()
    {
        var d = NotificationSoundPrefs.Default;
        foreach (var m in NotificationSoundPrefs.Modules) Assert.Equal(m, d.FileFor(m, false));
        Assert.Equal("meeting-urgent", d.FileFor("meeting", true));
        Assert.Equal("announce-firm", d.FileFor("announce", true));
        Assert.Equal("mail", d.FileFor("mail", true)); // no louder variant
        Assert.Equal("system", d.FileFor("unknown", false));
        Assert.Equal(80, d.Volume);
    }

    [Fact]
    public void A_pick_plays_as_picked_none_is_silent_and_junk_is_dropped()
    {
        var p = NotificationSoundPrefs.Parse("""{"volume":150,"map":{"mail":"x-glass","meeting":"x-harp","notes":"","dm":"dm","evil":"x-glass","tickets":"../../etc/passwd","system":7}}""");
        Assert.Equal(100, p.Volume);
        Assert.Equal("x-glass", p.FileFor("mail", false));
        Assert.Equal("x-harp", p.FileFor("meeting", true)); // a picked sound never swaps to the urgent one
        Assert.Null(p.FileFor("notes", false));
        Assert.Equal(new[] { "mail", "meeting", "notes" }, p.Map.Keys.OrderBy(k => k));
        Assert.Equal("tickets", p.FileFor("tickets", false));
        Assert.Equal(NotificationSoundPrefs.Default, NotificationSoundPrefs.Parse("not json"));
        Assert.True(NotificationSoundPrefs.Parse("""{"volume":80,"map":{"mail":"mail"}}""").IsDefault);
    }

    [Theory]
    [InlineData("mail", "mail.new", "mail", false)]
    [InlineData("tickets", "ticket.message_created", "tickets", false)]
    [InlineData("calendar", "meeting.reminder", "meeting", true)]
    [InlineData("calendar", "meeting.invited", "meeting", false)]
    [InlineData("chat", "chat.mention", "mention", false)]
    [InlineData("chat", "chat.emergency", "dm", false)]
    [InlineData("projects", "task.assigned", "project", false)]
    [InlineData("news", "memo.mandatory", "announce", true)]
    [InlineData("news", "news.published", "announce", false)]
    [InlineData("notes", "note.mention", "notes", false)]
    [InlineData("other", null, "system", false)]
    public void Notifier_modules_map_as_before(string module, string? eventType, string expected, bool urgent) =>
        Assert.Equal((expected, urgent), NotificationSoundPrefs.ModuleFor(module, eventType));

    [Fact]
    public async Task Account_saves_the_normalised_picks_and_none_means_not_saved_yet()
    {
        using var t = new TestDb();
        var u = t.AddUser("0001");
        Assert.Equal(204, (await UiPrefsEndpoints.GetAsync(t.Db, u.Id, "sounds", false, default)).Status);

        using var doc = JsonDocument.Parse("""{"volume":60,"map":{"mail":"x-drop","dm":"dm","bogus":"x-harp"}}""");
        Assert.Equal(204, await UiPrefsEndpoints.PutAsync(t.Db, u.Id, "sounds", doc.RootElement.Clone(), false, default));
        var (status, json) = await UiPrefsEndpoints.GetAsync(t.Db, u.Id, "sounds", false, default);
        Assert.Equal(200, status);
        var back = NotificationSoundPrefs.Parse(json);
        Assert.Equal(60, back.Volume);
        Assert.Equal("x-drop", back.FileFor("mail", false));
        Assert.Single(back.Map);

        using var bad = JsonDocument.Parse("\"loud\"");
        Assert.Equal(400, await UiPrefsEndpoints.PutAsync(t.Db, u.Id, "sounds", bad.RootElement.Clone(), false, default));
    }

    private sealed class Api(string? serverJson) : HttpMessageHandler
    {
        public List<(string Method, string Body)> Calls { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (req.RequestUri!.AbsolutePath != "/api/me/ui-prefs/sounds") return new HttpResponseMessage(HttpStatusCode.NotFound);
            Calls.Add((req.Method.Method, req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct)));
            if (req.Method == HttpMethod.Put) return new HttpResponseMessage(HttpStatusCode.NoContent);
            return serverJson is null
                ? new HttpResponseMessage(HttpStatusCode.NoContent) { Content = new ByteArrayContent([]) }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(serverJson, System.Text.Encoding.UTF8, "application/json") };
        }
    }

    private static (BunitContext Ctx, SoundPrefsSync Sync, Api Api) Make(string? serverJson, string? localJson)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        if (localJson is not null)
            ctx.JSInterop.Setup<JsonElement>("ipopSound.getPrefs").SetResult(JsonDocument.Parse(localJson).RootElement.Clone());
        var api = new Api(serverJson);
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        return (ctx, new SoundPrefsSync(new AuthState(http, ctx.JSInterop.JSRuntime), ctx.JSInterop.JSRuntime), api);
    }

    [Fact]
    public async Task Account_picks_replace_the_browsers_copy()
    {
        var (ctx, sync, api) = Make("""{"volume":55,"map":{"mail":"x-glass"}}""", null);
        using var _ = ctx;
        await sync.PullAsync();
        var call = Assert.Single(ctx.JSInterop.Invocations, i => i.Identifier == "ipopSound.setPrefs");
        Assert.Equal(55, call.Arguments[0]);
        Assert.DoesNotContain(api.Calls, c => c.Method == "PUT");
    }

    [Fact]
    public async Task First_time_on_the_account_the_old_browser_picks_are_saved_once()
    {
        var (ctx, sync, api) = Make(null, """{"volume":70,"map":{"mail":"x-harp","dm":"dm","group":"group"}}""");
        using var _ = ctx;
        await sync.PullAsync();
        var put = Assert.Single(api.Calls, c => c.Method == "PUT");
        Assert.Contains("\"volume\":70", put.Body);
        Assert.Contains("x-harp", put.Body);
        Assert.DoesNotContain(ctx.JSInterop.Invocations, i => i.Identifier == "ipopSound.setPrefs");
    }

    [Fact]
    public async Task Nothing_to_migrate_when_the_browser_has_only_defaults()
    {
        var (ctx, sync, api) = Make(null, """{"volume":80,"map":{"mail":"mail","dm":"dm"}}""");
        using var _ = ctx;
        await sync.PullAsync();
        Assert.DoesNotContain(api.Calls, c => c.Method == "PUT");
    }
}
