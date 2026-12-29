using IPop.Web.Services;

namespace IPop.Web.Components.Mail;

/// The files of the inline reply, kept per conversation: an upload goes on while the person looks at another mail, and
/// its file is only ever in the reply it was started in. (One not sent within 7 days is cleaned up by the server.)
public partial class MailQuickReply
{
    private readonly Dictionary<string, MailMessageUploads> byConversation = [];
    private MailMessageUploads uploads = default!;   // set with the first parameters, before anything is drawn
    private MailUploadList up => uploads.List;

    private void OnUploadChanged() => _ = InvokeAsync(StateHasChanged);

    /// The box now belongs to `key`.
    private void UseUploads(string key)
    {
        if (uploads is not null)
        {
            up.Changed -= OnUploadChanged;
            if (!uploads.Running) up.RemoveFailed();
            if (up.IsEmpty && !uploads.Running)
                foreach (var k in byConversation.Where(p => p.Value == uploads).Select(p => p.Key).ToList()) ForgetUploads(k);
        }
        if (!byConversation.TryGetValue(key, out var mine)) byConversation[key] = mine = new MailMessageUploads(Auth, Http, JS);
        uploads = mine;
        up.Changed += OnUploadChanged;
    }

    /// That reply went out or moved to the full editor. The box on screen gets a fresh, empty set.
    private void ForgetUploads(string key)
    {
        if (!byConversation.Remove(key, out var old)) return;
        old.End();
        if (old == uploads && key == draftKey) UseUploads(key);
    }

    /// Leaving Mail ends the replies' uploads; the files that did not make it are named.
    private void EndAllUploads()
    {
        up.Changed -= OnUploadChanged;
        var lost = byConversation.Values.Select(u => u.End()).OfType<MailMessageUploads.Leftover>().SelectMany(l => l.Unfinished).ToList();
        byConversation.Clear();
        if (lost.Count > 0) Toasts.Show(MailMessageUploads.NotAttached(lost), ToastKind.Warning);
    }
}
