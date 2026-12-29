using IPop.Web.Services;

namespace IPop.Web.Components.Mail;

/// Sending (now or scheduled). A send belongs to the message it was started for: everything it needs is taken the moment
/// Send is pressed, and the window is touched only while that same message is still in it. The window is one instance for
/// the whole session, so by the time a slow server answers it may be closed or hold another email.
public partial class MailComposer
{
    private sealed record Invite(string Title, DateTime Start, DateTime End, string Location, int ReminderMin,
        List<MemberSearchRow> People, List<MailGroupSummary> Groups);

    /// <summary>One message on its way out.</summary>
    private sealed record Outgoing(int Session, DraftSlot Slot, Guid? Sender, MailSendRequest Request, Guid? ForwardOf, Invite? Meeting, bool NeedsCount)
    {
        public bool Scheduled => Request.ScheduledAt.HasValue;
        /// For messages about a mail that is no longer on screen.
        public string Name => Request.Subject.Trim() is not { Length: > 0 } s ? "Your email" : $"“{(s.Length > 60 ? s[..60] + "…" : s)}”";
    }

    /// <summary>What came of it. No Sent and no Problem: the person said no to the recipient count, or left it unanswered.</summary>
    private sealed record Delivery(SendMailResult? Sent, string? Problem = null, ToastKind Kind = ToastKind.Error);

    /// The drafts of the messages on their way out (a slot gets its id late when the first save was still running).
    private readonly List<DraftSlot> goingOut = [];
    private bool gone;

    private Outgoing TakeOutgoing(DateTime? scheduledAt) => new(session, draftSlot, Auth.Me?.UserId, BuildRequest(scheduledAt), forwardOfId,
        isMeeting ? new Invite(subject, meetingStart, meetingEnd, meetingLocation, meetingReminderMin, [.. toRows, .. ccRows], [.. toGroups, .. ccGroups]) : null,
        GroupCount > 0 || TypedCount > MailLimits.ConfirmAbove);

    private bool OnScreen(Outgoing mail) => IsOpen && mail.Session == session;

    /// Editing a draft whose mail is just going out would end as a second copy, or as edits nobody gets.
    private bool RefuseWhileBeingSent(Guid draftId)
    {
        if (!goingOut.Any(s => s.Id == draftId)) return false;
        Toasts.Show("This email is being sent, so it can't be opened right now.", ToastKind.Info);
        return true;
    }

    private async Task DoSendAsync(DateTime? scheduledAt)
    {
        if (sending) return;
        // Ctrl+Enter bypasses the disabled button: a send now would go out without the file
        // still uploading (it then landed on a closed composer and was orphaned).
        if (Uploading)
        {
            Toasts.Show("Wait for the upload to finish, then send.", ToastKind.Warning);
            return;
        }
        if (toRows.Count == 0 && ccRows.Count == 0 && bccRows.Count == 0 && GroupCount == 0)
        {
            Toasts.Show("Please add at least one recipient.", ToastKind.Warning);
            return;
        }
        if (isMeeting && meetingEnd <= meetingStart)
        {
            Toasts.Show("The meeting must end after it starts.", ToastKind.Warning);
            return;
        }

        CancelAutosave();
        sending = true;
        StateHasChanged();
        var mail = TakeOutgoing(scheduledAt);
        goingOut.Add(mail.Slot);
        DateTime? dirtyBeforeSend = null;
        try
        {
            // The last keystrokes may still be in the editor's debounce: take its current content.
            if (rteRef is { } editor)
            {
                var html = await editor.CurrentHtmlAsync();
                mail = mail with { Request = mail.Request with { Body = html } };
                if (OnScreen(mail)) body = html;
            }
            await WaitForSaveAsync();
            // Nothing is "unsaved" while the send is in flight; restored below if the send fails.
            if (OnScreen(mail)) (dirtyBeforeSend, dirtySince) = (dirtySince, null);

            var result = await DeliverAsync(mail);
            if (result.Sent is { } sent) await AfterSentAsync(mail, sent);
            else if (OnScreen(mail))
            {
                if (result.Problem is { } problem) Toasts.Show(problem, result.Kind);
            }
            else if (!mail.Slot.Discarded) await BackToDraftsAsync(mail, result.Problem);
            else if (result.Problem is not null) Toasts.Show($"{mail.Name} wasn't sent. {result.Problem}", result.Kind);
        }
        finally
        {
            goingOut.Remove(mail.Slot);
            if (mail.Session == session) sending = false;
            // Not sent (error, cancelled confirm, …): the message is unsaved again.
            if (OnScreen(mail) && dirtyBeforeSend is not null && dirtySince is null) OnContentChanged();
            StateHasChanged();
        }
    }

