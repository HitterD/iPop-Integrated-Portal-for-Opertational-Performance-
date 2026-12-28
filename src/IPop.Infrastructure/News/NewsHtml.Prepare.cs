using System.Text.RegularExpressions;

namespace IPop.Infrastructure.News;

/// The sanitizer removes a tag it does not allow together with everything inside it. For a body that was never meant for it
/// ("Dear &lt;nama&gt;, the office is closed", &lt;font&gt;, &lt;center&gt;) that would take the author's words away unseen.
public static partial class NewsHtml
{
    // Read as a line of their own, so they become a <div>.
    private static readonly HashSet<string> BlockWrappers = new(StringComparer.OrdinalIgnoreCase)
    {
        "center", "section", "article", "header", "footer", "main", "nav", "aside", "address", "dl", "dt", "dd", "form", "fieldset", "legend",
        "details", "summary", "dir", "menu", "hgroup", "optgroup", "option",
    };

    // Only the tag goes; what it holds stays.
    private static readonly HashSet<string> InlineWrappers = new(StringComparer.OrdinalIgnoreCase)
    {
        "font", "label", "nobr", "big", "tt", "abbr", "acronym", "cite", "q", "dfn", "kbd", "samp", "var", "time", "data", "bdi", "bdo", "ruby",
        "rt", "rp", "wbr", "html", "head", "body", "title", "meta", "link", "base", "input", "button", "select", "textarea", "output", "iframe",
        "object", "param", "embed", "video", "audio", "source", "track", "picture", "map", "area", "noscript", "canvas", "blink", "marquee",
    };

    private static readonly HashSet<string> BareAttributes = new(StringComparer.OrdinalIgnoreCase)
        { "nowrap", "noshade", "compact", "hidden", "disabled", "checked", "selected", "readonly", "required", "contenteditable", "reversed", "ismap",
          "allowfullscreen", "controls", "autoplay", "loop", "muted", "novalidate", "multiple", "open" };

    // Whole blocks without words for a reader, then tags, then any other "<". A quoted value stops at "<", so a body full of
    // opened quotes costs no more than its length.
    private static readonly Regex Piece = new(
        @"<!--.*?-->|<(?<block>script|style|template|svg|math)\b[^<>]*>.*?</\k<block>\s*>|<(?:!doctype|\?xml|!\[)[^<>]*>"
        + @"|<(?<end>/?)(?<name>[a-z][^\s/<>]*)(?<attributes>(?>""[^""<]*""|'[^'<]*'|[^'""<>])*)>|<",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex Pair = new(@"[\w:@.-]+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s""'>]+)", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static string KeepWords(string body) => Piece.Replace(body, m =>
    {
        if (!m.Groups["name"].Success) return m.Length == 1 ? "&lt;" : "";
        var (name, end) = (m.Groups["name"].Value, m.Groups["end"].Value);
        // "Stock <b and c> left": words, not attributes.
        var known = Pair.Replace(m.Groups["attributes"].Value, " ").Split([' ', '\t', '\r', '\n', '/'], StringSplitOptions.RemoveEmptyEntries)
            .All(BareAttributes.Contains);
        if (known && Sanitizer.AllowedTags.Contains(name)) return m.Value;
        if (known && BlockWrappers.Contains(name)) return $"<{end}div>";
        if (known && (InlineWrappers.Contains(name) || IsOffice(name))) return "";
        return "&lt;" + m.Value[1..].Replace(">", "&gt;");
    });

    /// Word's own: &lt;o:p&gt;, &lt;w:sdt&gt;, &lt;v:shape&gt;, &lt;st1:place&gt;.
    private static bool IsOffice(string name) => name.Split(':') is [var prefix, _]
        && prefix.ToLowerInvariant() is ("o" or "w" or "v" or "m" or "st1");

    private static string Solid(string words) => string.Concat(words.Where(c => !char.IsWhiteSpace(c)));
}
