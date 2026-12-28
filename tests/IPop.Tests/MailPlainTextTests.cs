using IPop.Api.Notifications;
using IPop.Application.Mail;
using IPop.Application.Notifications;
using IPop.Application.Search;
using IPop.Core.Entities;
using IPop.Infrastructure.Mail;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Search.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// A tag in the middle of a word is not a blank: "pass<b>code</b>" reads as "passcode", and PasscodeMask only knows it as that.
public class MailPlainTextTests
{
    private const string Split = "<p>Halo tim,</p><p>pass<b>code</b>: 483<i>920</i></p><p>Salam</p>";

    [Theory]
    [InlineData("pass<b>code</b>: 483<i>920</i>", "passcode: 483920")]
    [InlineData("<span style=\"color: red\">P</span>IN: <a href=\"#\">48</a>21", "PIN: 4821")]
    [InlineData("H<sub>2</sub>O <mark>hi</mark>gh, <strong>penting</strong>!", "H2O high, penting!")]
    [InlineData("pass&shy;code pass\u200Bword pass<!-- x -->wd", "passcode password passwd")]
    [InlineData("<p title=\"a > b\">Hal<em title='x > y'>o</em></p>", "Halo")]
    public void Inline_tags_do_not_split_a_word(string html, string expected) => Assert.Equal(expected, MailHtml.ToPlainText(html));

    [Theory]
    [InlineData("<p>satu</p><p>dua</p>", "satu dua")]
    [InlineData("satu<br>dua<br/>tiga<hr>empat", "satu dua tiga empat")]
    [InlineData("<div>satu<div>dua</div>tiga</div>", "satu dua tiga")]
    [InlineData("<h1>Judul</h1>isi<ul><li>a</li><li>b</li></ul>", "Judul isi a b")]
    [InlineData("<table><tbody><tr><td>PIN</td><td>4821</td></tr><tr><th>x</th><td>y</td></tr></tbody></table>", "PIN 4821 x y")]
    [InlineData("<dl><dt>PIN</dt><dd>4821</dd></dl>", "PIN 4821")]
    [InlineData("Oke<details class=\"mail-quote\"><summary>Budi wrote:</summary><blockquote>Halo</blockquote></details>", "Oke Budi wrote: Halo")]
    [InlineData("satu<img src=\"/x.png\">dua", "satu dua")]
    [InlineData("satu\r\n  dua&nbsp;tiga &amp; &lt;b&gt;", "satu dua tiga & <b>")]
    [InlineData("Harga 1 < 2 & 3 > 2", "Harga 1 < 2 & 3 > 2")]
    [InlineData("<p>  </p>", "")]
    [InlineData(null, "")]
    public void Lines_cells_and_pictures_still_separate_words(string? html, string expected) => Assert.Equal(expected, MailHtml.ToPlainText(html));

    [Theory]
    [InlineData("<style>p{color:red}</style>satu<script>var x = '<p>';</script >dua", "satudua")]
    [InlineData("<p don't>satu</p> it's", "satu it's")]
    [InlineData("PIN<img alt = \"a > b\">4821</p", "PIN 4821")]
    [InlineData("satu<!-- open <p>dua</p>", "satu")]
    [InlineData("a <3 b </ c <", "a <3 b </ c")]   // a list line cut right after "<"
    public void Odd_markup_reads_as_a_browser_draws_it(string html, string expected) => Assert.Equal(expected, MailHtml.ToPlainText(html));

    [Theory]
    [InlineData("<a \"")]
    [InlineData("<a x='")]
    [InlineData("<!--")]
    [InlineData("<style>")]
    [InlineData("<")]
    [InlineData("</")]
    [InlineData("&#1")]
    public void Broken_or_repeated_markup_is_quick(string piece)
    {
        var html = "<p>satu</p>" + string.Concat(Enumerable.Repeat(piece, 300_000));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.StartsWith("satu", MailHtml.ToPlainText(html));
        Assert.True(watch.Elapsed < LoadTest.Limit, $"{piece}: {watch.Elapsed}");
    }

