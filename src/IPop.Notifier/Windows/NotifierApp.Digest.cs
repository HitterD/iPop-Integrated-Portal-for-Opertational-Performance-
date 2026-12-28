using IPop.Notifier.Core;

namespace IPop.Notifier.Windows;

/// "notificationDigest": how many stayed quiet and where. The rows themselves say since when, whether any still needs
/// an action, and what "Mark as read" covers; unreadable rows (or muted kinds) just leave those out.
public sealed partial class NotifierApp
{
    private async Task ShowDigestAsync(DigestEvent d, long generation, CancellationToken ct)
    {
        if (d.Total <= 0) return;
        try { await Task.Delay(DigestText.ReadDelayMs(Random.Shared), ct); }
        catch (OperationCanceledException) { return; }
        if (generation != api.Generation || feed is not { } current) return;
        // What is muted now. Unknown = the rows are not used at all, so nothing muted is described or marked read.
        var prefs = await api.GetJsonAsync("api/notifications/v1/preferences", ct);
        var muted = prefs?["mutedTypes"]?.GetValue<string>();
        var quiet = new List<InboxItem>();
        var complete = false;
        for (var page = 1; page <= 5 && !complete && prefs is not null; page++)
        {
            if (await current.InboxAsync("unread", page, 100, ct) is not { } p) break;
            quiet.AddRange(p.Items.Where(i => DigestText.Counted(i.QuietReason, muted, i.EventType, i.TargetUrl, i.Type)));
            complete = p.Items.Count < 100 || quiet.Count >= d.Total;
        }
        // Newest first from the server: the summary counts what came in since the last one.
        var rows = quiet.OrderByDescending(i => i.At).Take(d.Total).ToList();
        var known = complete && rows.Count > 0;
        var owed = known ? rows.Count(i => InboxThreads.Owes(i.Needs, i.NeedsResolvedAt, i.NeedsUntil, i.Body, DateTime.UtcNow)) : (int?)null;
        var note = DigestText.Note(known ? SyncRow.Utc(rows[^1].At).ToLocalTime() : null, owed, DateTime.Now);
        var n = new Notice(Guid.NewGuid(), "system", "system.digest", DigestText.Title(d.Total),
            string.Join("\n", new[] { DigestText.Categories(d.ByCategory), note }.Where(x => x.Length > 0)), "normal", "/notifications", SyncRow.Utc(d.At))
        { Synthetic = true, DigestIds = known ? [.. rows.Select(i => i.Id)] : null };
        Post(() => { if (generation == api.Generation && !ct.IsCancellationRequested) popups.ShowDigest(n); });
    }
}
