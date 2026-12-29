using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Notifications.Push;

/// After the push service or the internet was down: no flood of old toasts (owner). Per device, late chat messages become one toast
/// per conversation (the newest, plus how many came before) and other late notifications one summary. Everything stays in the chat
/// and the inbox. Never folded: calls, emergencies, high priority and mentions.
public sealed partial class PushDispatcher
{
    /// Most late rows taken in one pass on top of the batch.
    private const int LateBatch = 200;
    internal const string NewerShown = "newer-shown", Summarized = "summarized";

    private DateTime? LateBefore(DateTime now) => push.SummarizeAfterMinutes > 0 ? now.AddMinutes(-push.SummarizeAfterMinutes) : null;

    private static IQueryable<PushDelivery> Late(IQueryable<PushDelivery> q, DateTime before) =>
        q.Where(d => d.Job.CreatedAt < before && (d.Kind == "chat" || d.Kind == "notif") && (d.Job.Kind == "chat" || d.Job.Kind == "notif") && d.Job.Priority != "high");

    /// While late jobs still have to be expanded, late pushes wait: otherwise a device gets several summaries.
    private async Task<IQueryable<PushDelivery>> HoldLateAsync(IQueryable<PushDelivery> q, DateTime now, CancellationToken ct)
    {
        if (LateBefore(now) is not { } before) return q;
        if (!await db.PushJobs.AnyAsync(j => j.ExpandedAt == null && j.NextAttemptAt <= now && j.CreatedAt < before && (j.Kind == "chat" || j.Kind == "notif"), ct)) return q;
        return q.Where(d => !(d.Job.CreatedAt < before && (d.Kind == "chat" || d.Kind == "notif") && (d.Job.Kind == "chat" || d.Job.Kind == "notif") && d.Job.Priority != "high"));
    }

    /// The other late pushes of the devices in this pass, so one toast can speak for all of them.
    private async Task AddLateOfSameDevicesAsync(Dictionary<Guid, DateTime> due, DateTime now, CancellationToken ct)
    {
        if (due.Count == 0 || LateBefore(now) is not { } before) return;
        var ids = due.Keys.ToList();
        var devices = await Late(db.PushDeliveries.Where(d => ids.Contains(d.Id)), before).Select(d => d.SubscriptionId).Distinct().ToListAsync(ct);
        if (devices.Count == 0) return;
        var more = await Late(db.PushDeliveries.AsNoTracking().Where(d => devices.Contains(d.SubscriptionId) && d.NextAttemptAt <= now && !ids.Contains(d.Id)
                && (d.Status == Status.Queued || d.Status == Status.Retrying || d.Status == Status.Sending)), before)
            .OrderBy(d => d.SubscriptionId).ThenBy(d => d.Job.CreatedAt).Take(LateBatch).Select(d => new { d.Id, d.NextAttemptAt }).ToListAsync(ct);
        foreach (var d in more) due[d.Id] = d.NextAttemptAt;
    }

