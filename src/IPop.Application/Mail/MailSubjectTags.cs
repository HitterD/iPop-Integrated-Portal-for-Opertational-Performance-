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

    public static TaggedSubject Parse(string? subject, IReadOnlyDictionary<string, MailTagDto>? known)
    {
        var s = subject ?? "";
        if (known is null || known.Count == 0 || s.IndexOf('[') < 0) return new TaggedSubject([], s);

        var i = SkipSpaces(s, 0);
        var prefixEnd = SkipReplyPrefixes(s, i);          // "Re: ", "Fwd: " stay in the text
        var tags = new List<MailTagDto>();
        var pos = prefixEnd;
        var end = prefixEnd;
        while (tags.Count < MaxChips)
        {
            var p = SkipSpaces(s, pos);
            if (p >= s.Length || s[p] != '[') break;
            var close = s.IndexOf(']', p + 1);
            if (close < 0 || close - p - 1 > MaxNameLength) break;
            if (!TryCleanName(s.AsSpan(p + 1, close - p - 1).ToString(), out var name)
                || !known.TryGetValue(Normalize(name), out var tag)) break;
            if (!tags.Any(t => t.Id == tag.Id)) tags.Add(tag);
            pos = close + 1;
            end = pos;
        }
        if (tags.Count == 0) return new TaggedSubject([], s);

        var rest = s[end..].TrimStart();
        var prefix = s[i..prefixEnd].Trim();
        var text = prefix.Length == 0 ? rest : rest.Length == 0 ? prefix : $"{prefix} {rest}";
        return new TaggedSubject(tags, text);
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
