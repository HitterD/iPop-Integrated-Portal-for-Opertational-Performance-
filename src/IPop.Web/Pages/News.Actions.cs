// News page: reader actions (like, comment, save, acknowledge, publish, delete) and the editor-drawer save.
using IPop.Web.Components.News;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.JSInterop;
using System.Net.Http.Json;

namespace IPop.Web.Pages;

public partial class News
{
    private async Task ToggleLike()
    {
        if (detail is not { Status: "published" }) return;
        var method = discussion?.IsLiked == true ? HttpMethod.Delete : HttpMethod.Post;
        var res = await Auth.SendAsync(method, $"/api/news/{detail.Id}/like", null);
        if (res.IsSuccessStatusCode) discussion = await res.Content.ReadFromJsonAsync<NewsDiscussionDto>();
        else Toasts.Show("Could not update your reaction.", ToastKind.Error);
    }

    private async Task AddComment()
    {
        if (detail is not { Status: "published" } || string.IsNullOrWhiteSpace(commentText)) return;
        var res = await Auth.SendAsync(HttpMethod.Post, $"/api/news/{detail.Id}/comments", new { body = commentText.Trim() });
        if (res.IsSuccessStatusCode)
        {
            discussion = await res.Content.ReadFromJsonAsync<NewsDiscussionDto>();
            commentText = "";
        }
        else Toasts.Show("Could not post your comment.", ToastKind.Error);
    }

    private async Task ToggleSave()
    {
        if (detail is null) return;
        var save = !detail.IsSaved;
        var res = await Auth.SendAsync(save ? HttpMethod.Post : HttpMethod.Delete, $"/api/news/{detail.Id}/bookmark", null);
        if (!res.IsSuccessStatusCode) { Toasts.Show("Could not update saved posts.", ToastKind.Error); return; }
        detail = detail with { IsSaved = save };
        PatchRow(detail.Id, x => x with { IsSaved = save });
        Toasts.Show(save ? "Saved for later." : "Removed from saved.", ToastKind.Success);
        if (activeView == "saved") await Reload(1, true);
        await LoadCounts();
    }

    private async Task MarkUnread()
    {
        if (detail is null) return;
        var id = detail.Id;
        var res = await Auth.SendAsync(HttpMethod.Delete, $"/api/news/{id}/read", null);
        if (!res.IsSuccessStatusCode) { Toasts.Show("Could not mark as unread.", ToastKind.Error); return; }
        PatchRow(id, x => x with { IsRead = false });
        CloseDetail();
        await LoadCounts();
        Toasts.Show("Marked as unread.", ToastKind.Success);
    }

    private async Task Acknowledge()
    {
        if (detail is null) return;
        ackBusy = true;
        detailError = null;
        StateHasChanged();
        try
        {
            var res = await Auth.SendAsync(HttpMethod.Post, $"/api/news/{detail.Id}/acknowledge?contentVersion={detail.ContentVersion}", null);
            if (!res.IsSuccessStatusCode)
            {
                detailError = res.StatusCode == System.Net.HttpStatusCode.Conflict
                    ? "This post has changed. Reopen it and read the latest version before acknowledging."
                    : "Unable to record acknowledgement.";
                StateHasChanged();
                return;
            }
            var updated = await res.Content.ReadFromJsonAsync<NewsDetailDto>();
            if (updated is not null) detail = updated;
            PatchRow(detail.Id, x => x with { IsAcknowledged = true });
            homeTick++;
            await Task.WhenAll(LoadCounts(), LoadRibbon());
            if (activeView == "ack") await Reload(1, true);
            StateHasChanged();
            await JS.InvokeVoidAsync("ipop.icons");
            Toasts.Show("Acknowledgement recorded.", ToastKind.Success);
        }
        finally
        {
            ackBusy = false;
        }
    }

