using System.Net.Http.Json;
using IPop.Application.Tickets;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components.Web;

namespace IPop.Web.Pages;

/// The preview beside the list: the latest messages, ticket facts, the group's updates and a quick reply.
public partial class Notifications
{
    private sealed record DetailMsg(string Name, bool Mine, string Text, DateTime At, bool Deleted = false);
    private sealed record TicketFacts(string? Number, string Status, string? Priority, string? Assignee);
    private sealed record Update(string Icon, string Text, DateTime At, bool IsNew);
    private sealed record DetailData(string Key, IReadOnlyList<DetailMsg>? Messages, TicketFacts? Ticket, string? UnavailableNote = null)
    {
        public IReadOnlyList<Update>? Updates { get; init; }
    }

    private DetailData? detail;
    private bool detailLoading;
    private int detailSeq;
    private string replyText = "";
    private bool replySending;
    /// The open row was unread when it was opened: reading it here does not read the chat itself.
    private string? unreadChatKey;

    /// How many messages of this conversation still wait in Chat; 0 = read there, or not a conversation row.
    private int UnreadInChat(NotificationItemDto n) => !n.IsDone && (!n.IsRead || unreadChatKey == n.Key) ? NewCount(n) : 0;

    /// The row whose passcodes the reader asked to see.
    private string? revealedKey;

    private bool Revealed(NotificationItemDto n) => revealedKey == n.Key;
    private string Shown(NotificationItemDto n, string text) => Revealed(n) ? text : Masked(text);
    private bool HasSecret(NotificationItemDto n) =>
        detail?.Key == n.Key && detail.Messages is { Count: > 0 } msgs
            ? msgs.Any(m => Masked(m.Text) != m.Text)
            : Masked(BodyText(n)) != BodyText(n);
    private void ToggleReveal(NotificationItemDto n) => revealedKey = Revealed(n) ? null : n.Key;

    private static string? TargetOf(NotificationItemDto item) => !string.IsNullOrEmpty(item.TargetUrl) ? item.TargetUrl : item.Category switch
    {
        "mention" => MentionOrigin(item) switch { "The Hub" => "/hub", "Notes" => "/notes", "Projects" => "/projects", _ => "/chat" },
        "chat" => "/chat",
        "mail" => "/mail",
        "task" => "/projects",
        "meeting" => item.EventType == "call.missed" ? "/calls?tab=recents" : "/calls?tab=scheduled",
        "news" => "/news",
        "tickets" => "/tickets",
        _ => null
    };

    private static string OpenLabel(NotificationItemDto n)
    {
        var u = n.TargetUrl ?? "";
        return n.Category switch
        {
            "mention" => MentionOrigin(n) switch
            {
                "The Hub" => "Open in The Hub",
                "Notes" => "Open note",
                "Projects" => u.Contains("task=") ? "Open task" : "Open project",
                _ => "Open in Chat",
            },
            "chat" => "Open in Chat",
            "mail" => "Read in Mail",
            "tickets" => "Open ticket",
            "task" => "Open task",
            "meeting" when u.Contains("join=") => "Join meeting",
            "meeting" when u.StartsWith("/calendar") => "Open in Calendar",
            "meeting" => "Open in Calls & Meetings",
            "news" => n.EventType.StartsWith("memo.") ? "Read full memo" : "Read in News",
            _ when u.StartsWith("/mail") => "Open in Mail",
            _ when u.StartsWith("/notes") => "Open note",
            _ when u.StartsWith("/hub") => "Open in The Hub",
            _ => "Open in iPop",
        };
    }

    private static string TicketStatusClass(string status) => status.ToLowerInvariant() switch
    {
        "resolved" or "closed" => "g",
        "new" or "open" or "reopened" => "o",
        _ => "o",
    };

    private static Guid? ChatRoomOf(string? url) =>
        url is not null && url.StartsWith("/chat/") && url.Length >= 42 && Guid.TryParse(url.AsSpan(6, 36), out var id) ? id : null;

    /// My ticket (/tickets/{id}) or, as the assigned agent, the iDesk ticket (/idesk/tickets/{id}).
    private static (string Ref, bool Own)? TicketOf(string? url)
    {
        if (url is null) return null;
        var path = url.Split('?', '#')[0];
        foreach (var (prefix, own) in new[] { ("/tickets/", true), ("/idesk/tickets/", false) })
            if (path.StartsWith(prefix) && Guid.TryParse(path[prefix.Length..], out var id)) return (id.ToString(), own);
        return null;
    }

    private static bool CanReply(NotificationItemDto n) =>
        (n.Category is "chat" or "mention" && ChatRoomOf(n.TargetUrl) is not null && n.EventType != "chat.emergency")
        || (n.Category == "tickets" && TicketOf(n.TargetUrl) is not null);

