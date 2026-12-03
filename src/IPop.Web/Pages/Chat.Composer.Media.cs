using System.Globalization;
using System.Net.Http.Json;
using IPop.Application.Chat;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

public partial class Chat
{
    private bool composerOverlayOpen;
    private int overlaySelectedIndex;
    private ElementReference overlayCaptionRef;
    private ElementReference? lastUploadInputEl;

    private ElementReference EffectiveComposerRef =>
        composerOverlayOpen && overlayCaptionRef.Context is not null ? overlayCaptionRef : composerRef;

    private sealed class ExtractedFileMeta
    {
        public int Index { get; set; }
        public string? Kind { get; set; }
        public int? Width { get; set; }
        public int? Height { get; set; }
        public double? DurationSeconds { get; set; }
        public string? PosterBase64 { get; set; }
        public string? PosterUrl { get; set; }
        public string? LocalPreviewUrl { get; set; }
    }

    private const long MaxUploadBytes = ChatUploadPolicy.MaxBytes;
    private int uploadingFiles;
    private CancellationTokenSource? composerUploadCts;
    private IReadOnlyList<IBrowserFile>? failedUpload;

    private void CancelComposerUpload()
    {
        composerUploadCts?.Cancel();
        composerUploadCts = null;
        uploading = false;
        uploadingFiles = 0;
    }

    private async Task TriggerFileUpload()
    {
        if (uploading) { uploadError = "Wait for the current upload to finish."; return; }
        if (pendingAttachments.Count >= ChatUploadPolicy.MaxFiles)
        {
            uploadError = "You can attach up to 5 files per message.";
            return;
        }
        if (fileInput?.Element is { } input)
            await JS.InvokeVoidAsync("ipop.clickFileInput", input);
    }

    private async Task OnFileSelected(InputFileChangeEventArgs e)
    {
        if (ChatSvc.ActiveRoomId is null) return;
        if (uploading) { uploadError = "Wait for the current upload to finish."; return; }
        failedUpload = null;
        lastUploadInputEl = fileInput?.Element;
        await UploadFilesAsync(e.GetMultipleFiles(e.FileCount), lastUploadInputEl);
    }

    private async Task RetryFailedUpload()
    {
        if (failedUpload is not { } files || uploading) return;
        failedUpload = null;
        uploadError = null;
        await UploadFilesAsync(files, lastUploadInputEl);
    }

