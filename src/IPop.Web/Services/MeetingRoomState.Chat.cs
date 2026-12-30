using System.Net.Http.Json;
using System.Text.Json;
using IPop.Application.Chat;
using IPop.Application.MeetingRooms;
using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// In-meeting chat (v2 §3): the messages, the draft with its pictures, and what is still being sent. It lives here and not in
/// the panel, so closing the panel (or minimizing the meeting) loses nothing. js/meeting-chat.js holds the files themselves.
public sealed partial class MeetingRoomState
{
    /// One chat line. Kind "system" = joined/left/recording lines (UserId empty). Text and Name are plain text: the
    /// overlay renders them as Razor text, never as markup. TextIsNote: Text only exists for pages without pictures.
    public record ChatLine(Guid Id, Guid UserId, string Name, string Text, DateTime SentAt, string Kind,
        bool TextIsNote = false, bool Deleted = false, IReadOnlyList<MeetingChatImageDto>? Images = null)
    {
        public string Body => TextIsNote || Deleted ? "" : Text;
        /// Built once per line; a deleted copy (record "with" copies the field) has none.
        public IReadOnlyList<AttachmentDto> Attachments => Deleted ? [] : attachments;
        private readonly IReadOnlyList<AttachmentDto> attachments = Images is null ? [] :
            [.. Images.Select(i => new AttachmentDto(i.Id, string.IsNullOrEmpty(i.Name) ? "Image" : i.Name, i.Size, i.Mime,
                $"/api/meeting-rooms/chat/images/{i.Id}/thumbnail", i.Width, i.Height))];
    }

    /// A picture chosen but not sent; Url shows the local file.
    public sealed record ChatPick(string Id, string Name, string Url, int Width, int Height, string Type, long Size);
    /// Why a file was left out: name (bold) and reason.
    public sealed record ChatRefusal(string Name, string Reason);
    /// A message with pictures on its way.
    public sealed class ChatSending(Guid id, string text, IReadOnlyList<ChatPick> images, DateTime at)
    {
        public Guid Id { get; } = id;
        public string Text { get; } = text;
        public IReadOnlyList<ChatPick> Images { get; } = images;
        public DateTime At { get; } = at;
        public int Percent { get; internal set; }
        public bool Failed { get; internal set; }
        public string? Reason { get; internal set; }
    }
    public sealed class ChatUploadAnswer { public int Status { get; set; } public string? Body { get; set; } }

    public const int ChatMaxLength = MeetingChat.MaxLength;
    private static readonly JsonSerializerOptions ChatJson = new(JsonSerializerDefaults.Web);
    private readonly List<ChatLine> chat = [];
    private readonly HashSet<Guid> chatIds = [];
    private readonly List<ChatSending> outbox = [];

    /// Oldest → newest, one entry per message id (history, own POST answer and the room relay all merge here).
    public IReadOnlyList<ChatLine> Chat => chat;
    public IReadOnlyList<ChatSending> ChatOutbox => outbox;
    /// Goes up with every change to the lines or the outbox: the list renders only then, not on the meeting's 1 s tick.
    public int ChatVersion { get; private set; }
    /// Messages from others that arrived while the chat panel was closed (or the room minimized).
    public int Unread { get; private set; }
    /// The first of them: "New messages" stands above it until the panel closes again.
    public Guid? ChatNewFrom { get; private set; }
    /// The newest one, for the card shown while the panel is closed.
    public ChatLine? ChatPeek { get; private set; }
    public bool ChatOpen { get; private set; }
    public string ChatDraft { get; set; } = "";
    public List<ChatPick> ChatPicks { get; } = [];
    public IReadOnlyList<ChatRefusal> ChatRefusals { get; set; } = [];
    /// Pictures already sent: lets a local preview stand in for the server's thumbnail, and drops deleted ones.
    private ChatAttachments? Attachments { get; }

    /// The user's own id: the LiveKit identity is the iPop user id.
    public Guid MyId => Room is { } r && Guid.TryParse(r.Identity, out var id) ? id : Guid.Empty;

    public void SetChatOpen(bool open)
    {
        ChatOpen = open;
        ChatPeek = null;
        if (open && !Minimized) Unread = 0;
        if (!open) { ChatNewFrom = null; ChatVersion++; }
        Raise();
    }

    public void DismissChatPeek() { if (ChatPeek is null) return; ChatPeek = null; Raise(); }

    private void ClearChat()
    {
        foreach (var s in outbox) CancelUpload(s.Id);
        ReleasePicks([.. ChatPicks, .. outbox.SelectMany(s => s.Images)]);
        chat.Clear(); chatIds.Clear(); outbox.Clear(); ChatPicks.Clear();
        ChatRefusals = []; ChatDraft = ""; ChatPeek = null; ChatNewFrom = null; Unread = 0; ChatOpen = false; ChatVersion++;
    }

