using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Notifications.Push;

/// Who gets no toast (NotificationQuiet decides; kept here for the callers and tests that ask the dispatcher).
public sealed partial class PushDispatcher
{
    /// Plain chat messages: a leader's or VIP's direct chat gets through Important only, a group message never does.
    private Task<Dictionary<Guid, string>> ChatQuietAsync(IReadOnlyCollection<Guid> users, Guid senderId, string roomType, DateTime now, CancellationToken ct) =>
        NotificationQuiet.ReasonsAsync(db, users, new QuietFacts("chat.message", null, "normal", 0, senderId, _ => null, DirectChat: roomType == "dm", BusyMutes: true), opts, now, ct);

    /// The 08:00/13:00 summary (NotificationDigestWorker): Title = title and body, one job per person. Counts only, no content.
    internal const string DigestKind = "digest";

    private async Task<Audience?> DigestAudienceAsync(PushJob job, IReadOnlyCollection<Guid>? only, DateTime now, CancellationToken ct)
    {
        var asked = Restrict(ParseIds(job.UserIds), only);
        var users = await db.Users.AsNoTracking().Where(u => asked.Contains(u.Id) && u.IsActive).Select(u => u.Id).ToListAsync(ct);
        users = users.Except(await NotificationQuiet.HeldAsync(db, users, now, ct)).ToList();
        var text = (job.Title ?? "").Split('\n', 2);
        return new Audience("notif", users, uid => users.Contains(uid) ? new PushPayload("notif", text[0], text.Length > 1 ? text[1] : "", "/notifications", "digest") : null,
            false, job.CreatedAt + TimeSpan.FromHours(2));
    }

    internal static async Task<HashSet<Guid>> SilencedAsync(IPopDbContext db, IReadOnlyCollection<Guid> userIds,
        string eventType, string priority, DateTime now, CancellationToken ct, string? targetUrl = null) =>
        [.. (await NotificationQuiet.ReasonsAsync(db, userIds, new QuietFacts(eventType, targetUrl, priority, 0, null, _ => NotificationRules.LevelOf(eventType), BusyMutes: true), NotificationOptions.Default, now, ct)).Keys];

    internal static bool IsSilenced(NotificationPreference pref, string? timeZoneId, string eventType, string priority, DateTime now, string? targetUrl = null) =>
        NotificationQuiet.ReasonOf(pref, timeZoneId, eventType, priority, now, targetUrl) is not null;
}
