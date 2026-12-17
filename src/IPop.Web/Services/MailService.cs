using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace IPop.Web.Services;

/// Thin authenticated client for /api/mail/*. All calls go through AuthState.SendAsync
/// which attaches the bearer token and silently refreshes once on 401 (the shared policy).
public sealed class MailService(AuthState Auth, HttpClient http)
{
    private static string F(MailFolder f) => f switch
    {
        MailFolder.Inbox => "inbox",
        MailFolder.Sent => "sent",
        MailFolder.Draft => "draft",
        MailFolder.Starred => "starred",
        MailFolder.Archive => "archive",
        MailFolder.Trash => "trash",
        MailFolder.Scheduled => "scheduled",
        _ => "inbox",
    };

    public Task<MailPaged<MailSummary>?> GetFolderAsync(MailFolder folder, int page, int pageSize, string? q = null, bool? starredOnly = null, bool? unreadOnly = null, string? label = null,
        DateTime? dateFrom = null, DateTime? dateTo = null, bool? hasAttachment = null, string? after = null, CancellationToken ct = default, string? tag = null)
    {
        var url = $"/api/mail/folders/{F(folder)}?page={page}&pageSize={pageSize}";
        if (!string.IsNullOrWhiteSpace(q)) url += $"&q={Uri.EscapeDataString(q)}";
        if (starredOnly is not null) url += $"&starredOnly={(starredOnly.Value ? "true" : "false")}";
        if (unreadOnly is not null) url += $"&unreadOnly={(unreadOnly.Value ? "true" : "false")}";
        if (!string.IsNullOrWhiteSpace(label)) url += $"&label={Uri.EscapeDataString(label)}";
        if (dateFrom is not null) url += $"&dateFrom={dateFrom.Value:yyyy-MM-dd}";
        if (dateTo is not null) url += $"&dateTo={dateTo.Value:yyyy-MM-dd}";
        if (hasAttachment == true) url += "&hasAttachment=true";
        if (!string.IsNullOrEmpty(after)) url += $"&after={Uri.EscapeDataString(after)}";
        if (!string.IsNullOrWhiteSpace(tag)) url += $"&tag={Uri.EscapeDataString(tag)}";
        return Auth.GetAsync<MailPaged<MailSummary>>(url, ct);
    }

    public Task<MailCounts?> GetCountsAsync(CancellationToken ct = default) => Auth.GetAsync<MailCounts>("/api/mail/counts", ct);
    public Task<List<MailLabel>?> GetLabelsAsync(CancellationToken ct = default) => Auth.GetAsync<List<MailLabel>>("/api/mail/labels", ct);
    public Task<MailDetail?> GetAsync(Guid id, CancellationToken ct = default) => Auth.GetAsync<MailDetail>($"/api/mail/{id}", ct);
    public Task<MailPaged<MailSummary>?> GetThreadAsync(Guid rootId, int page, int pageSize, CancellationToken ct = default)
        => Auth.GetAsync<MailPaged<MailSummary>>($"/api/mail/threads/{rootId}?page={page}&pageSize={pageSize}", ct);

    public Task<SendMailResult?> SendAsync(MailSendRequest req, CancellationToken ct = default)
        => SendWithErrorAsync("/api/mail/send", req, ct);

    public async Task<SendMailResult?> SaveDraftAsync(MailSendRequest req, CancellationToken ct = default)
        => await PostAsync<SendMailResult>("/api/mail/drafts", req, ct);

    public async Task<SendMailResult?> UpdateDraftAsync(Guid id, MailSendRequest req, CancellationToken ct = default)
        => await PutAsync<SendMailResult>($"/api/mail/drafts/{id}", req, ct);

    public async Task<SendMailResult?> DiscardDraftAsync(Guid id, CancellationToken ct = default)
        => await DeleteAsync<SendMailResult>($"/api/mail/drafts/{id}", ct);

    public Task<SendMailResult?> ForwardAsync(Guid id, MailSendRequest req, CancellationToken ct = default)
        => SendWithErrorAsync($"/api/mail/{id}/forward", req, ct);