    internal static string ReplyPlaceholder(NotificationItemDto n) => n.Category == "tickets"
        ? "Reply in the ticket…"
        : $"Reply to {(n.EventType == "chat.message" ? ChatName(n) : n.ActorName is { } a ? IPop.Application.PersonName.First(a) : "the chat")}…";

    /// A chat row is titled with the person in a direct chat, or with the group's name: that one is not a person's name.
    private static string ChatName(NotificationItemDto n) => n.RoomType != "group" && RowTitle(n) == n.ActorName
        ? IPop.Application.PersonName.First(n.ActorName)
        : RowTitle(n).Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? RowTitle(n);

    private async Task LoadDetailAsync(NotificationItemDto n)
    {
        var seq = ++detailSeq;
        detail = null;
        var talk = n.Category is "chat" or "mention" or "tickets";
        if (!talk && n.UpdateCount < 2) { detailLoading = false; return; }
        detailLoading = talk;
        try
        {
            DetailData? d = null;
            if (ChatRoomOf(n.TargetUrl) is { } room && n.Category is "chat" or "mention")
            {
                var page = await Auth.GetAsync<PagedResult<MessageDto>>($"/api/chat/rooms/{room}/messages?page=1&pageSize=6");
                var me = Auth.Me?.UserId;
                var msgs = (page?.Items ?? []).Where(m => m.Type != "system" && m.ThreadParentId == null)
                    .OrderBy(m => m.CreatedAt).TakeLast(5)
                    .Select(m => new DetailMsg(m.SenderName, m.SenderId == me,
                        m.IsDeleted ? "Message deleted"
                            : IPop.Application.Chat.Mentions.MentionPlainText.Project(m.Content ?? "", 400) is { Length: > 0 } t ? t
                            : m.Attachments.Count > 0 ? "📎 Attachment" : m.Type == "sticker" ? "🎨 Sticker" : "",
                        m.CreatedAt, m.IsDeleted))
                    .ToList();
                d = new DetailData(n.Key, msgs, null);
            }
            else if (TicketOf(n.TargetUrl) is { Own: true } ownRef)
            {
                var tk = await Auth.GetAsync<TicketDetailDto>($"/api/tickets/{ownRef.Ref}");
                var tm = await Auth.GetAsync<TicketMessagesDto>($"/api/tickets/{ownRef.Ref}/messages?peek=1");
                var msgs = (tm?.Messages ?? []).TakeLast(5).Select(m => new DetailMsg(m.Mine ? "You" : m.Sender ?? "ICT", m.Mine, m.Content, m.CreatedAt)).ToList();
                d = new DetailData(n.Key, msgs.Count > 0 ? msgs : null,
                    tk is null ? null : new TicketFacts(tk.TicketNumber is { } num ? "#" + num.TrimStart('#') : TicketNumber(n), Humanize(tk.Status), Humanize(tk.Priority), tk.Assignee?.Name));
            }
            else if (TicketOf(n.TargetUrl) is { Own: false } agentRef)
            {
                d = await LoadIdeskAgentDetailAsync(n, agentRef.Ref);
            }
            if (n.UpdateCount > 1 && await LoadUpdatesAsync(n) is { } updates)
                d = (d ?? new DetailData(n.Key, null, null)) with { Updates = updates };
            if (seq == detailSeq) detail = d;
        }
        catch
        {
            if (seq == detailSeq && TicketOf(n.TargetUrl) is { Own: false })
                detail = new DetailData(n.Key, null, null, "Ticket details and conversation preview aren’t available right now.");
        }
        finally
        {
            if (seq == detailSeq) { detailLoading = false; StateHasChanged(); }
        }
    }

    /// Everything that was folded into one row, newest first.
    private async Task<IReadOnlyList<Update>?> LoadUpdatesAsync(NotificationItemDto n)
    {
        var history = await Auth.GetAsync<GroupHistoryDto>($"/api/notifications/v1/groups/{Uri.EscapeDataString(n.Key)}");
        return history?.Items?.Select(i => new Update(
            i.EventType?.Contains("mention") == true ? "at-sign" : i.EventType?.Contains("message") == true ? "message-square"
                : i.EventType?.EndsWith("resolved") == true ? "circle-check" : "dot",
            Masked(i.EventType == "chat.message" ? i.Body : NotificationPreview.Of(i.Body, i.TargetUrl)),
            Utc(i.At).ToLocalTime(), !i.IsRead)).ToList();
    }

