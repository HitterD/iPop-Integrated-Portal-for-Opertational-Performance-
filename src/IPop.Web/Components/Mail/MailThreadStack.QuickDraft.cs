using IPop.Web.Services;

namespace IPop.Web.Components.Mail;

/// The quick reply's draft: what is typed (and uploaded) survives switching mail and coming back.
public partial class MailThreadStack
{
    // ── draft per conversation (like Gmail): what is typed in the quick reply is kept for this account in the browser
    // and comes back when the mail is opened again; sending (or emptying the box) removes it. Files that were already
    // uploaded ride along while this page stays open (an upload not sent within 7 days is cleaned up by the server).
    private const int MaxDraftChars = 20_000;
    private string? qrDraftKey;
    private readonly Dictionary<string, List<MailAttachment>> qrAttDrafts = [];

    private string DraftKeyFor(MailDetail d) => $"mail.quickreply.{(d.ThreadRootId ?? d.Id):N}";

    /// Called when the open mail changes: the box leaves with its text safely stored, and the new mail's own draft returns.
    private async Task SwitchQuickReplyDraftAsync(Guid openedId)
    {
        if (qrDraftKey is not null)
        {
            if (qrAtts.Count > 0) qrAttDrafts[qrDraftKey] = qrAtts.ToList(); else qrAttDrafts.Remove(qrDraftKey);
            await FlushQuickDraftAsync();
        }
        ResetQuickReply(keepText: false);
        var key = DraftKeyFor(Detail);
        qrDraftKey = key;
        if (qrAttDrafts.TryGetValue(key, out var atts)) qrAtts.AddRange(atts);
        var saved = await Auth.GetUserSettingAsync(key);
        if (loadedFor != openedId) return;   // another mail was opened while we read the store
        if (!string.IsNullOrEmpty(saved) && qrText.Length == 0) qrText = saved;
    }

    private async Task StoreDraftTextAsync(string key, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) await Auth.RemoveUserSettingAsync(key);
        else await Auth.SetUserSettingAsync(key, text.Length > MaxDraftChars ? text[..MaxDraftChars] : text);
    }

    // Saved ~500 ms after the last keystroke, at once when the box loses focus or the mail is switched.
    private CancellationTokenSource? qrSaveTimer;

    private async Task OnQuickTextChanged()
    {
        qrSaveTimer?.Cancel();
        var timer = qrSaveTimer = new CancellationTokenSource();
        try { await Task.Delay(500, timer.Token); }
        catch (OperationCanceledException) { return; }
        if (qrSaveTimer == timer) await FlushQuickDraftAsync();
    }

    private async Task FlushQuickDraftAsync()
    {
        qrSaveTimer?.Cancel();
        qrSaveTimer = null;
        if (qrDraftKey is { } key) await StoreDraftTextAsync(key, qrText);
    }

    /// The reply went out (or was handed to the full editor): its draft is done.
    private async Task ForgetQuickDraftAsync()
    {
        qrSaveTimer?.Cancel();
        qrSaveTimer = null;
        if (qrDraftKey is not { } key) return;
        qrAttDrafts.Remove(key);
        await Auth.RemoveUserSettingAsync(key);
    }
}
