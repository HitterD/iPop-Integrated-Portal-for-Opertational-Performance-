using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Search;

/// Who may see a NIK in a People list. Office rule (2026-10-01, confirmed by the owner 2026-12-17): NIK is for admins only
/// and is not sent to anyone else.
public static class PeopleViewer
{
    public static Task<bool> CanSeeNikAsync(IPopDbContext db, Guid userId, CancellationToken ct) =>
        db.UserRoles.AsNoTracking().AnyAsync(ur => ur.UserId == userId && ur.Role.Name == "Admin", ct);

    /// The NIK for an admin, null for everyone else.
    public static string? Nik(bool admin, string nik) => admin ? nik : null;

    /// The key the Ctrl+K row hands to the calendar links: the NIK for an admin (as before), the user id for everyone else.
    /// /api/calendar/person/{key} and the invite link take either.
    public static string LinkKey(bool admin, Guid id, string nik) => admin ? nik : id.ToString();
}