    private async Task<DetailData> LoadIdeskAgentDetailAsync(NotificationItemDto n, string ideskTicketId)
    {
        using var res = await Auth.SendAsync(HttpMethod.Get, $"/api/tickets/idesk/{ideskTicketId}/preview", null);
        if (!res.IsSuccessStatusCode)
            return new DetailData(n.Key, null, null, "Ticket details and conversation preview aren’t available right now.");

        var preview = await res.Content.ReadFromJsonAsync<IdeskTicketPreviewDto>();
        if (preview is null)
            return new DetailData(n.Key, null, null, "Ticket details and conversation preview aren’t available right now.");

        var facts = new TicketFacts(
            preview.TicketNumber is { } num ? "#" + num.TrimStart('#') : TicketNumber(n),
            Humanize(preview.Status),
            Humanize(preview.Priority),
            preview.AssigneeName);

        var msgs = (preview.Messages ?? [])
            .TakeLast(5)
            .Select(m => new DetailMsg(
                m.Mine ? "You" : m.Sender ?? "Requester",
                m.Mine,
                !string.IsNullOrWhiteSpace(m.Content) ? m.Content : m.Attachments.Count > 0 ? "📎 " + string.Join(", ", m.Attachments) : "",
                m.CreatedAt))
            .ToList();

        var note = preview.MessagesUnavailable ? "Conversation preview isn’t available right now." : null;
        return new DetailData(n.Key, msgs.Count > 0 ? msgs : null, facts, note);
    }

    private static string Humanize(string? s) => string.IsNullOrWhiteSpace(s) ? "" :
        char.ToUpperInvariant(s[0]) + s[1..].Replace('_', ' ').Replace('-', ' ');

    private static string DayLabel(DateTime local) => local.Date == DateTime.Today ? "Today"
        : local.Date == DateTime.Today.AddDays(-1) ? "Yesterday" : local.ToString("ddd d MMM");

    private async Task ReplyKey(KeyboardEventArgs e)
    {
        if (e.Key == "Enter" && !e.ShiftKey) await SendReply();
    }

    private async Task SendReply()
    {
        var n = selectedItem;
        var text = replyText.Trim();
        if (n is null || text.Length == 0 || replySending) return;
        replySending = true;
        try
        {
            HttpResponseMessage res;
            if (n.Category == "tickets" && TicketOf(n.TargetUrl) is { } t)
                res = await Auth.SendAsync(HttpMethod.Post, $"/api/tickets/{t.Ref}/reply", new { content = text });
            else if (ChatRoomOf(n.TargetUrl) is { } room)
            {
                res = await Auth.SendAsync(HttpMethod.Post, $"/api/chat/rooms/{room}/messages", new { content = text, idempotencyKey = Guid.NewGuid() });
                if (res.IsSuccessStatusCode) _ = Notifs.MarkReadByTargetAsync("chat", room);
            }
            else return;

            if (!res.IsSuccessStatusCode)
            {
                Toasts.Show(n.Category == "tickets" ? "Your reply wasn’t sent. Open the ticket to try again." : "Your reply wasn’t sent. Try again.", ToastKind.Error);
                return;
            }
            replyText = "";
            var to = n.Category == "tickets" ? "the ticket" : n.EventType == "chat.message" ? ChatName(n) : n.ActorName ?? "the chat";
            Toasts.ShowDetailed("Sent", $"Your reply went to {to}.", ToastKind.Success, "send");
            await MarkReadAsync(n);
            await LoadDetailAsync(n);
        }
        catch { Toasts.Show("Your reply wasn’t sent. Try again.", ToastKind.Error); }
        finally { replySending = false; }
    }

    /// Recents has the call button per person (the inbox never carries anyone's NIK).
    private async Task CallBack(NotificationItemDto n)
    {
        await MarkReadAsync(n);
        Nav.NavigateTo("/calls?tab=recents");
    }

    private async Task NavigateToTarget(NotificationItemDto item)
    {
        await MarkReadAsync(item);
        if (TargetOf(item) is { } target) Nav.NavigateTo(IPop.Application.Notifications.OpenTarget.Safe(target));
    }

    private record GroupHistoryDto(List<GroupLatestDto>? Items, int Total);
    private record PagedResult<T>(IReadOnlyList<T> Items, int TotalCount, int Page, int PageSize);
    private record TicketDetailDto(Guid Id, string? TicketNumber, string Status, string Priority, TicketPerson? Assignee);
    private record TicketPerson(string Name);
    private record TicketMessagesDto(IReadOnlyList<TicketMessage> Messages);
    private record TicketMessage(string Id, string? Sender, bool Mine, string Content, DateTime CreatedAt);
    private record MessageDto(Guid Id, string SenderName, Guid SenderId, string Type, string? Content, DateTime CreatedAt, bool IsDeleted,
        Guid? ThreadParentId, IReadOnlyList<object> Attachments);
}