    /// Send/forward keep the server's code and message ("This mail would go to 1,204 people…").
    private async Task<SendMailResult?> SendWithErrorAsync(string url, MailSendRequest req, CancellationToken ct)
    {
        using var resp = await Auth.SendAsync(HttpMethod.Post, url, req);
        if (resp.IsSuccessStatusCode) return await resp.Content.ReadFromJsonAsync<SendMailResult>(cancellationToken: ct);
        string? code = null, message = null;
        int? count = null;
        try
        {
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (text.TrimStart().StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString();
                if (root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) message = m.GetString();
                if (root.TryGetProperty("recipientCount", out var n) && n.ValueKind == JsonValueKind.Number) count = n.GetInt32();
            }
        }
        catch (JsonException) { }
        return new SendMailResult(false, null, message ?? $"Couldn't send the mail ({(int)resp.StatusCode}).", count) { Code = code };
    }

    /// The server's de-duplicated count and breakdown for the "Send to N people?" dialog.
    public Task<RecipientPreview?> PreviewRecipientsAsync(MailSendRequest req, CancellationToken ct = default)
        => PostAsync<RecipientPreview>("/api/mail/recipients/preview", req, ct);

    public Task<MailStats?> GetStatsAsync(Guid id, CancellationToken ct = default)
        => Auth.GetAsync<MailStats>($"/api/mail/{id}/stats", ct);
    public Task<MailPaged<MailReader>?> GetReadersAsync(Guid id, bool read, int page, CancellationToken ct = default)
        => Auth.GetAsync<MailPaged<MailReader>>($"/api/mail/{id}/readers?read={(read ? "true" : "false")}&page={page}&pageSize=50", ct);
    public Task<ReplyAllInfo?> GetReplyAllAsync(Guid id, CancellationToken ct = default)
        => Auth.GetAsync<ReplyAllInfo>($"/api/mail/{id}/reply-all", ct);
    public Task<MailPaged<MailRecipient>?> GetRecipientsAsync(Guid id, int page, CancellationToken ct = default)
        => Auth.GetAsync<MailPaged<MailRecipient>>($"/api/mail/{id}/recipients?page={page}&pageSize=50", ct);

    // ── Address-book groups ──
    public Task<MailGroupList?> GetGroupsAsync(CancellationToken ct = default) => Auth.GetAsync<MailGroupList>("/api/mail/groups", ct);
    public Task<MailGroupDetail?> GetGroupAsync(string kind, Guid id, CancellationToken ct = default)
        => Auth.GetAsync<MailGroupDetail>($"/api/mail/groups/{kind}/{id}", ct);

    /// Creates (id null) or updates a personal group. Returns the error message on failure.
    public async Task<(Guid? Id, string? Error)> SaveGroupAsync(Guid? id, SaveMailGroup req, CancellationToken ct = default)
    {
        using var resp = id is { } gid
            ? await Auth.SendAsync(HttpMethod.Put, $"/api/mail/groups/{gid}", req)
            : await Auth.SendAsync(HttpMethod.Post, "/api/mail/groups", req);
        if (!resp.IsSuccessStatusCode) return (null, await ReadErrorAsync(resp, ct));
        try
        {
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return (doc.RootElement.TryGetProperty("id", out var v) ? v.GetGuid() : id, null);
        }
        catch (JsonException) { return (id, null); }
    }

    public async Task<bool> DeleteGroupAsync(Guid id, CancellationToken ct = default)
    {
        using var resp = await Auth.SendAsync(HttpMethod.Delete, $"/api/mail/groups/{id}");
        return resp.IsSuccessStatusCode;
    }

