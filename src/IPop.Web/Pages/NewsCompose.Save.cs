// News composer: regular attachments, autosave and leaving the page.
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
    // Regular attachments
    // ─────────────────────────────────────────────────────────────────────────────

    private string AttachmentFoot
    {
        get
        {
            var ready = attachments.Where(a => a.IsReady).ToList();
            return ready.Count == 0
                ? $"No files yet · up to {MaxFiles} files"
                : $"{ready.Count} of {MaxFiles} files · {NewsUiHelper.FileSize(ready.Sum(a => a.Size))}";
        }
    }

    private async Task OnFilesPicked(InputFileChangeEventArgs e)
    {
        if (draftId is not { } id) { Toasts.Show("The draft is not ready yet.", ToastKind.Error); return; }
        var rows = new List<DroppedFile>();
        foreach (var file in e.GetMultipleFiles(MaxFiles))
        {
            if (file.Size > MaxFileBytes)
            {
                Toasts.Show($"{file.Name} is larger than the 25 MB attachment limit.", ToastKind.Warning);
                continue;
            }
            using var ms = new MemoryStream();
            await using (var src = file.OpenReadStream(MaxFileBytes, lifetimeCts?.Token ?? default))
                await src.CopyToAsync(ms, lifetimeCts?.Token ?? default);
            rows.Add(new DroppedFile(file.Name,
                string.IsNullOrEmpty(file.ContentType) ? "application/octet-stream" : file.ContentType, ms.ToArray()));
        }
        await AddFileBytesAsync(id, rows);
    }

    private async Task AddFileBytesAsync(Guid id, IReadOnlyList<DroppedFile> files)
    {
        var changed = false;
        foreach (var file in files)
        {
            if (attachments.Count(a => a.IsReady) >= MaxFiles)
            {
                Toasts.Show($"{file.Name}: up to {MaxFiles} attachments per post.", ToastKind.Warning);
                continue;
            }
            if (file.Data.LongLength > MaxFileBytes)
            {
                Toasts.Show($"{file.Name} is larger than the 25 MB attachment limit.", ToastKind.Warning);
                continue;
            }
            var row = new NewsComposerAttachment(null, file.Name, file.ContentType, file.Data.LongLength, 0);
            attachments.Add(row);
            StateHasChanged();
            try
            {
                using var content = new MultipartFormDataContent();
                var bc = new ByteArrayContent(file.Data);
                bc.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(row.ContentType);
                content.Add(bc, "file", file.Name);
                var url = Id is { } pid ? $"/api/news/attachments?postId={pid}" : "/api/news/attachments";
                var res = await Auth.SendMultipartAsync(url, content);
                var index = attachments.IndexOf(row);
                if (index < 0) continue;
                if (!res.IsSuccessStatusCode)
                    attachments[index] = row with { Error = AttachmentError(res.StatusCode) };
                else if (await SafeReadAsync<NewsAttachmentDto>(res) is { } dto)
                    attachments[index] = new NewsComposerAttachment(dto.Id, dto.FileName, dto.ContentType, dto.Size);
            }
            catch (Exception ex)
            {
                var index = attachments.IndexOf(row);
                if (index >= 0) attachments[index] = row with { Error = ex.Message };
            }
            changed = true;
            StateHasChanged();
            await JS.InvokeVoidAsync("ipop.icons");
        }
        if (changed) await MarkDirty();
    }

    private static string AttachmentError(System.Net.HttpStatusCode status) => status switch
    {
        System.Net.HttpStatusCode.UnprocessableEntity => "This file type isn't allowed.",
        System.Net.HttpStatusCode.Forbidden => "Only the post's author, HR or Admin can attach files.",
        System.Net.HttpStatusCode.BadGateway => "File storage is unavailable right now.",
        _ => "Upload failed."
    };

    private static string AttIcon(string name) => NewsUiHelper.FileIcon(name);

    // ─────────────────────────────────────────────────────────────────────────────
    // Autosave
    // ─────────────────────────────────────────────────────────────────────────────

    private AppDtos.NewsDraftSnapshotDto BuildSnapshot()
    {
        var refs = new List<AppDtos.NewsDraftMediaRefDto>();
        var order = 0;
        foreach (var id in BodyMediaIds()) refs.Add(new AppDtos.NewsDraftMediaRefDto(id, "inline", order++));
        foreach (var kv in mediaRefs)
            if (refs.All(r => r.MediaId != kv.Key))
                refs.Add(new AppDtos.NewsDraftMediaRefDto(kv.Key, "inline", order++));

        return new AppDtos.NewsDraftSnapshotDto(
            Type: string.IsNullOrEmpty(formType) ? "news" : formType,
            Title: title,
            Body: plainBody ?? body,
            BodyFormat: plainBody is null ? "html" : "plain",
            RequiresAcknowledgement: formRequiresAck,
            AckDueAt: formRequiresAck ? formAckDueAt?.ToUniversalTime() : null,
            IsPinned: pinOn,
            PublishAt: scheduleOn ? publishAt?.ToUniversalTime() : null,
            CoverMediaId: coverMode == "manual" ? coverMediaId : null,
            CoverMode: coverMode,
            Targets: formTargets.ToList(),
            AttachmentIds: attachments.Where(a => a.IsReady).Select(a => a.Id!.Value).ToList(),
            Media: refs);
    }

    /// Debounced, serialized, generation-checked autosave. A response may only clear `dirty` when no
    /// newer edit happened while it was in flight — an edit made mid-save is never marked saved.
    private async Task SaveAsync()
    {
        if (disposed || conflict || loading || draftId is not { } id) return;
        await saveGate.WaitAsync();
        try
        {
            if (disposed || conflict || !dirty) return;
            // Never snapshot while an upload is still resolving: an id that lands after this save
            // would be dropped from the refs and the next save would then hit media_ref_mismatch.
            if (attachments.Any(a => !a.IsReady && a.Error is null) || uploadsInFlight > 0 || rteUploadsInFlight.Count > 0) return;
            var gen = editSeq;
            var conflictsBefore = generation;
            inflight = true;
            saveState = NewsSaveState.Saving;
            saveError = null;
            await InvokeAsync(StateHasChanged);

            var req = new AppDtos.SaveNewsDraftRequest(baseVersion, BuildSnapshot(), baseContentVersion);
            var res = await Auth.SendAsync(HttpMethod.Put, $"/api/news/composer/drafts/{id}", req);
            var result = await SafeReadAsync<AppDtos.NewsDraftResultDto>(res);

            if (res.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                EnterConflict(result?.Error);
            }
            else if (result is { Success: true, Draft: not null })
            {
                baseVersion = result.Draft.Version;
                baseContentVersion = result.Draft.BaseContentVersion;
                if (gen == editSeq && conflictsBefore == generation) { dirty = false; saveState = NewsSaveState.Saved; lastSavedAt = DateTime.Now; }
                else saveState = NewsSaveState.Dirty;
            }
            else
            {
                saveError = DraftError(result?.Error);
                saveState = NewsSaveState.Failed;
            }
        }
        catch (Exception ex)
        {
            saveError = ex.Message;
            saveState = NewsSaveState.Failed;
        }
        finally
        {
            inflight = false;
            saveGate.Release();
            await InvokeAsync(StateHasChanged);
            // The debounce may have fired while this save was queued, or while an upload blocked it.
            // Re-arm whenever work is still pending so a save is never silently dropped.
            if (!disposed && !conflict && dirty) RestartDebounce();
        }
    }

    /// Waits until every attachment and media upload has resolved, so a save/publish never snapshots
    /// a body whose media ids are still in flight (that would drop refs and hit media_ref_mismatch).
    private async Task<bool> WaitForUploadsAsync(int timeoutMs = 180000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!disposed && (uploadsInFlight > 0 || attachments.Any(a => !a.IsReady && a.Error is null) || rteUploadsInFlight.Count > 0))
        {
            if (Environment.TickCount64 > deadline) return false;
            await Task.Delay(150, lifetimeCts?.Token ?? default);
        }
        return !disposed;
    }

    private void EnterConflict(string? code)
    {
        if (disposed) return;   // the author is on another post by now: its page must not show this warning
        conflict = true;
        conflictCopy = code == "version_conflict";
        saveState = NewsSaveState.Conflict;
        Toasts.Show("Autosave stopped: this draft changed elsewhere. Reload or copy your work — nothing was overwritten.", ToastKind.Error);
    }

    /// Internal navigation away from dirty/in-flight/failed work: ask via ConfirmService first.
    /// A one-shot approval flag lets the approved navigation pass without re-entering this guard.
    private async Task OnBeforeInternalNavigation(LocationChangingContext ctx)
    {
        if (disposed) return;
        if (navigationApproved) { navigationApproved = false; return; }
        // Freeze navigation while a publish is in flight: leaving mid-promote would drop the result
        // (and the toast) and could navigate away from a post that just went live.
        if (PublishBusy) { ctx.PreventNavigation(); return; }
        if (!dirty && !inflight && saveState != NewsSaveState.Failed) return;
        ctx.PreventNavigation();
        var ok = await Confirm.AskAsync("Leave without saving?",
            dirty || inflight
                ? "Your latest changes are still saving or unsaved. Leaving now keeps the last saved version only."
                : "The last autosave failed. Leaving now keeps the last saved version only.",
            "Leave", danger: true);
        if (!ok) return;
        dirty = false;
        editSeq++;
        generation++;              // invalidate any in-flight save so its result cannot clear the flag
        navigationApproved = true;
        Nav.NavigateTo(ctx.TargetLocation);
    }

    /// The browser tab-close guard asks this before letting the page unload. A conflict counts as
    /// unsaved work: the newer version must not be lost silently by closing the tab. A publish in
    /// flight likewise blocks the unload (its result is still coming).
    public bool HasUnsavedChanges() => !disposed && (dirty || inflight || conflict || PublishBusy);

    private async Task BackAsync()
    {
        if (PublishBusy) { Toasts.Show("Finishing the publish — one moment.", ToastKind.Info); return; }
        if ((dirty || inflight || conflict))
        {
            var ok = await Confirm.AskAsync("Leave without saving?", "Your latest changes are still saving or unsaved.", "Leave", danger: true);
            if (!ok) return;
            dirty = false;
            editSeq++;
            generation++;
        }
        navigationApproved = true;
        Nav.NavigateTo("/news");
    }

    private async Task ReloadAfterConflictAsync()
    {
        conflict = false;
        dirty = false;
        generation++;
        if (draftId is { } id) await ResumeDraftAsync(id);
        else await LoadAsync();
        if (loadError is null)
        {
            SetClean();
            Toasts.Show("Reloaded the newer version.", ToastKind.Info);
        }
        StateHasChanged();
    }

    private async Task CopyConflictAsync()
    {
        await PullBodyAsync();
        var text = title + "\n\n" + body;
        try
        {
            await JS.InvokeVoidAsync("navigator.clipboard.writeText", text);
            Toasts.Show("Copied your title and body to the clipboard.", ToastKind.Success);
        }
        catch
        {
            Toasts.Show("Could not copy automatically — select and copy your text manually.", ToastKind.Warning);
        }
    }
}
