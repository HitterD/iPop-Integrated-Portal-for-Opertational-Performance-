using System.Net;
using Bunit;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// The preview beside the list (W1b): the mail itself with its facts, the ticket's conversation and facts, and one icon
/// per kind of update.
public class NotificationPreviewTests
{
    private static readonly Guid Me = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Dimas = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid MailId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003");
    private static readonly Guid TicketId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000004");

    private sealed class Api : HttpMessageHandler
    {
        public List<FakeRow> Rows { get; } = [];
        public List<string> Calls { get; } = [];
        public object? Mail { get; set; }
        public object? TicketMessages { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            Calls.Add($"{req.Method.Method} {req.RequestUri.PathAndQuery}");
            if (path == "/api/notifications/v1/groups") return FakeGroups.List(Rows, req.RequestUri);
            if (path == "/api/notifications/v1/groups/actions") return FakeGroups.Apply(Rows, await FakeGroups.ReadActionAsync(req, ct));
            if (path == "/api/auth/login") return FakeGroups.Json(new { accessToken = "t", refreshToken = "r", accessTokenExpiresAt = DateTime.UtcNow.AddHours(1), mustChangePassword = false });
            if (path == "/api/directory/me") return FakeGroups.Json(new { name = "Raka", position = "", department = "IT", departmentCode = "IT", site = "", siteCode = "", email = "r@t", status = "on", roles = Array.Empty<string>(), userId = Me, nik = "" });
            if (path == "/api/me/permissions") return FakeGroups.Json(Array.Empty<string>());
            if (path == $"/api/mail/{MailId}" && Mail is not null) return FakeGroups.Json(Mail);
            // What the directory may say about the sender: only the department is shown.
            if (path == $"/api/chat/users/{Dimas}") return FakeGroups.Json(new { nik = "77001", name = "DIMAS ARYASATYA", position = "PLANT MANAGER", department = "Utilities" });
            if (path == $"/api/tickets/{TicketId}") return FakeGroups.Json(new { id = TicketId, ticketNumber = "231226-ICT-0107", status = "IN_PROGRESS", priority = "MEDIUM", assignee = new { name = "Nadia Paramitha" } });
            if (path == $"/api/tickets/{TicketId}/messages") return FakeGroups.Json(TicketMessages!);
            return new(HttpStatusCode.NotFound);
        }
    }

    private static object Mail(string body, int recipientTotal = 5) => new
    {
        id = MailId, senderId = Dimas, senderName = "DIMAS ARYASATYA", senderNik = "77001", subject = "[URGENT] Boiler 2 pressure alarm, line stopped", body,
        recipients = new[] { new { userId = Me, name = "RAKA MAHENDRA", nik = "77002", recipientType = "to" }, new { userId = Guid.NewGuid(), name = "YOGA", nik = "77003", recipientType = "cc" } },
        attachments = new[] { new { fileName = "boiler-2-readings.pdf" } }, recipientTotal,
    };

