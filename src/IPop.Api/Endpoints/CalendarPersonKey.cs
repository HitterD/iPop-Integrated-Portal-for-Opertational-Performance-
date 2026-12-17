using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// How the calendar names a person in requests: a NIK (an admin, or an old bookmarked link) or a user id (everyone else —
/// NIK and position are admin-only, so a non-admin's page, links and requests only ever carry the id).
public static class CalendarPersonKey
{
    /// The user a key names, or null. <paramref name="activeOnly"/> skips deactivated accounts.
    public static async Task<Guid?> UserIdAsync(IPopDbContext db, string? key, bool activeOnly, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        key = key.Trim();
        var q = db.Users.AsNoTracking().Where(u => !activeOnly || u.IsActive);
        return Guid.TryParse(key, out var id)
            ? await q.Where(u => u.Id == id).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct)
            : await q.Where(u => u.Nik == key).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
    }

    /// Active users named by a comma list of keys, each paired with the key the caller used for it, so a reply can
    /// echo that key back instead of volunteering a NIK.
    public static async Task<Dictionary<Guid, string>> ResolveAsync(IPopDbContext db, string? csv, int max, CancellationToken ct)
    {
        var keys = (csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().Take(max).ToList();
        if (keys.Count == 0) return [];
        var ids = keys.Select(k => Guid.TryParse(k, out var g) ? g : (Guid?)null).OfType<Guid>().ToList();
        var users = await db.Users.AsNoTracking().Where(u => u.IsActive && (keys.Contains(u.Nik) || ids.Contains(u.Id)))
            .Select(u => new { u.Id, u.Nik }).ToListAsync(ct);
        var result = new Dictionary<Guid, string>();
        foreach (var u in users)
            result[u.Id] = keys.FirstOrDefault(k => k == u.Nik || (Guid.TryParse(k, out var g) && g == u.Id)) ?? u.Nik;
        return result;
    }

    /// Active users named by a comma list of user ids (anything that is not a Guid is skipped), duplicates dropped.
    public static async Task<List<Guid>> ActiveIdsAsync(IPopDbContext db, string? csv, int max, CancellationToken ct)
    {
        var ids = (csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(k => Guid.TryParse(k, out var g) ? g : (Guid?)null).OfType<Guid>().Distinct().Take(max).ToList();
        if (ids.Count == 0) return [];
        return await db.Users.AsNoTracking().Where(u => u.IsActive && ids.Contains(u.Id)).Select(u => u.Id).ToListAsync(ct);
    }

    /// The users a list of keys (NIK or user id, mixed) names, duplicates dropped. Old callers send NIKs, new ones user ids.
    public static async Task<List<Guid>> IdsAsync(IPopDbContext db, IEnumerable<string>? keys, bool activeOnly, CancellationToken ct)
    {
        var list = (keys ?? []).Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()).Distinct().ToList();
        if (list.Count == 0) return [];
        var ids = list.Select(k => Guid.TryParse(k, out var g) ? g : (Guid?)null).OfType<Guid>().ToList();
        return await db.Users.AsNoTracking().Where(u => (!activeOnly || u.IsActive) && (list.Contains(u.Nik) || ids.Contains(u.Id)))
            .Select(u => u.Id).ToListAsync(ct);
    }

    /// The NIK a reply may carry about <paramref name="userId"/>: an admin sees everyone's, anyone else only their own
    /// (office rule 2026-12-17: NIK and position are admin-only).
    public static string? NikFor(bool admin, Guid viewerId, Guid userId, string? nik) => admin || userId == viewerId ? nik : null;
}
