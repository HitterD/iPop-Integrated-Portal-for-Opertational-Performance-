using IPop.Application.Notifications;
using Microsoft.AspNetCore.Components;

namespace IPop.Web.Pages;

/// /notifications?open={target key}: opens the preview of that row (a banner, the bell, a push or the Notifier leads here).
public partial class Notifications
{
    [SupplyParameterFromQuery(Name = KeptEditNotice.OpenQuery)] public string? Open { get; set; }

    private string? opening;
    private readonly TaskCompletionSource firstLoad = new();
    /// The open row came from a link: it stays open although the list may not have it, <see cref="linkedAway"/> also when it
    /// was done or snoozed already.
    private string? linkedKey;
    private bool linkedAway;

    protected override async Task OnParametersSetAsync()
    {
        if (string.IsNullOrEmpty(Open)) { opening = null; return; }
        if (Open == opening || disposed) return;
        var key = opening = Open;
        await firstLoad.Task;   // the list on screen first: loading it must not close the row again
        var row = Find(key) ?? await FetchRowAsync(key);
        if (disposed || opening != key) return;
        // Off the address first: Back must not open it again, and the same link works a second time.
        Nav.NavigateTo(KeptEditNotice.OpenPath, replace: true);
        if (row is not null)
        {
            selecting = false;
            SelectNotification(row);
            (linkedKey, linkedAway) = (row.Key, row.IsDone || IsSnoozed(row));
            if (KeptEditOf(row) is not null) Notifs.DismissBanner(row.Id);   // the same button is in the preview now
        }
        else if (selectedItem is null && !showPrefs && !Phone.IsPhone && items.FirstOrDefault() is { } first)
        {
            selectedItem = first;
            await LoadDetailAsync(first);
        }
    }

    /// A row that is not in the list on screen: further down, filtered out, done or snoozed. Null = gone, or not mine.
    private async Task<NotificationItemDto?> FetchRowAsync(string key)
    {
        try
        {
            var res = await Auth.GetResultAsync<OpenGroupDto>($"/api/notifications/v1/groups/{Uri.EscapeDataString(key)}");
            if (!res.IsOk || res.Value?.Items is not { Count: > 0 } rows) return null;
            var now = DateTime.UtcNow;
            var latest = rows[0];   // newest first
            var utc = Utc(latest.At);
            var active = rows.Where(r => r.DoneAt is null).ToList();
            return new()
            {
                Key = key, Id = latest.Id, Title = latest.Title, Body = latest.Body, TargetUrl = latest.TargetUrl, ActorName = latest.ActorName,
                ActorId = latest.ActorId, EventType = latest.EventType ?? latest.Type, RoomType = latest.RoomType, Category = latest.Category ?? NotificationCategory.System,
                At = utc.ToLocalTime(), AtUtc = utc, UnreadCount = active.Count(r => !r.IsRead), UpdateCount = rows.Count,
                HasMention = rows.Any(r => r.Category == NotificationCategory.Mention),
                Tags = rows.SelectMany(r => r.Tags ?? []).Select(t => t.ToUpperInvariant()).Distinct().ToList(),
                Needs = active.FirstOrDefault(r => r.Needs is not null && r.NeedsResolvedAt is null && (r.NeedsUntil is not { } until || Utc(until) > now))?.Needs,
                NeedsUntil = latest.NeedsUntil is { } end ? Utc(end) : null,
                IsDone = active.Count == 0,
                SnoozedUntil = active.Max(r => r.SnoozedUntil) is { } snoozed && Utc(snoozed) > now ? Utc(snoozed) : null,
            };
        }
        catch { return null; }
    }

    private sealed record OpenGroupDto(List<OpenRowDto>? Items);
    private sealed record OpenRowDto(Guid Id, string Type, string Title, string Body, DateTime At, bool IsRead, string? TargetUrl = null, DateTime? SnoozedUntil = null,
        Guid? ActorId = null, string? ActorName = null, string? EventType = null, string? Category = null, List<string>? Tags = null, string? Needs = null,
        DateTime? NeedsUntil = null, DateTime? NeedsResolvedAt = null, DateTime? DoneAt = null, string? RoomType = null);
}