    /// Loads the booking's chat history (on join). History is not "unread": it was there before you came in. After a dropped
    /// connection (<paramref name="missed"/>) it brings what the relay could not deliver, deletions included.
    public async Task LoadChatAsync(bool missed = false)
    {
        if (Room is not { } room) return;
        try
        {
            var res = await auth.SendAsync(HttpMethod.Get, $"/api/meeting-rooms/{room.Key}/chat");
            if (!res.IsSuccessStatusCode) return;
            var lines = await res.Content.ReadFromJsonAsync<List<ChatLine>>(ChatJson);
            if (Room?.Key != room.Key || lines is null) return;
            foreach (var line in lines) Merge(line, countUnread: missed);
            Raise();
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException or NotSupportedException) { }
    }

    /// null = sent; else "empty" | "too_long" | "rate_limited" | "not_in_room" | "no_booking" | "forbidden" | "failed".
    public async Task<string?> SendChatAsync(string text)
    {
        if (Room is not { } room) return "not_in_room";
        text = text.Trim();
        if (text.Length == 0) return "empty";
        if (text.Length > ChatMaxLength) return "too_long";
        try
        {
            var res = await auth.SendAsync(HttpMethod.Post, $"/api/meeting-rooms/{room.Key}/chat", new { text });
            if (res.IsSuccessStatusCode)
            {
                var line = await res.Content.ReadFromJsonAsync<ChatLine>(ChatJson);
                if (line is not null && Room?.Key == room.Key && Valid(line)) { Merge(line, countUnread: false); Raise(); }
                return null;
            }
            if (res.StatusCode == System.Net.HttpStatusCode.TooManyRequests) return "rate_limited";
            return await ReadCodeAsync(res) ?? "failed";
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException or NotSupportedException) { return "failed"; }
    }

    // ---- pictures

    /// Takes the chosen pictures and the draft into the outbox and sends them; the composer is free again at once.
    public Task SendPicksAsync()
    {
        if (Room is null || ChatPicks.Count == 0) return Task.CompletedTask;
        var sending = new ChatSending(Guid.NewGuid(), ChatDraft.Trim(), [.. ChatPicks], Clock());
        ChatPicks.Clear(); ChatDraft = ""; ChatRefusals = [];
        outbox.Add(sending);
        return UploadAsync(sending);
    }

    public Task RetryChatAsync(Guid id) =>
        outbox.FirstOrDefault(s => s.Id == id && s.Failed) is { } s ? UploadAsync(s) : Task.CompletedTask;

    /// Cancel while sending, or Remove after it failed.
    public void DropChat(Guid id)
    {
        if (outbox.FirstOrDefault(s => s.Id == id) is not { } s) return;
        outbox.Remove(s);
        CancelUpload(id);
        ReleasePicks(s.Images);
        ChatVersion++;
        Raise();
    }

    public void RemovePick(ChatPick pick) { if (ChatPicks.Remove(pick)) ReleasePicks([pick]); Raise(); }

    private async Task UploadAsync(ChatSending s)
    {
        if (Room is not { } room) return;
        s.Failed = false; s.Reason = null; s.Percent = 0;
        ChatVersion++; Raise();
        selfRef ??= DotNetObjectReference.Create(this);
        var answer = await PostPicturesAsync(room.Key, s);
        // An expired token: this upload does not go through AuthState, so it asks for a new one itself.
        if (answer.Status == 401 && await auth.TryRestoreAsync()) answer = await PostPicturesAsync(room.Key, s);
        var sent = answer.Status is >= 200 and < 300;
        // Said first: the relay can have taken the outbox line already.
        if (sent && Room?.Key == room.Key && Refused(answer.Body) is { Count: > 0 } left) { ChatRefusals = left; ChatVersion++; Raise(); }
        if (!outbox.Contains(s)) return;   // cancelled, left the room, or the relay was faster than this answer
        if (sent)
        {
            ChatLine? line = null;
            try { line = JsonSerializer.Deserialize<ChatLine>(answer.Body ?? "", ChatJson); } catch (JsonException) { }
            if (line is not null && Valid(line)) Merge(line, countUnread: false);
            else _ = LoadChatAsync();
            // Still waiting: no readable answer, or only the text went because no picture could be opened.
            if (outbox.Remove(s)) ReleasePicks(s.Images);
        }
        else
        {
            s.Failed = true;
            s.Reason = answer.Status is 0 or >= 500 ? null : Message(answer.Body);
        }
        ChatVersion++;
        Raise();
    }

    private async Task<ChatUploadAnswer> PostPicturesAsync(string key, ChatSending s)
    {
        try
        {
            return await js.InvokeAsync<ChatUploadAnswer?>("ipopMeetingChat.send", s.Id, auth.ApiUrl($"/api/meeting-rooms/{key}/chat/images"),
                auth.AccessToken, s.Text, s.Images.Select(i => i.Id).ToArray(), selfRef) ?? new();
        }
        catch (Exception e) when (e is JSException or JSDisconnectedException or TaskCanceledException or InvalidOperationException) { return new(); }
    }

