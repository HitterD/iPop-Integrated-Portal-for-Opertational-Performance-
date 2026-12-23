using IPop.Application.Mail;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Mail;
using IPop.Infrastructure.Notifications;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// Official tags reach the notification, and what it waits for ends with what the person does in Mail (BIGIS 473, contract
/// sections 4 and 9). Real gateway and real INotificationNeeds.
public sealed class MailNotificationNeedsTests : IDisposable
{
    private static readonly Guid Kpi = MailOfficialTags.Kpi, Sign = MailOfficialTags.Sign, Info = MailOfficialTags.Info, Urgent = MailOfficialTags.Urgent;

    private readonly TestDb t = new();
    private readonly User sam, bea, cal;
    private readonly CancellationTokenSource browser = new();

    public MailNotificationNeedsTests()
    {
        (sam, bea, cal) = (t.AddUser("SAM"), t.AddUser("BEA"), t.AddUser("CAL"));
        sam.Name = "GO SONNY GOZALI";
        t.Db.SaveChanges();
    }

    public void Dispose() { browser.Dispose(); t.Dispose(); }

    private sealed class Hasher : IPop.Application.Auth.IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string password, string hash) => false;
    }

    private sealed class Quiet : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    /// Records the token each call gets, then does the real thing.
    private sealed class Spy(INotificationNeeds inner) : INotificationNeeds
    {
        public List<bool> CanBeCancelled { get; } = [];
        public Task ResolveAsync(IReadOnlyCollection<Guid> u, string k, string n, CancellationToken ct) { CanBeCancelled.Add(ct.CanBeCanceled); return inner.ResolveAsync(u, k, n, ct); }
        public Task RequireAsync(IReadOnlyCollection<Guid> u, string k, string n, DateTime? until, CancellationToken ct) { CanBeCancelled.Add(ct.CanBeCanceled); return inner.RequireAsync(u, k, n, until, ct); }
    }

    private MailService Mail()
    {
        var db = t.Verify();
        return new MailService(db, new NotificationGatewayService(db, new Hasher(), NullLogger<NotificationGatewayService>.Instance, new Quiet()),
            needs: new NotificationNeeds(db, NullLogger<NotificationNeeds>.Instance));
    }

    private Task<int> Notify() => Mail().ProcessNotifyJobsAsync(default);

    private async Task<Guid> Send(string subject, params Guid[] tags)
    {
        var r = await Mail().SendAsync(sam.Id, new ComposeMailRequest(subject, "<p>x</p>", [bea.Nik], [cal.Nik], [], OfficialTagIds: tags), browser.Token);
        Assert.True(r.Success, r.Error);
        return r.MailId!.Value;
    }

    private async Task<Guid> Announce(string subject, params Guid[] tags) { var id = await Send(subject, tags); await Notify(); return id; }

    private async Task<Guid> Reply(User by, Guid to, DateTime? at = null)
    {
        var r = await Mail().SendAsync(by.Id, new ComposeMailRequest("Re: x", "<p>ok</p>", [sam.Nik], [], [], InReplyToId: to, ScheduledAt: at), browser.Token);
        Assert.True(r.Success, r.Error);
        return r.MailId!.Value;
    }

    private NotificationDelivery Row(User u, Guid mail) => t.Verify().NotificationDeliveries.Single(d => d.UserId == u.Id && d.TargetKey == $"mail:{mail:D}");
    private bool Open(User u, Guid mail) => Row(u, mail) is { Needs: not null, NeedsResolvedAt: null };
    private NotificationRequest Request(Guid mail) => t.Verify().NotificationRequests.Single(r => r.IdempotencyKey == $"mail-new-{mail:N}");

    // ── what is sent ──

    [Fact]
    public async Task The_stored_tags_go_along_and_the_title_is_the_senders_name()
    {
        var mail = await Announce("[URGENT][KPI] Budget", Urgent, Kpi);
        var req = Request(mail);
        Assert.Equal(("Go Sonny Gozali", (short)5, "mail.new", "normal", $"/mail?mailId={mail}"), (req.Title, req.TagMask, req.EventType, req.Priority, req.TargetUrl));
        Assert.Equal(("urgent", "urgent"), (Row(bea, mail).Level, Row(bea, mail).Needs));
    }

    [Fact]
    public async Task Each_official_tag_has_its_own_level_and_only_SIGN_and_URGENT_wait()
    {
        foreach (var (id, name, needs) in new[] { (Kpi, "KPI", null), (Info, "INFO", null), (Sign, "SIGN", "sign"), (Urgent, "URGENT", "urgent") })
        {
            var row = Row(bea, await Announce($"[{name}] x", id));
            Assert.Equal((name.ToLowerInvariant(), needs), (row.Level, row.Needs));
        }
    }

    [Fact]
    public async Task A_typed_tag_and_a_tag_admin_added_do_nothing_and_a_renamed_one_still_works()
    {
        var typed = await Announce("[URGENT] typed");
        Assert.Equal(((short)0, null, null), (Request(typed).TagMask, Row(bea, typed).Level, Row(bea, typed).Needs));

        var own = new MailTag { Id = Guid.NewGuid(), Name = "AUDIT", NormalizedName = "AUDIT", Color = "#e5372b", IsActive = true, SortOrder = 9 };
        t.Db.MailTags.Add(own);
        t.Db.MailTags.Single(x => x.Id == Urgent).Name = "ASAP";
        t.Db.SaveChanges();
        Assert.Equal(0, Request(await Announce("[AUDIT] x", own.Id)).TagMask);
        Assert.Equal("urgent", Row(bea, await Announce("[ASAP] x", Urgent)).Needs);
    }

    // ── URGENT: a reply ends it ──

    [Fact]
    public async Task Replying_ends_URGENT_for_that_person_only_and_reading_does_not()
    {
        var (mail, other) = (await Announce("[URGENT] x", Urgent), await Announce("[URGENT] y", Urgent));
        await Mail().MarkReadAsync(bea.Id, mail, default);
        Assert.True(Open(bea, mail));
        await Reply(bea, mail);
        Assert.False(Open(bea, mail));
        Assert.True(Open(cal, mail));
        Assert.True(Open(bea, other));
    }

    [Fact]
    public async Task Replying_does_not_end_SIGN()
    {
        var (sign, both) = (await Announce("[SIGN] x", Sign), await Announce("[SIGN][URGENT] x", Sign, Urgent));
        await Reply(bea, sign);
        await Reply(bea, both);
        Assert.True(Open(bea, sign));
        Assert.True(Open(bea, both));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_scheduled_reply_ends_URGENT_only_once_it_leaves(bool sendNow)
    {
        var mail = await Announce("[URGENT] x", Urgent);
        var reply = await Reply(bea, mail, DateTime.UtcNow.AddHours(2));
        Assert.True(Open(bea, mail));
        if (sendNow) Assert.True((await Mail().SendScheduledImmediatelyAsync(bea.Id, reply, browser.Token)).Success);
        else
        {
            t.Db.Mails.Single(m => m.Id == reply).ScheduledAt = DateTime.UtcNow.AddMinutes(-1);
            t.Db.SaveChanges();
            Assert.Equal(1, await Mail().DeliverDueScheduledMailsAsync(browser.Token));
        }
        Assert.False(Open(bea, mail));
    }

    [Fact]
    public async Task A_forward_and_an_out_of_office_reply_do_not_end_URGENT()
    {
        t.Db.MailAutoReplySettings.Add(new MailAutoReplySetting { Id = Guid.NewGuid(), UserId = bea.Id, IsEnabled = true, Message = "Away" });
        t.Db.SaveChanges();
        var mail = await Announce("[URGENT] x", Urgent);
        Assert.Contains(t.Verify().Mails, m => m.InReplyToId == mail && m.SenderId == bea.Id);
        Assert.True((await Mail().ForwardAsync(cal.Id, mail, new ComposeMailRequest("Fwd: x", "<p>x</p>", [sam.Nik], [], []), default)).Success);
        Assert.True(Open(bea, mail));
        Assert.True(Open(cal, mail));
    }

    // ── deleting your own copy ──

    [Theory]
    [InlineData("delete")]
    [InlineData("move")]
    [InlineData("bulk-delete")]
    [InlineData("bulk-move")]
    public async Task Deleting_your_own_copy_ends_SIGN_and_URGENT_for_you_alone(string how)
    {
        var (sign, urgent) = (await Announce("[SIGN] x", Sign), await Announce("[URGENT] x", Urgent));
        foreach (var id in new[] { sign, urgent })
            switch (how)
            {
                case "delete": await Mail().DeleteAsync(bea.Id, id, browser.Token); break;
                case "move": await Mail().MoveToFolderAsync(bea.Id, id, MailFolder.Trash, browser.Token); break;
                case "bulk-delete": await Mail().BulkDeleteAsync(bea.Id, [id], browser.Token); break;
                default: await Mail().BulkMoveAsync(bea.Id, [id], MailFolder.Trash, browser.Token); break;
            }
        Assert.False(Open(bea, sign));
        Assert.False(Open(bea, urgent));
        Assert.Null(Row(bea, sign).ReadAt);
        Assert.True(Open(cal, sign));
        Assert.True(Open(cal, urgent));
    }

    [Fact]
    public async Task Archiving_and_the_sender_deleting_their_copy_leave_it_open()
    {
        var mail = await Announce("[SIGN] x", Sign);
        await Mail().MoveToFolderAsync(bea.Id, mail, MailFolder.Archive, default);
        await Mail().BulkMoveAsync(cal.Id, [mail], MailFolder.Archive, default);
        await Mail().DeleteAsync(sam.Id, mail, default);
        Assert.True(Open(bea, mail));
        Assert.True(Open(cal, mail));
    }

    /// The worker writes the notification a moment after the send (or minutes later, on a retry).
    [Fact]
    public async Task What_happened_before_the_notification_was_written_counts_too()
    {
        var (urgent, sign) = (await Send("[URGENT] x", Urgent), await Send("[SIGN] x", Sign));
        await Reply(bea, urgent);
        await Mail().DeleteAsync(cal.Id, urgent, default);
        await Mail().DeleteAsync(cal.Id, sign, default);
        var gone = await Send("[SIGN] y", Sign);
        await Mail().DeleteAsync(cal.Id, gone, default);
        await Mail().DeleteAsync(cal.Id, gone, default);   // for good: no longer a recipient, so never notified
        await Notify();
        Assert.DoesNotContain(t.Verify().NotificationDeliveries, d => d.UserId == cal.Id && d.TargetKey == $"mail:{gone:D}");
        Assert.False(Open(bea, urgent));
        Assert.False(Open(cal, urgent));
        Assert.False(Open(cal, sign));
        Assert.True(Open(bea, sign));
    }

    // ── invitations ──

    private DateTime Invite(Guid mail, User organizer, string status = MeetingStatus.Active, string beaAnswer = "pending", int endsInHours = 3)
    {
        var end = new DateTime(DateTime.UtcNow.AddHours(endsInHours).Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        var m = new Meeting { Id = Guid.NewGuid(), Title = "Sync", StartAt = end.AddHours(-1), EndAt = end, OrganizerId = organizer.Id, SourceMailId = mail, Status = status, CreatedAt = DateTime.UtcNow };
        t.Db.Meetings.Add(m);
        t.Db.MeetingAttendees.Add(new MeetingAttendee { Id = Guid.NewGuid(), MeetingId = m.Id, UserId = bea.Id, RsvpStatus = beaAnswer });
        t.Db.SaveChanges();
        return end;
    }

    [Fact]
    public async Task A_mail_invitation_waits_for_an_answer_from_the_invited_until_the_meeting_ends()
    {
        var mail = await Send("Sync");
        var end = Invite(mail, sam);
        await Notify();
        Assert.Equal(("rsvp", end), (Row(bea, mail).Needs, Row(bea, mail).NeedsUntil!.Value));
        Assert.Null(Row(cal, mail).Needs);   // got the mail, was not invited
    }

    [Theory]
    [InlineData(MeetingStatus.Cancelled, "pending", 3)]
    [InlineData(MeetingStatus.Active, "accept", 3)]
    [InlineData(MeetingStatus.Active, "pending", -1)]
    public async Task A_cancelled_answered_or_finished_invitation_waits_for_nothing(string status, string answer, int endsInHours)
    {
        var mail = await Send("Sync");
        Invite(mail, sam, status, answer, endsInHours);
        await Notify();
        Assert.Null(Row(bea, mail).Needs);
    }

    [Fact]
    public async Task Someone_elses_meeting_cannot_claim_the_mail_and_SIGN_stays_SIGN()
    {
        var mail = await Send("Sync");
        Invite(mail, cal);
        var sign = await Send("[SIGN] Sync", Sign);
        Invite(sign, sam);
        await Notify();
        Assert.Null(Row(bea, mail).Needs);
        Assert.Equal("sign", Row(bea, sign).Needs);
    }

    // ── never in the way ──

    [Fact]
    public async Task Every_call_runs_to_the_end_even_when_the_browser_is_gone()
    {
        var db = t.Verify();
        var spy = new Spy(new NotificationNeeds(db, NullLogger<NotificationNeeds>.Instance));
        var svc = new MailService(db, new NotificationGatewayService(db, new Hasher(), NullLogger<NotificationGatewayService>.Instance, new Quiet()), needs: spy);
        var mail = await Send("[URGENT] x", Urgent);
        Invite(mail, sam);
        await svc.ProcessNotifyJobsAsync(browser.Token);
        await svc.SendAsync(bea.Id, new ComposeMailRequest("Re: x", "<p>ok</p>", [sam.Nik], [], [], InReplyToId: mail), browser.Token);
        await svc.DeleteAsync(cal.Id, mail, browser.Token);
        Assert.True(spy.CanBeCancelled.Count >= 3);
        Assert.DoesNotContain(true, spy.CanBeCancelled);
    }

    [Fact]
    public async Task A_failing_lookup_never_fails_the_delete()
    {
        var mail = await Announce("[SIGN] x", Sign);
        var broken = t.Verify();
        broken.Dispose();
        var svc = new MailService(t.Verify(), needs: new NotificationNeeds(broken, NullLogger<NotificationNeeds>.Instance));
        Assert.True((await svc.DeleteAsync(bea.Id, mail, default)).Success);
        Assert.Equal("trash", t.Verify().MailRecipients.Single(r => r.MailId == mail && r.UserId == bea.Id).Folder);
    }
}
