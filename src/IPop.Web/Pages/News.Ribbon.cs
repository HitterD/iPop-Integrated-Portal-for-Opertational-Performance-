// News page: the memo ribbon's data and acknowledge flow (A3).
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.JSInterop;
using System.Net.Http.Json;

namespace IPop.Web.Pages;

public partial class News
{
    /// Unacknowledged required-reading posts, most urgent first; the ribbon shows one at a time.
    private List<NewsSummaryDto> ribbon = [];
    private int ribbonTotal;
    private bool ribbonBusy;

    /// Posts this reader opened during this visit, by content version. "I've read this" in the ribbon stays disabled
    /// until the memo is in here: a memo edited after it was opened must be opened (read) again, which matches the
    /// server, where an acknowledgement is only accepted for the content version the reader saw.
    private readonly HashSet<(Guid Id, int Version)> opened = [];

    private bool IsOpened(NewsSummaryDto memo) => opened.Contains((memo.Id, memo.ContentVersion));

    private void MarkOpened(NewsDetailDto d) => opened.Add((d.Id, d.ContentVersion));

    private async Task LoadRibbon()
    {
        var res = await Auth.GetAsync<PagedNewsResult<NewsSummaryDto>>("/api/news?requiresAck=true&page=1&pageSize=50&sort=newest");
        if (res is null) return;   // keep what is shown; the next refresh catches up
        ribbon = res.Items
            .Where(p => p.Status == "published" && p.RequiresAcknowledgement && !p.IsAcknowledged)
            .OrderBy(p => p.AckDueAt ?? DateTime.MaxValue)
            .ThenByDescending(p => p.PublishedAt ?? p.CreatedAt)
            .ToList();
        ribbonTotal = Math.Max(res.TotalCount, ribbon.Count);
        StateHasChanged();
    }

    private async Task AckFromRibbon(NewsSummaryDto memo)
    {
        if (ribbonBusy || !IsOpened(memo)) return;   // never acknowledge a memo that was not opened
        ribbonBusy = true;
        StateHasChanged();
        try
        {
            var res = await Auth.SendAsync(HttpMethod.Post, $"/api/news/{memo.Id}/acknowledge?contentVersion={memo.ContentVersion}", null);
            if (res.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                opened.Remove((memo.Id, memo.ContentVersion));
                Toasts.Show("This memo has changed. Open it again and read the latest version.", ToastKind.Error);
                await LoadRibbon();
                return;
            }
            if (!res.IsSuccessStatusCode)
            {
                Toasts.Show("Couldn't record your acknowledgement. Please try again.", ToastKind.Error);
                return;
            }
            var updated = await res.Content.ReadFromJsonAsync<NewsDetailDto>();
            ribbon.RemoveAll(p => p.Id == memo.Id);
            ribbonTotal = Math.Max(ribbon.Count, ribbonTotal - 1);
            PatchRow(memo.Id, x => x with { IsAcknowledged = true });
            if (updated is not null && detail?.Id == memo.Id) detail = updated;
            homeTick++;
            _ = Badges.RefreshAsync();
            await Task.WhenAll(LoadCounts(), LoadRibbon());
            if (activeView == "ack") await Reload(1, true);
            Toasts.Show("Acknowledgement recorded.", ToastKind.Success);
        }
        finally
        {
            ribbonBusy = false;
            StateHasChanged();
        }
    }
}
