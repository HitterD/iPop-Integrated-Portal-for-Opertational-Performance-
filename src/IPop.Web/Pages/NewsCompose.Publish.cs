// News composer: reader preview, publish/update/schedule, the status pill and dispose.
using IPop.Web.Components.News;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.JSInterop;
using System.Net.Http.Json;
using AppDtos = IPop.Application.News;

namespace IPop.Web.Pages;

public partial class NewsCompose
{
    // ─────────────────────────────────────────────────────────────────────────────
    // Preview
    // ─────────────────────────────────────────────────────────────────────────────

    private void TogglePreview()
    {
        if (PublishBusy) return;
        previewOpen = !previewOpen;
        if (previewOpen) _ = RefreshPreviewAsync();
    }

    private void RefreshPreviewIfOpen() { if (previewOpen) _ = RefreshPreviewAsync(); }

    /// Preview runs the same sanitizer the reader will: flush the editor, save, then read the
    /// sanitized HTML back from the server, so what the author sees is what a reader gets.
    private async Task RefreshPreviewAsync()
    {
        if (draftId is not { } id) return;
        previewError = null;
        if (!await FlushAndSaveAsync())
        {
            // Never show a stale body as if it were the current one.
            previewError = saveState == NewsSaveState.Conflict
                ? "Resolve the conflict, then reload to preview the newer version."
                : "Your latest changes could not be saved, so the preview would be out of date.";
            previewHtml = null;
            await InvokeAsync(StateHasChanged);
            return;
        }
        var preview = await Auth.GetAsync<AppDtos.NewsPreviewDto>($"/api/news/composer/drafts/{id}/preview");
        if (preview is null)
        {
            previewError = "Could not load the preview.";
            previewHtml = null;
        }
        else
        {
            previewHtml = preview.Html;
        }
        await InvokeAsync(StateHasChanged);
    }

    /// Takes over what was typed just now and is not reported yet. True when there was something.
    private async Task<bool> PullBodyAsync()
    {
        // While the post is still on its way, the empty editor is not an answer.
        if (rte?.Holds(body) != true) return false;
        var html = await rte.GetHtmlAsync();
        if (html == body) return false;
        body = html;
        plainBody = null;
        return true;
    }