    private static async Task<(BunitContext Ctx, Api Api, IRenderedComponent<Notifications> Page)> Open(Action<Api> set)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var api = new Api();
        set(api);
        var http = new HttpClient(api) { BaseAddress = new Uri("http://127.0.0.1:1/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        await auth.LoginAsync("77002", "pw", null);
        await auth.LoadMeAsync();
        var toasts = new ToastService();
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(toasts);
        ctx.Services.AddSingleton(new NotificationState(auth, http, toasts, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(new BadgeState(auth));
        ctx.Services.AddSingleton(new NotificationSettingsState());
        ctx.Services.AddSingleton(new OverlayStack());
        ctx.Services.AddSingleton(new PhoneState(ctx.JSInterop.JSRuntime));
        return (ctx, api, ctx.Render<Notifications>());
    }

    private static FakeRow MailRow() => new()
    {
        Title = "Dimas Aryasatya", ActorName = "DIMAS ARYASATYA", ActorId = Dimas, Tags = ["urgent"], TargetUrl = $"/mail?mailId={MailId}",
        // As MailService writes it: "subject — start of the text".
        Body = "[URGENT] Boiler 2 pressure alarm, line stopped — Hi all, The alarm went off.",
    };

    private static Dictionary<string, string> Facts(IRenderedComponent<Notifications> cut) =>
        cut.FindAll(".nf-dt-s .notifs-info > div").ToDictionary(d => d.QuerySelector("dt")!.TextContent.Trim(), d => d.QuerySelector("dd")!.TextContent.Trim());

    [Fact]
    public async Task A_mail_shows_its_subject_text_and_details_without_being_marked_read()
    {
        var (ctx, api, cut) = await Open(a =>
        {
            a.Rows.Add(MailRow());
            a.Mail = Mail("<p>Hi all,</p><p>The alarm went off.<br>Line stopped &amp; isolated.</p><p>Meeting passcode: 482913</p>");
        });
        using var _ = ctx;
        cut.WaitForAssertion(() => Assert.Equal("Boiler 2 pressure alarm, line stopped", cut.Find(".notifs-dt-title").TextContent));
        Assert.StartsWith("Boiler 2 pressure alarm", cut.Find(".notifs-row-body").TextContent);   // the chip says URGENT
        var text = cut.Find(".nf-dt-m .notifs-dt-text").TextContent;
        Assert.StartsWith("Hi all,\n\nThe alarm went off.\nLine stopped & isolated.", text);
        Assert.DoesNotContain("482913", cut.Markup);
        Assert.Equal(new Dictionary<string, string>
        {
            ["From"] = "Dimas Aryasatya", ["Department"] = "Utilities", ["To"] = "You and 4 others", ["Attachment"] = "boiler-2-readings.pdf",
        }, Facts(cut));
        Assert.DoesNotContain("PLANT MANAGER", cut.Markup);
        Assert.DoesNotContain("7700", cut.Markup);   // no NIK
        Assert.DoesNotContain(api.Calls, c => c.StartsWith("POST /api/mail"));

        cut.Find("[data-a=show]").Click();
        Assert.Contains("482913", cut.Find(".nf-dt-m .notifs-dt-text").TextContent);
    }

    /// A password in a table, or on the line under its name, is as secret as one written after a colon (review of #281).
    [Theory]
    [InlineData("<table><tr><td>Username</td><td>mia</td></tr><tr><td><b>Password</b></td><td>Santos2026</td></tr></table>")]
    [InlineData("<div>Password</div><div>Santos2026</div>")]
    [InlineData("<p>Password:</p><p><span>Santos2026</span></p>")]
    public async Task A_password_in_its_own_cell_or_line_is_hidden_until_asked(string body)
    {
        var (ctx, _, cut) = await Open(a => { a.Rows.Add(MailRow()); a.Mail = Mail(body); });
        using var _ = ctx;
        cut.WaitForAssertion(() => Assert.Contains("hidden", cut.Find(".nf-dt-m .notifs-dt-text").TextContent));
        Assert.DoesNotContain("Santos2026", cut.Markup);
        cut.Find("[data-a=show]").Click();
        Assert.Contains("Santos2026", cut.Find(".nf-dt-m .notifs-dt-text").TextContent);
    }

    [Theory]
    [InlineData("<div>Your PIN</div><div>4821</div>", "Your PIN\nhidden")]
    [InlineData("<p><b>Kata sandi</b></p><p>123 456</p>", "Kata sandi\n\nhidden")]
    [InlineData("Username<br>mia<br>Password<br>Santos2026<br>Thanks", "Username\nmia\nPassword\nhidden\nThanks")]
    [InlineData("<div>Pin</div><div>Board meeting at 9</div>", "Pin\nBoard meeting at 9")]
    [InlineData("<div>Spin</div><div>2026</div>", "Spin\n2026")]
    public void A_value_on_the_line_under_its_name_is_hidden(string html, string shown) => Assert.Equal(shown, MailPreviewText.Both(html).Masked);

    [Theory]
    [InlineData("<table><tr><th>Qty</th><td>12</td><td>Pump</td></tr><tr><td>1</td></tr></table>", "Qty 12 Pump\n1")]
    [InlineData("Hi all,<p>The alarm</p>", "Hi all,\nThe alarm")]
    [InlineData("Hi<div>there</div>and<ul><li>one</li></ul>after<h3>Title</h3>text<blockquote>quoted</blockquote>end", "Hi\nthere\nand\n• one\n\nafter\nTitle\ntext\nquoted\n\nend")]
    [InlineData("<div>Regards</div><div>Dimas</div>", "Regards\nDimas")]
    public void Cells_and_blocks_do_not_run_into_each_other(string html, string text) => Assert.Equal(text, MailPreviewText.From(html));

    [Fact]
    public async Task A_mail_that_is_gone_or_not_mine_keeps_what_the_notification_says()
    {
        var (ctx, api, cut) = await Open(a => a.Rows.Add(MailRow()));
        using var _ = ctx;
        cut.WaitForAssertion(() => Assert.Contains(api.Calls, c => c == $"GET /api/mail/{MailId}"));
        cut.WaitForAssertion(() => Assert.Equal("Boiler 2 pressure alarm, line stopped", cut.Find(".notifs-dt-title").TextContent));
        Assert.Equal("Hi all, The alarm went off.", cut.Find(".nf-dt-m .notifs-dt-text").TextContent);
        Assert.Empty(cut.FindAll(".nf-dt-s"));
        Assert.Empty(cut.FindAll(".nf-dt-m .skel"));
    }

    [Fact]
    public async Task A_ticket_shows_its_conversation_and_facts()
    {
        var (ctx, _, cut) = await Open(a =>
        {
            a.Rows.Add(new FakeRow { Category = "tickets", EventType = "ticket.message_created", Title = "Label printer", Body = "Nadia replied\n#231226-ICT-0107", TargetUrl = $"/tickets/{TicketId}" });
            a.TicketMessages = new
            {
                messages = new object[]
                {
                    new { id = "1", sender = (string?)null, mine = true, content = "It prints blank labels.", createdAt = DateTime.UtcNow.AddMinutes(-60), attachments = Array.Empty<string>() },
                    new { id = "2", sender = "Nadia Paramitha", mine = false, content = "", createdAt = DateTime.UtcNow.AddMinutes(-2), attachments = new[] { "label.jpg" } },
                },
                unread = 0, offline = false,
            };
        });
        using var _ = ctx;
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".notifs-msg").Count));
        Assert.Contains("📎 label.jpg", cut.FindAll(".notifs-msg")[1].TextContent);
        Assert.Equal(new Dictionary<string, string>
        {
            ["Ticket"] = "#231226-ICT-0107", ["Status"] = "In progress", ["Priority"] = "Medium", ["Handled by"] = "Nadia Paramitha",
        }, Facts(cut));
        Assert.Contains("facts-first", cut.Find(".nf-dt").ClassList);
    }

