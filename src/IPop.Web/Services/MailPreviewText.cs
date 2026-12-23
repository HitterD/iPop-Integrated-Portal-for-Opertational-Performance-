using System.Net;
using System.Text.RegularExpressions;

namespace IPop.Web.Services;

/// A mail body as plain text with its paragraphs, for the preview on /notifications. The mail API's own bodyText puts
/// everything on one line. The result is text, never markup: nothing in it is rendered or fetched.
public static partial class MailPreviewText
{
    public const int MaxLength = 3000;

    [GeneratedRegex(@"<(style|script|head)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Hidden();
    [GeneratedRegex(@"<br\s*/?>|</(div|li|tr|h[1-6])\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex LineEnd();
    [GeneratedRegex(@"</(p|blockquote|table|ul|ol)\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex ParagraphEnd();
    [GeneratedRegex(@"<li\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ListItem();
    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tag();
    [GeneratedRegex(@"[^\S\n]+")]
    private static partial Regex Blanks();
    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex Gaps();

    public static string From(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        // Source line breaks mean nothing in HTML; only the tags decide where a line ends.
        var text = Hidden().Replace(html, " ").Replace('\r', ' ').Replace('\n', ' ');
        text = ListItem().Replace(text, "• ");
        text = ParagraphEnd().Replace(text, "\n\n");
        text = LineEnd().Replace(text, "\n");
        text = WebUtility.HtmlDecode(Tag().Replace(text, ""));
        text = string.Join('\n', Blanks().Replace(text, " ").Split('\n').Select(l => l.Trim()));
        text = Gaps().Replace(text, "\n\n").Trim();
        return text.Length <= MaxLength ? text : text[..(char.IsHighSurrogate(text[MaxLength - 1]) ? MaxLength - 1 : MaxLength)].TrimEnd() + "…";
    }
}