    private async Task<Delivery> DeliverAsync(Outgoing mail)
    {
        try
        {
            SendMailResult? res = null;
            // Big or group mail: the server counts (deduped, groups expanded) and the user confirms
            // that exact number. If it changed in between, the server asks again.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                int? confirmed = null;
                if (mail.NeedsCount || res?.Code == "confirm_required")
                {
                    var p = await MailSvc.PreviewRecipientsAsync(mail.Request);
                    if (p is null) return new(null, "Couldn't count the recipients. Try again.");
                    if (OnScreen(mail)) preview = p;
                    if (p.Invalid.Count > 0)
                        return new(null, p.Invalid.Any(i => i.StartsWith("group:"))
                            ? "One of the groups no longer exists. Remove it and try again."
                            : "Some recipients don't exist or are no longer active. Remove them and try again.");
                    if (p.Total == 0) return new(null, "Nobody to send to: everyone in these groups is inactive.", ToastKind.Warning);
                    if (p.Total > p.Limit)
                        return new(null, $"This mail would go to {p.Total:N0} people. The limit is {p.Limit:N0} per mail. Remove {p.Total - p.Limit:N0} or split it into several mails.");
                    if (p.NeedsConfirm)
                    {
                        // Only the person looking at this message can say yes to it.
                        if (!OnScreen(mail) || !await AskConfirmAsync(p, mail.Scheduled)) return new(null);
                        confirmed = p.Total;
                    }
                }
                var request = mail.Request with { ConfirmedRecipientCount = confirmed };
                res = mail.ForwardOf is { } original
                    ? await MailSvc.ForwardAsync(original, request)
                    : await MailSvc.SendAsync(request);
                if (res?.Code != "confirm_required") break;
            }
            return res?.Success == true ? new(res) : new(null, res?.Error ?? MailUploadBridge.SendFailedMessage);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"mail send failed: {ex}");
            return new(null, MailUploadBridge.SendFailedMessage);
        }
    }

    private async Task AfterSentAsync(Outgoing mail, SendMailResult sent)
    {
        try
        {
            if (mail.Slot.Id is { } draftId) await RemoveSentDraftAsync(draftId);

            // Awaited so a failure is visible; the meeting links back through SourceMailId.
            var meetingCreated = mail.Meeting is null;
            if (mail.Meeting is { } invite && sent.MailId is { } mailId) meetingCreated = await CreateMeetingAsync(invite, mailId);
            else if (mail.Meeting is not null) Toasts.Show("Email sent, but meeting creation failed.", ToastKind.Error);

            if (meetingCreated)
                Toasts.Show(mail.Request.ScheduledAt is { } at
                    ? $"Email scheduled for {at.ToLocalTime():dd MMM yyyy HH:mm}."
                    : mail.Meeting is not null ? "Meeting invitation sent." : "Email sent.", ToastKind.Success);

            if (OnScreen(mail))
            {
                sending = false;
                dirtySince = null;
                _ = ClearUnloadStashAsync();
                Close();
            }
            await OnSent.InvokeAsync();
        }
        // The mail is out: nothing after that may read as "not sent".
        catch (Exception ex) { Console.Error.WriteLine($"after mail send: {ex}"); }
    }

    /// Not sent, and its window is closed or holds another email: the text must not be lost, nor cover what is open now.
    private async Task BackToDraftsAsync(Outgoing mail, string? problem)
    {
        var what = mail.Scheduled ? "scheduled" : "sent";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) await Task.Delay(1000 * attempt);
            // Signed out, or someone else signed in: this is not their mail to save.
            if (gone || Auth.Me?.UserId != mail.Sender) return;
            if (!await TryStoreAsync(mail)) continue;
            Toasts.Show(problem switch
            {
                null => $"{mail.Name} wasn't {what}: the number of recipients was not confirmed. It is in Drafts.",
                MailUploadBridge.SendFailedMessage => $"{mail.Name} wasn't {what}. It is in Drafts, open it to try again.",
                _ => $"{mail.Name} wasn't {what}. It is in Drafts. {problem}",
            }, problem is null ? ToastKind.Warning : ToastKind.Error);
            await OnDiscard.InvokeAsync(); // the lists show drafts too
            return;
        }
        Toasts.ShowUndo($"{mail.Name} wasn't {what} and couldn't be saved to Drafts. Check your connection before you close iPop.",
            () => InvokeAsync(() => BackToDraftsAsync(mail, problem)), "Try again", ms: 10 * 60_000, icon: "triangle-alert");
    }

    private async Task<bool> TryStoreAsync(Outgoing mail)
    {
        await saveGate.WaitAsync();
        try { return await StoreDraftAsync(mail.Slot, mail.Request with { ScheduledAt = null }); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"unsent mail not saved: {ex}");
            return false;
        }
        finally { saveGate.Release(); }
    }

    private async Task<bool> CreateMeetingAsync(Invite invite, Guid mailId)
    {
        try
        {
            // Resolve current To/Cc group membership, not stale chip counts. Bcc remains private.
            var attendeeNiks = invite.People.Select(MailRecipientKey.ToMeetingAttendee).ToList();
            foreach (var group in invite.Groups.DistinctBy(g => (g.Kind, g.Id)))
            {
                var detail = await MailSvc.GetGroupAsync(group.Kind, group.Id);
                if (detail is null)
                {
                    Toasts.Show("Email sent, but meeting creation failed.", ToastKind.Error);
                    return false;
                }
                attendeeNiks.AddRange(detail.Members.Where(m => m.IsActive).Select(m => m.UserId?.ToString() ?? m.Nik));
            }
            attendeeNiks = attendeeNiks.Distinct().ToList();
            // A recipient row may carry a user id instead of a NIK (mailto: lookups); the meeting API takes ids in attendeeIds.
            var attendeeIds = attendeeNiks.Where(k => Guid.TryParse(k, out _)).Select(Guid.Parse).ToList();
            attendeeNiks = attendeeNiks.Where(k => !Guid.TryParse(k, out _)).ToList();

            using var res = await Auth.SendAsync(HttpMethod.Post, "/api/meetings", new
            {
                title = string.IsNullOrWhiteSpace(invite.Title) ? "Meeting" : invite.Title,
                startAt = invite.Start.ToUniversalTime(),
                endAt = invite.End.ToUniversalTime(),
                timeZone = (string?)null,
                location = string.IsNullOrWhiteSpace(invite.Location) ? null : invite.Location,
                link = (string?)null,
                attendeeIds = (IReadOnlyList<Guid>?)(attendeeIds.Count > 0 ? attendeeIds : null),
                requiredIds = (IReadOnlyList<Guid>?)null,
                attendeeNiks,
                reminderMinutes = invite.ReminderMin,
                roomId = (Guid?)null,
                sourceMailId = mailId,
            });
            if (!res.IsSuccessStatusCode)
                Toasts.Show("Email sent, but meeting creation failed.", ToastKind.Error);
            return res.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            // Mail is already sent: close normally so retry cannot send it a second time.
            Console.Error.WriteLine($"meeting creation failed: {ex}");
            Toasts.Show("Your email was sent, but the meeting invitation could not be created.", ToastKind.Error);
            return false;
        }
    }
}