    private async Task RemindAck()
    {
        if (detail is null) return;
        var pending = detail.AckTotal - detail.AckCount;
        if (!await Confirm.AskAsync("Send reminder?", $"{pending} {(pending == 1 ? "employee has" : "employees have")} not acknowledged \"{detail.Title}\" yet. They will get a high-priority notification.", "Send reminder", danger: false))
            return;
        var res = await Auth.SendAsync(HttpMethod.Post, $"/api/news/{detail.Id}/remind-ack", null);
        if (res.IsSuccessStatusCode)
        {
            await ReloadAudits();
            Toasts.Show($"Reminder sent to {pending} {(pending == 1 ? "employee" : "employees")}.", ToastKind.Success);
        }
        else Toasts.Show("Unable to send the reminder.", ToastKind.Error);
    }

    private void ScheduleNewsFollowup()
    {
        if (detail is not null) Nav.NavigateTo(CalLinks.NewMeeting(detail.Title, notes: Nav.ToAbsoluteUri($"/news/{detail.Id}").ToString(), from: $"From news “{detail.Title}”"));
    }

    private async Task CopyLink()
    {
        if (detail is null) return;
        var url = Nav.ToAbsoluteUri($"news/{detail.Id}").ToString();
        try
        {
            await JS.InvokeVoidAsync("navigator.clipboard.writeText", url);
            Toasts.Show("Link copied to clipboard.", ToastKind.Success);
        }
        catch
        {
            Toasts.Show(url, ToastKind.Info);
        }
    }

    private Task Publish() => Workflow("publish", "Post published.");
    private async Task Unpublish()
    {
        if (detail is null) return;
        if (!await Confirm.AskAsync("Unpublish post?", $"\"{detail.Title}\" will be hidden from readers and moved back to drafts.", "Unpublish", danger: false)) return;
        await Workflow("unpublish", "Post moved back to drafts.");
    }

    private async Task TogglePin()
    {
        if (detail is null) return;
        var method = detail.IsPinned ? HttpMethod.Delete : HttpMethod.Post;
        var res = await Auth.SendAsync(method, $"/api/news/{detail.Id}/pin", null);
        if (!res.IsSuccessStatusCode)
        {
            detailError = await ReadErr(res);
            StateHasChanged();
            return;
        }
        detail = await res.Content.ReadFromJsonAsync<NewsDetailDto>();
        await ReloadAudits();
        await Refresh();
        Toasts.Show(detail!.IsPinned ? "Post pinned to the top." : "Post unpinned.", ToastKind.Success);
    }

    private async Task Workflow(string action, string done)
    {
        if (detail is null) return;
        detailError = null;
        StateHasChanged();
        var res = await Auth.SendAsync(HttpMethod.Post, $"/api/news/{detail.Id}/{action}", null);
        if (!res.IsSuccessStatusCode)
        {
            detailError = await ReadErr(res);
            StateHasChanged();
            return;
        }
        detail = await res.Content.ReadFromJsonAsync<NewsDetailDto>();
        await ReloadAudits();
        await Refresh();
        Toasts.Show(done, ToastKind.Success);
    }

    private async Task ReloadAudits()
    {
        if (detail is { CanManage: true })
            audits = await Auth.GetAsync<NewsAuditDto[]>($"/api/news/{detail.Id}/audits") is { } a ? a.ToList() : audits;
        StateHasChanged();
        await JS.InvokeVoidAsync("ipop.icons");
    }

    private async Task DeleteCurrentPost()
    {
        if (detail is null) return;
        if (!await Confirm.AskAsync("Delete post?", $"\"{detail.Title}\" and its comments, acknowledgements and attachments will be permanently removed. This is recorded in the audit trail.", "Delete", danger: true))
            return;
        var res = await Auth.SendAsync(HttpMethod.Delete, $"/api/news/{detail.Id}");
        if (res.IsSuccessStatusCode)
        {
            CloseDetail();
            await Refresh();
            Toasts.Show("Post deleted.", ToastKind.Success);
        }
        else
        {
            Toasts.Show("Could not delete post.", ToastKind.Error);
        }
    }

