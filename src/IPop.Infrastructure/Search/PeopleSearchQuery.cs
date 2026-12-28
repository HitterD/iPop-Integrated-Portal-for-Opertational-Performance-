using IPop.Application.Search;
using IPop.Core.Entities;
using IPop.Core.Presence;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Search;

/// A matching person with the facts the three People lists show.
public sealed record PeopleRow(Guid Id, string Nik, string Name, string Email, string? Department, string? Division,
    string? Mark, DateTime UpdatedAt, string PresenceStatus, string? PhotoId = null, string? Position = null, string? BackOn = null);

/// People search shared by Ctrl+K, the phone search and the chat sidebar, so all three rank the same way:
/// (1) exact name, (2) name starts with the text, (3) a word inside the name starts with it,
/// (4) name contains it, (5) email contains it. Alphabetical inside each tier. One page per call with
/// the total counted in SQL, so the client can load 20 at a time as the list is scrolled.
public static class PeopleSearchQuery
{
    /// <param name="excludeUserId">Left out of the results (the caller, in the chat sidebar).</param>
    /// <param name="excludeDmPartnersOf">Also leave out everyone this user already has a visible DM with
    /// (they show up as a conversation instead).</param>
    /// <param name="leave">When given, a person on leave today (type shown to colleagues) comes back with status "leave" and a
    /// BackOn day; callers that pass none (Ctrl+K) are unchanged.</param>
    /// <param name="excludeIds">Accounts left out of the results and the total.</param>
    public static async Task<(List<PeopleRow> Rows, int Total)> PageAsync(IPopDbContext db, string lowerQuery,
        int skip, int take, Guid? excludeUserId, Guid? excludeDmPartnersOf, CancellationToken ct,
        Calendar.ICalendarLeaveService? leave = null, IReadOnlyCollection<Guid>? excludeIds = null)
    {
        var s = PeopleSearch.NormalizeQuery(lowerQuery).ToLowerInvariant();
        if (s.Length == 0) return ([], 0);
        var users = db.Users.AsNoTracking().Where(u => u.IsActive &&
            (u.Name.ToLower().Contains(s) || (u.Email != null && u.Email.ToLower().Contains(s))));
        if (excludeUserId is { } self) users = users.Where(u => u.Id != self);
        if (excludeIds is { Count: > 0 }) users = users.Where(u => !excludeIds.Contains(u.Id));
        if (excludeDmPartnersOf is { } me)
        {
            var partners = DmPartnerIds(db, me);
            users = users.Where(u => !partners.Contains(u.Id));
        }

        var total = await users.CountAsync(ct);
        if (total == 0 || take <= 0) return ([], total);

        var page = await users
            .OrderBy(u => u.Name.ToLower() == s ? 0
                : u.Name.ToLower().StartsWith(s) ? 1
                : (u.Name.ToLower().Contains(" " + s) || u.Name.ToLower().Contains("-" + s) || u.Name.ToLower().Contains("." + s)) ? 2
                : u.Name.ToLower().Contains(s) ? 3 : 4)
            .ThenBy(u => u.Name).ThenBy(u => u.Nik)
            .Skip(skip).Take(take)
            .Select(u => new
            {
                u.Id, u.Nik, u.Name, u.Email, u.DepartmentId, u.DivisionId, u.UpdatedAt,
                Department = u.Department != null ? u.Department.Name : null,
                Division = u.Division != null ? u.Division.Name : null,
                u.PresenceLastSeenAt, u.PresenceManualStatus, u.PresenceIsIdle, u.PhotoPath,
                Position = u.Position ?? u.HrisPosition,
            })
            .ToListAsync(ct);

        // Same name in the same department and division anywhere in the directory (not only on this page):
        // those rows get a Mark (email by default) to be told apart.
        var names = page.Select(r => r.Name.ToLower()).Distinct().ToList();
        var twins = (await db.Users.AsNoTracking()
                .Where(u => u.IsActive && names.Contains(u.Name.ToLower()))
                .Select(u => new { Name = u.Name.ToLower(), u.DepartmentId, u.DivisionId })
                .ToListAsync(ct))
            .GroupBy(u => (u.Name, u.DepartmentId, u.DivisionId))
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet();

        var now = DateTime.UtcNow;
        var onLeave = leave is null ? null : await Chat.ChatLeave.EveryoneAsync(leave, ct);
        var rows = page.Select(r =>
        {
            var (status, backOn) = Chat.ChatLeave.Overlay(
                PresenceStatus.ComputeStatus(r.PresenceLastSeenAt, r.PresenceManualStatus, now, r.PresenceIsIdle), r.Id,
                onLeave ?? new Dictionary<Guid, Calendar.LeaveStatus>());
            return new PeopleRow(r.Id, r.Nik, r.Name, r.Email, r.Department, r.Division,
                twins.Contains((r.Name.ToLower(), r.DepartmentId, r.DivisionId)) ? PeopleSearch.TwinLabel(r.Email, r.Nik) : null, r.UpdatedAt,
                status!, r.PhotoPath, r.Position, backOn);
        }).ToList();
        return (rows, total);
    }

    /// People in a DM that is in the user's conversation list: they're a member, the room is active,
    /// and the user hasn't archived it or deleted it for themselves since its last message.
    private static IQueryable<Guid> DmPartnerIds(IPopDbContext db, Guid me)
    {
        var mine = db.ChatRoomMembers.Where(m => m.UserId == me && m.LeftAt == null && m.Room.Type == "dm" && m.Room.IsActive)
            .Select(m => m.RoomId);
        var archived = db.ChatRoomUserSettings.Where(x => x.UserId == me && x.IsArchived).Select(x => x.RoomId);
        var hidden = db.ChatRoomUserSettings
            .Where(x => x.UserId == me && x.DeletedAt != null && x.Room.LastMessageAt <= x.DeletedAt).Select(x => x.RoomId);
        return db.ChatRoomMembers
            .Where(m => m.LeftAt == null && m.UserId != me && mine.Contains(m.RoomId) && !archived.Contains(m.RoomId) && !hidden.Contains(m.RoomId))
            .Select(m => m.UserId);
    }
}
