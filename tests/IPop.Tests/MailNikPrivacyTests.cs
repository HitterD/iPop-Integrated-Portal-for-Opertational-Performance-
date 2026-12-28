using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Attachments;
using IPop.Application.Files;
using IPop.Application.Mail;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Mail;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// Office rule (2026-12-17): NIK is admin-only; a person's own NIK is the only one a normal user sees. Mail:HideNik turns it on
/// for every Mail endpoint (one filter per route group). Off: nothing changes (clients that still read the NIK keep working).
/// Real endpoint map on a loopback host (same seam as MailTagEndpointTests): admin vs normal user, per endpoint.
public sealed class MailNikPrivacyTests
{
    private sealed record World(TestDb Db, User Sender, User Me, User Other, Guid MailId);

    /// Sender → Me (To) and Other (Cc). Every NIK is "NIK-<name>" and every email "<nik>@t.co" (it embeds the NIK).
    private static async Task<World> SeedAsync(TestDb t)
    {
        var s = t.AddUser("NIK-S"); var me = t.AddUser("NIK-ME"); var o = t.AddUser("NIK-OTH");
        s.Name = "Sally"; me.Name = "Mia"; o.Name = "Oto";   // names that do not contain the NIK
        t.Db.SaveChanges();
        var res = await new MailService(t.Verify()).SendAsync(s.Id,
            new ComposeMailRequest("Hello", "<p>x</p>", [me.Id.ToString()], [o.Id.ToString()], []), default);
        Assert.True(res.Success, res.Error);
        return new World(t, s, me, o, res.MailId!.Value);
    }

