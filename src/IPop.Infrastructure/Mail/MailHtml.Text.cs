using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace IPop.Infrastructure.Mail;

public static partial class MailHtml
{
    // Tags that start a new line or cell, and pictures. Every other tag stands inside a word as far as the reader can see:
    // "pass<b>code</b>" is one word, and PasscodeMask only knows it as one. The same rule as NewsHtml.Words.
    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> Separating = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "br", "hr", "h1", "h2", "h3", "h4", "h5", "h6", "ul", "ol", "li", "dl", "dt", "dd", "blockquote", "pre", "table", "thead",
        "tbody", "tfoot", "tr", "td", "th", "caption", "figure", "figcaption", "section", "article", "header", "footer", "address", "main", "nav", "aside",
        "details", "summary", "center", "form", "fieldset", "legend", "option", "img",
    }.GetAlternateLookup<ReadOnlySpan<char>>();

    // Soft hyphen, zero-width space, byte order mark: invisible, but they would split a word.
    [GeneratedRegex(@"[\u00AD\u200B\uFEFF]+")]
    private static partial Regex Invisible();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Blanks();

    /// The body as one line of text: list lines, search, notifications. Read in one pass and not from the DOM: a page of the mail
    /// list takes 20 times longer with a parser. What a cut leaves open at the end ("&lt;p cla") is dropped, as a browser does.
    public static string ToPlainText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var text = new StringBuilder();
        for (var at = 0; at < html.Length;)
        {
            var tag = html.IndexOf('<', at);
            if (tag < 0) tag = html.Length;
            text.Append(html, at, tag - at);
            if (tag >= html.Length) break;

            var name = tag + 1;
            if (string.CompareOrdinal(html, tag, "<!--", 0, 4) == 0) { at = After(html, "-->", tag + 4); continue; }
            var closing = name < html.Length && html[name] == '/';
            if (closing) name++;
            if (name < html.Length && !char.IsAsciiLetter(html[name]) && html[name] is not ('!' or '?')) { text.Append(html, tag, name - tag); at = name; continue; }   // "1 < 2"

            var end = name;
            while (end < html.Length && char.IsAsciiLetterOrDigit(html[end])) end++;
            var tagName = html.AsSpan(name, end - name);
            if (Separating.Contains(tagName)) text.Append(' ');
            at = TagEnd(html, end);
            if (!closing && tagName.Equals("style", StringComparison.OrdinalIgnoreCase)) at = After(html, "</style", at);
            else if (!closing && tagName.Equals("script", StringComparison.OrdinalIgnoreCase)) at = After(html, "</script", at);
        }
        return Blanks().Replace(Invisible().Replace(WebUtility.HtmlDecode(text.ToString()), ""), " ").Trim();
    }

    /// Past the next "what" and, for a closing tag, its ">"; the end of the text when there is none.
    private static int After(string html, string what, int from)
    {
        var found = html.IndexOf(what, Math.Min(from, html.Length), StringComparison.OrdinalIgnoreCase);
        return found < 0 ? html.Length : what[0] == '<' ? TagEnd(html, found + what.Length) : found + what.Length;
    }

    /// Just past the ">" of a tag; one inside a quoted value (title="a > b") does not count.
    private static int TagEnd(string html, int at)
    {
        var value = false;   // right after "=": only there does a quote open a value
        for (; at < html.Length; at++)
        {
            var c = html[at];
            if (c == '>') return at + 1;
            if (value && c is ('"' or '\''))
            {
                at = html.IndexOf(c, at + 1);
                if (at < 0) return html.Length;
            }
            if (!char.IsWhiteSpace(c)) value = c == '=';
        }
        return html.Length;
    }
}