    public Task<SendMailResult?> MarkReadAsync(Guid id, CancellationToken ct = default) => PostEmpty($"/api/mail/{id}/read", ct);
    public Task<SendMailResult?> MarkUnreadAsync(Guid id, CancellationToken ct = default) => PostEmpty($"/api/mail/{id}/unread", ct);
    public Task<SendMailResult?> ToggleStarAsync(Guid id, CancellationToken ct = default) => PostEmpty($"/api/mail/{id}/star", ct);
    public Task<SendMailResult?> TogglePinAsync(Guid id, CancellationToken ct = default) => PostEmpty($"/api/mail/{id}/pin", ct);
    public Task<SendMailResult?> CancelScheduleAsync(Guid id, CancellationToken ct = default) => PostEmpty($"/api/mail/{id}/cancel-schedule", ct);
    public Task<SendMailResult?> RescheduleAsync(Guid id, DateTime scheduledAt, CancellationToken ct = default) => PostAsync<SendMailResult>($"/api/mail/{id}/reschedule", new { scheduledAt }, ct);
    public Task<SendMailResult?> SendScheduledNowAsync(Guid id, CancellationToken ct = default) => PostEmpty($"/api/mail/{id}/send-now", ct);
    public Task<SendMailResult?> MoveAsync(Guid id, MailFolder f, CancellationToken ct = default)
        => PostAsync<SendMailResult>($"/api/mail/{id}/move", new { folder = F(f) }, ct);
    public Task<SendMailResult?> DeleteAsync(Guid id, CancellationToken ct = default) => DeleteEmpty($"/api/mail/{id}", ct);
    public Task<SendMailResult?> ExportPdfAsync(Guid id, CancellationToken ct = default) => PostEmpty($"/api/mail/{id}/export-pdf", ct);

    public async Task<bool> BulkMoveAsync(IReadOnlyList<Guid> ids, MailFolder f, CancellationToken ct = default)
        => (await PostAsync<object?>("/api/mail/bulk/move", new BatchMove(ids, F(f)), ct)) is not null;
    /// Bulk move with the server's count of rows actually moved (null on failure).
    public async Task<int?> BulkMoveCountAsync(IReadOnlyList<Guid> ids, MailFolder f, CancellationToken ct = default)
        => (await PostAsync<BulkResult>("/api/mail/bulk/move", new BatchMove(ids, F(f)), ct))?.Affected;
    private sealed record BulkResult(int Affected, string? Error);
    public async Task<bool> BulkStarAsync(IReadOnlyList<Guid> ids, CancellationToken ct = default)
        => (await PostAsync<object?>("/api/mail/bulk/star", new BatchIds(ids), ct)) is not null;
    public async Task<bool> BulkDeleteAsync(IReadOnlyList<Guid> ids, CancellationToken ct = default)
        => (await PostAsync<object?>("/api/mail/bulk/delete", new BatchIds(ids), ct)) is not null;
    public async Task<bool> BulkRestoreAsync(IReadOnlyList<Guid> ids, CancellationToken ct = default)
        => (await PostAsync<object?>("/api/mail/bulk/restore", new BatchIds(ids), ct)) is not null;
    public async Task<bool> BulkReadAsync(IReadOnlyList<Guid> ids, CancellationToken ct = default)
        => (await PostAsync<object?>("/api/mail/bulk/read-ids", new BatchIds(ids), ct)) is not null;
    public async Task<bool> MarkAllReadAsync(MailFolder f, CancellationToken ct = default)
        => (await PostAsync<object?>("/api/mail/bulk/read", new FolderReq(F(f)), ct)) is not null;

    public async Task<MailAttachment[]?> UploadAsync(MultipartFormDataContent content, CancellationToken ct = default)
        => (await UploadWithErrorAsync(content, ct)).Files;

