using System.Globalization;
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

    private static Regex? blockTag;
    private static Regex BlockTag() => blockTag ??= new(@"^</?(?:p|div|br|hr|tr|li|ul|ol|h[1-6]|table|dl|dt|blockquote|pre|section|article|header|footer|details|summary)\b", Opt | Built);
    private static Regex? cellTag;
    private static Regex CellTag() => cellTag ??= new(@"^<(?:t[dh]|dd)\b", Opt | Built);

    /// A name alone on its line and a value with digits alone on the next ("<p>PIN</p><p>4821</p>"). Only in markup, where a line is
    /// a block of its own; any other word on either line and it stays. After PIN and OTP only digits count.
    private static Regex? below;
    private static Regex Below() => below ??= new("^ ?(?:(?:your|my|the|new|kode|ini|berikut) ){0,2}[*_~`]{0,3}(?:(?<n>" + Clear + ")" + UnderName + "(?:" + Digits + "|" + Mixed + ")|(?<n>" + Short + ")" + UnderName + Digits + ")" + Close + " ?$", Opt | RegexOptions.Multiline | Built);
    private const string UnderName = After + KnownWord + @"{0,2}[*_~`]{0,3} ?\n ?[*_~`]{0,3}";

    /// Tags, comments and whole style/script blocks. One pass: a search that reached the end without finding its close is never
    /// started again, so broken markup costs no more than its length (ticket text comes from outside, unchecked). What is never
    /// closed counts as text, so a passcode in it is still hidden.
    private static IEnumerable<(int Start, int End)> Markup(string html)
    {
        var (comments, styles, scripts) = (true, true, true);
        for (var i = html.IndexOf('<'); i >= 0 && i + 1 < html.Length;)
        {
            var end = -1;
            if (string.CompareOrdinal(html, i, "<!--", 0, 4) == 0)
            {
                if (comments) { end = Find(html, "-->", i + 4) is >= 0 and var c ? c + 3 : -1; comments = end > 0; }
            }
            else if (html[i + 1] is '/' or '!' || char.IsAsciiLetter(html[i + 1]))
            {
                end = TagEnd(html, i + 1);
                if (end == Never) yield break;
                if (end > 0 && styles && IsTag(html, i + 1, "style")) styles = SkipBlock(html, "</style", ref end);
                else if (end > 0 && scripts && IsTag(html, i + 1, "script")) scripts = SkipBlock(html, "</script", ref end);
            }
            if (end > 0) yield return (i, end);
            i = html.IndexOf('<', end > 0 ? end : i + 1);
        }
    }

    /// Moves end past the closing tag; false when there is none left.
    private static bool SkipBlock(string html, string tag, ref int end)
    {
        if (Find(html, tag, end) is not (>= 0 and var at)) return false;
        if (html.IndexOf('>', at) is not (>= 0 and var close)) return false;
        end = close + 1;
        return true;
    }

    private static int Find(string html, string what, int from) => html.IndexOf(what, from, StringComparison.OrdinalIgnoreCase);

    private static bool IsTag(string html, int at, string name) =>
        string.Compare(html, at, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0
        && at + name.Length < html.Length && !char.IsAsciiLetterOrDigit(html[at + name.Length]);

    private static bool IsRow(string tag) => tag[1] == '/' ? IsTag(tag, 2, "tr") || IsTag(tag, 2, "table") : IsTag(tag, 1, "tr") || IsTag(tag, 1, "table");

    private const int Never = int.MaxValue;

    /// Just past the ">" of a tag; Never when there is none; -1 when another "<" comes first (then it was text).
    private static int TagEnd(string html, int i)
    {
        for (; i < html.Length; i++)
            switch (html[i])
            {
                case '>': return i + 1;
                case '<': return -1;
                case '"' or '\'':
                    i = html.IndexOf(html[i], i + 1);
                    if (i < 0) return Never;
                    break;
            }
        return Never;
    }

    /// Length of the entity at this "&", 0 when it is just a "&". Looks at 33 characters at most.
    private static int EntityLength(string html, int at, int end)
    {
        for (var i = at + 1; i < end && i <= at + 32; i++)
            if (html[i] == ';') return i > at + 1 ? i + 1 - at : 0;
            else if (!char.IsAsciiLetterOrDigit(html[i]) && !(html[i] == '#' && i == at + 1)) return 0;
        return 0;
    }

    /// Where an iPop meeting link keeps its passcode; the link itself opens without it.
    private static Regex? meetingFragment;
    private static Regex MeetingFragment() => meetingFragment ??= new(@"(?<=calls(?:/|%(?:25)*2F)j(?:/|%(?:25)*2F)[^\s""'<>#]{1,80}?)(?:#|%(?:25)*23)p(?:=|%(?:25)*3D)[^\s""'<>&]+", Opt | Built);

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
                var (value, length) = html[i] == '&' && EntityLength(html, i, to) is > 0 and var n
                    ? (WebUtility.HtmlDecode(html.Substring(i, n)), n) : (html[i].ToString(), 1);
                for (var k = 0; k < value.Length; k++)
                {
                    if (char.GetUnicodeCategory(value[k]) == UnicodeCategory.Format) continue;   // soft hyphen, zero-width: not seen by the reader
                    var c = char.IsWhiteSpace(value[k]) ? ' ' : value[k];
                    if (c == ' ' && (text.Length == 0 || text[^1] is ' ' or '\n')) continue;   // as a browser draws it
                    Add(c, i, k == 0 ? length : 0);
                }
                i += length;
            }
        }

        var (at, cells) = (0, 0);
        foreach (var (start, end) in Markup(html))
        {
            Text(at, start);
            at = end;
            var tag = html.Substring(start, Math.Min(12, end - start));   // enough for the longest name
            if (BlockTag().IsMatch(tag)) { if (IsRow(tag)) cells = 0; if (text.Length > 0 && text[^1] != '\n' && !tag.StartsWith("</p", StringComparison.OrdinalIgnoreCase)) Add('\n', at, 0); }
            else if (CellTag().IsMatch(tag) && (cells++ > 0 || IsTag(tag, 1, "dd")))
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
        return InTags(result.ToString());
    }

    /// Passcodes inside tags: in addresses (href="...?pwd=...") and in the text of title and alt.
    private static string InTags(string html)
    {
        var result = new StringBuilder(html.Length);
        var at = 0;
        foreach (var (start, end) in Markup(html))
        {
            result.Append(html, at, start - at).Append(Shown(MeetingFragment().Replace(UrlValue().Replace(html[start..end], "hidden"), "")));
            at = end;
        }
        return result.Append(html, at, html.Length - at).ToString();
    }

    /// Title and alt, the attributes people read. The tag is read from its start as whole name=value pairs, the way a browser does,
    /// so "title=" inside another value ("class='a title=PIN:4821 onclick=...'") is never taken for an attribute of its own.
    private static string Shown(string tag)
    {
        if (tag.Length < 2 || !char.IsAsciiLetter(tag[1])) return tag;   // a closing tag or a comment
        StringBuilder? result = null;
        var copied = 0;
        var i = 1;
        int Until(Func<char, bool> stop) { while (i < tag.Length && !stop(tag[i])) i++; return i; }
        Until(c => IsBlank(c) || c is '/' or '>');
        while (Until(c => !IsBlank(c) && c != '/') < tag.Length && tag[i] != '>')
        {
            var name = i++;   // a "=" that comes first belongs to the name
            var nameEnd = Until(c => IsBlank(c) || c is '/' or '>' or '=');
            Until(c => !IsBlank(c));
            if (i >= tag.Length || tag[i] != '=') continue;
            i++;
            if (Until(c => !IsBlank(c)) >= tag.Length || tag[i] == '>') break;
            var start = i;
            string value;
            if (tag[i] is '"' or '\'')
            {
                var close = tag.IndexOf(tag[i], i + 1);
                if (close < 0) break;
                value = tag[(i + 1)..close];
                i = close + 1;
            }
            else value = tag[start..Until(c => IsBlank(c) || c == '>')];
            if (tag.AsSpan(name, nameEnd - name) is var n && !n.Equals("title", StringComparison.OrdinalIgnoreCase) && !n.Equals("alt", StringComparison.OrdinalIgnoreCase)) continue;
            var hidden = Html(value);
            if (hidden == value) continue;
            // Always in quotes (bare, "hidden" would be an attribute of its own), and never with that quote inside: masking a tag
            // written in the value may have added one.
            var quote = tag[start] == '\'' ? '\'' : '"';
            (result ??= new StringBuilder(tag.Length)).Append(tag, copied, start - copied).Append(quote)
                .Append(hidden.Replace(quote.ToString(), quote == '"' ? "&quot;" : "&#39;")).Append(quote);
            copied = i;
        }
        return result is null ? tag : result.Append(tag, copied, tag.Length - copied).ToString();
    }

    private static bool IsBlank(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f';

    /// Text from outside systems that may carry simple markup.
    public static string TextOrHtml(string? text) => text is not null && text.Contains("</", StringComparison.Ordinal) ? Html(text) : Body(text);

    /// The typed-value rules, keeping the length: everything after the name becomes Hidden.
    private static string Mark(string text)
    {
        text = MeetingFragment().Replace(text, m => new string(Dropped, m.Length));
        text = UrlValue().Replace(text, m => new string(HiddenInUrl, m.Length));
        foreach (var rule in (Regex[])[Written(), Typed(), TypedBare(), TypedWord(), Glued(), Below()])
            text = rule.Replace(text, m =>
            {
                var name = m.Groups["n"] is { Success: true } n ? n : m.Groups[1];
                var keep = name.Index + name.Length - m.Index;
                return m.Value[..keep] + new string(Hidden, m.Length - keep);
            });
        return text;
    }
}