    private static async Task<JsonElement> Json(Task<HttpResponseMessage> call)
    {
        var r = await call;
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return await r.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string[] Niks(JsonElement array, string prop = "nik") => array.EnumerateArray().Select(e => e.GetProperty(prop).GetString()!).ToArray();

    [Fact]
    public async Task Off_nothing_changes_for_anyone()
    {
        using var t = new TestDb();
        var w = await SeedAsync(t);
        await using var host = await Host.StartAsync(t, hideNik: false);

        var d = await Json(host.Get($"/api/mail/{w.MailId}", w.Me.Id, "User"));
        Assert.Equal("NIK-S", d.GetProperty("senderNik").GetString());
        Assert.Contains("NIK-OTH", Niks(d.GetProperty("recipients")));
    }

    [Fact]
    public async Task A_normal_user_gets_no_foreign_nik_from_detail_lists_threads_recipients_and_reply_all()
    {
        using var t = new TestDb();
        var w = await SeedAsync(t);
        await using var host = await Host.StartAsync(t, hideNik: true);

        var d = await Json(host.Get($"/api/mail/{w.MailId}", w.Me.Id, "User"));
        Assert.Equal("", d.GetProperty("senderNik").GetString());
        var people = d.GetProperty("recipients").EnumerateArray().ToList();
        Assert.Contains(people, p => p.GetProperty("userId").GetGuid() == w.Other.Id);   // still addressable by user id
        Assert.All(people.Where(p => p.GetProperty("userId").GetGuid() != w.Me.Id), p => Assert.Equal("", p.GetProperty("nik").GetString()));
        Assert.Contains(people, p => p.GetProperty("nik").GetString() == "NIK-ME");        // my own NIK stays
        Assert.DoesNotContain("NIK-S", d.GetRawText());
        Assert.DoesNotContain("NIK-OTH", d.GetRawText());
        Assert.All(people.Where(p => p.GetProperty("userId").GetGuid() != w.Me.Id), p => Assert.DoesNotContain("@t.co", p.GetProperty("email").GetString()));   // an address that embeds the NIK goes too

        var inbox = await Json(host.Get("/api/mail/folders/inbox", w.Me.Id, "User"));
        Assert.All(Niks(inbox.GetProperty("items"), "senderNik"), n => Assert.Equal("", n));
        var thread = await Json(host.Get($"/api/mail/threads/{w.MailId}", w.Me.Id, "User"));
        Assert.DoesNotContain("NIK-S", thread.GetRawText());
        var recipients = await Json(host.Get($"/api/mail/{w.MailId}/recipients", w.Me.Id, "User"));
        Assert.DoesNotContain("NIK-OTH", recipients.GetRawText());
        var replyAll = await Json(host.Get($"/api/mail/{w.MailId}/reply-all", w.Me.Id, "User"));
        Assert.DoesNotContain("NIK-OTH", replyAll.GetRawText());
        Assert.Contains(w.Other.Id.ToString(), replyAll.GetRawText());
    }

    [Fact]
    public async Task The_sender_sees_delivery_stats_and_readers_without_the_nik_of_recipients()
    {
        using var t = new TestDb();
        var w = await SeedAsync(t);
        await using var host = await Host.StartAsync(t, hideNik: true);

        var delivery = await Json(host.Get($"/api/mail/{w.MailId}/delivery", w.Sender.Id, "User"));
        Assert.NotEmpty(delivery.EnumerateArray());
        Assert.DoesNotContain("NIK-ME", delivery.GetRawText());
        Assert.DoesNotContain("NIK-OTH", delivery.GetRawText());
        var stats = await Json(host.Get($"/api/mail/{w.MailId}/stats", w.Sender.Id, "User"));
        Assert.DoesNotContain("NIK-", stats.GetRawText());
        var readers = await Json(host.Get($"/api/mail/{w.MailId}/readers?read=false", w.Sender.Id, "User"));
        Assert.DoesNotContain("NIK-ME", readers.GetRawText());
        Assert.Contains(w.Me.Id.ToString(), readers.GetRawText());
        var detail = await Json(host.Get($"/api/mail/{w.MailId}", w.Sender.Id, "User"));
        Assert.Equal("NIK-S", detail.GetProperty("senderNik").GetString());                    // my own, as the sender
        Assert.DoesNotContain("NIK-ME", detail.GetProperty("deliveryState").GetRawText());
    }

    [Fact]
    public async Task An_admin_still_sees_every_nik()
    {
        using var t = new TestDb();
        var w = await SeedAsync(t);
        await using var host = await Host.StartAsync(t, hideNik: true);

        var d = await Json(host.Get($"/api/mail/{w.MailId}", w.Sender.Id, "Admin"));
        Assert.Contains("NIK-OTH", Niks(d.GetProperty("recipients")));
        Assert.Contains("NIK-ME", Niks(d.GetProperty("deliveryState")));
        var inbox = await Json(host.Get("/api/mail/folders/inbox", w.Me.Id, "Admin"));
        Assert.Equal("NIK-S", Niks(inbox.GetProperty("items"), "senderNik").Single());
    }

    [Fact]
    public async Task A_normal_user_cannot_address_by_nik_or_probe_a_nik_through_search_or_the_sender_filter()
    {
        using var t = new TestDb();
        var w = await SeedAsync(t);
        await using var host = await Host.StartAsync(t, hideNik: true);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await host.Post("/api/mail/send", w.Me.Id, "User",
            new { subject = "x", body = "<p>y</p>", to = new[] { "NIK-OTH" }, cc = Array.Empty<string>(), bcc = Array.Empty<string>() })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await host.Post("/api/mail/drafts", w.Me.Id, "User",
            new { subject = "x", body = "<p>y</p>", to = new[] { "NIK-OTH" }, cc = Array.Empty<string>(), bcc = Array.Empty<string>() })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await host.Post("/api/mail/recipients/preview", w.Me.Id, "User",
            new { subject = "x", body = "<p>y</p>", to = new[] { "NIK-OTH" }, cc = Array.Empty<string>(), bcc = Array.Empty<string>() })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await host.Get("/api/mail/folders/inbox?senderNik=NIK-S", w.Me.Id, "User")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await host.Post("/api/mail/groups", w.Me.Id, "User", new { name = "G", niks = new[] { "NIK-OTH" } })).StatusCode);

