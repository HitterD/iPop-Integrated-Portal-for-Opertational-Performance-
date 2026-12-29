using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace IPop.Web.Components.Mail;

public partial class MailQuickReply
{
    private bool open, sending, emoji, focus, bound, takePane;
    private MailReplyMode mode = MailReplyMode.Reply;
    private MailDetail? target;
    private string text = "";
    private string? flash;
    private string? sendingKey;   // the conversation whose reply is going out
    private List<MailAttachment> fwdFiles = [];
    private ElementReference zoneRef, textRef, fileWrap;
    private CancellationTokenSource? flashTimer;

    public bool IsOpen => open;
    private MailDetail Target => target ?? Newest;
    private IReadOnlyList<MailUploadItem> InFlight => up.Items.Where(i => i.State != MailUploadState.Done).ToList();
    private bool CanSend => !string.IsNullOrWhiteSpace(text) || up.Attached.Count > 0 || mode == MailReplyMode.Forward && toRows.Count > 0;
    private string ToLabel(MailDetail d, bool all) => MailAddressing.ReplyToLabel(d, MyId, all);

    /// Opens the box under the newest message answering `message` (default: the newest) in `wanted` mode. From the pane
    /// toolbar (R / A), a message's ↩ / ⋯, or a file dropped on the pane.
    public async Task OpenAsync(MailDetail? message, MailReplyMode wanted)
    {
        var t = message ?? Newest;
        var changed = target is null || target.Id != t.Id;
        target = t;
        if (changed || !open) ResetRecipients();
        open = true;
        focus = true;
        await ApplyModeAsync(wanted, announce: open && !changed);
    }

    /// A drop on the reading pane while the box was closed: open it and take the files.
    public async Task OpenForDropAsync()
    {
        takePane = true;
        await OpenAsync(null, MailReplyMode.Reply);
    }

    private async Task SetMode(MailReplyMode m) => await ApplyModeAsync(m, announce: true);