    private void OpenCreate()
    {
        if (!canManage) return;
        Nav.NavigateTo($"/news/new?category={Uri.EscapeDataString(string.IsNullOrEmpty(typeFilter) ? "news" : typeFilter)}");
    }

    private void OpenEdit()
    {
        if (detail is null) return;
        if (!detail.CanEdit) return;
        Nav.NavigateTo($"/news/{detail.Id}/edit");
    }

    private void CloseForm()
    {
        showCreate = false;
        showEdit = false;
        formError = null;
        formBusy = false;
        StateHasChanged();
    }

    private async Task SaveForm(NewsSaveRequest req)
    {
        formError = null;
        if (string.IsNullOrWhiteSpace(req.Title)) { formError = "Post title is required."; StateHasChanged(); return; }
        if (string.IsNullOrWhiteSpace(req.Body)) { formError = "Content is required."; StateHasChanged(); return; }
        if (req.Mode == "schedule" && (req.PublishAt is null || req.PublishAt <= DateTime.UtcNow))
        {
            formError = "Pick a future date and time to schedule this post.";
            StateHasChanged();
            return;
        }
        formBusy = true;
        StateHasChanged();

        var editing = showEdit && detail is not null;
        HttpResponseMessage res;
        if (editing)
        {
            res = await Auth.SendAsync(new HttpMethod("PATCH"), $"/api/news/{detail!.Id}", new
            {
                title = req.Title,
                body = req.Body,
                type = req.Type,
                publishAt = req.PublishAt,
                clearPublishAt = req.PublishAt is null,
                requiresAcknowledgement = req.RequiresAcknowledgement,
                ackDueAt = req.AckDueAt,
                clearAckDueAt = req.AckDueAt is null,
                isPinned = req.IsPinned,
                targets = req.Targets,
                attachmentIds = req.AttachmentIds ?? []
            });
        }
        else
        {
            res = await Auth.SendAsync(HttpMethod.Post, "/api/news", new
            {
                type = req.Type,
                title = req.Title,
                body = req.Body,
                publishAt = req.Mode == "schedule" ? req.PublishAt : null,
                requiresAcknowledgement = req.RequiresAcknowledgement,
                ackDueAt = req.AckDueAt,
                isPinned = req.IsPinned,
                targets = req.Targets.Count == 0 ? null : req.Targets,
                mode = req.Mode,
                attachmentIds = req.AttachmentIds
            });
        }

        if (!res.IsSuccessStatusCode)
        {
            formError = FriendlyError(await ReadErr(res));
            formBusy = false;
            StateHasChanged();
            return;
        }

        var saved = await res.Content.ReadFromJsonAsync<NewsDetailDto>();
        formBusy = false;
        showCreate = false;
        showEdit = false;
        if (saved is not null)
        {
            detail = saved;
            openDetailId = saved.Id;
            showDetail = true;
            await ReloadAudits();
        }
        await Refresh();
        Toasts.Show(editing ? "Post updated."
            : req.Mode == "publish" ? "Post published."
            : req.Mode == "schedule" ? $"Post scheduled for {req.PublishAt!.Value.ToLocalTime():dd MMM, HH:mm}."
            : "Draft saved.", ToastKind.Success);
    }

    private static string FriendlyError(string code) => code switch
    {
        "forbidden" => "Only the post's author, HR or Admin can edit this post.",
        "schedule_requires_future_time" => "Pick a future date and time to schedule this post.",
        "title_required" => "Post title is required.",
        "body_required" => "Content is required.",
        "title_too_long" => "Title must be 300 characters or fewer.",
        _ => code
    };

    private static async Task<string> ReadErr(HttpResponseMessage r)
    {
        try
        {
            var j = await r.Content.ReadFromJsonAsync<Dictionary<string, string>>();
            if (j is not null && j.TryGetValue("message", out var m)) return m;
            if (j is not null && j.TryGetValue("code", out var c)) return c;
        }
        catch { }
        return r.StatusCode.ToString();
    }
}