    [Theory]
    [InlineData("ticket.sent", "send")]
    [InlineData("ticket.assigned", "user-check")]
    [InlineData("ticket.message_created", "message-square")]
    [InlineData("ticket.resolved", "circle-check-big")]
    [InlineData("ticket.reopened", "rotate-ccw")]
    [InlineData("ticket.send_failed", "triangle-alert")]
    [InlineData("chat.message", "message-circle")]
    [InlineData("chat.mention", "at-sign")]
    [InlineData("project.task_due_tomorrow", "alarm-clock")]
    [InlineData("project.task_unassigned", "user-minus")]
    [InlineData("meeting.invited", "calendar-plus")]
    [InlineData("meeting.cancelled", "calendar-x")]
    [InlineData("meeting.updated", "loader")]
    [InlineData("hub.reply", "message-square")]
    [InlineData("call.missed", "phone-missed")]
    [InlineData("news.published", "newspaper")]
    [InlineData("something.else", "bell")]
    public void Each_kind_of_update_has_its_own_icon(string eventType, string icon) => Assert.Equal(icon, Notifications.UpdateIcon(eventType));

    [Fact]
    public void A_mail_body_becomes_text_with_its_paragraphs_and_nothing_else()
    {
        Assert.Equal("Hi,\n\n• one\n• two\n\nRegards\nDimas",
            MailPreviewText.From("<style>p{color:red}</style><p>Hi,</p>\n<ul><li>one</li><li>two</li></ul><div>Regards</div><div>Dimas</div><script>x()</script>"));
        Assert.Equal("a <b> c", MailPreviewText.From("<span>a &lt;b&gt;&nbsp; c</span><img src=\"http://tracker/x.png\">"));
        Assert.EndsWith("…", MailPreviewText.From(new string('a', MailPreviewText.MaxLength + 50)));
        Assert.Equal("", MailPreviewText.From(null));
    }
}
