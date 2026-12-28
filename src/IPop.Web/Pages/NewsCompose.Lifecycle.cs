// News composer: lifecycle, loading the draft and the edit handlers that mark it dirty.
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
    // Lifecycle
    // ─────────────────────────────────────────────────────────────────────────────

    protected override async Task OnInitializedAsync()
    {
        Phone.Changed += PhoneChanged;
        lifetimeCts = new CancellationTokenSource();
        try { await JS.InvokeVoidAsync("ipop.newsEditor.ensureStyle"); } catch { }
        await LoadAsync();
    }

    /// NavigationLock handles in-app navigation; the module below covers closing/reloading the tab
    /// and the drag-and-drop / keyboard file pickers (Blazor's DragEventArgs carries file names only).
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        try
        {
            guardModule ??= await JS.InvokeAsync<IJSObjectReference>("import", "./js/news-compose.js?v=20261004-micro");
            if (firstRender) await guardModule.InvokeVoidAsync("install");
            await guardModule.InvokeVoidAsync("setDirty", HasUnsavedChanges());
            if (!dropsInstalled && !loading)
            {
                dropsInstalled = true;
                selfRef ??= DotNetObjectReference.Create(this);
                await guardModule.InvokeVoidAsync("installDrop", selfRef, "nc-cover-drop", false, "image/png,image/jpeg,image/gif,image/webp");
                await guardModule.InvokeVoidAsync("installDrop", selfRef, "nc-file-drop", true, AttachAccept);
            }
        }
        catch { /* bfcache / disposed runtime — the guard is best-effort */ }
        await JS.InvokeVoidAsync("ipop.icons");
    }

    // ── Files handed over by JS (drag/drop and the keyboard picker) ──────────────

    [JSInvokable]
    public async Task OnDroppedCover(List<DroppedFile> files)
    {
        if (files is not { Count: > 0 } || draftId is not { } id) return;
        var f = files[0];
        if (f?.Data is null) return;
        await UploadCoverBytesAsync(id, f.Name, f.ContentType, f.Data);
    }

    [JSInvokable]
    public async Task OnDroppedFile(List<DroppedFile> files)
    {
        if (files is null || files.Count == 0 || draftId is not { } id) return;
        await AddFileBytesAsync(id, files);
    }

    /// The keyboard path on the drop zone: "choose files" without an InputFile ref.
    [JSInvokable]
    public async Task OnPickFiles()
    {
        if (guardModule is not null) await guardModule.InvokeVoidAsync("pickFiles", selfRef, AttachAccept);
    }

    private async Task LoadAsync()
    {
        loading = true;
        loadError = null;
        try
        {
            canManage = (await Auth.GetAsync<NewsCountsDto>("/api/news/counts"))?.CanManage ?? false;

            var query = System.Web.HttpUtility.ParseQueryString(Nav.ToAbsoluteUri(Nav.Uri).Query);
            var cat = query["category"];
            if (!string.IsNullOrEmpty(cat)) formType = cat!;

            if (Guid.TryParse(query["draft"], out var resumeId))
            {
                await ResumeDraftAsync(resumeId);
            }
            else if (Id is { } postId)
            {
                var list = await Auth.GetAsync<AppDtos.NewsDraftListDto>("/api/news/composer/drafts");
                var existing = list?.Items.FirstOrDefault(i => i.PostId == postId);
                if (existing is not null) await ResumeDraftAsync(existing.Id);
                else await CreateDraftAsync(postId);
            }
            else
            {
                await CreateDraftAsync(null);
            }
            if (loadError is null)
            {
                SetClean();
                // Resolve display URLs for media the body already references (a resumed draft or a
                // revision seeded from the live post): the body stores ids, never URLs.
                _ = ResolveMissingAsync(BodyMediaIds().ToList());
        _ = ResolveMissingAsync(mediaRefs.Keys.ToList());
            }
        }
        catch (Exception ex)
        {
            loadError = ex.Message;
        }
        finally
        {
            loading = false;
        }
    }

    private async Task CreateDraftAsync(Guid? postId)
    {
        var res = await Auth.SendAsync(HttpMethod.Post, "/api/news/composer/drafts", new AppDtos.CreateNewsDraftRequest(postId));
        var result = await SafeReadAsync<AppDtos.NewsDraftResultDto>(res);
        if (result is not { Success: true, Draft: not null }) { loadError = DraftError(result?.Error); return; }
        ApplyDraft(result.Draft);
        if (result.Draft.PostId is { } pid) await LoadPostContextAsync(pid);
    }

    private async Task ResumeDraftAsync(Guid resumeId)
    {
        var res = await Auth.SendAsync(HttpMethod.Get, $"/api/news/composer/drafts/{resumeId}");
        var result = await SafeReadAsync<AppDtos.NewsDraftResultDto>(res);
        if (result is not { Success: true, Draft: not null }) { loadError = DraftError(result?.Error); return; }
        if (Id is { } postId && result.Draft.PostId != postId) { loadError = "That draft belongs to a different post."; return; }
        ApplyDraft(result.Draft);
        if (result.Draft.PostId is { } pid) await LoadPostContextAsync(pid);
    }

    private async Task LoadPostContextAsync(Guid postId)
    {
        var d = await Auth.GetAsync<NewsDetailDto>($"/api/news/{postId}");
        postStatus = d?.Status;
        foreach (var file in d?.Attachments ?? [])
        {
            var i = attachments.FindIndex(a => a.Id == file.Id);
            if (i >= 0) attachments[i] = new NewsComposerAttachment(file.Id, file.FileName, file.ContentType, file.Size);
        }
        if (d?.AckCount is > 0)
            ackAgainHint = $"Clears the {(d.AckCount == 1 ? "existing acknowledgement" : $"{d.AckCount} existing acknowledgements")} and asks everyone to confirm the updated post.";
    }

    private void ApplyDraft(AppDtos.NewsDraftDto d)
    {
        draftId = d.Id;
        baseVersion = d.Version;
        baseContentVersion = d.BaseContentVersion;

        var s = d.Snapshot;
        title = s.Title ?? "";
        var plain = !string.Equals(s.BodyFormat, "html", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(s.Body);
        plainBody = plain ? s.Body : null;
        body = plain ? PlainToHtml(s.Body!) : s.Body ?? "";
        if (!string.IsNullOrEmpty(s.Type)) formType = s.Type!;
        formRequiresAck = s.RequiresAcknowledgement;
        formAckDueAt = s.AckDueAt?.ToLocalTime();
        pinOn = s.IsPinned;
        scheduleOn = s.PublishAt is not null;
        publishAt = s.PublishAt?.ToLocalTime();
        coverMode = string.IsNullOrEmpty(s.CoverMode) ? "auto" : s.CoverMode;
        coverMediaId = s.CoverMediaId;
        attachments.Clear();
        // The snapshot has ids only: LoadPostContextAsync adds the names of the files the post already has.
        foreach (var a in s.AttachmentIds ?? []) attachments.Add(new NewsComposerAttachment(a, "Attachment", "application/octet-stream", 0));
        formTargets.Clear();
        formTargets.AddRange(s.Targets ?? []);
    }

    /// The editor edits html: escape the text and keep the lines and spaces the reader shows.
    private static string PlainToHtml(string text) => "<p>" + System.Net.WebUtility.HtmlEncode(text)
        .Replace("\r\n", "\n").Replace("\n", "<br>").Replace("  ", " &nbsp;") + "</p>";

    private void SetClean()
    {
        dirty = false;
        saveState = NewsSaveState.Saved;
        lastSavedAt = DateTime.Now;
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // Edit handlers → dirty + debounce
    // ─────────────────────────────────────────────────────────────────────────────

    private Task MarkDirty()
    {
        // While a publish is in flight the promoted snapshot must not drift: controls are disabled,
        // and any stray change event is ignored rather than queued behind the promote call.
        if (disposed || conflict || PublishBusy) return Task.CompletedTask;
        dirty = true;
        editSeq++;
        saveState = NewsSaveState.Dirty;
        RestartDebounce();
        return Task.CompletedTask;
    }

    private void RestartDebounce()
    {
        debounce?.Dispose();
        debounce = new System.Threading.Timer(_ => _ = InvokeAsync(SaveAsync), null, 1500, Timeout.Infinite);
    }

    private async Task AfterTitle()
    {
        try { await JS.InvokeVoidAsync("ipop.measure", titleRef); } catch { }
        await MarkDirty();
    }

    /// Clearing acknowledgements is destructive and the checkbox sits next to a Publish button, so a
    /// deliberate confirm stands between the toggle and the reset.
    private async Task OnAckAgainChanged()
    {
        if (!ackAgain)
        {
            _ = MarkDirty();
            return;
        }
        var ok = await Confirm.AskAsync(
            "Request acknowledgement again?",
            "This clears every existing acknowledgement on the published post and asks the audience to confirm the updated version. It cannot be undone.",
            "Yes, request again");
        if (!ok) ackAgain = false;
        _ = MarkDirty();
    }

    private void AfterCategory()
    {
        RefreshPreviewIfOpen();
        _ = MarkDirty();
    }

    private void AfterSchedule()
    {
        if (scheduleOn && publishAt is null) publishAt = DateTime.Today.AddDays(1).AddHours(9);
        _ = MarkDirty();
    }

    private void OnBodyChanged(string html)
    {
        body = html ?? "";
        plainBody = null;
        SyncMediaFromBody();
        RefreshPreviewIfOpen();
        _ = MarkDirty();
    }
}
