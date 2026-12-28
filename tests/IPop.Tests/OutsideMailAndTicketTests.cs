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
using IPop.Application.Notifications;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Application.Tickets;
using IPop.Core.Entities;
using IPop.Infrastructure.Mail;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Tickets;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// Load tests of the passcode rules. Alone each takes well under 2 s. The limit leaves room for a busy machine; the sizes are such
/// that work growing with the square of the text goes far past it (tried with searches that start over at every tag: minutes).
internal static class LoadTest
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
}

/// Owner 2026-12-23: passcodes, passwords, PINs and OTPs are hidden from the Notifier, in mail and ticket messages too. The web app,
/// what is stored, and what other people receive keep every word. Real endpoints on a loopback host, with Mail:HideNik on.
public class OutsideMailAndTicketTests
{
    private const string Browser = "Mozilla/5.0", Notifier = "iPopNotifier/1.9.0";
    private const string Subject = "VPN baru, password: Kopi2026", Secret = "Santos2026", Body =
        "<p>Halo Mia,</p><table><tr><td>Username</td><td>mia</td></tr><tr><td><b>Password</b></td><td>Santos2026</td></tr></table>"
        + "<p>Tiket 102938, rapat 24/12/2026.</p><p><a href=\"https://us02web.zoom.us/j/1?pwd=aB3xY9&amp;uname=x\">Zoom</a></p>";

    // ── HTML ──

    [Theory]
    [InlineData("<p>Password: aB3xY9</p>", "<p>Password hidden</p>")]
    [InlineData("<p>Password: <b>aB3</b>xY9 ok</p>", "<p>Password hidden<b></b> ok</p>")]
    [InlineData("<b>PIN</b>:&nbsp;<span style=\"color:red\">4821</span>", "<b>PIN</b> hidden<span style=\"color:red\"></span>")]
    [InlineData("<div>Kode akses:</div><div>123 456</div><div>Terima kasih</div>", "<div>Kode akses hidden</div><div></div><div>Terima kasih</div>")]
    [InlineData("<tr><td>PIN</td><td>4821</td></tr>", "<tr><td>PIN</td><td> hidden</td></tr>")]
    [InlineData("<tr><th>OTP :</th><td><p>884213</p></td></tr>", "<tr><th>OTP hidden</th><td><p></p></td></tr>")]
    [InlineData("Password: rahasia<br>Salam, Budi", "Password hidden<br>Salam, Budi")]
    [InlineData("Password:\nTom&amp;Jerry9 ya", "Password hidden ya")]
    [InlineData("<a href=\"https://z.us/j/1?pwd=aB3&amp;x=1\">https://z.us/j/1?pwd=aB3</a>", "<a href=\"https://z.us/j/1?pwd=hidden&amp;x=1\">https://z.us/j/1?pwd=hidden</a>")]
    [InlineData("<a href=\"https://ipop.test/calls/j/482193706#p=483920\">Join</a>", "<a href=\"https://ipop.test/calls/j/482193706\">Join</a>")]
    public void Html_loses_only_the_value(string html, string expected) => Assert.Equal(expected, PasscodeMask.Html(html));

    [Theory]
    [InlineData("<p>Tiket 102938 selesai &amp; ditutup 24/12/2026.</p>")]
    [InlineData("<p title=\"a > b\">Total: Rp&nbsp;1.250.000</p><!-- PIN: 4821 --><style>.pin{width:4821px}</style>")]
    [InlineData("<p>Reset password tiket: 102938</p><p>Telp: 081234567890</p>")]
    [InlineData("1 < 2 & 3 > 2")]
    [InlineData("<tr><td>Password policy</td><td>Minimal 8 karakter</td></tr>")]
    [InlineData("")]
    public void Html_without_a_passcode_comes_back_unchanged(string html) => Assert.Equal(html, PasscodeMask.Html(html));

    [Fact]
    public void A_long_mail_is_quick()
    {
        var html = string.Concat(Enumerable.Repeat("<p>Halo <b>tim</b>, password baru dikirim &amp; dicek. Total 1.250.000</p>", 8000)) + "<img src=\"data:image/png;base64," + new string('A', 2_000_000) + "\"><p>PIN: 4821</p>";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.EndsWith("<p>PIN hidden</p>", PasscodeMask.Html(html));
        Assert.True(watch.Elapsed < LoadTest.Limit, watch.Elapsed.ToString());
    }

