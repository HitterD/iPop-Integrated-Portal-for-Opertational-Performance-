using IPop.Web.Services;

namespace IPop.Web.Components.Mail;

/// A message that was not sent and whose window is closed or holds another email: it goes back to Drafts. While that does
/// not work either, this list holds the only copy of it. It is tried again until it is saved; the toast only tells.
public partial class MailComposer
{
    private sealed class Unsaved(Outgoing mail, string? problem)
    {
        public Outgoing Mail { get; } = mail;
        public string? Problem { get; } = problem;
        /// Where it is saved. Its own draft, until the person opens that draft again: then a new one.
        public DraftSlot Slot { get; set; } = mail.Slot;
        public bool Apart => Slot != Mail.Slot;
        public Guid Toast { get; set; }
    }

    private readonly List<Unsaved> unsaved = [];

    /// The text must not be lost, nor cover what is open now.
    private async Task BackToDraftsAsync(Outgoing mail, string? problem)
    {
        var it = new Unsaved(mail, problem);
        unsaved.Add(it);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) await Task.Delay(1000 * attempt);
            if (await TrySaveUnsentAsync(it)) return;
        }
        SayNotSaved(it);
        _ = KeepSavingAsync(it);
    }

    private async Task KeepSavingAsync(Unsaved it)
    {
        for (var wait = 5; unsaved.Contains(it); wait = Math.Min(wait * 2, 60))
        {
            await Task.Delay(TimeSpan.FromSeconds(wait));
            await TrySaveUnsentAsync(it);
        }
    }

    private void SayNotSaved(Unsaved it) => it.Toast = Toasts.ShowUndo(
        $"{it.Mail.Name} wasn't {What(it.Mail)} and isn't in Drafts yet. iPop keeps trying to save it, so don't close iPop.",
        () => InvokeAsync(async () => { if (!await TrySaveUnsentAsync(it)) SayNotSaved(it); }), "Try again", ms: 10 * 60_000, icon: "triangle-alert");

    /// <summary>False: not saved, still in the list.</summary>
    private async Task<bool> TrySaveUnsentAsync(Unsaved it)
    {
        await saveGate.WaitAsync();
        try
        {
            while (unsaved.Contains(it))
            {
                // Signed out, or someone else signed in: this is not their mail to save.
                if (gone || Auth.Me?.UserId != it.Mail.Sender) { unsaved.Remove(it); return true; }
                var slot = it.Slot;
                if (!await StoreUnsentAsync(slot, it.Mail.Request with { ScheduledAt = null })) return false;
                // Its draft was opened during this save, so the window does not show this text: once more, as its own draft.
                if (slot == it.Slot) break;
            }
            if (!unsaved.Remove(it)) return true; // saved by the other try (timer, "Try again")
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"unsent mail not saved: {ex}");
            return false;
        }
        finally { saveGate.Release(); }

        Toasts.DismissImmediate(it.Toast);
        var place = it.Apart ? "It is in Drafts as a separate copy" : "It is in Drafts";
        Toasts.Show(it.Problem switch
        {
            null => $"{it.Mail.Name} wasn't {What(it.Mail)}: the number of recipients was not confirmed. {place}.",
            MailUploadBridge.SendFailedMessage => $"{it.Mail.Name} wasn't {What(it.Mail)}. {place}, open it to try again.",
            _ => $"{it.Mail.Name} wasn't {What(it.Mail)}. {place}. {it.Problem}",
        }, it.Problem is null ? ToastKind.Warning : ToastKind.Error);
        await OnDiscard.InvokeAsync(); // the lists show drafts too
        return true;
    }

    /// The old draft may be deleted in the meantime: the text is then saved as a new one.
    private async Task<bool> StoreUnsentAsync(DraftSlot slot, MailSendRequest req)
    {
        if (slot.Id is { } draftId)
        {
            var res = await MailSvc.UpdateDraftAsync(draftId, req);
            if (res?.Code != "draft_not_found") return res?.Success == true;
            slot.Id = null;
        }
        return await StoreDraftAsync(slot, req);
    }

    /// The draft of an unsaved message is opened: from here on it belongs to the window, whatever is typed there is newer.
    private void KeepUnsavedApart(Guid draftId)
    {
        foreach (var it in unsaved.Where(u => u.Slot.Id == draftId)) it.Slot = new DraftSlot();
    }

    private static string What(Outgoing mail) => mail.Scheduled ? "scheduled" : "sent";
}
