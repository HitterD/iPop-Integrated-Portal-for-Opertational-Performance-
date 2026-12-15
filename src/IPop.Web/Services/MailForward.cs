using System.Globalization;
using System.Net;
using System.Text;

namespace IPop.Web.Services;

/// The body of a forwarded mail: the "---------- Forwarded message ----------" block with the original From, Date,
/// Subject, To and Cc (as Outlook and Gmail do), then the original body. Bcc is never shown, and neither is an
/// employee id; a hidden recipient list stays "undisclosed recipients" for everyone but the sender.
public static class MailForward
{
    public static string Body(MailDetail d, string? myNik)
    {
        var sb = new StringBuilder("<p><br/></p>");
        sb.Append("<div class=\"mail-fwd-head\">---------- Forwarded message ----------<br/>");
        Row(sb, "From", From(d));
        Row(sb, "Date", (d.SentAt ?? d.ScheduledAt)?.ToLocalTime().ToString("ddd, dd MMM yyyy 'at' HH:mm", CultureInfo.InvariantCulture) ?? "—");
        Row(sb, "Subject", d.Subject);
        if (d.HideRecipients && !d.SenderNik.Equals(myNik, StringComparison.OrdinalIgnoreCase))
            Row(sb, "To", "undisclosed recipients");
        else
        {
            if (Field(d, "to") is { } to) Row(sb, "To", to);
            if (Field(d, "cc") is { } cc) Row(sb, "CC", cc);
        }
        sb.Append("</div><br/>").Append(d.IsHtml ? d.Body : MailAddressing.PlainToHtml(d.Body));
        return sb.ToString();
    }

    private static void Row(StringBuilder sb, string label, string value) =>
        sb.Append("<b>").Append(label).Append(":</b> ").Append(WebUtility.HtmlEncode(value)).Append("<br/>");

    private static string From(MailDetail d)
    {
        var name = MailRecipientLine.GroupTitle(d.SenderName);
        return MailRecipientLine.SenderEmail(d) is { } email ? $"{name} <{email}>" : name;
    }

    /// Names, group names and "+N more" for people the detail does not list; null when the field is empty.
    private static string? Field(MailDetail d, string field)
    {
        var parts = d.Recipients.Where(r => r.RecipientType == field).Select(r => MailRecipientLine.GroupTitle(r.Name)).ToList();
        parts.AddRange(d.RecipientGroups.Where(g => g.Field == field).Select(g => MailRecipientLine.GroupTitle(g.Name)));
        if (field == "to")
        {
            var covered = d.Recipients.Count(r => r.RecipientType is "to" or "cc" or "bcc")
                + d.RecipientGroups.Where(g => g.Field != "bcc").Sum(g => g.Count);
            var more = d.RecipientTotal - covered;
            if (more > 0) parts.Add($"+{more.ToString("N0", CultureInfo.InvariantCulture)} more");
        }
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }
}