    /// Review of #230: each of these took 3 to 44 seconds.
    [Theory]
    [InlineData("&#1", 600_000)]
    [InlineData("&", 500_000)]
    [InlineData("&aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", 15_000)]
    [InlineData("<!--", 600_000)]
    [InlineData("<style>", 300_000)]
    [InlineData("<script><style>", 180_000)]
    [InlineData("<a \"", 200_000)]
    [InlineData("<a '\"", 200_000)]
    [InlineData("<", 500_000)]
    [InlineData("<td>PIN", 60_000)]
    [InlineData("password: ", 60_000)]
    public void Broken_or_repeated_markup_is_quick(string piece, int times)
    {
        var html = "<p>PIN: 4821</p>" + string.Concat(Enumerable.Repeat(piece, times));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.StartsWith("<p>PIN hidden</p>", PasscodeMask.Html(html));
        Assert.True(watch.Elapsed < LoadTest.Limit, $"{piece}: {watch.Elapsed}");
    }

    /// The same for text without markup (ticket messages, chat, toasts).
    [Theory]
    [InlineData("password a b ", 25_000)]
    [InlineData("password: a ", 25_000)]
    [InlineData("Passcode:        ", 20_000)]
    [InlineData("password", 80_000)]
    [InlineData("1 ", 300_000)]
    [InlineData("\n", 500_000)]
    [InlineData(" ", 500_000)]
    [InlineData("*_~`", 75_000)]
    [InlineData("calls/j/1#p=", 40_000)]
    [InlineData("calls%252Fj%252F", 30_000)]
    [InlineData("%25", 150_000)]
    [InlineData("?pwd=", 100_000)]
    [InlineData("a", 300_000)]
    public void Repeated_plain_text_is_quick(string piece, int times)
    {
        var text = "PIN: 4821 ok. " + string.Concat(Enumerable.Repeat(piece, times));
        foreach (var (name, run) in new (string, Func<string?, string>)[] { ("body", PasscodeMask.Body), ("html", PasscodeMask.Html), ("title", PasscodeMask.Title) })
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.StartsWith("PIN hidden ok.", run(text));
            Assert.True(watch.Elapsed < LoadTest.Limit, $"{name} {piece}: {watch.Elapsed}");
        }
    }

    [Theory]
    [InlineData("<p>PIN: 4821</p><!-- open, PIN: 4821", "<p>PIN hidden</p><!-- open, PIN hidden")]             // never closed: may be shown as text
    [InlineData("kalau x <b maka PIN: 4821", "kalau x <b maka PIN hidden")]
    [InlineData("<a \"PIN: 4821>", "<a \"PIN hidden>")]
    [InlineData("<style>PIN: 4821", "<style>PIN hidden")]
    [InlineData("<!-- PIN: 4821 --><p>PIN: 4821</p>", "<!-- PIN: 4821 --><p>PIN hidden</p>")]
    [InlineData("<STYLE>a{}</STYLE ><p>PIN: 4821</p>", "<STYLE>a{}</STYLE ><p>PIN hidden</p>")]
    [InlineData("<styled>PIN: 4821</styled>", "<styled>PIN hidden</styled>")]
    [InlineData("a <b PIN: 4821 <i>x</i>", "a <b PIN hidden <i>x</i>")]
    [InlineData("R&D PIN: 4821 &amp ok", "R&D PIN hidden &amp ok")]
    public void Unusual_markup_is_still_read(string html, string expected) => Assert.Equal(expected, PasscodeMask.Html(html));

    [Fact]
    public void Putting_the_quote_back_is_quick_for_a_huge_repeated_body()
    {
        MailDetailDto Mail(string body) => new(Guid.NewGuid(), Guid.NewGuid(), "S", "", "s", body, true, null, null, null, null, 1, false, true, "inbox", null, null, [], [], []);
        ComposeMailRequest Reply(string body) => new("Re: s", body, [], [], []);
        var original = Mail(string.Concat(Enumerable.Repeat("ab", 300_000)) + "<p>PIN: 4821</p>");
        var given = OutsideHide(original);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var noQuote = Reply(string.Concat(Enumerable.Repeat("ab", 2_000_000)) + "</blockquote>");
        Assert.Same(noQuote.Body, IPop.Api.Notifications.OutsideMailFilter.WithOriginalQuote(noQuote, original).Body);
        var back = IPop.Api.Notifications.OutsideMailFilter.WithOriginalQuote(Reply(noQuote.Body + "<blockquote>" + given.Body + "</blockquote></div></details>"), original);
        Assert.EndsWith("<p>PIN: 4821</p></blockquote></div></details>", back.Body);
        Assert.True(watch.Elapsed < LoadTest.Limit, watch.Elapsed.ToString());
    }

    private static MailDetailDto OutsideHide(MailDetailDto m) => IPop.Api.Notifications.OutsideMailFilter.Hide(m);

    // ── Mail ──

    private sealed record World(User Sender, User Me, User Other, Guid Mail);

    private static async Task<World> SeedAsync(TestDb t, string subject = Subject, string body = Body)
    {
        var (s, me, o) = (t.AddUser("NIK-S"), t.AddUser("NIK-ME"), t.AddUser("NIK-OTH"));
        s.Name = "Sally"; me.Name = "Mia"; o.Name = "Oto";
        t.Db.SaveChanges();
        var sent = await new MailService(t.Verify()).SendAsync(s.Id, new ComposeMailRequest(subject, body, [me.Id.ToString()], [o.Id.ToString()], []), default);
        Assert.True(sent.Success, sent.Error);
        return new World(s, me, o, sent.MailId!.Value);
    }

    [Fact]
    public async Task The_Notifier_reads_a_mail_without_its_password_and_the_web_reads_it_whole()
    {
        using var t = new TestDb();
        var w = await SeedAsync(t);
        await using var host = await Host.StartAsync(t);
        foreach (var path in new[] { $"/api/mail/{w.Mail}", $"/api/mail/threads/{w.Mail}", "/api/mail/folders/inbox" })
        {
            var web = await host.Get(path, w.Me, Browser);
            var app = await host.Get(path, w.Me, Notifier);
            Assert.Contains("Kopi2026", web);
            Assert.DoesNotContain("Kopi2026", app);
            Assert.DoesNotContain(Secret, app);
            Assert.DoesNotContain("aB3xY9", app);
            Assert.DoesNotContain("NIK-S", app);                                              // MailNikFilter still did its part, not a 500
        }
        var (full, hidden) = (Parse(await host.Get($"/api/mail/{w.Mail}", w.Me, Browser)), Parse(await host.Get($"/api/mail/{w.Mail}", w.Me, Notifier)));
        Assert.Contains(Secret, full.GetProperty("body").GetString());
        Assert.Contains("Tiket 102938, rapat 24/12/2026.", hidden.GetProperty("body").GetString());
        Assert.DoesNotContain(Secret, hidden.GetProperty("bodyText").GetString());
        // Same shape: every field the web gets, officialTagIds included.
        Assert.Equal(full.EnumerateObject().Select(p => p.Name), hidden.EnumerateObject().Select(p => p.Name));
        Assert.Contains(Secret, t.Verify().Mails.Single().Body);
    }

    [Fact]
    public async Task Official_tags_survive()
    {
        using var t = new TestDb();
        var w = await SeedAsync(t);
        var tag = Guid.NewGuid();
        var dto = (await new MailService(t.Verify()).GetAsync(w.Me.Id, w.Mail, default))! with { OfficialTagIds = [tag], IsMass = true };
        var hidden = IPop.Api.Notifications.OutsideMailFilter.Hide(dto);
        Assert.Equal([tag], hidden.OfficialTagIds);
        Assert.True(hidden.IsMass);
    }

    /// The Notifier's popup-loaders.js: "Re: " + subject, its own text, then quoteOf(d) with the body it was given.
    [Fact]
    public async Task A_reply_from_the_Notifier_quotes_the_original_to_the_people_who_get_it()
    {
        using var t = new TestDb();
        var w = await SeedAsync(t);
        await using var host = await Host.StartAsync(t);
        var given = Parse(await host.Get($"/api/mail/{w.Mail}", w.Me, Notifier));
        var reply = new
        {
            subject = "Re: " + given.GetProperty("subject").GetString(),
            body = $"<p>Terima kasih, PIN saya: 4821</p><details class=\"mail-quote\"><div class=\"mail-quote-inner\"><blockquote>{given.GetProperty("body").GetString()}</blockquote></div></details>",
            to = new[] { w.Sender.Id.ToString() }, cc = Array.Empty<string>(), bcc = Array.Empty<string>(), inReplyToId = w.Mail, threadRootId = w.Mail,
        };
        Assert.DoesNotContain(Secret, reply.body);

        var res = await host.Post("/api/mail/send", w.Me, Notifier, reply);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var sent = t.Verify().Mails.Single(m => m.InReplyToId == w.Mail);
        Assert.Equal("Re: " + Subject, sent.Subject);
        Assert.Contains("PIN saya: 4821", sent.Body);                                          // what I typed is mine
        Assert.Contains(Secret, sent.Body);
        Assert.Contains("aB3xY9", sent.Body);
        Assert.DoesNotContain("hidden", sent.Body);
    }

    [Fact]
    public async Task A_reply_to_a_mail_I_cannot_open_gets_nothing_from_it()
    {
        using var t = new TestDb();
        var w = await SeedAsync(t);
        var outsider = t.AddUser("NIK-OUT");
        await using var host = await Host.StartAsync(t);
        var hidden = PasscodeMask.Html(MailHtml.ForDisplay(Body));
        var res = await host.Post("/api/mail/send", outsider, Notifier, new { subject = "Re: x", body = hidden, to = new[] { w.Sender.Id.ToString() }, cc = Array.Empty<string>(), bcc = Array.Empty<string>(), inReplyToId = w.Mail });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.DoesNotContain(Secret, t.Verify().Mails.Single(m => m.SenderId == outsider.Id).Body);
    }

    // ── Tickets ──

    [Fact]
    public async Task The_Notifier_reads_tickets_without_passwords_and_the_web_reads_them_whole()
    {
        using var t = new TestDb();
        var me = t.AddUser("NIK-ME");
        await using var host = await Host.StartAsync(t);
        foreach (var path in new[] { $"/api/tickets/{Guid.NewGuid()}/messages?peek=1", $"/api/idesk/tickets/{Guid.NewGuid()}", $"/api/tickets/idesk/{Guid.NewGuid()}/preview", $"/api/tickets/{Guid.NewGuid()}", "/api/tickets" })
        {
            var (web, app) = (await host.Get(path, me, Browser), await host.Get(path, me, Notifier));
            Assert.Contains(Secret, web);
            Assert.DoesNotContain(Secret, app);
            Assert.Contains("hidden", app);
            Assert.Contains("Printer 102938", app);
            Assert.Equal(Parse(web).EnumerateObject().Select(p => p.Name), Parse(app).EnumerateObject().Select(p => p.Name));
        }
    }

    /// The ticket toast and inbox row: "Person\nRizky: “…” · 2 new messages\n#number".
    [Theory]
    [InlineData("password: Santos2026", 1)]
    [InlineData("password: Santos2026", 3)]
    [InlineData("password: rahasia", 1)]
    [InlineData("password: rahasia", 3)]
    [InlineData("PIN: 4821", 2)]
    public void Ticket_toast_text_is_hidden_inside_its_quotes(string said, int count)
    {
        var shown = PasscodeMask.Body(TicketNotificationText.Body("Rizky · Your PIC", TicketNotificationText.ChatSentence("Rizky", said, count), "281026-ORD-0012"));
        Assert.Contains("hidden", shown);
        foreach (var value in new[] { "Santos2026", "rahasia", "4821" }) Assert.DoesNotContain(value, shown);
        Assert.EndsWith("#281026-ORD-0012", shown);
        if (count > 1) Assert.Contains($"{count} new messages", shown);
    }

    [Fact]
    public void A_ticket_toast_cut_in_the_middle_of_a_password_shows_no_part_of_it()
    {
        var shown = PasscodeMask.Body("Rizky\nRizky: “ganti password: San…”\n#281026-ORD-0012");
        Assert.DoesNotContain("San", shown);
    }

    [Fact]
    public async Task The_reply_key_reaches_the_ticket_service_and_an_older_Notifier_may_leave_it_out()
    {
        using var t = new TestDb();
        var me = t.AddUser("NIK-ME");
        await using var host = await Host.StartAsync(t);
        var (path, key) = ($"/api/tickets/{Guid.NewGuid()}/reply", Guid.NewGuid());

        var keyed = await host.Post(path, me, Browser, new { content = "halo", clientRequestId = key });
        var plain = await host.Post(path, me, Notifier, new { content = "halo" });

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (keyed.StatusCode, plain.StatusCode));
        Assert.Equal([key, null], Tickets.ReplyKeys.TakeLast(2));
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    private class Unused : DispatchProxy { protected override object? Invoke(MethodInfo? m, object?[]? a) => m!.ReturnType == typeof(Task) ? Task.CompletedTask : null; }

    /// Answers every read with a ticket that carries a password.
    private class Tickets : DispatchProxy
    {
        private static readonly DateTime At = DateTime.UtcNow;
        private static readonly TicketMessageDto Said = new("m1", "Rina", false, "password: Santos2026 untuk Printer 102938", [], At);
        public static readonly List<Guid?> ReplyKeys = [];
        private static Task<TicketReplyOutcome> Reply(object? key)
        {
            ReplyKeys.Add((Guid?)key);
            return Task.FromResult(new TicketReplyOutcome(TicketReplyKind.Sent, null));
        }
        protected override object? Invoke(MethodInfo? m, object?[]? a) => m!.Name switch
        {
            nameof(ITicketService.ReplyAsync) => Reply(a![3]),
            nameof(ITicketService.GetMessagesAsync) => Task.FromResult<TicketMessagesDto?>(new([Said], 1, null, false, Said)),
            nameof(ITicketService.GetIdeskPreviewAsync) => Task.FromResult(new IdeskPreviewOutcome(IdeskPreviewKind.Ok, new("1", "T1", "Open", "High", null, [Said]))),
            nameof(ITicketService.GetIdeskDetailAsync) => Task.FromResult(new IdeskDetailOutcome(IdeskPreviewKind.Ok, new("1", "T1", "Printer 102938, password: Santos2026", "Open", "High", null, null, null, null, "Rina", At, "<p>PIN: <b>4821</b></p><p>password: Santos2026</p>", null, Said, null))),
            nameof(ITicketService.GetAsync) => Task.FromResult<TicketDetailDto?>(new(Guid.NewGuid(), null, null, "IPOP", "TODO", "HIGH", "it", "IT", "c", "Printer 102938", "password: Santos2026", null, null, null, null, null, null, null, null, At, At, null, null, null, null, [], [])),
            nameof(ITicketService.ListAsync) => Task.FromResult(new TicketListDto([new(Guid.NewGuid(), null, null, "IPOP", "TODO", "HIGH", "it", "IT", "c", "Printer 102938, password: Santos2026", At, At)], At, false, false)),
            _ => throw new NotSupportedException(m.Name),
        };
    }

    private sealed class AllowAll : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", Request.Headers["X-Sub"].ToString()), new Claim("nik", Request.Headers["X-Nik"].ToString())], "test")), "test")));
    }

    private sealed class Host(WebApplication app, HttpClient http) : IAsyncDisposable
    {
        private static object Stub(Type t, Type proxy) => typeof(DispatchProxy).GetMethod("Create", 2, Type.EmptyTypes)!.MakeGenericMethod(t, proxy).Invoke(null, null)!;

        public static async Task<Host> StartAsync(TestDb t)
        {
            var b = WebApplication.CreateBuilder();
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Services.AddScoped(_ => new IPopDbContext(t.Options));
            b.Services.AddScoped<IMailService>(sp => new MailService(sp.GetRequiredService<IPopDbContext>()));
            foreach (var s in new[] { typeof(IFileAccessService), typeof(IAttachmentStore), typeof(IRealtime) }) b.Services.AddSingleton(s, Stub(s, typeof(Unused)));
            b.Services.AddSingleton(typeof(ITicketService), Stub(typeof(ITicketService), typeof(Tickets)));
            b.Services.AddSingleton(new IdeskOptions());
            foreach (var s in new[] { typeof(IPop.Infrastructure.Documents.MailPdfRenderer), typeof(IPop.Infrastructure.Files.AttachmentFileCache) })
                b.Services.AddSingleton(s, System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(s));
            b.Services.AddSingleton<IPermissionEvaluator, AllowAll>();
            b.Services.Configure<MailPrivacyOptions>(o => o.HideNik = true);
            b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
            b.Services.AddAuthorization();
            var app = b.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapMail();
            app.MapTickets();
            await app.StartAsync();
            return new Host(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
        }

        private Task<HttpResponseMessage> Send(HttpMethod method, string path, User user, string agent, object? body = null)
        {
            var req = new HttpRequestMessage(method, path);
            req.Headers.Add("X-Sub", user.Id.ToString()); req.Headers.Add("X-Nik", user.Nik);
            req.Headers.TryAddWithoutValidation("User-Agent", agent);
            if (body is not null) req.Content = JsonContent.Create(body);
            return http.SendAsync(req);
        }

        public async Task<string> Get(string path, User user, string agent)
        {
            var res = await Send(HttpMethod.Get, path, user, agent);
            Assert.True(res.StatusCode == HttpStatusCode.OK, $"{path} {agent}: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
            return await res.Content.ReadAsStringAsync();
        }

        public Task<HttpResponseMessage> Post(string path, User user, string agent, object body) => Send(HttpMethod.Post, path, user, agent, body);
        public async ValueTask DisposeAsync() { http.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }
}
