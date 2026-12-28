using IPop.Web.Services;

namespace IPop.Web.Components.Mail;

/// The inline composer's draft (like Gmail): what is typed is kept for this account in the browser, per conversation, and
/// comes back when the mail is opened again; sending (or emptying the box) removes it. Files that were already uploaded
/// ride along while this page stays open (an upload not sent within 7 days is cleaned up by the server).
public partial class MailQuickReply
{
    private const int MaxDraftChars = 20_000;
    private string? draftKey;
    private Guid pickedId;   // the message the pane is on: the box answers it unless a ↩ names another
    private readonly Dictionary<string, List<MailAttachment>> attDrafts = [];
    private CancellationTokenSource? saveTimer;

    private static string KeyFor(MailDetail d) => $"mail.quickreply.{(d.ThreadRootId ?? d.Id):N}";

    protected override async Task OnParametersSetAsync()
    {
        var key = KeyFor(Detail);
        if (key == draftKey)
        {
            // Another message of the same conversation was picked: the box (text and files stay) answers that one, not the earlier pick.
            if (pickedId != Detail.Id)
            {
                target = null;
                if (open) { ResetRecipients(); await ApplyModeAsync(mode, announce: false); }
            }
            pickedId = Detail.Id;
            return;
        }
        // Another conversation: the box leaves with its text safely stored, and that conversation's own draft returns.
        if (draftKey is not null)
        {
            var files = up.Attached;
            if (files.Count > 0) attDrafts[draftKey] = files.ToList(); else attDrafts.Remove(draftKey);
            await FlushDraftAsync();
        }
        open = false; emoji = false; target = null; text = "";
        up.Clear();
        fwdFiles = [];
        ResetRecipients();
        mode = MailReplyMode.Reply;
        draftKey = key;
        pickedId = Detail.Id;
        if (attDrafts.TryGetValue(key, out var kept)) up.AddAttached(kept);
        var saved = await Auth.GetUserSettingAsync(key);
        if (draftKey != key) return;   // yet another mail was opened while the store was read
        if (!string.IsNullOrEmpty(saved) && text.Length == 0) text = saved;
        await OnModeChanged.InvokeAsync(null);
    }

    // Writes to the browser store run in the order they were asked for: the box losing focus when Send is pressed
    // saves its text, and the "reply is gone" removal that follows must not be overtaken by that save.
    private readonly SemaphoreSlim storeLock = new(1, 1);

    private async Task Serial(Func<Task> op)
    {
        await storeLock.WaitAsync();
        try { await op(); }
        finally { storeLock.Release(); }
    }

    private Task StoreAsync(string key, string value) => Serial(() =>
        string.IsNullOrWhiteSpace(value) ? Auth.RemoveUserSettingAsync(key)
            : Auth.SetUserSettingAsync(key, value.Length > MaxDraftChars ? value[..MaxDraftChars] : value));

    // Saved ~500 ms after the last keystroke, at once when the box loses focus or the mail is switched.
    private async Task OnTextChanged()
    {
        saveTimer?.Cancel();
        var timer = saveTimer = new CancellationTokenSource();
        try { await Task.Delay(500, timer.Token); }
        catch (OperationCanceledException) { return; }
        if (saveTimer == timer) await FlushDraftAsync();
    }

    private async Task FlushDraftAsync()
    {
        saveTimer?.Cancel();
        saveTimer = null;
        if (draftKey is { } key) await StoreAsync(key, text);
    }

    private Task ForgetDraftAsync()
    {
        saveTimer?.Cancel();
        saveTimer = null;
        if (draftKey is not { } key) return Task.CompletedTask;
        attDrafts.Remove(key);
        _ = Serial(() => Auth.RemoveUserSettingAsync(key));   // not awaited: the reply must not wait on the browser store
        return Task.CompletedTask;
    }
}