    private async Task UploadFilesAsync(IReadOnlyList<IBrowserFile> selected, ElementReference? inputEl = null)
    {
        if (ChatSvc.ActiveRoomId is not { } roomId) return;
        var composerId = composerWrapRef.Id;
        var plan = ChatUploadPolicy.Plan(selected.Select(f => new ChatUploadPolicy.File(f.Name, f.Size)).ToList(), pendingAttachments.Count);
        uploadError = plan.Notice;
        if (plan.Accepted.Count == 0) return;

        var failed = false;
        var cts = composerUploadCts = new CancellationTokenSource();
        uploading = true;
        uploadingFiles = plan.Accepted.Count;
        StateHasChanged();

        Dictionary<int, ExtractedFileMeta> metaByOrigIdx = [];
        try
        {
            try
            {
                var extracted = await JS.InvokeAsync<List<ExtractedFileMeta>?>(
                    "ipopVideoGallery.extractBatchMeta", cts.Token, inputEl, plan.Accepted);
                if (extracted is not null)
                    foreach (var m in extracted) metaByOrigIdx[m.Index] = m;
            }
            catch { /* graceful fallback: upload proceeds without client poster/metadata */ }

            using var content = new MultipartFormDataContent();
            content.Add(new StringContent(roomId.ToString()), "roomId");
            var formIdx = 0;
            foreach (var i in plan.Accepted)
            {
                var file = selected[i];
                var part = new StreamContent(file.OpenReadStream(MaxUploadBytes, cts.Token));
                part.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(ChatAttachments.Mime(file.ContentType, file.Name));
                content.Add(part, "file", file.Name);

                if (metaByOrigIdx.TryGetValue(i, out var meta))
                {
                    if (meta.Width is > 0) content.Add(new StringContent(meta.Width.Value.ToString(CultureInfo.InvariantCulture)), $"width_{formIdx}");
                    if (meta.Height is > 0) content.Add(new StringContent(meta.Height.Value.ToString(CultureInfo.InvariantCulture)), $"height_{formIdx}");
                    if (meta.DurationSeconds is { } dur && double.IsFinite(dur) && dur >= 0)
                        content.Add(new StringContent(dur.ToString("R", CultureInfo.InvariantCulture)), $"duration_{formIdx}");
                    if (!string.IsNullOrEmpty(meta.PosterBase64))
                    {
                        try
                        {
                            var posterBytes = Convert.FromBase64String(meta.PosterBase64);
                            var posterPart = new ByteArrayContent(posterBytes);
                            posterPart.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
                            content.Add(posterPart, $"poster_{formIdx}", "poster.jpg");
                        }
                        catch { }
                    }
                }
                formIdx++;
            }

            using var resp = await Auth.SendMultipartAsync($"/api/chat/attachments/upload?roomId={roomId}", content, cts.Token);
            if (ChatSvc.ActiveRoomId != roomId || composerWrapRef.Id != composerId || _disposed) return;

            if (resp.IsSuccessStatusCode)
            {
                var uploaded = await resp.Content.ReadFromJsonAsync<List<AttachmentDto>>();
                if (uploaded is { Count: > 0 })
                {
                    var orderedMeta = plan.Accepted.Select(idx => metaByOrigIdx.GetValueOrDefault(idx)).ToList();
                    await AddPendingWithThumbs(uploaded, roomId, composerId, orderedMeta);
                    metaByOrigIdx.Clear(); // ownership transferred to pendingAttachments
                }
                else uploadError = "No files were uploaded. Select the files and try again.";
            }
            else
            {
                uploadError = await ReadUploadError(resp);
                failed = (int)resp.StatusCode >= 500 || resp.StatusCode is System.Net.HttpStatusCode.RequestTimeout or System.Net.HttpStatusCode.BadGateway;
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception)
        {
            if (ChatSvc.ActiveRoomId == roomId && composerWrapRef.Id == composerId && !_disposed)
            {
                uploadError = "Couldn't upload. Check your connection, then try again.";
                failed = true;
            }
        }
        finally
        {
            foreach (var leftover in metaByOrigIdx.Values)
            {
                if (!string.IsNullOrEmpty(leftover.PosterUrl)) _ = JS.InvokeVoidAsync("ipop.revokeBlob", leftover.PosterUrl);
                if (!string.IsNullOrEmpty(leftover.LocalPreviewUrl) && leftover.LocalPreviewUrl != leftover.PosterUrl)
                    _ = JS.InvokeVoidAsync("ipop.revokeBlob", leftover.LocalPreviewUrl);
            }
            if (failed && ChatSvc.ActiveRoomId == roomId && !_disposed)
                failedUpload = plan.Accepted.Select(i => selected[i]).ToList();
            if (composerUploadCts == cts)
            {
                composerUploadCts = null;
                uploading = false;
                uploadingFiles = 0;
            }
            cts.Dispose();
            if (!_disposed) StateHasChanged();
        }
    }

    private async Task AddPendingWithThumbs(
        IReadOnlyList<AttachmentDto> uploaded,
        Guid roomId,
        string? composerId,
        IReadOnlyList<ExtractedFileMeta?>? extracted = null)
    {
        for (var i = 0; i < uploaded.Count; i++)
        {
            if (ChatSvc.ActiveRoomId != roomId || composerWrapRef.Id != composerId || _disposed) return;
            var a = uploaded[i];
            var meta = extracted is not null && i < extracted.Count ? extracted[i] : null;
            var isVideo = ChatAttachments.Kind(a) == AttachmentKind.Video;
            var preview = meta?.PosterUrl;
            var localVid = isVideo ? meta?.LocalPreviewUrl : null;

            if (preview is null && (ChatAttachments.IsImage(a) || (isVideo && !string.IsNullOrEmpty(a.ThumbnailUrl))))
            {
                try
                {
                    var url = new Uri(Http.BaseAddress!, $"/api/chat/attachments/{a.Id}/thumbnail").ToString();
                    preview = await JS.InvokeAsync<string?>("ipop.authBlob", url, Auth.AccessToken);
                }
                catch { }
            }

            if (ChatSvc.ActiveRoomId != roomId || composerWrapRef.Id != composerId || _disposed)
            {
                if (preview is not null) _ = JS.InvokeVoidAsync("ipop.revokeBlob", preview);
                if (localVid is not null && localVid != preview) _ = JS.InvokeVoidAsync("ipop.revokeBlob", localVid);
                return;
            }

            pendingAttachments.Add(new PendingAttachmentItem(
                a.Id, a.FileName, a.FileSize, a.MimeType, preview,
                localVid, a.Width ?? meta?.Width, a.Height ?? meta?.Height, a.DurationSeconds ?? meta?.DurationSeconds));
        }

        if (pendingAttachments.Any(p => ChatAttachments.IsVisualMedia(p.AsDto())))
        {
            overlaySelectedIndex = Math.Max(0, pendingAttachments.Count - 1);
            composerOverlayOpen = true;
        }
        focusComposerPending = true;
    }

    private void OpenOverlayAt(int index)
    {
        if (pendingAttachments.Count == 0) return;
        overlaySelectedIndex = Math.Clamp(index, 0, pendingAttachments.Count - 1);
        composerOverlayOpen = true;
    }

    private void CloseComposerOverlay() => composerOverlayOpen = false;

    private void DiscardAllPending()
    {
        ClearPendingPreviews();
        pendingAttachments = [];
        composerOverlayOpen = false;
        overlaySelectedIndex = 0;
    }

    private void RemovePending(Guid id)
    {
        var idx = pendingAttachments.FindIndex(x => x.Id == id);
        if (idx < 0) return;
        RevokePendingBlobs(pendingAttachments[idx]);
        pendingAttachments.RemoveAt(idx);
        if (pendingAttachments.Count == 0 || !pendingAttachments.Any(p => ChatAttachments.IsVisualMedia(p.AsDto())))
            composerOverlayOpen = false;
        else if (overlaySelectedIndex >= pendingAttachments.Count)
            overlaySelectedIndex = Math.Max(0, pendingAttachments.Count - 1);
    }

    private void RevokePendingBlobs(PendingAttachmentItem p)
    {
        if (!string.IsNullOrEmpty(p.PreviewUrl))
            _ = JS.InvokeVoidAsync("ipop.revokeBlob", p.PreviewUrl);
        if (!string.IsNullOrEmpty(p.LocalVideoUrl) && p.LocalVideoUrl != p.PreviewUrl)
            _ = JS.InvokeVoidAsync("ipop.revokeBlob", p.LocalVideoUrl);
    }

    private async Task OnOverlayCaptionInput(ChangeEventArgs e)
    {
        messageText = e.Value?.ToString() ?? "";
        await OnComposerInput();
    }

    private async Task OnOverlayCaptionKeyDown(KeyboardEventArgs e)
    {
        if (e.Key is "ArrowDown" or "ArrowUp" or "Tab" && MentionListVisible)
        {
            await OnJsMentionKey(e.Key);
            return;
        }
        if (e.Key == "Enter" && !e.ShiftKey)
            await OnJsEnter();
    }

    [JSInvokable]
    public Task OnPasteUploadNotice(string message) => InvokeAsync(() =>
    {
        uploadError = message;
        StateHasChanged();
    });

    private static async Task<string> ReadUploadError(HttpResponseMessage resp)
    {
        try
        {
            var body = await resp.Content.ReadFromJsonAsync<Dictionary<string, string>>();
            if (body is not null && body.TryGetValue("code", out var code))
                return code switch
                {
                    "file_too_large" => "Files can be up to 50 MB each.",
                    "too_many_attachments" => "You can attach up to 5 files per message.",
                    "room_not_found" => "This conversation is no longer available.",
                    "file_required" => "No files were uploaded. Select the files and try again.",
                    "image_too_large" => body.TryGetValue("message", out var m) ? m : "That picture is too large. Send a smaller one.",
                    "storage_unavailable" => "The file server is not reachable right now. Try again in a moment.",
                    _ => "Couldn't upload. Select the files and try again."
                };
        }
        catch { }
        if (resp.StatusCode is System.Net.HttpStatusCode.TooManyRequests) return "Too many uploads at once. Wait a minute, then try again.";
        return resp.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized
            ? "You don't have permission to upload to this conversation."
            : "Couldn't upload. Check your connection, then select the files and try again.";
    }
}
