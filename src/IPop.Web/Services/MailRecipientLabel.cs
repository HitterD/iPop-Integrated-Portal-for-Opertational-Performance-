namespace IPop.Web.Services;

/// The small grey line under a recipient's name in Mail (chips and search results).
/// Rule (office decision): department only; when another person in the same list has the same name the site is
/// added; and only when that person is at the same site too, the email is added as the last tell-apart.
/// Never position or NIK (admin-only data): this reads Department, Site and Email, nothing else.
public sealed class MailRecipientLabel
{
    private readonly Dictionary<string, List<MemberSearchRow>> byName;

    private MailRecipientLabel(Dictionary<string, List<MemberSearchRow>> byName) => this.byName = byName;

    /// Everyone the list holds (several rows with the same NIK count once).
    public static MailRecipientLabel For(IEnumerable<MemberSearchRow> everyone)
    {
        var map = new Dictionary<string, List<MemberSearchRow>>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in everyone)
        {
            if (!map.TryGetValue(Key(r.Name), out var list)) map[Key(r.Name)] = list = [];
            if (!list.Any(x => SameUser(x, r))) list.Add(r);
        }
        return new MailRecipientLabel(map);
    }

    /// True when somebody else in the list has this name.
    public bool IsSameName(MemberSearchRow r) => byName.TryGetValue(Key(r.Name), out var l) && l.Any(x => !SameUser(x, r));

    /// "Finance" / "ICT · Sepanjang" / "ICT · Sepanjang · budi@santos.co.id".
    public string Sub(MemberSearchRow r)
    {
        if (!IsSameName(r)) return Clean(r.Department);
        var parts = new List<string>();
        if (Clean(r.Department) is { Length: > 0 } d) parts.Add(d);
        if (Clean(r.Site) is { Length: > 0 } s) parts.Add(s);
        var sameSite = byName[Key(r.Name)].Any(x => !SameUser(x, r) && string.Equals(Clean(x.Site), Clean(r.Site), StringComparison.OrdinalIgnoreCase));
        if (sameSite && Clean(r.Email) is { Length: > 0 } e) parts.Add(e);
        return string.Join(" · ", parts);
    }

    private static string Key(string? name) => (name ?? "").Trim();
    private static string Clean(string? s) => (s ?? "").Trim();
    private static bool SameUser(MemberSearchRow a, MemberSearchRow b) => string.Equals(a.Nik, b.Nik, StringComparison.OrdinalIgnoreCase);
}
