using IPop.Application.News;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.News;

/// "user" audience targets (item 241, NIK privacy step B). Clients send a user id; older clients and
/// old rows still use a NIK. Rows keep the NIK, because Dashboard and Calendar match "user"
/// targets on the viewer's NIK. Every response carries the user id plus a display name, so a
/// reader never gets another person's NIK back.
public static class NewsUserTargets
{
    public sealed record Person(Guid Id, string Nik, string Name, string? Email, string? Site);

    private static bool IsUser(string? kind) => string.Equals(kind?.Trim(), "user", StringComparison.OrdinalIgnoreCase);

    /// Write side: a user id becomes that user's NIK. A NIK, or an id nobody has, stays as sent.
    /// Labels and hints are dropped, because the client only gets them for display.
    public static async Task<IReadOnlyList<NewsTargetInput>?> ToStoredAsync(IPopDbContext db, IReadOnlyList<NewsTargetInput>? targets, CancellationToken ct)
    {
        if (targets is null) return null;
        var ids = targets.Where(t => IsUser(t.Kind) && Guid.TryParse(t.Value?.Trim(), out _))
            .Select(t => Guid.Parse(t.Value!.Trim())).Distinct().ToList();
        var niks = ids.Count == 0 ? []
            : await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Nik, ct);
        return targets.Select(t =>
            IsUser(t.Kind) && Guid.TryParse(t.Value?.Trim(), out var id) && niks.TryGetValue(id, out var nik)
                ? new NewsTargetInput(t.Kind, nik)
                : new NewsTargetInput(t.Kind, t.Value)).ToList();
    }

    /// Read side: the people behind a set of stored "user" values (NIK or user id), keyed by that value.
    public static async Task<Dictionary<string, Person>> LookupAsync(IPopDbContext db, IEnumerable<(string Kind, string? Value)> targets, CancellationToken ct)
    {
        var values = targets.Where(t => IsUser(t.Kind) && !string.IsNullOrWhiteSpace(t.Value))
            .Select(t => t.Value!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var map = new Dictionary<string, Person>(StringComparer.OrdinalIgnoreCase);
        if (values.Count == 0) return map;
        var ids = values.Where(v => Guid.TryParse(v, out _)).Select(Guid.Parse).ToList();
        var niks = values.Where(v => !Guid.TryParse(v, out _)).ToList();
        var people = await db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id) || niks.Contains(u.Nik))
            .Select(u => new Person(u.Id, u.Nik, u.Name, u.Email,
                u.Site != null ? u.Site.Name : (u.Division != null && u.Division.Site != null ? u.Division.Site.Name : null)))
            .ToListAsync(ct);
        foreach (var p in people)
        {
            map[p.Nik] = p;
            map[p.Id.ToString("D")] = p;
        }
        return map;
    }

    /// One target as a reader sees it: a "user" target carries the user id, name and an email/site
    /// hint (to tell two people with the same name apart), never the NIK.
    public static NewsTargetDto ToDto(string kind, string? value, IReadOnlyDictionary<string, Person> people) =>
        IsUser(kind) && value is not null && people.TryGetValue(value.Trim(), out var p)
            ? new NewsTargetDto(kind, p.Id.ToString("D"), p.Name, Hint(p))
            : new NewsTargetDto(kind, IsUser(kind) ? Unknown(value) : value);

    /// The same for a draft snapshot, which round-trips through the composer as NewsTargetInput.
    public static NewsTargetInput ToInput(NewsTargetInput t, IReadOnlyDictionary<string, Person> people) =>
        IsUser(t.Kind) && t.Value is not null && people.TryGetValue(t.Value.Trim(), out var p)
            ? new NewsTargetInput(t.Kind, p.Id.ToString("D"), p.Name, Hint(p))
            : new NewsTargetInput(t.Kind, IsUser(t.Kind) ? Unknown(t.Value) : t.Value);

    public static async Task<List<NewsTargetDto>> ToDtosAsync(IPopDbContext db, IEnumerable<(string Kind, string? Value)> targets, CancellationToken ct)
    {
        var list = targets.ToList();
        var people = await LookupAsync(db, list, ct);
        return list.Select(t => ToDto(t.Kind, t.Value, people)).ToList();
    }

    public static async Task<IReadOnlyList<NewsTargetInput>?> ToInputsAsync(IPopDbContext db, IReadOnlyList<NewsTargetInput>? targets, CancellationToken ct)
    {
        if (targets is null) return null;
        var people = await LookupAsync(db, targets.Select(t => (t.Kind, t.Value)), ct);
        return targets.Select(t => ToInput(t, people)).ToList();
    }

    /// A value that matches nobody: a user id stays (it reveals nothing), anything else could be a
    /// NIK, so it is replaced by a marker. A client that saves the marker back stores the marker,
    /// which reaches nobody, just like the unmatched value it replaced.
    private static string? Unknown(string? value) =>
        value is null || Guid.TryParse(value.Trim(), out _) ? value : UnknownMarker;

    /// Sent instead of a NIK that matches no user. Nobody has this as a NIK or user id, so it targets no one.
    public const string UnknownMarker = "unknown-person";

    private static string? Hint(Person p) =>
        !string.IsNullOrWhiteSpace(p.Email) ? p.Email : string.IsNullOrWhiteSpace(p.Site) ? null : p.Site;

    /// The stored value matches this viewer (NIK row, or a user id row).
    public static bool Matches(string? value, Guid userId, string nik) =>
        value is not null && (string.Equals(value.Trim(), nik, StringComparison.OrdinalIgnoreCase)
                              || (Guid.TryParse(value.Trim(), out var id) && id == userId));
}
