using System.Text;

namespace IPop.Application.Mail;

/// A tag as the client and the parser see it.
public sealed record MailTagDto(Guid Id, string Name, string Color, string? Description, bool IsOfficial, int SortOrder, bool IsActive = true);

/// GET /api/mail/tags: what the sidebar shows. Unread = unread Inbox mails per tag id.
public sealed record MailTagListDto(IReadOnlyList<MailTagDto> Official, IReadOnlyList<MailTagDto> Mine, IReadOnlyDictionary<Guid, int> Unread);
/// Admin table row: an official tag and how many mails sent in the last 30 days carried it.
public sealed record OfficialTagAdminDto(MailTagDto Tag, int Used30Days);

/// The recognised tags (in subject order) and what is left of the subject once they are cut off the front.
public sealed record TaggedSubject(IReadOnlyList<MailTagDto> Tags, string Text);

/// Subject tags: "[KPI] Q4 target" / "[urgent][sign] PR-1" / "Re: [KPI] Q4". Only tags that are known (official
/// and the reader's own) are recognised, only at the very front (after any Re:/Fwd:), so "[External] hi" and
/// "hi [KPI]" stay plain text. The subject itself is never rewritten; this only decides how to show it.
public static class MailSubjectTags
{
    public const int MaxNameLength = 20;
    /// Chips shown per subject; anything beyond stays in the text.
    public const int MaxChips = 5;
    public const int MaxPersonalTags = 20;
    public const int MaxOfficialTags = 30;

    /// The colours a tag may use (the mockup palette); anything else is rejected.
    public static readonly IReadOnlyList<string> Palette =
        ["#3a86c8", "#2e9e5b", "#6f8290", "#e5372b", "#d19a2a", "#1f8fa6", "#8a5fd0", "#c4568a"];

    public static string? NormalizeColor(string? raw)
    {
        var c = raw?.Trim().ToLowerInvariant();
        return c is not null && Palette.Contains(c) ? c : null;
    }

    /// Letters, digits, spaces and dashes; 1–20 characters after trimming and collapsing runs of spaces.
    public static bool TryCleanName(string? raw, out string name)
    {
        name = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var sb = new StringBuilder();
        var lastSpace = false;
        foreach (var ch in raw.Trim())
        {
            if (ch == ' ') { if (!lastSpace) sb.Append(' '); lastSpace = true; continue; }
            if (!char.IsLetterOrDigit(ch) && ch != '-') return false;
            sb.Append(ch);
            lastSpace = false;
        }
        name = sb.ToString();
        return name.Length is >= 1 and <= MaxNameLength && name.Any(char.IsLetterOrDigit);
    }

    public static string Normalize(string name) => name.Trim().ToUpperInvariant();

    /// Known tags by normalised name. Official tags win over a personal tag of the same name.
    public static IReadOnlyDictionary<string, MailTagDto> Index(IEnumerable<MailTagDto> official, IEnumerable<MailTagDto> mine)
    {
        var map = new Dictionary<string, MailTagDto>(StringComparer.Ordinal);
        foreach (var t in official.Where(t => t.IsActive)) map.TryAdd(Normalize(t.Name), t);
        foreach (var t in mine.Where(t => t.IsActive)) map.TryAdd(Normalize(t.Name), t);
        return map;
    }

    /// Every tag in front of the subject, also past a reply prefix that follows a tag: a reply to "[KPI] Q4" that got its own
    /// tag is "[SIGN] Re: [KPI] Q4" and carries both.
    public static TaggedSubject Parse(string? subject, IReadOnlyDictionary<string, MailTagDto>? known)
    {
        var s = subject ?? "";
        if (known is null || known.Count == 0 || s.IndexOf('[') < 0) return new TaggedSubject([], s);

        var tags = new List<MailTagDto>();
        var prefixes = new List<string>();
        var end = 0;
        while (tags.Count < MaxChips)
        {
            var start = SkipSpaces(s, end);
            var prefixEnd = SkipReplyPrefixes(s, start);          // "Re: ", "Fwd: " stay in the text
            var runEnd = ReadTags(s, prefixEnd, known, tags, null);
            if (runEnd == prefixEnd) break;
            if (prefixEnd > start) prefixes.Add(s[start..prefixEnd].Trim());
            end = runEnd;
        }
        if (tags.Count == 0) return new TaggedSubject([], s);

        var rest = s[end..].TrimStart();
        if (rest.Length > 0) prefixes.Add(rest);
        return new TaggedSubject(tags, string.Join(' ', prefixes));
    }

