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
}
