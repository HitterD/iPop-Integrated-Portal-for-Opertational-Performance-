using IPop.Web.Services;

namespace IPop.Web.Components.Mail;

/// The inline composer's draft (like Gmail): what is typed is kept for this account in the browser, per conversation, and
/// comes back when the mail is opened again; sending (or emptying the box) removes it. Files that were already uploaded
/// ride along while this page stays open (an upload not sent within 7 days is cleaned up by the server).
public partial class MailQuickReply
{
    private const int MaxDraftChars = 20_000;
    private string? draftKey;
    private readonly Dictionary<string, List<MailAttachment>> attDrafts = [];
    private CancellationTokenSource? saveTimer;

    private static string KeyFor(MailDetail d) => $"mail.quickreply.{(d.ThreadRootId ?? d.Id):N}";

    protected override async Task OnParametersSetAsync()
    {
        var key = KeyFor(Detail);
        if (key == draftKey) return;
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
        if (attDrafts.TryGetValue(key, out var kept)) up.AddAttached(kept);
        var saved = await Auth.GetUserSettingAsync(key);
        if (draftKey != key) return;   // yet another mail was opened while the store was read
        if (!string.IsNullOrEmpty(saved) && text.Length == 0) text = saved;
        await OnModeChanged.InvokeAsync(null);
    }

    private async Task StoreAsync(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) await Auth.RemoveUserSettingAsync(key);
        else await Auth.SetUserSettingAsync(key, value.Length > MaxDraftChars ? value[..MaxDraftChars] : value);
    }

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

    private async Task ForgetDraftAsync()
    {
        saveTimer?.Cancel();
        saveTimer = null;
        if (draftKey is not { } key) return;
        attDrafts.Remove(key);
        await Auth.RemoveUserSettingAsync(key);
    }
}