    /// The composer's view of a stored subject: only tags at the very start that <paramref name="accept"/> lets through become
    /// chips; the first one it refuses (and everything after it) stays text, so typed text is never turned into a picked tag.
    public static TaggedSubject SplitLeading(string? subject, IReadOnlyDictionary<string, MailTagDto> known, Func<MailTagDto, bool> accept)
    {
        var s = subject ?? "";
        var tags = new List<MailTagDto>();
        var end = ReadTags(s, 0, known, tags, accept);
        return tags.Count == 0 ? new TaggedSubject([], s) : new TaggedSubject(tags, s[end..].TrimStart());
    }

    /// Reads "[A][B] " from <paramref name="pos"/> into <paramref name="tags"/> (a repeated tag is swallowed) and returns where the run ends.
    private static int ReadTags(string s, int pos, IReadOnlyDictionary<string, MailTagDto> known, List<MailTagDto> tags, Func<MailTagDto, bool>? accept)
    {
        while (tags.Count < MaxChips && ReadBracket(s, pos, out var name) is var close && close > 0
               && known.TryGetValue(Normalize(name), out var tag) && accept?.Invoke(tag) != false)
        {
            if (!tags.Any(t => t.Id == tag.Id)) tags.Add(tag);
            pos = close;
        }
        return pos;
    }

    /// The position after a "[Name]" that starts at <paramref name="pos"/> (spaces before it allowed), or -1.
    private static int ReadBracket(string s, int pos, out string name)
    {
        name = "";
        var p = SkipSpaces(s, pos);
        if (p >= s.Length || s[p] != '[') return -1;
        var close = s.IndexOf(']', p + 1);
        if (close < 0 || close - p - 1 > MaxNameLength) return -1;
        return TryCleanName(s.AsSpan(p + 1, close - p - 1).ToString(), out name) ? close + 1 : -1;
    }

    /// A reply or forward never inherits URGENT: takes "[URGENT]" out of the tags behind a "Re:"/"Fwd:" ("Re: [KPI][URGENT] x" →
    /// "Re: [KPI] x"). A tag in front of the prefix belongs to the new mail and stays.
    public static string WithoutInheritedUrgent(string subject)
    {
        var s = subject;
        var pos = 0;
        var inherited = false;
        while (true)
        {
            var start = SkipSpaces(s, pos);
            var prefixEnd = SkipReplyPrefixes(s, start);
            inherited |= prefixEnd > start;
            var close = ReadBracket(s, prefixEnd, out var name);
            if (close < 0) return s;
            if (inherited && Normalize(name) == MailOfficialTags.UrgentName)
            {
                // "Re: [URGENT] x" → "Re: x"; "Re: [KPI][URGENT] x" → "Re: [KPI] x": one space stays between what is left.
                var rest = s[close..].TrimStart();
                var head = s[..prefixEnd].TrimEnd();
                s = rest.Length == 0 ? head : head.EndsWith(']') && rest.StartsWith('[') ? head + rest : $"{head} {rest}";
                pos = Math.Min(head.Length, s.Length);
            }
            else pos = close;
        }
    }

    /// True when the subject carries this tag in its leading run (parsed against every known tag, so the
    /// first of "[URGENT][SIGN]" does not hide the second). Used to filter lists and to count.
    public static bool HasTag(string? subject, MailTagDto tag, IReadOnlyDictionary<string, MailTagDto> known)
        => Parse(subject, known).Tags.Any(t => t.Id == tag.Id);

    private static int SkipSpaces(string s, int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        return i;
    }

    private static int SkipReplyPrefixes(string s, int i)
    {
        while (true)
        {
            var j = i;
            var word = j;
            while (j < s.Length && char.IsLetter(s[j])) j++;
            var w = s[word..j];
            var isPrefix = w.Equals("re", StringComparison.OrdinalIgnoreCase)
                || w.Equals("fw", StringComparison.OrdinalIgnoreCase)
                || w.Equals("fwd", StringComparison.OrdinalIgnoreCase);
            var k = SkipSpaces(s, j);
            if (!isPrefix || k >= s.Length || s[k] != ':') return i;
            i = SkipSpaces(s, k + 1);
        }
    }
}
