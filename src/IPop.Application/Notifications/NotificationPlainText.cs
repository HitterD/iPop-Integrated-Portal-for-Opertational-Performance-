using System.Net;
using System.Text;

namespace IPop.Application.Notifications;

/// The words of a news or memo notification. A post made through the API may carry markup in a "plain" body, and the stored
/// notification has it too, cut at some length ("&lt;p&gt;Dear all&lt;/p&gt;&lt;p sty..."). Rows are never rewritten: every
/// place that hands the text out calls <see cref="Of"/>, before <see cref="PasscodeMask"/>, so markup cannot stand between
/// "passcode" and its value. The result is text, never HTML: whoever shows it must escape it.
public static class NotificationPlainText
{
    private static readonly HashSet<string> Blocks = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "br", "hr", "h1", "h2", "h3", "h4", "h5", "h6", "ul", "ol", "li", "blockquote", "pre", "table", "thead", "tbody", "tfoot",
        "tr", "caption", "section", "article", "header", "footer", "figure", "figcaption", "html", "head", "body",
    };
    private static readonly HashSet<string> Inline = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "b", "strong", "i", "em", "u", "s", "strike", "del", "ins", "sub", "sup", "mark", "small", "span", "font", "code", "label", "img",
        "wbr", "td", "th", "col", "colgroup", "video", "audio", "source", "iframe", "o:p", "style", "script",
    };
    /// Opening tags nobody writes as a placeholder: without a closing tag they already say "this is markup".
    private static readonly HashSet<string> Plainly = new(StringComparer.OrdinalIgnoreCase)
        { "p", "div", "br", "hr", "h1", "h2", "h3", "h4", "h5", "h6", "ul", "ol", "li", "blockquote", "span", "strong", "em" };
    private static readonly string[] CutEntities = ["&nbsp;", "&amp;", "&lt;", "&gt;", "&quot;", "&apos;", "&#39;"];

    private enum Kind { Text, Opening, Closing }

    /// Only news and memos: a chat message or mail subject that says "&lt;p&gt;" means it.
    public static string Of(string? eventType, string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var e = (eventType ?? "").Trim();
        return e.StartsWith("news.", StringComparison.OrdinalIgnoreCase) || e.StartsWith("memo.", StringComparison.OrdinalIgnoreCase)
            || e.Equals("news", StringComparison.OrdinalIgnoreCase) ? Of(text) : text;
    }

    /// Text without markup keeps every character ("a &lt; b", "&lt;nama&gt;"); only its entities are read.
    public static string Of(string text) =>
        text.Contains('<') && IsMarkup(text) ? Strip(text) : text.Contains('&') ? WebUtility.HtmlDecode(text) : text;

    /// A known closing tag, a known tag with attributes, or one from <see cref="Plainly"/>.
    private static bool IsMarkup(string text)
    {
        for (var i = text.IndexOf('<'); i >= 0; i = text.IndexOf('<', i + 1))
            if (Tag(text, i, out var name, out var attributes) is var (kind, _)
                && (kind == Kind.Closing || kind == Kind.Opening && (attributes || Plainly.Contains(name)))) return true;
        return false;
    }

    private static string Strip(string html)
    {
        var text = new StringBuilder(html.Length);
        var (cells, comments) = (0, true);
        void Break() { while (text.Length > 0 && text[^1] == ' ') text.Length--; if (text.Length > 0 && text[^1] != '\n') text.Append('\n'); }
        void Add(string run)
        {
            foreach (var c in WebUtility.HtmlDecode(run))
            {
                if (c is '\u00AD' or '\u200B' or '\uFEFF') continue;   // nothing to see, but it would split a word
                if (!char.IsWhiteSpace(c)) text.Append(c);
                else if (text.Length > 0 && text[^1] is not (' ' or '\n')) text.Append(' ');   // as a browser draws it
            }
        }

        var end = CutEnd(html, out var dots);
        var at = 0;
        for (var i = html.IndexOf('<'); i >= 0 && i < end;)
        {
            if (comments && string.CompareOrdinal(html, i, "<!--", 0, 4) == 0)
            {
                var close = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                if (close < 0) comments = false;   // never closed: it is text, and is not looked for again
                else { Add(html[at..i]); at = close + 3; i = html.IndexOf('<', at); continue; }
            }
            var (kind, next) = Tag(html, i, out var name, out _);
            if (kind == Kind.Text) { i = html.IndexOf('<', i + 1); continue; }
            Add(html[at..i]);
            at = next;
            if (kind == Kind.Opening && (Is(name, "style") || Is(name, "script")))
                at = html.IndexOf("</" + name, next, StringComparison.OrdinalIgnoreCase) is >= 0 and var close ? close : end;
            else if (Blocks.Contains(name)) { cells = 0; Break(); }
            else if (kind == Kind.Opening && (Is(name, "td") || Is(name, "th")) && cells++ > 0)
                text.Append(text.Length == 0 || text[^1] is ':' or '=' or '\n' or ' ' ? " " : ": ");   // "PIN | 4821" reads "PIN: 4821", as in PasscodeMask.Html
            i = at < html.Length ? html.IndexOf('<', at) : -1;
        }
        if (at < end) Add(html[at..end]);
        return text.ToString().Trim() + (text.Length > 0 ? dots : "");
    }

    private static bool Is(string name, string other) => name.Equals(other, StringComparison.OrdinalIgnoreCase);

    /// Where the text ends when a tag or entity was cut in half by a preview ("...&lt;span sty...", "...&amp;nb...").
    private static int CutEnd(string html, out string dots)
    {
        dots = html.EndsWith("...", StringComparison.Ordinal) ? "..." : html.EndsWith('…') ? "…" : "";
        if (dots.Length == 0) return html.Length;
        var end = html.Length - dots.Length;
        if (html.LastIndexOf('<', end - 1 < 0 ? 0 : end - 1) is >= 0 and var open && html.IndexOf('>', open) < 0 && IsHalfTag(html.AsSpan(open + 1, end - open - 1))) return open;
        if (html.LastIndexOf('&', end - 1 < 0 ? 0 : end - 1) is >= 0 and var amp && end - amp is > 1 and < 6)
            foreach (var entity in CutEntities)
                if (entity.AsSpan().StartsWith(html.AsSpan(amp, end - amp), StringComparison.Ordinal)) return amp;
        return end;
    }

    private static bool IsHalfTag(ReadOnlySpan<char> rest)
    {
        if (rest.StartsWith("!--", StringComparison.Ordinal)) return true;
        if (rest.Length > 0 && rest[0] == '/') rest = rest[1..];
        var length = 0;
        while (length < rest.Length && (char.IsAsciiLetterOrDigit(rest[length]) || rest[length] == ':')) length++;
        var name = rest[..length].ToString();
        if (length < rest.Length) return Known(name) && (rest.Contains('=') || rest[length..].Trim().IsEmpty);
        return Blocks.Concat(Inline).Any(t => t.StartsWith(name, StringComparison.OrdinalIgnoreCase));
    }

    private static bool Known(string name) => Blocks.Contains(name) || Inline.Contains(name);

    /// The tag at this "&lt;" and the place just past it. Strict on purpose: a known name, then only name="value" pairs, so
    /// "&lt;nama&gt;", "5 &lt; p" and "&lt;b and c&gt;" stay text.
    private static (Kind Kind, int Next) Tag(string html, int at, out string name, out bool attributes)
    {
        (name, attributes) = ("", false);
        var i = at + 1;
        var closing = i < html.Length && html[i] == '/';
        if (closing) i++;
        var start = i;
        while (i < html.Length && i - start < 12 && (char.IsAsciiLetterOrDigit(html[i]) || html[i] == ':')) i++;
        name = html[start..i];
        if (!Known(name)) return (Kind.Text, at);
        while (true)
        {
            var before = i;
            while (i < html.Length && (char.IsWhiteSpace(html[i]) || html[i] == '/')) i++;
            if (i >= html.Length) return (Kind.Text, at);
            if (html[i] == '>') return (closing ? Kind.Closing : Kind.Opening, i + 1);
            if (i == before) return (Kind.Text, at);
            while (i < html.Length && (char.IsAsciiLetterOrDigit(html[i]) || html[i] is '-' or '_' or ':')) i++;
            while (i < html.Length && html[i] == ' ') i++;
            if (i >= html.Length || html[i] != '=') return (Kind.Text, at);
            i++;
            while (i < html.Length && html[i] == ' ') i++;
            if (i >= html.Length) return (Kind.Text, at);
            attributes = true;
            if (html[i] is '"' or '\'')
            {
                var value = i + 1;
                // Stored before MeetingLinkMask stopped at a quote: <a href="Meeting link now</a>. The label is all there is to read.
                if (string.CompareOrdinal(html, value, MeetingLinkMask.Label, 0, MeetingLinkMask.Label.Length) == 0
                    && value + MeetingLinkMask.Label.Length is var label && (label >= html.Length || html[label] != html[i])) return (Kind.Opening, value);
                i = html.IndexOf(html[i], value);
                if (i < 0) return (Kind.Text, at);
                i++;
            }
            else while (i < html.Length && !char.IsWhiteSpace(html[i]) && html[i] is not ('>' or '<' or '"' or '\'')) i++;
        }
    }
}
