using System.Text.Json;
using IPop.Application.Realtime;
using IPop.Web.Services;

namespace IPop.Web.Pages;

/// How the list is shown: the Inbox tabs, what counts as a filter, date headings, folded tags, and fresh read counts.
public partial class Mail
{
    private const string TagsFoldedKey = "ipop.mail.tagsFolded";

    /// "Starred" under "Show only" (Inbox); other lists pick it as their tab ("starred").
    private bool starOnly;
    private bool tagsFolded;

    private bool HasTabs => activeFolder == MailFolder.Inbox && labelFilter is null;
    private bool? UnreadParam => tabFilter == "unread" ? true : null;
    private bool? StarredParam => starOnly || tabFilter == "starred" ? true : null;

    /// Filters behind the icon; the Inbox tabs are in plain sight and do not count.
    private int FilterCount => AdvancedCount + (starOnly ? 1 : 0) + (tabFilter != "all" && !HasTabs ? 1 : 0);
    /// Something narrows the list besides the folder (or label) and the Inbox tabs.
    private bool Narrowed => AdvancedActive && !(labelFilter is not null && AdvancedCount == 1 && advLabel == labelFilter)
        || !string.IsNullOrWhiteSpace(search) || tagFilter is not null || starOnly || (tabFilter != "all" && !HasTabs);

    private Task SetStarOnly(bool on)
    {
        starOnly = on;
        return LoadPage(1);
    }

    private void ResetTabs() { tabFilter = "all"; starOnly = false; }

    /// Scheduled is about when a mail leaves; every other list about when it was sent or received.
    private DateTime? RowAt(MailSummary m) => activeFolder == MailFolder.Scheduled && labelFilter is null
        ? m.ScheduledAt ?? m.ReceivedAt : m.ReceivedAt ?? m.ScheduledAt;

    private static string DayGroup(DateTime? t) => MailDayGroup.Of(t?.ToLocalTime(), DateTime.Today);

    private async Task ToggleTagsFolded()
    {
        tagsFolded = !tagsFolded;
        await Auth.SetUserSettingAsync(TagsFoldedKey, tagsFolded ? "1" : "0");
    }

    /// The mail opened from the Unread tab: reading it takes it off the server's list, but it stays on screen while it
    /// is open, so the reader keeps their place (and Previous / Next).
    private Guid? keptUnread;

    private List<MailSummary> WithOpened(List<MailSummary> fresh, ref int total)
    {
        if (tabFilter != "unread" || keptUnread is not { } id || id != selectedMail || fresh.Any(m => m.Id == id)) return fresh;
        var at = Items.FindIndex(m => m.Id == id);
        if (at < 0) return fresh;
        var before = Items.Take(at).Select(m => m.Id).ToHashSet();
        fresh.Insert(fresh.Count(m => before.Contains(m.Id)), Items[at] with { IsRead = true });
        total++;
        return fresh;
    }

    // ── Read counts on my sent mail: someone read one that is on screen ──
    private static readonly TimeSpan ReceiptPause = TimeSpan.FromSeconds(3);
    private IDisposable? _receiptSub;
    private bool _receiptPending;

    private void WatchReceipts() => _receiptSub = Auth.On<JsonElement>(RealtimeEvents.MailReceiptChanged, e =>
    {
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("mailId", out var v) && v.TryGetGuid(out var id))
            _ = InvokeAsync(() => ReceiptChangedAsync(id));
    });

    /// At most one refresh per pause: a mass mail is read by many people at once.
    private async Task ReceiptChangedAsync(Guid id)
    {
        if (_disposed || _receiptPending || !Items.Any(m => m.Id == id && m.Read is { } r && r.Read < r.Total)) return;
        _receiptPending = true;
        try { await Task.Delay(ReceiptPause); }
        finally { _receiptPending = false; }
        if (!_disposed) await LiveRefreshAsync();
    }
}