    /// Flushes the editor and saves. Returns false when the draft is not in a state that could be
    /// promoted/previewed safely: a conflict, a failed save, or an edit that arrived mid-save.
    private async Task<bool> FlushAndSaveAsync()
    {
        try
        {
            if (await PullBodyAsync())
            {
                dirty = true;
                editSeq++;
                saveState = NewsSaveState.Dirty;
            }
        }
        catch { return false; }
        if (conflict) return false;
        if (draftId is null) return true;
        if (!dirty && saveState is NewsSaveState.Saved or NewsSaveState.Idle) return true;
        await SaveAsync();
        return !conflict && !dirty && saveState != NewsSaveState.Failed;
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // Publish / update / schedule (real endpoint — no fake success)
    // ─────────────────────────────────────────────────────────────────────────────

    private string PublishLabel => scheduleOn ? "Schedule" : IsRevision && postStatus == "published" ? "Update published" : "Publish post";

    private async Task PublishAsync()
    {
        if (draftId is not { } id || PublishBusy || conflict || !BodyReady) return;

        // Take the lock BEFORE any await: the form freezes now, so the snapshot the promote call
        // reads cannot drift and a double-click cannot start a second publish.
        PublishBusy = true;
        try
        {
            // Every attachment and inline media upload must have resolved before promoting, or the
            // published post would reference ids the snapshot dropped.
            if (!await WaitForUploadsAsync())
            {
                Toasts.Show("Still uploading — try again once the uploads finish.", ToastKind.Warning);
                return;
            }

            // Flush the editor and land one last save so the promoted version is exactly what is on
            // screen. If that save did not settle cleanly, publishing would push the OLDER server
            // snapshot — so refuse instead.
            if (!await FlushAndSaveAsync())
            {
                Toasts.Show(saveState == NewsSaveState.Conflict
                    ? "Resolve the conflict before publishing."
                    : "Could not save your latest changes. Publishing now would send an older version.",
                    ToastKind.Error);
                return;
            }
            if (!await WaitForUploadsAsync())
            {
                Toasts.Show("Still uploading — try again once the uploads finish.", ToastKind.Warning);
                return;
            }

            var err = Validate();
            if (err is not null) { Toasts.Show(err, ToastKind.Warning); return; }

            var mode = scheduleOn ? "schedule" : "publish";
            var promoteVersion = baseVersion;
            var promoteContentVersion = baseContentVersion;
            var req = new AppDtos.PromoteNewsDraftRequest(promoteVersion, promoteContentVersion, ackAgain, mode);
            var res = await Auth.SendAsync(HttpMethod.Post, $"/api/news/composer/drafts/{id}/publish", req);

            var result = await SafeReadAsync<AppDtos.NewsPostResultDto>(res);
            if (res.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                EnterConflict(result?.Error);
                return;
            }
            if (!(result is { Success: true }))
            {
                Toasts.Show(PublishError(result?.Error), ToastKind.Error);
                return;
            }

            dirty = false;
            // PublishBusy is still set here, so the leave guard would block this redirect and the
            // author would stay on the composer of a post that is already live: approve it once.
            navigationApproved = true;
            if (mode == "schedule")
            {
                // A schedule is a freeze: the live post is untouched (and News is null). The worker
                // applies it when due, so leave the composer and list the frozen draft instead.
                Toasts.Show($"Scheduled for {publishAt:dd MMM yyyy HH:mm}. It publishes automatically when due.", ToastKind.Success);
                Nav.NavigateTo("/news/drafts");
            }
            else if (result.News is not null)
            {
                Toasts.Show(IsRevision ? "Published post updated." : "Post published.", ToastKind.Success);
                Nav.NavigateTo($"/news/{result.News.Id}");
            }
            else
            {
                Nav.NavigateTo("/news/drafts");
            }
        }
        catch (Exception ex)
        {
            Toasts.Show("Publish failed: " + ex.Message, ToastKind.Error);
        }
        finally
        {
            PublishBusy = false;
            await InvokeAsync(StateHasChanged);
        }
    }

    private string? Validate()
    {
        if (string.IsNullOrWhiteSpace(title)) return "A post needs a title before it can be published.";
        // A body of media only (an image or video with no caption) is still a body.
        if (string.IsNullOrWhiteSpace(Strip(body)) && !BodyMediaIds().Any()) return "The post body is empty.";
        return null;
    }

    private static string Strip(string? html) =>
        System.Text.RegularExpressions.Regex.Replace(html ?? "", "<[^>]*>", " ").Replace("&nbsp;", " ").Trim();

    private static string PublishError(string? code) => code switch
    {
        "title_required" => "A post needs a title before it can be published.",
        "body_required" => "The post body is empty.",
        "title_too_long" => "The title is too long.",
        "body_too_long" => "The body is too long.",
        "schedule_requires_future_time" => "Choose a publish time in the future.",
        "invalid_target_kind" or "invalid_target_value" => "One of the audience entries is not valid.",
        "invalid_media" or "media_ref_mismatch" => "One of the images or videos is not valid for this post.",
        "invalid_attachment" => "One of the attachments is not valid for this post.",
        "forbidden" => "Only HR and Admin can publish news and memos.",
        "not_found" => "This draft no longer exists.",
        _ => "Could not publish the post."
    };

    private static string DraftError(string? code) => code switch
    {
        "forbidden" => "You do not have permission to edit this post.",
        "not_found" or "not_active" => "This draft is no longer available.",
        "invalid_media" => "One of the media items is not valid for this draft.",
        "invalid_attachment" => "One of the attachments is not valid for this draft.",
        "media_ref_mismatch" => "The body references media the draft does not own.",
        "body_too_long" => "The body is too long to save.",
        "title_too_long" => "The title is too long.",
        _ => "Could not save the draft."
    };

    private static async Task<T?> SafeReadAsync<T>(HttpResponseMessage res) where T : class
    {
        try { return await res.Content.ReadFromJsonAsync<T>(); } catch { return null; }
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // Status pill
    // ─────────────────────────────────────────────────────────────────────────────

    private string StatusClass => saveState switch
    {
        NewsSaveState.Saving => "saving",
        NewsSaveState.Saved => "saved",
        NewsSaveState.Dirty => "dirty",
        NewsSaveState.Failed => "failed",
        NewsSaveState.Conflict => "conflict",
        _ => ""
    };

    private string StatusIcon => saveState switch
    {
        NewsSaveState.Saving => "loader-circle",
        NewsSaveState.Saved => "circle-check",
        NewsSaveState.Dirty => "circle-dot",
        NewsSaveState.Failed => "cloud-off",
        NewsSaveState.Conflict => "triangle-alert",
        _ => "cloud"
    };

    private string StatusText => saveState switch
    {
        NewsSaveState.Saving => "Saving…",
        NewsSaveState.Saved => lastSavedAt is { } t
            ? (IsRevision && postStatus == "published" ? $"Live post updated {t:HH:mm}" : $"Draft saved {t:HH:mm}")
            : "Saved",
        NewsSaveState.Dirty => "Unsaved changes",
        NewsSaveState.Failed => saveError ?? "Autosave failed",
        NewsSaveState.Conflict => "Not saved — conflict",
        _ => loading ? "Loading…" : "Autosave on"
    };

    // ─────────────────────────────────────────────────────────────────────────────
    // Dispose
    // ─────────────────────────────────────────────────────────────────────────────

    public void Dispose()
    {
        Phone.Changed -= PhoneChanged;
        if (disposed) return;
        disposed = true;
        try { debounce?.Dispose(); } catch { }
        try { lifetimeCts?.Cancel(); } catch { }
        try { lifetimeCts?.Dispose(); } catch { }
        try { if (guardModule is not null) _ = guardModule.InvokeVoidAsync("remove"); } catch { }
        try { if (guardModule is not null) _ = guardModule.DisposeAsync(); } catch { }
        try { selfRef?.Dispose(); } catch { }
    }
}
