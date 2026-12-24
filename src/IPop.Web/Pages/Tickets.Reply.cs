// Replying from the web. "Try again" repeats the reply's clientRequestId, and a reply whose outcome is unknown is
// still looked up in the chat before it (or "Edit") lets it go out a second time: a rolled-back iDesk has no key.
using IPop.Application.Tickets;
using IPop.Web.Services;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

public partial class Tickets
{
    private const string CantCheck = "Can't reach iDesk to check whether it was sent. Try again shortly.";
    private TicketReplies replies = new();
    private bool chatToEnd, replySent;

    private void KeepReplies()
    {
        replies = Cache.Peek<TicketReplies>("tickets.replies") ?? replies;
        Cache.Put("tickets.replies", replies);
    }

    private async Task SendReplyAsync()
    {
        if (detail is not { } t) return;
        var text = replies.Draft(t.Id).Trim();
        if (text.Length == 0) return;
        var known = msgsFor == t.Id && msgs is { Offline: false } chat ? chat.Messages.Select(m => m.Id) : null;
        var reply = replies.Add(t.Id, text, DateTime.UtcNow, known);
        replies.SetDraft(t.Id, "");
        chatToEnd = replySent = true;
        await DeliverAsync(t.Id, reply);
    }

    private async Task DeliverAsync(Guid id, TicketReplies.Reply reply)
    {
        StateHasChanged();
        var r = await Api.ReplyAsync(id, reply.Text, reply.RequestId);
        switch (r.Status)
        {
            case TicketCallStatus.Ok:
                reply.Accept();
                if (Id == id) await LoadMessagesAsync(id);
                break;
            case TicketCallStatus.Rejected or TicketCallStatus.Invalid or TicketCallStatus.NotFound or TicketCallStatus.NotPending:
                reply.Fail($"Not sent. {r.Error?.Message ?? "iDesk didn't accept it."}", mayHaveArrived: false);
                if (Id == id) await LoadDetailAsync(id, live: true); // it may have been closed meanwhile
                break;
            case TicketCallStatus.NotConfigured:
                reply.Fail("Not sent. iDesk isn't configured on this server yet.", mayHaveArrived: false);
                break;
            default:
                reply.Fail("Not sent. iDesk didn't answer.", mayHaveArrived: true);
                break;
        }
        // The "Not sent" row adds height under the bubble; keep its buttons in view.
        if (reply.Error is not null && Id == id) chatToEnd = replySent = true;
        if (!disposed) StateHasChanged();
    }

    /// True: the chat already has it (and it is dropped here). False: it doesn't. Null: the chat can't be read.
    private async Task<bool?> WasDeliveredAsync(Guid id, TicketReplies.Reply reply)
    {
        reply.Retry();
        StateHasChanged();
        var r = await Api.GetMessagesAsync(id);
        if (r.Value is not { Offline: false } chat) { reply.Fail(CantCheck, mayHaveArrived: true); return null; }
        if (replies.FindDelivered(reply, chat.Messages) is not { } hit) return false;
        replies.Delivered(id, reply, hit.Id);
        if (msgsFor == id) { msgs = chat; chatToEnd = true; }
        return true;
    }

    private async Task RetryReplyAsync(TicketReplies.Reply reply)
    {
        if (detail is not { } t || reply.Sending) return;
        if (reply.MayHaveArrived && await WasDeliveredAsync(t.Id, reply) is not false) return;
        reply.Retry();
        await DeliverAsync(t.Id, reply);
    }

    private async Task EditReplyAsync(TicketReplies.Reply reply)
    {
        if (detail is not { } t || reply.Sending) return;
        if (reply.MayHaveArrived)
        {
            var delivered = await WasDeliveredAsync(t.Id, reply);
            if (delivered is true) Toasts.Show("That reply was already sent.", ToastKind.Success);
            if (delivered is not false) return;
        }
        var draft = replies.Draft(t.Id);
        replies.SetDraft(t.Id, draft.Length == 0 ? reply.Text : $"{reply.Text}\n{draft}");
        replies.TakeBack(t.Id, reply);
        try { await JS.InvokeVoidAsync("ipopTickets.caretEnd", ".tk2-cmp textarea"); }
        catch (JSException) { } catch (InvalidOperationException) { }
    }

    private void SetDraft(string text)
    {
        if (detail is { } t) replies.SetDraft(t.Id, text);
    }

    /// Keeps the chat at its newest message and the reply box as tall as its text.
    private async Task SettleChatAsync()
    {
        if (chatToEnd && msgs is not null)
        {
            chatToEnd = false;
            // Desktop scrolls its own column; a phone scrolls the screen, and only for a message just sent.
            if (!Phone.IsPhone) await JS.InvokeVoidAsync("ipopTickets.toEnd", "#tk2-scroll");
            else if (replySent) await JS.InvokeVoidAsync("ipopTickets.showLast", ".m-tickets-detail .tk-msg");
            replySent = false;
        }
        if (detail is not null) await JS.InvokeVoidAsync("ipopTickets.fit", ".tk2-cmp textarea");
    }
}
