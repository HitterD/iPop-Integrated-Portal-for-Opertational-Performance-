using IPop.Web.Services;
using Xunit;
using WebMail = IPop.Web.Services;

namespace IPop.Tests;

public sealed class MailForwardTests
{
    private static MailDetail Mail(bool hide = false, int total = 0, params WebMail.MailRecipient[] r) => new(
        Guid.NewGuid(), MailIds.Of("1001"), "ADRIO PUTRA", "1001", "Laporan <Q3>", "<p>isi</p>", true, null,
        new DateTime(2026, 12, 10, 3, 4, 0, DateTimeKind.Utc), null, null, 0, false, true, "inbox", null, null, r, [], [])
    { HideRecipients = hide, RecipientTotal = total };

    private static WebMail.MailRecipient R(string name, string type, string nik = "9", string email = "") => new(MailIds.Of(nik), name, nik, email, type);

    [Fact]
    public void Block_has_From_Date_Subject_To_Cc_then_the_original_body_and_never_Bcc()
    {
        var d = Mail(false, 3,
            R("ADRIO PUTRA", "from", "1001", "adrio@santos.co.id"), R("Budi Santoso", "to"), R("Citra Dewi", "cc"), R("Rahasia Orang", "bcc"));
        var html = MailForward.Body(d, MailIds.Of("9"));
        Assert.Contains("---------- Forwarded message ----------", html);
        Assert.Contains("<b>From:</b> Adrio Putra &lt;adrio@santos.co.id&gt;", html);
        Assert.Contains("<b>Subject:</b> Laporan &lt;Q3&gt;", html);
        Assert.Contains("<b>To:</b> Budi Santoso", html);
        Assert.Contains("<b>CC:</b> Citra Dewi", html);
        Assert.Contains("<b>Date:</b>", html);
        Assert.DoesNotContain("Rahasia", html);
        Assert.EndsWith("<p>isi</p>", html);
        Assert.True(html.IndexOf("From:") < html.IndexOf("Subject:") && html.IndexOf("Subject:") < html.IndexOf("To:"));
    }

    [Fact]
    public void Hidden_recipient_list_is_undisclosed_unless_the_sender_forwards()
    {
        var d = Mail(true, 2, R("Budi Santoso", "to"));
        Assert.Contains("undisclosed recipients", MailForward.Body(d, MailIds.Of("9")));
        Assert.DoesNotContain("Budi", MailForward.Body(d, MailIds.Of("9")));
        Assert.Contains("Budi Santoso", MailForward.Body(d, MailIds.Of("1001")));
    }

    [Fact]
    public void People_the_detail_does_not_list_are_counted_not_dropped_and_ids_stay_hidden()
    {
        var d = Mail(false, 60, R("Budi Santoso", "to", "7"), R("ADRIO", "from", "1001", "1001@santos.co.id"));
        var html = MailForward.Body(d, MailIds.Of("9"));
        Assert.Contains("+59 more", html);
        Assert.DoesNotContain("1001@", html); // an address made of the employee id is not shown
    }
}