    /// The pictures the server could not open; the rest of the message was sent.
    private static IReadOnlyList<ChatRefusal> Refused(string? body)
    {
        try
        {
            return [.. JsonSerializer.Deserialize<JsonElement>(body ?? "").GetProperty("refused").EnumerateArray()
                .Select(n => new ChatRefusal(n.GetString() ?? "Image", "can’t be opened as a picture."))];
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException) { return []; }
    }

    private static string? Message(string? body)
    {
        try { return JsonSerializer.Deserialize<JsonElement>(body ?? "").TryGetProperty("message", out var m) ? m.GetString() : null; }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; }
    }

    [JSInvokable]
    public void OnChatProgress(Guid id, int percent)
    {
        if (outbox.FirstOrDefault(s => s.Id == id) is not { } s || s.Percent == percent) return;
        s.Percent = percent; ChatVersion++;
        Raise();
    }

    private void CancelUpload(Guid id) => ChatJsCall("ipopMeetingChat.cancel", id);
    private void ReleasePicks(IReadOnlyList<ChatPick> picks) { if (picks.Count > 0) ChatJsCall("ipopMeetingChat.release", (object)picks.Select(p => p.Id).ToArray()); }

    private void ChatJsCall(string name, params object?[] args)
    {
        try { _ = js.InvokeVoidAsync(name, args).AsTask().ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); }
        catch (Exception e) when (e is JSException or InvalidOperationException) { }
    }

    // ---- deleting

    /// True when the message is deleted (now or already).
    public async Task<bool> DeleteChatAsync(Guid id)
    {
        try
        {
            var res = await auth.SendAsync(HttpMethod.Delete, $"/api/meeting-rooms/chat/messages/{id}");
            if (!res.IsSuccessStatusCode) return false;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return false; }
        MarkDeleted(id);
        return true;
    }

    /// Someone deleted a message (topic ipop.chat.deleted).
    [JSInvokable]
    public void OnRoomChatDeleted(string id) { if (Guid.TryParse(id, out var message)) MarkDeleted(message); }

    private void MarkDeleted(Guid id)
    {
        var at = chat.FindIndex(l => l.Id == id);
        if (at < 0 || chat[at].Deleted) return;
        foreach (var image in chat[at].Images ?? []) Attachments?.Forget(image.Id);
        chat[at] = chat[at] with { Deleted = true, Text = MeetingChat.DeletedText, TextIsNote = true, Images = null };
        if (ChatPeek?.Id == id) ChatPeek = null;
        ChatVersion++;
        Raise();
    }

    // ---- lines

    /// A chat line relayed by the API through LiveKit (topic ipop.chat; js/meeting-chat.js validated its shape).
    [JSInvokable]
    public void OnRoomChat(string json)
    {
        ChatLine? line;
        try { line = JsonSerializer.Deserialize<ChatLine>(json, ChatJson); }
        catch (Exception e) when (e is JsonException or NotSupportedException) { return; }
        if (line is null || Room is null || !Valid(line)) return;
        if (Merge(line, countUnread: true)) Raise();
    }

    private static bool Valid(ChatLine l) =>
        l.Id != Guid.Empty && l.Text is { Length: > 0 and <= ChatMaxLength } && l.Name is not null && l.Kind is "text" or "system";

    /// False when the id is already there (a relay of a line we already have).
    private bool Merge(ChatLine line, bool countUnread)
    {
        if (!chatIds.Add(line.Id))
        {
            if (line.Deleted) MarkDeleted(line.Id);
            return false;
        }
        var sentAt = line.SentAt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(line.SentAt, DateTimeKind.Utc) : line.SentAt.ToUniversalTime();
        line = line with { SentAt = sentAt };
        if (line.Images is { Count: > 0 } images)
        {
            Attachments?.UseMeetingStore(images.Select(i => i.Id));
            if (outbox.FirstOrDefault(s => s.Id == line.Id) is { } sent)
            {
                // Mine arrived: the pictures already on screen stand in for the thumbnails, so nothing blinks.
                outbox.Remove(sent);
                if (Attachments is { } store && sent.Images.Count == images.Count)
                {
                    for (var i = 0; i < images.Count; i++) store.PutCached(images[i].Id, thumb: true, sent.Images[i].Url, sent.Images[i].Type, sent.Images[i].Size);
                    ChatJsCall("ipopMeetingChat.forget", (object)sent.Images.Select(p => p.Id).ToArray());
                }
                else ReleasePicks(sent.Images);
            }
        }
        var at = chat.Count;
        while (at > 0 && chat[at - 1].SentAt > sentAt) at--;
        chat.Insert(at, line);
        ChatVersion++;
        if (countUnread && line.Kind == "text" && !line.Deleted && line.UserId != MyId && (!ChatOpen || Minimized))
        {
            Unread++;
            ChatNewFrom ??= line.Id;
            ChatPeek = line;
        }
        return true;
    }
}
