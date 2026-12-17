// News composer: cover image and inline media uploads.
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
    // Cover
    // ─────────────────────────────────────────────────────────────────────────────

    private string? CoverUrl
    {
        get
        {
            if (coverMode == "none") return null;
            if (coverMode == "manual" && coverMediaId is { } manual && mediaUrls.TryGetValue(manual, out var u)) return u;
            foreach (var mid in BodyMediaIds("image"))
                if (mediaUrls.TryGetValue(mid, out var url)) return url;
            return null;
        }
    }

    private string CoverNoteText => coverMode switch
    {
        "manual" => "Custom cover image. The body image is ignored.",
        "none" => "No cover — this post shows as a text card in the feed.",
        _ => "Cover follows the first image in the body."
    };

    private IEnumerable<Guid> BodyMediaIds(string? kind = null)
    {
        var html = body ?? "";
        var pattern = kind is null
            ? "data-news-media=\"([0-9a-fA-F-]{36})\""
            : $"data-news-media=\"([0-9a-fA-F-]{{36}})\"[^>]*data-news-kind=\"{kind}\"|data-news-kind=\"{kind}\"[^>]*data-news-media=\"([0-9a-fA-F-]{{36}})\"";
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(html, pattern))
        {
            var raw = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            if (Guid.TryParse(raw, out var g)) yield return g;
        }
    }

    private void RemoveCover()
    {
        coverMode = "none";
        coverMediaId = null;
        _ = MarkDirty();
        Toasts.Show("Cover removed. The post will show as a text card.", ToastKind.Info);
    }

    private void UseAutoCover()
    {
        coverMode = "auto";
        coverMediaId = null;
        _ = MarkDirty();
    }

    private async Task OnCoverPick(InputFileChangeEventArgs e)
    {
        if (e.File is not { } file) return;
        // Guard on Size BEFORE OpenReadStream: a stream opened with a max throws once the file
        // exceeds it, and that throw would surface as a raw exception instead of a message.
        if (file.Size > MaxInlineImageBytes)
        {
            Toasts.Show($"{file.Name} is larger than the 5 MB image limit.", ToastKind.Warning);
            return;
        }
        if (draftId is not { } id) return;
        using var ms = new MemoryStream();
        await using (var src = file.OpenReadStream(MaxInlineImageBytes, lifetimeCts?.Token ?? default))
            await src.CopyToAsync(ms, lifetimeCts?.Token ?? default);
        await UploadCoverBytesAsync(id, file.Name, file.ContentType, ms.ToArray());
    }

    private async Task UploadCoverBytesAsync(Guid id, string name, string? contentType, byte[] data)
    {
        if (!ImageExts.Contains(Path.GetExtension(name.ToLowerInvariant())))
        {
            Toasts.Show("Only PNG, JPEG, GIF or WebP images can be a cover.", ToastKind.Warning);
            return;
        }
        if (data.LongLength > MaxInlineImageBytes)
        {
            Toasts.Show($"{name} is larger than the 5 MB image limit.", ToastKind.Warning);
            return;
        }

        coverUploading = true;
        try
        {
            var dto = await PostMediaAsync(id, name, contentType, data, "image");
            if (dto is null) return;
            coverMediaId = dto.MediaId;
            coverMode = "manual";
            _ = MarkDirty();
            Toasts.Show($"Cover set: {name}", ToastKind.Success);
        }
        finally
        {
            coverUploading = false;
            await JS.InvokeVoidAsync("ipop.icons");
        }
    }

    private void SyncMediaFromBody()
    {
        var ids = new HashSet<Guid>(BodyMediaIds());
        foreach (var gone in mediaRefs.Keys.Where(k => !ids.Contains(k) && k != coverMediaId).ToList())
        {
            mediaRefs.Remove(gone);
            mediaUrls.Remove(gone);
        }
        _ = ResolveMissingAsync(ids);
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // Uploads
    // ─────────────────────────────────────────────────────────────────────────────

    /// Multipart POST of one file's bytes to the composer media endpoint.
    private async Task<AppDtos.NewsComposerMediaDto?> PostMediaAsync(Guid id, string fileName, string? contentType, byte[] data, string kind)
    {
        uploadsInFlight++;
        try
        {
            using var content = new MultipartFormDataContent();
            var bc = new ByteArrayContent(data);
            bc.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(
                string.IsNullOrEmpty(contentType) ? "application/octet-stream" : contentType);
            content.Add(bc, "file", fileName);

            var res = await Auth.SendMultipartAsync($"/api/news/composer/drafts/{id}/media?kind={kind}", content);
            if (!res.IsSuccessStatusCode)
            {
                Toasts.Show(MediaError(res.StatusCode, fileName), ToastKind.Error);
                return null;
            }
            var dto = await SafeReadAsync<AppDtos.NewsComposerMediaDto>(res);
            if (dto is null || dto.MediaId == Guid.Empty)
            {
                Toasts.Show($"The server did not confirm the upload of {fileName}.", ToastKind.Error);
                return null;
            }
            TrackMedia(dto);
            return dto;
        }
        finally
        {
            uploadsInFlight--;
        }
    }

    private void TrackMedia(AppDtos.NewsComposerMediaDto dto)
    {
        if (!string.IsNullOrEmpty(dto.StreamUrl)) mediaUrls[dto.MediaId] = dto.StreamUrl!;
        mediaRefs[dto.MediaId] = new NewsComposerMediaRef(dto.MediaId, dto.Kind, dto.StreamUrl, dto.FileName, dto.Size);
    }

    /// Absolute URL the editor's XHR posts one file to. The kind is in the query string because the
/// media endpoint reads it from there. Relative to the API origin, not the page origin.
    private string? MediaUploadUrl(string kind)
        => draftId is { } id ? $"{Http.BaseAddress}api/news/composer/drafts/{id}/media?kind={kind}" : null;

    /// The editor finished an upload itself (its XHR path). Record the id/URL and mark the draft
    /// dirty so the ref is autosaved. No bytes ever cross into C# on this path.
    private Task OnMediaUploaded(NewsRichEditor.NewsMediaRef media)
    {
        if (media is null || media.MediaId == Guid.Empty) return Task.CompletedTask;
        if (!string.IsNullOrEmpty(media.Url)) mediaUrls[media.MediaId] = media.Url!;
        mediaRefs[media.MediaId] = new NewsComposerMediaRef(media.MediaId, media.Kind, media.Url, media.Name, 0);
        _ = MarkDirty();
        return Task.CompletedTask;
    }

    /// The editor's XHR reports each inline upload's progress. Held so save/publish can wait for it
/// (a save mid-upload would drop the media ref the editor is about to insert).
    private readonly HashSet<string> rteUploadsInFlight = [];

    private Task OnRteUploadProgress(NewsRichEditor.NewsUploadProgress p)
    {
        if (p is null) return Task.CompletedTask;
        var key = p.Kind + ":" + p.Name;
        if (p.State == "uploading") rteUploadsInFlight.Add(key);
        else rteUploadsInFlight.Remove(key);
        return Task.CompletedTask;
    }

    private void OnRteNotice(string message)
    {
        if (!string.IsNullOrWhiteSpace(message)) Toasts.Show(message, ToastKind.Warning);
    }

    private static string MediaError(System.Net.HttpStatusCode status, string name) => status switch
    {
        System.Net.HttpStatusCode.RequestEntityTooLarge => $"{name}: the file is too large for this post.",
        System.Net.HttpStatusCode.Conflict => $"{name}: only one video per post is allowed, or storage is unavailable.",
        System.Net.HttpStatusCode.Forbidden => "You cannot attach media to this post.",
        System.Net.HttpStatusCode.UnprocessableEntity => $"{name}: that file type isn't allowed.",
        System.Net.HttpStatusCode.NotFound => "This draft no longer exists.",
        _ => $"Could not upload {name}."
    };

    private async Task ResolveMissingAsync(IEnumerable<Guid> ids)
    {
        if (draftId is not { } id) return;
        var missing = ids.Where(i => !mediaUrls.ContainsKey(i)).ToList();
        if (missing.Count == 0) return;
        var list = await Auth.GetAsync<List<AppDtos.NewsComposerMediaDto>>($"/api/news/composer/drafts/{id}/media");
        if (list is null) return;
        foreach (var m in list) TrackMedia(m);
        if (rte is not null) await rte.SetMediaAsync(mediaUrls);
        await InvokeAsync(StateHasChanged);
    }
}
