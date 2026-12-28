using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;

namespace IPop.Infrastructure.News;

/// Reading a body as words, and telling which "plain" bodies are really HTML.
public static partial class NewsHtml
{
    // Tags that start a new line or cell. Every other tag stands inside a word as far as the reader can see: "pass<b>code</b>" is
    // one word, and PasscodeMask only knows it as one.
    private static readonly HashSet<string> Separating = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "br", "hr", "h1", "h2", "h3", "h4", "h5", "h6", "ul", "ol", "li", "dl", "dt", "dd", "blockquote", "pre", "table", "thead",
        "tbody", "tfoot", "tr", "td", "th", "caption", "figure", "figcaption", "section", "article", "header", "footer", "address", "main", "nav", "aside",
    };

    private const string Lines = "p|div|h[1-6]|ul|ol|li|blockquote|pre|table|thead|tbody|tfoot|tr|td|th|figure";
    private const string Known = Lines + "|br|hr|b|strong|i|em|u|s|strike|del|ins|sub|sup|mark|small|span|font|code|a|figcaption|caption";

    // A known closing tag, a known tag with an attribute, or an opening tag nobody writes as a placeholder. "<nama>", "a < b" and
    // "<b and c>" are text.
    private static readonly Regex Markup = new(
        $@"</(?:{Known})\s*>|<(?:{Known})\s+[a-z][a-z0-9:-]*\s*=\s*[""'\w#]|<(?:p|div|br|hr|h[1-6]|ul|ol|li|blockquote|span|strong|em)\s*/?>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex LineTag = new(
        $@"<(?:{Lines}|br|hr)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// The body and the format to read it in. <c>POST /api/news</c> has no format field, so HTML sent to it is stored as "plain";
    /// such a body comes back sanitized, as "html". Everything else is returned as it is, and rows are never rewritten.
    /// An "html" result still goes through <see cref="Sanitize"/> before it is rendered, like any other html body.
    /// </summary>
    public static (string Body, string Format) Normalize(string? body, string? bodyFormat)
    {
        body ??= "";
        if (string.Equals(bodyFormat, BodyFormatHtml, StringComparison.OrdinalIgnoreCase)) return (body, BodyFormatHtml);
        if (!Markup.IsMatch(body)) return (body, BodyFormatPlain);

        var prepared = KeepWords(body);
        var html = Sanitize(prepared);
        // Typed text with a <b> or a link in it: its line breaks are real ones.
        if (!LineTag.IsMatch(html)) html = html.Replace("\r\n", "\n").Replace("\n", "<br>");
        // Nothing left to read (a lone image or script), a word lost on the way, or too long to store or edit: show what was typed.
        var words = Solid(Words(html));
        return html.Length > MaxBodyChars || words.Length == 0 || words != Solid(Words(prepared)) ? (body, BodyFormatPlain) : (html, BodyFormatHtml);
    }

    /// The text of an html body, with a blank at every line or cell. Read from the DOM, so attributes, comments and entities are
    /// taken the way a browser takes them.
    private static string Words(string html)
    {
        var text = new StringBuilder(html.Length);
        // Not recursive: nesting depth is whatever was sent.
        var root = (INode?)Parser.ParseDocument(html).Body;
        for (var node = root; node is not null;)
        {
            var skip = node is IElement { LocalName: "style" or "script" or "template" };
            if (node is IElement open && Separating.Contains(open.LocalName)) text.Append(' ');
            if (node is IText t)
                foreach (var c in t.Data)
                    if (c is not ('\u00AD' or '\u200B' or '\uFEFF')) text.Append(c);   // invisible, but it would split a word

            if (!skip && node.FirstChild is { } child) { node = child; continue; }
            while (node is not null && node != root && node.NextSibling is null)
            {
                node = node.Parent;
                if (node is IElement close && Separating.Contains(close.LocalName)) text.Append(' ');
            }
            node = node == root ? null : node?.NextSibling;
        }
        return text.ToString();
    }
}