    /// Upload that keeps the server's reason on failure (file too large, too many files, …).
    public async Task<(MailAttachment[]? Files, string? Error)> UploadWithErrorAsync(MultipartFormDataContent content, CancellationToken ct = default)
    {
        using var resp = await Auth.SendMultipartAsync("/api/mail/attachments/upload", content);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync<MailAttachment[]>(cancellationToken: ct), null);
        return (null, await ReadErrorAsync(resp, ct));
    }

    /// Attaches files the user can open on a NAS; the API copies them server-side (up to 500 MB each).
    public async Task<(MailAttachment[]? Files, string? Error)> AttachFromNasAsync(string server, IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        using var resp = await Auth.SendAsync(HttpMethod.Post, "/api/mail/attachments/from-nas", new { server, paths }, ct);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync<MailAttachment[]>(cancellationToken: ct), null);
        return (null, await ReadErrorAsync(resp, ct));
    }

    internal static async Task<string> ReadErrorAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!string.IsNullOrWhiteSpace(text) && text.TrimStart().StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(text);
                foreach (var key in new[] { "message", "detail", "title", "error" })
                    if (doc.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()))
                        return v.GetString()!;
            }
        }
        catch { /* fall through to the status-based message */ }
        return (int)resp.StatusCode switch
        {
            413 => "The upload is too large. Each file can be up to 500 MB; send fewer files at a time.",
            401 or 403 => "You don't have permission to attach files.",
            _ => $"Upload failed ({(int)resp.StatusCode}).",
        };
    }

    /// Creates one of the user's labels; null when the server refuses (duplicate name, bad colour).
    public async Task<MailLabel?> CreateLabelAsync(string name, string color, CancellationToken ct = default)
    {
        using var resp = await Auth.SendAsync(HttpMethod.Post, "/api/mail/labels", new { name, color });
        return resp.IsSuccessStatusCode ? await resp.Content.ReadFromJsonAsync<MailLabel>(cancellationToken: ct) : null;
    }

    /// Applies or removes one of the user's labels on a mail. Returns whether the server accepted it.
    public async Task<bool> SetLabelAsync(Guid mailId, Guid labelId, bool on, CancellationToken ct = default)
    {
        using var resp = await Auth.SendAsync(on ? HttpMethod.Post : HttpMethod.Delete, $"/api/mail/{mailId}/labels/{labelId}");
        return resp.IsSuccessStatusCode;
    }

    /// Read receipts for the sender and any To/Cc/Bcc recipient (null when not on the mail).
    public Task<MailReceipts?> GetReceiptsAsync(Guid id, CancellationToken ct = default)
        => Auth.GetAsync<MailReceipts>($"/api/mail/{id}/receipts", ct);

    /// Records the read receipt. Only <see cref="MailSeen"/> calls this, after the visibility rules held.
    public async Task<bool> PostSeenAsync(Guid id, CancellationToken ct = default)
    {
        using var resp = await Auth.SendAsync(HttpMethod.Post, $"/api/mail/{id}/seen", new { }, ct);
        return resp.IsSuccessStatusCode;
    }

    public async Task<IReadOnlyList<MailDeliveryState>?> GetDeliveryAsync(Guid id, CancellationToken ct = default)
        => await Auth.GetAsync<IReadOnlyList<MailDeliveryState>>($"/api/mail/{id}/delivery", ct);

    // ── helpers ──
    private async Task<T?> PostAsync<T>(string url, object body, CancellationToken ct)
    {
        using var resp = await Auth.SendAsync(HttpMethod.Post, url, body);
        if (!resp.IsSuccessStatusCode) return default;
        return await resp.Content.ReadFromJsonAsync<T>(cancellationToken: ct);
    }
    private async Task<T?> PutAsync<T>(string url, object body, CancellationToken ct)
    {
        using var resp = await Auth.SendAsync(HttpMethod.Put, url, body);
        if (!resp.IsSuccessStatusCode) return default;
        return await resp.Content.ReadFromJsonAsync<T>(cancellationToken: ct);
    }
    private async Task<T?> DeleteAsync<T>(string url, CancellationToken ct)
    {
        using var resp = await Auth.SendAsync(HttpMethod.Delete, url);
        if (!resp.IsSuccessStatusCode) return default;
        return await resp.Content.ReadFromJsonAsync<T>(cancellationToken: ct);
    }
    private async Task<SendMailResult?> PostEmpty(string url, CancellationToken ct)
        => await PostAsync<SendMailResult>(url, new { }, ct);
    private async Task<SendMailResult?> DeleteEmpty(string url, CancellationToken ct)
        => await DeleteAsync<SendMailResult>(url, ct);
}
