using IPop.Application.Auth;
using IPop.Application.News;
using IPop.Application.Notifications;
using IPop.Application.Search;
using IPop.Core.Entities;
using IPop.Infrastructure.News;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Search.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// POST /api/news has no body format, so a post made through it is stored as "plain" even when the body is HTML. Every place that
/// shows such a post reads it as HTML, through the News allow-list; the row itself is never rewritten.
public sealed class NewsPlainMarkupTests
{
    private const string Memo = "<p style=\"margin:0\">Dear all,</p><p>Office is <b>closed</b> on Friday.</p><script>alert(1)</script>";

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string password, string hash) => password == hash;
    }

    private sealed class Silent : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static NewsService News(TestDb t)
    {
        var db = t.Verify();
        return new NewsService(db, new NotificationGatewayService(db, new Hasher(), NullLogger<NotificationGatewayService>.Instance, new Silent()));
    }

    private static async Task<(Guid Id, User Hr, User Reader)> PublishAsync(TestDb t, string body)
    {
        var hr = t.AddHr("HR1");
        var reader = t.AddUser("READER");
        t.SignIn(reader.Id);   // an account that never signed in gets no announcement
        var made = await News(t).CreateAsync(hr.Id, new CreateNewsRequest("memo", "Aturan", body,
            Targets: [new NewsTargetInput("user", reader.Id.ToString())], Mode: "publish"), default);
        Assert.True(made.Success, made.Error);
        return (made.News!.Id, hr, reader);
    }

    private static async Task<string> NotifiedAsync(TestDb t)
    {
        await using var db = t.Verify();
        return (await db.NotificationRequests.SingleAsync()).Body;
    }

    [Fact]
    public async Task Html_body_reaches_the_reader_as_sanitized_html_and_the_row_stays()
    {
        using var t = new TestDb();
        var (id, _, reader) = await PublishAsync(t, Memo);

        var detail = (await News(t).GetAsync(id, reader.Id, default))!;
        Assert.Equal("html", detail.BodyFormat);
        Assert.Contains("<b>closed</b>", detail.Body);
        Assert.DoesNotContain("script", detail.Body);

        var item = Assert.Single((await News(t).ListAsync(reader.Id, new NewsListFilter(), default)).Items);
        Assert.Equal("html", item.BodyFormat);
        Assert.Equal("Dear all, Office is closed on Friday.", item.Summary);

        await using var db = t.Verify();
        var row = await db.NewsPosts.SingleAsync(p => p.Id == id);
        Assert.Equal((Memo, "plain"), (row.Body, row.BodyFormat));
    }

    [Fact]
    public async Task Notification_is_cut_after_the_markup_is_gone()
    {
        using var t = new TestDb();
        await PublishAsync(t, "<p style=\"margin:0;font-family:Arial,Helvetica,sans-serif;font-size:14px;color:#222222\">" + new string('a', 119) + "</p><p>bcd</p>");
        Assert.Equal(new string('a', 119) + " ...", await NotifiedAsync(t));
    }

    [Fact]
    public async Task Notification_keeps_a_formatted_passcode_maskable()
    {
        using var t = new TestDb();
        await PublishAsync(t, "<p>pass<b>code</b> 48<i>39</i>20</p>");
        var stored = await NotifiedAsync(t);
        Assert.Equal("passcode 483920", stored);
        Assert.DoesNotContain("483920", PasscodeMask.Body(stored));
    }

    [Fact]
    public async Task Search_snippet_reads_as_text()
    {
        using var t = new TestDb();
        var (_, _, reader) = await PublishAsync(t, Memo);
        var page = await new NewsSearchProvider(t.Verify()).SearchAsync(new SearchQuery(reader.Id, "friday", 1, 20), default);
        Assert.DoesNotContain("<", Assert.Single(page.Items).Snippet);
    }

    [Fact]
    public async Task Composer_opens_it_as_html()
    {
        using var t = new TestDb();
        var (id, hr, _) = await PublishAsync(t, Memo);
        var draft = await new NewsComposerService(t.Verify(), News(t)).CreateDraftAsync(hr.Id, new CreateNewsDraftRequest(id), default);
        Assert.True(draft.Success, draft.Error);
        Assert.Equal("html", draft.Draft!.Snapshot.BodyFormat);
        Assert.DoesNotContain("script", draft.Draft.Snapshot.Body);
    }

    [Fact]
    public async Task The_api_can_still_patch_what_it_posted()
    {
        using var t = new TestDb();
        var (id, hr, _) = await PublishAsync(t, Memo);
        var edit = await News(t).UpdateAsync(hr.Id, id, new UpdateNewsRequest(Body: "<p>New <b>text</b></p>"), default);
        Assert.True(edit.Success, edit.Error);
        Assert.Equal(("<p>New <b>text</b></p>", "html"), (edit.News!.Body, edit.News.BodyFormat));
    }

    [Theory]
    [InlineData("Dear all,\n\nPlease be on time.")]
    [InlineData("a < b and c > d")]
    [InlineData("Fill in <nama> and <NIK>")]
    [InlineData("Stock <b and c> left & right")]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("<p><img src=\"https://example.test/a.png\"></p>")]   // nothing would be left to read
    [InlineData("")]
    public void Other_plain_bodies_stay_exactly_as_typed(string body) =>
        Assert.Equal((body, "plain"), NewsHtml.Normalize(body, "plain"));

    [Theory]
    [InlineData("<p>One</p>", "<p>One</p>")]
    [InlineData("One<br>Two", "One<br>Two")]
    [InlineData("Dear all,\r\nplease <b>read</b>\nthis", "Dear all,<br>please <b>read</b><br>this")]   // typed line breaks survive
    [InlineData("<p>One</p>\n<p>Two</p>", "<p>One</p>\n<p>Two</p>")]
    [InlineData("<P onclick=\"x()\">One</P>", "<p>One</p>")]
    [InlineData("<a href=\"javascript:x()\">One</a>", "<a>One</a>")]
    public void Plain_bodies_with_markup_become_sanitized_html(string body, string html) =>
        Assert.Equal((html, "html"), NewsHtml.Normalize(body, "plain"));

    /// The sanitizer drops a tag it does not know with everything in it; the author's words must survive that.
    [Theory]
    [InlineData("<p>Dear <nama>, the office closes on Friday. Bring your badge.</p>", "<p>Dear &lt;nama&gt;, the office closes on Friday. Bring your badge.</p>")]
    [InlineData("<p>Hello</p><p><font color=\"red\">Gate B is closed.</font> Use gate A.</p>", "<p>Hello</p><p>Gate B is closed. Use gate A.</p>")]
    [InlineData("Use <br> for a new line, fill in <Kode> and send it to HR.", "Use <br> for a new line, fill in &lt;Kode&gt; and send it to HR.")]
    [InlineData("<p>Mail <budi@santos.co.id> for help today.</p>", "<p>Mail &lt;budi@santos.co.id&gt; for help today.</p>")]
    [InlineData("<p>See <https://x.test/a> now.</p>", "<p>See &lt;https://x.test/a&gt; now.</p>")]
    [InlineData("<p>One</p><center>Two</center><section><p>Three</p></section>", "<p>One</p><div>Two</div><div><p>Three</p></div>")]
    [InlineData("<p>One</p><dl><dt>Two</dt><dd>Three</dd></dl><label>Four</label>", "<p>One</p><div><div>Two</div><div>Three</div></div>Four")]
    [InlineData("<p class=\"MsoNormal\">One<o:p>Two</o:p></p>", "<p class=\"MsoNormal\">OneTwo</p>")]
    [InlineData("<p>Stock <b and c> left</p>", "<p>Stock &lt;b and c&gt; left</p>")]
    [InlineData("<p>One</p> 3 <5 and a <b", "<p>One</p> 3 &lt;5 and a &lt;b")]
    [InlineData("<p>One</p><iframe src=\"https://x.test\">Two</iframe><textarea>Three</textarea>", "<p>One</p>TwoThree")]
    [InlineData("<style>p{}</style><p>One</p><svg><path d=\"M0\"/></svg><!-- no -->", "<p>One</p>")]
    [InlineData("<p>One</p><scr<script></script>ipt>alert(1)</script>", "<p>One</p>&lt;script&gt;alert(1)&lt;/script&gt;")]   // put together again: text, never a tag
    public void No_word_is_lost(string body, string html)
    {
        Assert.Equal((html, "html"), NewsHtml.Normalize(body, "plain"));
        Assert.Equal(html, NewsHtml.Sanitize(html));   // safe as it stands
    }

    [Fact]
    public async Task Summary_of_a_long_body_equals_the_one_of_the_whole_text()
    {
        using var t = new TestDb();
        var (_, _, reader) = await PublishAsync(t, string.Concat(Enumerable.Range(0, 500).Select(i => $"<p>Line <b>{i}</b></p>")));
        var item = Assert.Single((await News(t).ListAsync(reader.Id, new NewsListFilter(), default)).Items);
        Assert.StartsWith("Line 0 Line 1 Line 2 ", item.Summary);
        Assert.InRange(item.Summary.Length, 150, 161);
    }

    [Theory]
    [InlineData("pass<b>code</b>", "passcode")]
    [InlineData("<label>p</label>ass<font color=\"red\">code</font>", "passcode")]
    [InlineData("p<span style=\"color:red\">ass</span><i>co</i>de", "passcode")]
    [InlineData("pass<wbr>code pass<!-- x -->word", "passcode password")]
    [InlineData("pass&shy;code pass\u200Bword", "passcode password")]
    [InlineData("<a title=\"a > b\" href=\"https://x.test\">link</a>ed", "linked")]
    [InlineData("one<br>two<br/>three", "one two three")]
    [InlineData("<p>one</p><p>two</p><div>three</div>four", "one two three four")]
    [InlineData("<ul><li>one</li><li>two</li></ul>", "one two")]
    [InlineData("<table><tr><td>PIN</td><td>4821</td></tr></table>", "PIN 4821")]
    [InlineData("<h2>Title</h2>text<hr>end", "Title text end")]
    [InlineData("a &lt; b &amp; c&nbsp;d", "a < b & c d")]
    [InlineData("<style>p{color:red}</style>text<script>x()</script>", "text")]
    public void Only_blocks_and_breaks_separate_words(string html, string text) =>
        Assert.Equal(text, NewsHtml.ToPlainText(html, "html"));
}
