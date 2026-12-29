using IPop.Web.Services;

namespace IPop.Web.Components.Mail;

/// Storing a message in its draft, and cleaning up drafts: the old one after a send, and "Discard".
public partial class MailComposer
{
    /// Call it holding saveGate. The HTTP calls are never cancelled: a POST dropped mid-flight may still have created the
    /// draft, and the next save would then create a second one. The slot is read after the gate, so a previous save's
    /// POST id is already there.
    private async Task<bool> StoreDraftAsync(DraftSlot slot, MailSendRequest req)
    {
        if (slot.Id is { } draftId) return (await MailSvc.UpdateDraftAsync(draftId, req))?.Success == true;
        if (await MailSvc.SaveDraftAsync(req) is not { Success: true } res) return false;
        slot.Id = res.MailId;
        return true;
    }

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
        // Another message may be opened during the waits below: only this one is discarded and closed.
        var (mine, slot) = (session, draftSlot);
        slot.Discarded = true;
        await WaitForSaveAsync();
        if (slot.Id is { } draftId)
        {
            slot.Id = null;
            try { await MailSvc.DiscardDraftAsync(draftId); }
            catch (Exception ex)
            {
                // No connection. The window closes all the same: nothing typed in it would be saved any more.
                Console.Error.WriteLine($"mail draft not removed: {ex}");
                Toasts.Show("The draft could not be removed. You can delete it from Drafts.", ToastKind.Warning);
            }
        }
        if (mine == session) CloseWindow();
        await OnDiscard.InvokeAsync();
    }
}
