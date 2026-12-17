using IPop.Web.Services;

namespace IPop.Web.Components.Mail;

/// The full editor's attachment chips: per-file upload rows, reordering, removal.
public partial class MailComposer
{
    private readonly MailUploadList uploadList = new();

    /// Files still uploading or that failed (an attached file is in composerAtts and shown from there).
    private IReadOnlyList<MailUploadItem> InFlightFiles => uploadList.Items.Where(i => i.State != MailUploadState.Done).ToList();

    private void OnUploadListChanged() => _ = InvokeAsync(StateHasChanged);

    private Task MoveAtt((MailAttachment File, int Delta) move)
    {
        var i = composerAtts.IndexOf(move.File);
        var j = i + move.Delta;
        if (i < 0 || j < 0 || j >= composerAtts.Count) return Task.CompletedTask;
        (composerAtts[i], composerAtts[j]) = (composerAtts[j], composerAtts[i]);
        OnContentChanged(); // the order is saved with the draft
        return Task.CompletedTask;
    }

    private Task RemoveForwarded(MailAttachment a)
    {
        forwardAtts.Remove(a);
        OnContentChanged();
        return Task.CompletedTask;
    }

    // Removed from the UI even if the server call fails; the worker cleans up orphans.
    private async Task RemoveAtt(MailAttachment a)
    {
        composerAtts.Remove(a);
        OnContentChanged();
        StateHasChanged();
        try { await Auth.SendAsync(HttpMethod.Delete, $"/api/mail/attachments/{a.Id}"); }
        catch { /* best-effort */ }
    }

    /// People put in by code (the inline reply handing over what the person arranged).
    public void SetToRows(List<MemberSearchRow> to)
    {
        toRows = to;
        _ = HydrateRecipientsAsync();
        SchedulePreview();
        StateHasChanged();
    }

    public void SetBccRows(List<MemberSearchRow> bcc)
    {
        bccRows = bcc;
        _ = HydrateRecipientsAsync();
        showBcc = bccRows.Count > 0;
        SchedulePreview();
        StateHasChanged();
    }
}
