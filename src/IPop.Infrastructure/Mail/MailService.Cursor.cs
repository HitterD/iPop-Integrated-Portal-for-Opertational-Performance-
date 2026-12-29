using System.Globalization;
using IPop.Core.Entities;

namespace IPop.Infrastructure.Mail;

/// "Load more" for a folder list continues after the last row the reader has (pinned, time, id), not after N rows:
/// when a mail above is archived or deleted meanwhile, an offset would slide one unseen mail over the page edge.
/// Same order as the list: pinned first, newest first (Scheduled: soonest first), id as the tie-breaker.
public sealed partial class MailService
{
    internal readonly record struct ListCursor(bool Pinned, DateTime At, Guid MailId)
    {
        public string Encode() => $"{(Pinned ? 1 : 0)}.{At.Ticks.ToString(CultureInfo.InvariantCulture)}.{MailId:N}";

        public static ListCursor? Parse(string? s)
        {
            var p = s?.Split('.');
            if (p is not { Length: 3 }
                || p[0] is not ("0" or "1")
                || !long.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                || ticks > DateTime.MaxValue.Ticks
                || !Guid.TryParseExact(p[2], "N", out var id)) return null;
            return new ListCursor(p[0] == "1", new DateTime(ticks, DateTimeKind.Utc), id);
        }
    }

    /// Rows strictly after the cursor in list order.
    private static IQueryable<MailRecipient> After(IQueryable<MailRecipient> query, ListCursor c)
    {
        var at = c.At;
        var id = c.MailId;
        return c.Pinned
            ? query.Where(r => !r.IsPinned
                || (r.Mail.SentAt ?? r.Mail.CreatedAt) < at
                || ((r.Mail.SentAt ?? r.Mail.CreatedAt) == at && r.MailId.CompareTo(id) < 0))
            : query.Where(r => !r.IsPinned
                && ((r.Mail.SentAt ?? r.Mail.CreatedAt) < at
                    || ((r.Mail.SentAt ?? r.Mail.CreatedAt) == at && r.MailId.CompareTo(id) < 0)));
    }

    /// The Scheduled folder itself (a label view spans folders and keeps the usual order): soonest first.
    private static bool IsScheduledList(Application.Mail.MailFolder folder, Application.Mail.MailSearchRequest? search)
        => folder == Application.Mail.MailFolder.Scheduled && string.IsNullOrWhiteSpace(search?.Label);

    private static IQueryable<MailRecipient> AfterScheduled(IQueryable<MailRecipient> query, ListCursor c)
    {
        var at = c.At;
        var id = c.MailId;
        return c.Pinned
            ? query.Where(r => !r.IsPinned
                || (r.Mail.ScheduledAt ?? r.Mail.CreatedAt) > at
                || ((r.Mail.ScheduledAt ?? r.Mail.CreatedAt) == at && r.MailId.CompareTo(id) > 0))
            : query.Where(r => !r.IsPinned
                && ((r.Mail.ScheduledAt ?? r.Mail.CreatedAt) > at
                    || ((r.Mail.ScheduledAt ?? r.Mail.CreatedAt) == at && r.MailId.CompareTo(id) > 0)));
    }
}
