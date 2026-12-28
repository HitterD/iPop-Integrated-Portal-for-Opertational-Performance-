using System.Net;

namespace IPop.Web.Services;

/// A template body is typed in a plain box, the editor wants HTML: keep the line breaks and never let typed "<" become markup.
public static class MailTemplateBody
{
    public static string ToHtml(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        var lines = body.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        return string.Concat(lines.Select(l => $"<p>{(l.Length == 0 ? "<br>" : WebUtility.HtmlEncode(l))}</p>"));
    }
}
