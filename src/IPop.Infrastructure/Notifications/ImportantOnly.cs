using IPop.Application.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Notifications;

public sealed record ImportantOnlyPerson(Guid UserId, string Name, string? Department, string? Position, string? Group, bool? Override, bool Auto, bool? OwnChoice);

/// Who has Important only on: the person's own choice, else (only when switched on) the admin's correction, else the job title.
public static class ImportantOnly
{
    public static async Task<HashSet<Guid>> ActiveAsync(IPopDbContext db, IReadOnlyCollection<Guid> userIds, NotificationOptions options, CancellationToken ct)
    {
        var chosen = await db.NotificationPreferences.AsNoTracking().Where(p => userIds.Contains(p.UserId) && p.ImportantOnly != null)
            .Select(p => new { p.UserId, On = p.ImportantOnly == true }).ToListAsync(ct);
        var active = chosen.Where(c => c.On).Select(c => c.UserId).ToHashSet();
        if (!options.ImportantOnlyAuto) return active;

        var open = userIds.Except(chosen.Select(c => c.UserId)).ToList();
        var overrides = await db.ImportantOnlyOverrides.AsNoTracking().Where(o => open.Contains(o.UserId)).ToDictionaryAsync(o => o.UserId, o => o.Auto, ct);
        foreach (var u in await db.Users.AsNoTracking().Where(u => open.Contains(u.Id)).Select(u => new { u.Id, u.HrisPosition, u.Position }).ToListAsync(ct))
            if (overrides.TryGetValue(u.Id, out var auto) ? auto : ImportantOnlyRoster.GroupOf(u.HrisPosition, u.Position) is not null) active.Add(u.Id);
        return active;
    }

    /// For admins: everyone the title matches and everyone an admin corrected, active accounts only, by name.
    public static async Task<List<ImportantOnlyPerson>> RosterAsync(IPopDbContext db, CancellationToken ct)
    {
        var rows = await db.Users.AsNoTracking().Where(u => u.IsActive).Select(u => new
        {
            u.Id, u.Name, Department = u.Department != null ? u.Department.Name : null, u.HrisPosition, u.Position,
            Override = db.ImportantOnlyOverrides.Where(o => o.UserId == u.Id).Select(o => (bool?)o.Auto).FirstOrDefault(),
            Own = db.NotificationPreferences.Where(p => p.UserId == u.Id).Select(p => p.ImportantOnly).FirstOrDefault(),
        }).ToListAsync(ct);
        return rows.Select(u =>
        {
            var group = ImportantOnlyRoster.GroupOf(u.HrisPosition, u.Position);
            return new ImportantOnlyPerson(u.Id, u.Name, u.Department, string.IsNullOrWhiteSpace(u.HrisPosition) ? u.Position : u.HrisPosition, group, u.Override, u.Override ?? group is not null, u.Own);
        }).Where(p => p.Group is not null || p.Override is not null).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
