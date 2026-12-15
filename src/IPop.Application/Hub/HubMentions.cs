using System.Text;
using System.Text.RegularExpressions;

namespace IPop.Application.Hub;

/// A piece of a Hub post body: plain text, a mentioned person or a mentioned department.
public abstract record HubSegment
{
    public sealed record Text(string Value) : HubSegment;
    public sealed record Person(Guid Id, string Name) : HubSegment;
    public sealed record Department(Guid Id, string Name) : HubSegment;
}

/// @mentions in Hub posts. Stored as @[Name](u:GUID) for people (the same token as Chat) and @[Name](d:GUID) for
/// departments; the composer shows readable "@Name" text and keeps the picked mentions on the side.
public static partial class HubMentions
{
    [GeneratedRegex(@"@\[([^\[\]\r\n]{1,100})\]\((u|d):([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\)")]
    private static partial Regex TokenRx();

    public static IReadOnlyList<HubSegment> Parse(string? body)
    {
        var list = new List<HubSegment>();
        if (string.IsNullOrEmpty(body)) return list;
        var at = 0;
        foreach (Match m in TokenRx().Matches(body))
        {
            if (m.Index > at) list.Add(new HubSegment.Text(body[at..m.Index]));
            var id = Guid.Parse(m.Groups[3].Value);
            var name = m.Groups[1].Value.Trim();
            list.Add(m.Groups[2].Value == "u" ? new HubSegment.Person(id, name) : new HubSegment.Department(id, name));
            at = m.Index + m.Length;
        }
        if (at < body.Length) list.Add(new HubSegment.Text(body[at..]));
        return list;
    }

    public static IReadOnlySet<Guid> People(string? body) => Parse(body).OfType<HubSegment.Person>().Select(p => p.Id).ToHashSet();
    public static IReadOnlySet<Guid> Departments(string? body) => Parse(body).OfType<HubSegment.Department>().Select(d => d.Id).ToHashSet();

    /// "@Name" text instead of tokens: previews, notifications, quotes.
    public static string Plain(string? body)
    {
        if (string.IsNullOrEmpty(body)) return "";
        var sb = new StringBuilder();
        foreach (var s in Parse(body))
            sb.Append(s switch
            {
                HubSegment.Person p => "@" + p.Name,
                HubSegment.Department d => "@" + d.Name,
                HubSegment.Text t => t.Value,
                _ => "",
            });
        return sb.ToString();
    }

    public static string Token(HubSegment s) => s switch
    {
        HubSegment.Person p => $"@[{Safe(p.Name)}](u:{p.Id:D})",
        HubSegment.Department d => $"@[{Safe(d.Name)}](d:{d.Id:D})",
        HubSegment.Text t => t.Value,
        _ => "",
    };

    public static string Safe(string name) => name.Replace("[", "").Replace("]", "").Replace("\r", " ").Replace("\n", " ").Trim();

    /// Readable composer text + the mentions picked from the popup → the stored body. A picked mention whose "@Name"
    /// was edited away is simply dropped; the longest names are matched first ("@Ann Lee" before "@Ann").
    public static string ToWire(string text, IEnumerable<HubSegment> picked)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var names = picked.Where(p => p is not HubSegment.Text)
            .Select(p => (Name: Safe(NameOf(p)), Seg: p))
            .Where(p => p.Name.Length > 0)
            .GroupBy(p => p.Name, StringComparer.Ordinal).Select(g => g.First())
            .OrderByDescending(p => p.Name.Length).ToList();
        if (names.Count == 0) return text;
        var sb = new StringBuilder();
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '@' && (i == 0 || char.IsWhiteSpace(text[i - 1]) || text[i - 1] is '(' or '"' or '\''))
            {
                var hit = names.FirstOrDefault(n => string.CompareOrdinal(text, i + 1, n.Name, 0, n.Name.Length) == 0
                    && (i + 1 + n.Name.Length >= text.Length || !char.IsLetterOrDigit(text[i + 1 + n.Name.Length])));
                if (hit.Seg is not null)
                {
                    sb.Append(Token(hit.Seg));
                    i += 1 + hit.Name.Length;
                    continue;
                }
            }
            sb.Append(text[i]);
            i++;
        }
        return sb.ToString();
    }

    /// The stored body → readable composer text + the mentions in it (to edit a post).
    public static (string Text, List<HubSegment> Picked) FromWire(string? body)
    {
        var picked = new List<HubSegment>();
        foreach (var s in Parse(body)) if (s is not HubSegment.Text && !picked.Contains(s)) picked.Add(s);
        return (Plain(body), picked);
    }

    /// "u:{guid}" / "d:{guid}": the key of a mention in <see cref="HubTopicDto.MentionNames"/>.
    public static string Key(HubSegment s) => s switch
    {
        HubSegment.Person p => $"u:{p.Id:D}",
        HubSegment.Department d => $"d:{d.Id:D}",
        _ => "",
    };

    public static string NameOf(HubSegment s) => s switch
    {
        HubSegment.Person p => p.Name,
        HubSegment.Department d => d.Name,
        _ => "",
    };
}
