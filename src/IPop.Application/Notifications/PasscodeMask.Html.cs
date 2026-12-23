using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace IPop.Application.Notifications;

/// The same rules for a mail body. The markup stays exactly as it is; only the characters of a value are taken out, also when it
/// stands in its own tag, line or table cell ("Password: <b>aB3</b>xY9", <td>PIN</td><td>4821</td>).
public static partial class PasscodeMask
{
    // Stand in for hidden characters while the text keeps its length, so every one can be traced back to its place in the HTML.
    private const char Hidden = '\uE000', HiddenInUrl = '\uE001', Dropped = '\uE002';

    [GeneratedRegex(@"<!--.*?-->|<(style|script)\b.*?</\1\s*>|</?[a-z!](?:[^<>""']|""[^""]*""|'[^']*')*>", Opt | RegexOptions.Singleline)]
    private static partial Regex Tag();
    [GeneratedRegex(@"^</?(?:p|div|br|hr|tr|li|ul|ol|h[1-6]|table|blockquote|pre|section|article|header|footer|details|summary)\b", Opt)]
    private static partial Regex BlockTag();
    [GeneratedRegex(@"^<t[dh]\b", Opt)]
    private static partial Regex CellTag();
    [GeneratedRegex(@"&(?:#[0-9]{1,7}|#x[0-9a-f]{1,6}|[a-z][a-z0-9]{1,30});", Opt)]
    private static partial Regex Entity();

    /// Where an iPop meeting link keeps its passcode; the link itself opens without it.
    [GeneratedRegex(@"(?<=calls(?:/|%(?:25)*2F)j(?:/|%(?:25)*2F)[^\s""'<>#]{1,80}?)(?:#|%(?:25)*23)p(?:=|%(?:25)*3D)[^\s""'<>&]+", Opt)]
    private static partial Regex MeetingFragment();

    public static string Html(string? html)
    {
        if (string.IsNullOrEmpty(html)) return html ?? "";
        var text = new StringBuilder(html.Length);
        var place = new List<(int Start, int Length)>(html.Length);   // of each character of text in html; length 0 = not in it
        void Add(char c, int start, int length) { text.Append(c); place.Add((start, length)); }
        void Text(int from, int to)
        {
            for (var i = from; i < to;)
            {
                var (value, length) = html[i] == '&' && Entity().Match(html, i, to - i) is { Success: true } e && e.Index == i
                    ? (WebUtility.HtmlDecode(e.Value), e.Length) : (html[i].ToString(), 1);
                for (var k = 0; k < value.Length; k++)
                {
                    var c = char.IsWhiteSpace(value[k]) ? ' ' : value[k];
                    if (c == ' ' && (text.Length == 0 || text[^1] is ' ' or '\n')) continue;   // as a browser draws it
                    Add(c, i, k == 0 ? length : 0);
                }
                i += length;
            }
        }

        var (at, cells) = (0, 0);
        var tags = Tag().Matches(html);
        foreach (Match tag in tags)
        {
            Text(at, tag.Index);
            at = tag.Index + tag.Length;
            if (BlockTag().IsMatch(tag.Value)) { cells = 0; if (text.Length > 0 && text[^1] != '\n' && !tag.Value.StartsWith("</p", StringComparison.OrdinalIgnoreCase)) Add('\n', at, 0); }
            else if (CellTag().IsMatch(tag.Value) && cells++ > 0)
            {
                // "PIN | 4821" reads as "PIN: 4821".
                if (text.ToString(Math.Max(0, text.Length - 3), Math.Min(3, text.Length)).TrimEnd() is { Length: > 0 } last && last[^1] is not (':' or '=')) Add(':', at, 0);
                Add(' ', at, 0);
            }
        }
        Text(at, html.Length);

        var marked = Mark(text.ToString());
        var result = new StringBuilder(html.Length);
        var copied = 0;
        void Copy(int to)   // markup and visible text up to here; addresses inside tags lose their passcodes too
        {
            if (to > copied) result.Append(html, copied, to - copied);
            copied = Math.Max(copied, to);
        }
        var previous = '\0';
        for (var i = 0; i < marked.Length; i++)
        {
            var c = marked[i];
            if (c is Hidden or HiddenInUrl or Dropped)
            {
                var (start, length) = place[i];
                if (length > 0)
                {
                    Copy(start);
                    if (c != previous) result.Append(c == Hidden ? " hidden" : c == HiddenInUrl ? "hidden" : "");
                    copied = Math.Max(copied, start + length);
                    previous = c;
                }
            }
            else previous = '\0';
        }
        Copy(html.Length);
        return Tag().Replace(result.ToString(), t => MeetingFragment().Replace(UrlValue().Replace(t.Value, "hidden"), ""));
    }

    /// Text from outside systems that may carry simple markup.
    public static string TextOrHtml(string? text) => text is not null && text.Contains("</", StringComparison.Ordinal) ? Html(text) : Body(text);

    /// The typed-value rules, keeping the length: everything after the name becomes Hidden.
    private static string Mark(string text)
    {
        text = MeetingFragment().Replace(text, m => new string(Dropped, m.Length));
        text = UrlValue().Replace(text, m => new string(HiddenInUrl, m.Length));
        foreach (var rule in (Regex[])[Written(), Typed(), TypedBare(), TypedWord()])
            text = rule.Replace(text, m =>
            {
                var name = m.Groups["n"] is { Success: true } n ? n : m.Groups[1];
                var keep = name.Index + name.Length - m.Index;
                return m.Value[..keep] + new string(Hidden, m.Length - keep);
            });
        return text;
    }
}
