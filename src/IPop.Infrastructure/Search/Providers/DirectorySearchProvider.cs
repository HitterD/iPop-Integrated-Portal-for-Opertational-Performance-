using IPop.Application.Rbac;
using IPop.Application.Search;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace IPop.Infrastructure.Search.Providers;

/// People: active accounts ranked exact name › name starts with › word starts with › contains › email. Carries the link key and free/busy
/// hint the palette's Calendar/Invite actions need, and the preview facts (Person). NIK and position go to an admin caller only.
public sealed class DirectorySearchProvider(IPopDbContext db, IPermissionEvaluator? perms = null, IMemoryCache? cache = null) : ISearchModuleProvider
{
    public SearchModuleInfo Info { get; } = new(SearchModules.Directory, "People", "user", 10);

    public Task<bool> CanSearchAsync(Guid userId, CancellationToken ct) => SearchPaging.AllowedAsync(perms, userId, "directory.read", ct);

    public async Task<SearchPage> SearchAsync(SearchQuery q, CancellationToken ct)
    {
        var s = q.Lower;
        // Ranking and paging live in PeopleSearchQuery (shared with the chat sidebar): exact name, name starts
        // with, word starts with, contains, then email; alphabetical inside each tier.
        var admin = await PeopleViewer.CanSeeNikAsync(db, q.UserId, ct);   // only an admin gets the NIK; everyone else gets the user id as link key
        // Accounts that are not a person stay out of the Directory for everyone but an Admin (who fixes their data).
        var hidden = admin ? null : await HiddenAccounts.IdsAsync(db, ct, cache);
        var (rows, total) = await PeopleSearchQuery.PageAsync(db, s, q.Skip, q.PageSize, null, null, ct, excludeIds: hidden);

        // Busy right now (personal events not shown as Free, or meetings they didn't decline) for the "Free now" hint.
        var ids = rows.Select(r => r.Id).ToList();
        var now = DateTime.UtcNow;
        var busyUntil = new Dictionary<Guid, DateTime>();
        if (ids.Count > 0)
        {
            var events = await db.CalendarEvents.AsNoTracking()
                .Where(e => ids.Contains(e.OwnerId) && e.MeetingId == null && !e.AllDay && !e.IsFree && e.StartAt <= now && e.EndAt > now)
                .Select(e => new { UserId = e.OwnerId, e.EndAt }).ToListAsync(ct);
            var meetings = await db.MeetingAttendees.AsNoTracking()
                .Where(a => ids.Contains(a.UserId) && a.RsvpStatus != "decline" && a.Meeting.Status != "cancelled" && a.Meeting.StartAt <= now && a.Meeting.EndAt > now)
                .Select(a => new { a.UserId, a.Meeting.EndAt }).ToListAsync(ct);
            foreach (var g in events.Concat(meetings).GroupBy(b => b.UserId)) busyUntil[g.Key] = g.Max(b => b.EndAt);
        }

        var hits = rows.Select(r => new SearchHit(
            r.Id.ToString(), Info.Key, r.Name, PeopleSubtitle(r),
            !r.Name.Contains(s, StringComparison.OrdinalIgnoreCase) && r.Email.Contains(s, StringComparison.OrdinalIgnoreCase) ? r.Email : null,
            $"/directory/person/{r.Id}", "user", r.UpdatedAt, SearchMatch.Classify(r.Name, s),
            AvatarColor: PeopleAvatar.ColorFor(r.Id), Initials: SearchPaging.Initials(r.Name), Nik: PeopleViewer.LinkKey(admin, r.Id, r.Nik),
            Status: busyUntil.TryGetValue(r.Id, out var until) ? $"busy:{until:o}" : "free", Mark: r.Mark,
            Person: new SearchPerson(r.Email, r.Department, r.Division, r.PhotoId, r.PresenceStatus,
                admin ? r.Position : null, PeopleViewer.Nik(admin, r.Nik)))).ToList();
        return SearchPage.Ready(Info.Key, hits, total, q.Page, q.PageSize);
    }

    private static string PeopleSubtitle(PeopleRow r) => PeopleSearch.Line(r.Department, r.Division) is { Length: > 0 } line ? line : "Employee";
}
