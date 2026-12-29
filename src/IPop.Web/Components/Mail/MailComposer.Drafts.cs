using IPop.Web.Services;

namespace IPop.Web.Components.Mail;

/// Cleaning up drafts: the old one after a send, and "Discard".
public partial class MailComposer
{
    /// The mail is out; its old draft must not linger in Drafts as a duplicate. Awaited, retried once, and the person
    /// is told when it still could not be removed.
    private async Task RemoveSentDraftAsync(Guid draftId)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                if (await MailSvc.DiscardDraftAsync(draftId) is { Success: true }) return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine($"mail draft cleanup failed: {ex}");
            }
            if (attempt == 0) await Task.Delay(400);
        }
        Toasts.Show("Your email was sent, but the old draft could not be removed. You can delete it from Drafts.", ToastKind.Warning);
    }

    private async Task DiscardDraft()
    {
        EndUploads(discard: true); // before the first await: a file arriving now would save the draft again
        CancelAutosave();
        dirtySince = null;
        _ = ClearUnloadStashAsync();
        await WaitForSaveAsync();
        if (editingDraftId.HasValue)
            await MailSvc.DiscardDraftAsync(editingDraftId.Value);
        Close();
        await OnDiscard.InvokeAsync();
    }
}