        // The same people by user id work, and the sender filter takes an id.
        var sent = await host.Post("/api/mail/send", w.Me.Id, "User",
            new { subject = "x", body = "<p>y</p>", to = new[] { w.Other.Id.ToString() }, cc = Array.Empty<string>(), bcc = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        var bySender = await Json(host.Get($"/api/mail/folders/inbox?senderNik={w.Sender.Id}", w.Me.Id, "User"));
        Assert.Single(bySender.GetProperty("items").EnumerateArray());

        // Typing digits of a sender's NIK in the search box finds nothing for a normal user, but does for an admin.
        Assert.Empty((await Json(host.Get("/api/mail/folders/inbox?q=NIK-S", w.Me.Id, "User"))).GetProperty("items").EnumerateArray());
        Assert.Single((await Json(host.Get("/api/mail/folders/inbox?q=NIK-S", w.Me.Id, "Admin"))).GetProperty("items").EnumerateArray());

        // An admin may still use NIKs.
        Assert.Equal(HttpStatusCode.OK, (await host.Post("/api/mail/send", w.Me.Id, "Admin",
            new { subject = "x", body = "<p>y</p>", to = new[] { "NIK-OTH" }, cc = Array.Empty<string>(), bcc = Array.Empty<string>() })).StatusCode);
    }

    [Fact]
    public async Task Group_members_by_user_id_come_back_without_nik_for_a_normal_user_and_with_it_for_an_admin()
    {
        using var t = new TestDb();
        var w = await SeedAsync(t);
        await using var host = await Host.StartAsync(t, hideNik: true);

        var made = await host.Post("/api/mail/groups", w.Me.Id, "User", new { name = "Team", niks = new[] { w.Other.Id.ToString(), w.Sender.Id.ToString() } });
        Assert.Equal(HttpStatusCode.OK, made.StatusCode);
        var id = (await made.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var group = await Json(host.Get($"/api/mail/groups/personal/{id}", w.Me.Id, "User"));
        Assert.Equal(2, group.GetProperty("members").GetArrayLength());
        Assert.DoesNotContain("NIK-", group.GetRawText());
        Assert.Contains(w.Other.Id.ToString(), group.GetRawText());
        Assert.Contains("NIK-OTH", (await Json(host.Get($"/api/mail/groups/personal/{id}", w.Me.Id, "Admin"))).GetRawText());
    }

    [Fact]
    public void Skipped_people_keep_only_my_own_nik_and_rows_without_a_user_id_lose_it()
    {
        var me = Guid.NewGuid();
        var preview = new RecipientPreviewDto(3, 3, 0, 1000, false, [], [new("NIK-1", "A", Guid.NewGuid()), new("NIK-ME", "Me", me), new("NIK-OLD", "Old row", null)], []);
        var red = Assert.IsType<RecipientPreviewDto>(MailNikRedaction.Apply(preview, me));
        Assert.Equal(["", "NIK-ME", ""], red.Skipped.Select(s => s.Nik));
        var stats = Assert.IsType<MailStatsDto>(MailNikRedaction.Apply(new MailStatsDto(1, 1, 0, preview.Skipped), me));
        Assert.Equal(["", "NIK-ME", ""], stats.Skipped.Select(s => s.Nik));
        var readers = Assert.IsType<PagedResult<MailReaderDto>>(MailNikRedaction.Apply(
            new PagedResult<MailReaderDto>([new("A", "NIK-1", null, Guid.NewGuid()), new("Me", "NIK-ME", null, me)], 2, 1, 50), me));
        Assert.Equal(["", "NIK-ME"], readers.Items.Select(r => r.Nik));
        var members = Assert.IsType<MailGroupEndpoints.MailGroupDetailDto>(MailNikRedaction.Apply(new MailGroupEndpoints.MailGroupDetailDto(
            Guid.NewGuid(), "personal", "G", 2, [new("NIK-1", "A", null, null, true, Guid.NewGuid()), new("NIK-ME", "Me", null, null, true, me)]), me));
        Assert.Equal(["", "NIK-ME"], members.Members.Select(m => m.Nik));
    }

    [Fact]
    public async Task Photo_map_never_pairs_a_nik_with_its_user_id_for_a_normal_user()
    {
        using var t = new TestDb();
        var u = t.AddUser("NIK-P"); u.PhotoPath = "abc"; t.Db.SaveChanges();

        var viaId = new Dictionary<string, string> { [u.Id.ToString()] = "abc" };
        Assert.Equal(viaId, await DirectoryPeople.PhotoMapCore(t.Db, byId: false, admin: false, default));   // item 277: no NIK key at all
        Assert.Equal(viaId, await DirectoryPeople.PhotoMapCore(t.Db, byId: true, admin: false, default));
        Assert.Equal(2, (await DirectoryPeople.PhotoMapCore(t.Db, byId: false, admin: true, default)).Count);   // an admin's legacy map keeps both
    }

    [Fact]
    public async Task Schedule_meeting_from_mail_invites_everyone_but_me_by_user_id_with_the_flag_on()
    {
        using var t = new TestDb();
        var w = await SeedAsync(t);
        await using var host = await Host.StartAsync(t, hideNik: true);

        // What the web client really receives for a normal user: no NIK anywhere, so the invitees must come from the user ids.
        var json = await Json(host.Get($"/api/mail/{w.MailId}", w.Me.Id, "User"));
        var detail = json.Deserialize<IPop.Web.Services.MailDetail>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.DoesNotContain("NIK-S", json.GetRawText());
        Assert.DoesNotContain("NIK-OTH", json.GetRawText());   // my own NIK may stay
        var invitees = IPop.Web.Services.MailAddressing.MeetingInvitees(detail, w.Me.Id);
        Assert.Equal(new[] { w.Sender.Id, w.Other.Id }.Order(), invitees.Order());

        // The link carries them as tokens, and the Calendar page reads them back as user ids.
        var people = new IPop.Web.Services.PeopleLinks();
        var url = new IPop.Web.Services.CalendarLinks(people).NewMeeting("Budget", userIds: invitees, from: "From mail");
        var q = System.Web.HttpUtility.ParseQueryString(new Uri("https://ipop.test" + url).Query);
        Assert.Equal(invitees.Order(), people.UserIds(q["people"]).Order());
        Assert.DoesNotContain(w.Sender.Id.ToString(), url);   // tokens, not ids, in the address bar
    }

    /// Through the real filter: the refusal is a 500 with the machine code, the DTO never reaches the client, and the log names
    /// the response type so the missing rule is easy to find. An admin and a ruled response are not affected.
    [Fact]
    public async Task The_filter_refuses_an_unruled_response_with_a_500_and_logs_its_type()
    {
        using var t = new TestDb();
        var u = t.AddUser("NIK-U");
        var logs = new CapturingLogs();
        await using var host = await Host.StartAsync(t, hideNik: true, logs, app => app.MapGroup("/api/mail-test").RequireAuthorization()
            .AddEndpointFilter<MailNikFilter>().MapGet("/unruled", () => Results.Ok(new UnruledDto("NIK-SECRET"))));

        var r = await host.Get("/api/mail-test/unruled", u.Id, "User");
        var body = await r.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
        Assert.Contains("nik_redaction_missing", body);
        Assert.DoesNotContain("NIK-SECRET", body);
        var entry = Assert.Single(logs.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains(typeof(UnruledDto).FullName!, entry.Message);
        Assert.Contains("/api/mail-test/unruled", entry.Message);

        // An admin is not filtered at all (the route is not a Mail response she must not see).
        Assert.Equal(HttpStatusCode.OK, (await host.Get("/api/mail-test/unruled", u.Id, "Admin")).StatusCode);
    }

    private sealed class CapturingLogs : ILoggerProvider
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public ILogger CreateLogger(string categoryName) => new Sink(Entries);
        public void Dispose() { }
        private sealed class Sink(List<(LogLevel, string)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            { lock (entries) entries.Add((logLevel, formatter(state, exception))); }
        }
    }

    [Fact]
    public void A_response_that_reaches_a_nik_without_a_rule_fails_closed()
    {
        Assert.Null(MailNikRedaction.Apply(new PagedResult<UnruledDto>([new UnruledDto("NIK-1")], 1, 1, 20), null));
        Assert.Null(MailNikRedaction.Apply(new { Rows = new[] { new UnruledDto("NIK-1") } }, null));
        Assert.Null(MailNikRedaction.Apply(new UnruledDto("NIK-1"), null));
        // Responses without a NIK field pass through untouched.
        var plain = new { shared = new[] { new MailGroupEndpoints.MailGroupSummaryDto(Guid.NewGuid(), "shared", "G", 1) } };
        Assert.Same(plain, MailNikRedaction.Apply(plain, null));
        Assert.NotNull(MailNikRedaction.Apply(new SendMailResult(true, Guid.NewGuid(), null), null));
    }

    private sealed record UnruledDto(string Nik);

    /// A new Mail DTO with a NIK field must get a rule in MailNikRedaction: this fails until it is listed there (and
    /// at run time such a response is refused, see the test above).
    [Fact]
    public void Every_mail_dto_with_a_nik_field_has_a_redaction_rule()
    {
        var mailTypes = typeof(MailDetailDto).Assembly.GetTypes().Where(x => x.Namespace == "IPop.Application.Mail")
            .Concat(typeof(MailGroupEndpoints).GetNestedTypes()).Where(x => (!x.IsAbstract || x.IsSealed) && !x.Name.EndsWith("Request")).ToList();   // requests carry a key in, not a NIK out

        var withNik = mailTypes.Where(MailNikRedaction.HasNikField).ToList();
        Assert.NotEmpty(withNik);
        Assert.Empty(withNik.Except(MailNikRedaction.RuledNikDtos));

        // Types that only hold one (a page, a preview, a detail…) are the ones Apply switches on.
        var ruledHolders = new HashSet<Type>(MailNikRedaction.RuledNikDtos)
        {
            typeof(ReplyAllDto), typeof(RecipientPreviewDto), typeof(MailStatsDto), typeof(MailGroupEndpoints.MailGroupDetailDto),
        };
        var holders = mailTypes.Where(MailNikRedaction.CarriesNik).Where(x => !x.IsGenericTypeDefinition).ToList();
        Assert.Empty(holders.Except(ruledHolders));
        Assert.True(typeof(PagedResult<>).IsGenericTypeDefinition);   // PagedResult<MailSummaryDto|MailReaderDto|MailRecipientDto> are ruled; any other element type fails closed
    }

    // ── loopback host ──

    internal class NullProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
    }

    private static T Unused<T>() where T : class => (T)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static object Stub(Type iface) => typeof(DispatchProxy).GetMethods().Single(m => m.Name == nameof(DispatchProxy.Create) && m.IsGenericMethodDefinition).MakeGenericMethod(iface, typeof(NullProxy)).Invoke(null, null)!;

    private sealed class Host(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        public static async Task<Host> StartAsync(TestDb t, bool hideNik, ILoggerProvider? logs = null, Action<WebApplication>? map = null)
        {
            var b = WebApplication.CreateBuilder();
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            if (logs is not null) b.Logging.AddProvider(logs);
            b.Services.AddScoped(_ => new IPopDbContext(t.Options));
            b.Services.AddScoped<IMailService>(sp => new MailService(sp.GetRequiredService<IPopDbContext>()));
            b.Services.AddSingleton(typeof(IFileAccessService), Stub(typeof(IFileAccessService)));
            b.Services.AddSingleton(typeof(IAttachmentStore), Stub(typeof(IAttachmentStore)));
            b.Services.AddSingleton(typeof(IRealtime), Stub(typeof(IRealtime)));
            // Mapped by the export/attachment routes, never called here.
            b.Services.AddSingleton(Unused<IPop.Infrastructure.Documents.MailPdfRenderer>());
            b.Services.AddSingleton(Unused<IPop.Infrastructure.Files.AttachmentFileCache>());
            b.Services.AddSingleton<IPermissionEvaluator, AllowAll>();
            b.Services.Configure<MailPrivacyOptions>(o => o.HideNik = hideNik);
            b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
            b.Services.AddAuthorization();
            var app = b.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapMail();
            app.MapMailGroups();
            map?.Invoke(app);
            await app.StartAsync();
            return new Host(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
        }

        public Task<HttpResponseMessage> Get(string path, Guid? userId, string role) => Send(HttpMethod.Get, path, userId, role);
        public Task<HttpResponseMessage> Post(string path, Guid? userId, string role, object body) => Send(HttpMethod.Post, path, userId, role, body);

        private Task<HttpResponseMessage> Send(HttpMethod method, string path, Guid? userId, string role, object? body = null)
        {
            var req = new HttpRequestMessage(method, path);
            if (userId is not null) { req.Headers.Add("X-Test-Sub", userId.Value.ToString()); req.Headers.Add("X-Test-Role", role); }
            if (body is not null) req.Content = JsonContent.Create(body);
            return client.SendAsync(req);
        }

        public async ValueTask DisposeAsync() { client.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    private sealed class AllowAll : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
        : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Sub", out var sub)) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, sub.ToString()), new(ClaimTypes.Role, Request.Headers["X-Test-Role"].ToString()) };
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), "test")));
        }
    }
}