    [Fact]
    public void A_mail_with_a_large_pasted_picture_is_quick()
    {
        var html = "<p>pass<b>code</b></p><img src=\"data:image/png;base64," + new string('A', 13_000_000) + "\"><p>ok</p>";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("passcode ok", MailHtml.ToPlainText(html));
        Assert.True(watch.Elapsed < LoadTest.Limit, watch.Elapsed.ToString());
    }

    private static async Task<(User Me, Guid Mail)> SendAsync(TestDb t, string body, MailService? service = null)
    {
        var (from, me) = (t.AddUser("NIK-S"), t.AddUser("NIK-ME"));
        var sent = await (service ?? new MailService(t.Verify())).SendAsync(from.Id, new ComposeMailRequest("Rapat", body, [me.Id.ToString()], [], []), default);
        Assert.True(sent.Success, sent.Error);
        return (me, sent.MailId!.Value);
    }

    [Fact]
    public async Task The_list_line_and_the_opened_mail_read_whole_words_and_hide_a_split_passcode_outside_iPop()
    {
        using var t = new TestDb();
        var (me, id) = await SendAsync(t, Split);
        var line = Assert.Single((await new MailService(t.Verify()).GetFolderAsync(me.Id, MailFolder.Inbox, 1, 20)).Items);
        Assert.Equal("Halo tim, passcode: 483920 Salam", line.Snippet);
        Assert.Equal("Halo tim, passcode hidden Salam", OutsideMailFilter.Hide(line).Snippet);

        var mail = (await new MailService(t.Verify()).GetAsync(me.Id, id, default))!;
        Assert.Equal("Halo tim, passcode: 483920 Salam", mail.BodyText);
        var hidden = OutsideMailFilter.Hide(mail);
        Assert.Equal("Halo tim, passcode hidden Salam", hidden.BodyText);
        Assert.Equal("Halo tim, passcode hidden Salam", MailHtml.ToPlainText(hidden.Body));
    }

    [Fact]
    public async Task A_list_line_cut_inside_a_tag_shows_nothing_of_the_tag()
    {
        using var t = new TestDb();
        // The list reads the first 4000 characters of the body; the cut lands in the title of the second paragraph.
        var (me, _) = await SendAsync(t, "<p>pass<b>word</b> baru</p><p title=\"a > " + new string('z', 5000) + "\">akhir</p>");
        var line = Assert.Single((await new MailService(t.Verify()).GetFolderAsync(me.Id, MailFolder.Inbox, 1, 20)).Items);
        Assert.Equal("password baru", line.Snippet);
    }

    [Fact]
    public async Task Search_shows_whole_words()
    {
        using var t = new TestDb();
        var (me, _) = await SendAsync(t, Split);
        var hit = Assert.Single((await new MailSearchProvider(t.Verify()).SearchAsync(new SearchQuery(me.Id, "halo", 1, 20), default)).Items);
        Assert.Contains("passcode: 483920", hit.Snippet);
    }

    private sealed class Hasher : IPop.Application.Auth.IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string password, string hash) => false;
    }

    private sealed class Quiet : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task The_notification_reads_whole_words_and_hides_a_split_passcode_outside_iPop()
    {
        using var t = new TestDb();
        var db = t.Verify();
        var service = new MailService(db, new NotificationGatewayService(db, new Hasher(), NullLogger<NotificationGatewayService>.Instance, new Quiet()));
        await SendAsync(t, Split, service);
        await service.ProcessNotifyJobsAsync(default);
        var message = Assert.Single(t.Verify().NotificationRequests.Select(r => r.Body));
        Assert.Equal("Rapat — Halo tim, passcode: 483920 Salam", message);
        Assert.Equal("Rapat — Halo tim, passcode hidden Salam", PasscodeMask.Body(message));
    }
}