    private async Task ApplyModeAsync(MailReplyMode wanted, bool announce)
    {
        var t = Target;
        if (wanted == MailReplyMode.ReplyAll && !t.CanReplyAll)
        {
            Toasts.Show($"This mail went to many people, so replies go to {MailReceiptView.TitleCase(t.SenderName)} only.", ToastKind.Info);
            wanted = MailReplyMode.Reply;
        }
        var before = ccRows.Select(r => r.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        mode = wanted;
        if (wanted == MailReplyMode.Forward && fwdFiles.Count == 0 && t.Attachments.Count > 0) fwdFiles = t.Attachments.ToList();
        Recompute();
        var added = ccRows.Where(r => !before.Contains(r.Key)).ToList();
        if (announce)
        {
            if (wanted == MailReplyMode.ReplyAll && !MailAddressing.ReplyAllReachesMore(t, MyId))
                Flash("Reply all: nobody else to add");
            else if (wanted == MailReplyMode.ReplyAll && (t.RecipientGroups.Count > 0 || t.RecipientTotal > t.Recipients.Count(r => r.RecipientType != "from")))
                Flash("Includes a group: the full list opens when you send");
            else if (added.Count > 0)
            {
                fresh = added.Select(r => r.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                Flash($"+{added.Count} in Cc");
            }
        }
        await OnModeChanged.InvokeAsync(mode);
        StateHasChanged();
    }

    private void Flash(string message)
    {
        flash = message;
        flashTimer?.Cancel();
        var timer = flashTimer = new CancellationTokenSource();
        _ = Task.Delay(2600, timer.Token).ContinueWith(_ => InvokeAsync(() => { flash = null; fresh.Clear(); StateHasChanged(); }),
            CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    private async Task Collapse()
    {
        open = false;
        emoji = false;
        await FlushDraftAsync();
        await OnModeChanged.InvokeAsync(null);
    }

    private async Task OnKey(KeyboardEventArgs e)
    {
        if (e.Key == "Escape" && !emoji) await Collapse();
        else if (e.Key == "Enter" && (e.CtrlKey || e.MetaKey)) await SendAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (open && !bound)
        {
            bound = true;
            await JS.InvokeVoidAsync("ipop.icons");
            await JS.InvokeVoidAsync("ipop.mailBindDropZone", zoneRef, ".mqr-file-input", "Drop files to attach", "Up to 20 files, 500 MB each");
            await JS.InvokeVoidAsync("ipopMailAttach.bindPaste", textRef);
        }
        else if (!open && bound) { bound = false; await Unbind(); }
        if (open) await JS.InvokeVoidAsync("ipop.icons");
        if (focus) { focus = false; try { await JS.InvokeVoidAsync("ipop.mailFocusReply"); } catch (JSException) { } }
        if (takePane) { takePane = false; await JS.InvokeAsync<bool>("ipopMailAttach.flushPending"); }
    }

    private async Task Unbind()
    {
        try
        {
            await JS.InvokeVoidAsync("ipop.mailUnbindDropZone", zoneRef);
            await JS.InvokeVoidAsync("ipopMailAttach.unbindPaste", textRef);
        }
        catch (Exception e) when (e is JSException or JSDisconnectedException or ObjectDisposedException or InvalidOperationException) { }
    }

    // ── emoji ──
    private async Task ToggleEmoji()
    {
        try { await JS.InvokeVoidAsync("ipop.emojiSaveCaret", "mail-quick-reply-text"); } catch (JSException) { }
        emoji = !emoji;
    }

    private async Task InsertEmoji(string value)
    {
        try { text = await JS.InvokeAsync<string>("ipop.emojiInsert", "mail-quick-reply-text", value) ?? (text + value); }
        catch (JSException) { text += value; }
        emoji = false;
        await OnTextChanged();
    }

    private async Task CloseEmoji()
    {
        emoji = false;
        try { await JS.InvokeVoidAsync("ipop.mailFocusReply"); } catch (JSException) { }
    }

    // ── files: the browser uploads them itself (MailUploadBridge): up to 500 MB each, each with its own progress ──
    private async Task PickFiles()
    {
        try { await JS.InvokeAsync<bool>("ipop.clickFileInput", fileWrap); } catch (JSException) { }
    }

    private async Task OnFiles(InputFileChangeEventArgs e)
    {
        if (sending && sendingKey == draftKey) { Toasts.Show("This reply is being sent, so files can't be added to it any more.", ToastKind.Info); return; }
        var mine = uploads;   // the conversation may change while the files are on their way
        if (mine.Running) { Toasts.Show("Wait for the current upload to finish.", ToastKind.Info); return; }
        try { await mine.UploadAsync(fileWrap); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"mail upload failed: {ex}");
            Toasts.Show(MailUploadBridge.UploadFailedMessage, ToastKind.Error);
            mine.List.FailUploading("Couldn't be uploaded. Check your connection and try again.");
        }
        await FlushDraftAsync();
    }

    private async Task RemoveFileAsync(MailAttachment a)
    {
        var item = up.Items.FirstOrDefault(i => i.Attachment?.Id == a.Id);
        if (item is not null) up.Remove(item);
        try { await Auth.SendAsync(HttpMethod.Delete, $"/api/mail/attachments/{a.Id}"); }
        catch { /* best-effort: the server cleans up orphans */ }
    }

    private Task RemoveForwarded(MailAttachment a)
    {
        fwdFiles.Remove(a);
        return Task.CompletedTask;
    }

    // ── send ──
    private MailReplyStart Start() => new(Target, text, mode == MailReplyMode.ReplyAll, up.Attached)
    {
        Mode = mode, To = toRows.ToList(), Cc = ccRows.ToList(), Bcc = bccRows.ToList(), ForwardFiles = mode == MailReplyMode.Forward ? fwdFiles.ToList() : null,
    };

    private async Task SendAsync()
    {
        if (sending || !CanSend || Send is null) return;
        // Ctrl+Enter skips the disabled button: the reply would go without the file that is still on its way.
        if (up.Busy) { Toasts.Show("Wait for the upload to finish, then send.", ToastKind.Warning); return; }
        if (toRows.Count + ccRows.Count + bccRows.Count == 0) { Flash("Add a recipient first"); return; }
        sending = true;
        var key = sendingKey = draftKey;
        try
        {
            if (await Send(Start()))
            {
                if (key == draftKey) await ClearAsync();
                else ForgetDraft(key);   // moved on meanwhile: the box now holds another conversation's reply
            }
        }
        finally { sending = false; }
        StateHasChanged();
    }

    private async Task OpenFull()
    {
        // The full editor takes the files that are attached; one still on its way would be lost.
        if (up.Busy) { Toasts.Show("Wait for the upload to finish, then open the full editor.", ToastKind.Warning); return; }
        var start = Start();
        await ClearAsync();
        await OnOpenFull.InvokeAsync(start);
    }

    /// The reply went out (or moved to the full editor): the box empties and closes, its draft is done.
    private async Task ClearAsync()
    {
        open = false; emoji = false; target = null; text = "";
        fwdFiles = [];
        ResetRecipients();
        mode = MailReplyMode.Reply;
        ForgetDraft(draftKey);
        await OnModeChanged.InvokeAsync(null);
    }

    public async ValueTask DisposeAsync()
    {
        EndAllUploads();
        flashTimer?.Cancel();
        _ = FlushDraftAsync();
        if (bound) { bound = false; await Unbind(); }
    }
}