    private async Task<List<Outgoing>> CatchUpAsync(List<Outgoing> ready, DateTime lease, DateTime now)
    {
        if (LateBefore(now) is not { } before) return ready;

        // An old message must not replace the toast of a newer one in the same conversation.
        var oldChats = ready.Where(p => p is { Urgent: false, Row: { Kind: "chat", Job.Kind: "chat" } } && p.Row.Job.CreatedAt < now - NewFor).ToList();
        if (oldChats.Count > 0)
        {
            var (devices, since) = (oldChats.Select(p => p.Sub.Id).Distinct().ToList(), oldChats.Min(p => p.Row.Job.CreatedAt));
            var shown = await db.PushDeliveries.AsNoTracking()
                .Where(d => devices.Contains(d.SubscriptionId) && d.Status == Status.Accepted && d.Kind == "chat" && d.CreatedAt >= since && d.Job.Kind == "chat" && d.Job.CreatedAt > since)
                .Join(db.ChatMessages.Where(m => m.Type != "emergency"), d => d.Job.RefId, m => m.Id, (d, m) => new { d.SubscriptionId, m.RoomId, At = d.Job.CreatedAt })
                .GroupBy(x => new { x.SubscriptionId, x.RoomId }).Select(g => new { g.Key.SubscriptionId, g.Key.RoomId, At = g.Max(x => x.At) })
                .ToDictionaryAsync(x => (x.SubscriptionId, $"chat:{x.RoomId}"), x => x.At, CancellationToken.None);
            var passed = oldChats.Where(p => shown.TryGetValue((p.Sub.Id, p.Payload.Tag), out var at) && at > p.Row.Job.CreatedAt).ToHashSet();
            foreach (var g in passed.GroupBy(p => p.Row.Attempts))
            {
                var row = g.First().Row;
                (row.Status, row.Code) = (Status.Suppressed, NewerShown);
                await SaveAsync([.. g.Select(p => p.Row.Id)], lease, row, now);
            }
            ready.RemoveAll(passed.Contains);
        }

        var late = ready.Where(p => !p.Urgent && !p.Payload.RequireInteraction && p.Row.Job.CreatedAt < before && p.Row.Job.Kind == p.Payload.Kind && p.Payload.Kind is "chat" or "notif")
            .GroupBy(p => (p.Sub.Id, p.Payload.Kind, Room: p.Payload.Kind == "chat" ? p.Payload.Tag : null)).Where(g => g.Count() > 1);
        foreach (var g in late.ToList())
        {
            var all = g.OrderByDescending(p => p.Row.Job.CreatedAt).ToList();
            var newest = all[0];
            ready.RemoveAll(all.Contains);
            ready.Add(newest with
            {
                Payload = g.Key.Kind == "chat" ? newest.Payload with { Body = $"{newest.Payload.Body}\n({Count(all.Count - 1, "earlier message")})" } : SummaryOf(all),
                Covered = [.. all.Skip(1).Select(p => p.Row)],
            });
        }
        return ready;
    }

    /// "5 notifications" and the newest three, already without what the person hides. A later summary replaces this one (same tag).
    private static PushPayload SummaryOf(List<Outgoing> newestFirst)
    {
        var lines = newestFirst.Take(3).Select(p => Line(p.Payload)).ToList();
        if (newestFirst.Count > 3) lines.Add($"and {newestFirst.Count - 3} more");
        return newestFirst[0].Payload with
        {
            Title = Count(newestFirst.Count, "notification"), Body = string.Join('\n', lines), Url = "/notifications", Tag = "late", MessageId = null,
            Sound = newestFirst.All(p => p.Payload.Sound == "none") ? "none" : null,
        };

        static string Line(PushPayload p)
        {
            var text = p.Body.Length == 0 ? p.Title : $"{p.Title}: {p.Body.ReplaceLineEndings(" ")}";
            return text.Length > 80 ? text[..79] + "…" : text;
        }
    }

    private static string Count(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";

    /// The toast is out: in one statement, so a crash cannot leave what it covered in the queue.
    private Task SaveWithCoveredAsync(PushDelivery sent, List<Guid> covered, DateTime lease, DateTime at) => KeepTryingAsync(() => db.PushDeliveries
        .Where(d => (d.Id == sent.Id || covered.Contains(d.Id)) && d.Status == Status.Sending && d.NextAttemptAt == lease)
        .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, d => d.Id == sent.Id ? Status.Accepted : Status.Suppressed)
            .SetProperty(d => d.Code, d => d.Id == sent.Id ? null : Summarized)
            .SetProperty(d => d.Attempts, d => d.Id == sent.Id ? sent.Attempts : d.Attempts)
            .SetProperty(d => d.AcceptedAt, d => d.Id == sent.Id ? sent.AcceptedAt : null).SetProperty(d => d.UpdatedAt, at), CancellationToken.None));
}
