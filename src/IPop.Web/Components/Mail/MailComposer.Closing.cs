using IPop.Web.Services;

namespace IPop.Web.Components.Mail;

/// Closing the window (or opening another message in it) keeps what was typed: it goes to Drafts, and into the list of
/// MailComposer.Unsent.cs until it is really there.
public partial class MailComposer
{
    /// No subject, recipients or files: worth a draft only if something is written in it.
    private bool OnlyBody => string.IsNullOrWhiteSpace(subject) && toRows.Count + ccRows.Count + bccRows.Count + GroupCount == 0 && composerAtts.Count == 0;

    /// Closing keeps the message: anything unsaved goes to Drafts (Discard is the bin button).
    public void Close()
    {
        EndUploads();
        KeepTyped();
        CloseWindow();
    }

    /// The message is sent or thrown away: nothing of it is saved any more.
    private void CloseWindow()
    {
        EndUploads(discard: true);
        CancelAutosave();
        dirtySince = null;
        IsOpen = false;
        showCustomScheduleModal = false;
        ResolveConfirm(false);
        IsOpenChanged.InvokeAsync(false);
    }

    /// Call it while the message is still in the window. A message being sent looks after itself (MailComposer.Sending.cs).
    private void KeepTyped()
    {
        CancelAutosave();
        if (IsOpen && !sending && !draftSlot.Discarded)
            _ = KeepTypedAsync(TakeOutgoing(null), dirtySince is not null, OnlyBody, AsDraft(), rteRef?.PendingHtmlAsync());
        dirtySince = null;
    }

    private async Task KeepTypedAsync(Outgoing mail, bool changed, bool onlyBody, Func<MailDetail, string, MailDetail> asDraft, Task<string?>? lastWords)
    {
        // The editor reports typing after 200 ms: words typed just before closing are only in there.
        if (lastWords is not null && await lastWords is { } html)
        {
            mail = mail with { Request = mail.Request with { Body = html } };
            if (mail.Session == session)
            {
                body = html;
                _ = StashForUnloadAsync();
            }
        }
        else if (!changed) return;
        var text = mail.Request.Body;
        if (onlyBody && IsBodyEmpty(text)) return;
        await KeepAsync(new Unsaved(mail, null, d => asDraft(d, text)));
    }

    /// The open message as its stored draft would look with everything in the window saved.
    private Func<MailDetail, string, MailDetail> AsDraft()
    {
        var req = BuildRequest();
        List<MailRecipient> people = [.. People(toRows, "to"), .. People(ccRows, "cc"), .. People(bccRows, "bcc")];
        List<RecipientGroupCount> groups = [.. Groups(toGroups, "to"), .. Groups(ccGroups, "cc"), .. Groups(bccGroups, "bcc")];
        List<MailAttachment> files = [.. composerAtts];
        return (stored, html) => stored with
        {
            Subject = req.Subject, Body = html, Importance = req.Importance ?? "normal", Recipients = people, RecipientGroups = groups,
            Attachments = files, LabelIds = req.LabelIds ?? [], OfficialTagIds = req.OfficialTagIds ?? [], DraftExtra = req.DraftExtra,
            HideRecipients = req.HideRecipients,
        };

        static IEnumerable<MailRecipient> People(List<MemberSearchRow> rows, string field)
            => rows.Select(r => new MailRecipient(r.UserId ?? Guid.Empty, r.Name, r.Nik, r.Email ?? "", field));
        static IEnumerable<RecipientGroupCount> Groups(List<MailGroupSummary> list, string field)
            => list.Select(g => new RecipientGroupCount(field, g.Kind, g.Id, g.Name, g.Count));
    }

    /// These drafts were deleted for good: what was still waiting to be saved in them goes too.
    public void ForgetUnsaved(IReadOnlyCollection<Guid> draftIds)
    {
        foreach (var it in unsaved.Where(u => u.Slot.Id is { } id && draftIds.Contains(id)).ToList())
        {
            unsaved.Remove(it);
            Toasts.DismissImmediate(it.Toast);
        }
    }

    /// The draft of a message that was closed with changes and is not saved yet is opened again: the window takes the
    /// changes over, so they are neither replaced by the older draft nor saved as a second one.
    private Func<MailDetail, MailDetail>? TakeBackTyped(Guid draftId)
    {
        if (unsaved.Find(u => u.Typed is not null && u.Mail.Slot.Id == draftId) is not { } it) return null;
        unsaved.Remove(it);
        Toasts.DismissImmediate(it.Toast);
        return it.Typed;
    }
}
