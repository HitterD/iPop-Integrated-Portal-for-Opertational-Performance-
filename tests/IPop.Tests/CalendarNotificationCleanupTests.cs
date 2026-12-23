using IPop.Api.Endpoints;
using IPop.Application.Auth;
using IPop.Application.Notifications;
using IPop.Application.Tickets;
using IPop.Core.Entities;
using IPop.Infrastructure.Meetings;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Tickets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static IPop.Api.Endpoints.CalendarEndpoints;

namespace IPop.Tests;

/// Audit 2026-12-23, S1 + S2 for the calendar: whoever loses access loses their notifications, a deleted event leaves
/// "Message deleted", and nobody else notices.
public class CalendarNotificationCleanupTests
{
    private const string Deleted = "Message deleted";

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string hash, string password) => hash == password;
    }

    private sealed class Quiet : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static NotificationGatewayService Gateway(IPopDbContext db) =>
        new(db, new Hasher(), NullLogger<NotificationGatewayService>.Instance, new Quiet(), new PushQueue());

    /// Org invites Andi and Budi; Pia acts on Andi's behalf, Rio on Budi's.
    private sealed class World : IDisposable
    {
        public TestDb T { get; } = new();
        public User Org { get; }
        public User Andi { get; }
        public User Budi { get; }
        public User Pia { get; }
        public User Rio { get; }
        public DateTime At { get; } = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(2).AddHours(3), DateTimeKind.Utc);

        public World()
        {
            (Org, Andi, Budi, Pia, Rio) = (T.AddUser("O1"), T.AddUser("A1"), T.AddUser("B1"), T.AddUser("P1"), T.AddUser("R1"));
            foreach (var (owner, assistant) in new[] { (Andi, Pia), (Budi, Rio) })
                T.Db.CalendarDelegates.Add(new CalendarDelegate { Id = Guid.NewGuid(), OwnerId = owner.Id, DelegateId = assistant.Id, Level = DelegateLevel.Full, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            T.Db.SaveChanges();
        }

        private SaveEventRequest Form(string title, string? repeat, User[] people) =>
            new(title, At, At.AddHours(1), Location: "Lantai 3", Recurrence: repeat, AttendeeIds: people.Select(p => p.Id).ToList());

        public async Task<CalendarEvent> InviteAsync(string title, string? repeat = null, params User[] people)
        {
            using var db = T.Verify();
            var (r, ev, invited) = await CreateSeriesAsync(db, Org.Id, Form(title, repeat, people), default);
            Assert.Equal(SaveResult.Ok, r);
            await NotifyInvitedAsync(db, Gateway(db), ev!, Org.Id, invited, null, default);
            return ev!;
        }

        public async Task KeepOnlyAsync(CalendarEvent ev, params User[] people)
        {
            using var db = T.Verify();
            var (r, saved, invited) = await UpdateEventAsync(db, ev.Id, Org.Id, Form(ev.Title, null, people), default);
            Assert.Equal(SaveResult.Ok, r);
            await NotifyInvitedAsync(db, Gateway(db), saved!, Org.Id, invited, null, default);
        }

        public async Task RemindAsync(Guid meetingId, params User[] people)
        {
            using var db = T.Verify();
            foreach (var p in people) db.MeetingReminders.Add(new MeetingReminder { Id = Guid.NewGuid(), MeetingId = meetingId, UserId = p.Id, SendAt = DateTime.UtcNow.AddMinutes(-1) });
            db.SaveChanges();
            Assert.Equal(people.Length, await MeetingReminderWorker.ProcessDueRemindersAsync(db, Gateway(db), default));
        }

        public List<(string Title, string Body)> Inbox(User u)
        {
            using var db = T.Verify();
            return db.NotificationDeliveries.AsNoTracking().Where(d => d.UserId == u.Id).Select(d => new { d.Request.Title, d.Request.Body })
                .AsEnumerable().Select(x => (x.Title, x.Body)).OrderBy(x => x).ToList();
        }

        /// Whose toasts are told to close.
        public HashSet<Guid> Closing()
        {
            using var db = T.Verify();
            return db.PushJobs.AsNoTracking().Where(j => j.Kind == "close").Select(j => j.UserIds).AsEnumerable()
                .SelectMany(PushDispatcherIds).ToHashSet();
        }

        private static IEnumerable<Guid> PushDispatcherIds(string? ids) =>
            System.Text.RegularExpressions.Regex.Matches(ids ?? "", "[0-9a-fA-F]{8}-?([0-9a-fA-F]{4}-?){3}[0-9a-fA-F]{12}").Select(m => Guid.Parse(m.Value));

        public void Dispose() => T.Dispose();
    }

    // ---------------------------------------------------------------- taken off the event

    [Fact]
    public async Task Someone_taken_off_an_event_loses_its_notifications_and_so_does_their_assistant()
    {
        using var w = new World();
        var ev = await w.InviteAsync("Evaluation", null, w.Andi, w.Budi);
        await w.RemindAsync(ev.MeetingId!.Value, w.Andi, w.Budi);
        await w.InviteAsync("Other", null, w.Andi);
        var (budi, rio) = (w.Inbox(w.Budi), w.Inbox(w.Rio));
        Assert.Equal((3, 2, 2, 1), (w.Inbox(w.Andi).Count, w.Inbox(w.Pia).Count, budi.Count, rio.Count));

        await w.KeepOnlyAsync(ev, w.Budi);

        Assert.Equal(["Meeting invite: Other"], w.Inbox(w.Andi).Select(n => n.Title));
        Assert.Equal([$"Meeting invite for {w.Andi.Name}: Other"], w.Inbox(w.Pia).Select(n => n.Title));
        Assert.Equal(budi, w.Inbox(w.Budi));
        Assert.Equal(rio, w.Inbox(w.Rio));
        Assert.Equal([w.Andi.Id, w.Pia.Id], w.Closing().ToHashSet());
    }

    [Fact]
    public async Task Invited_again_means_notified_again()
    {
        using var w = new World();
        var ev = await w.InviteAsync("Evaluation", null, w.Andi, w.Budi);
        await w.KeepOnlyAsync(ev, w.Budi);
        await w.KeepOnlyAsync(ev, w.Budi, w.Andi);
        Assert.Single(w.Inbox(w.Andi));
        Assert.Single(w.Inbox(w.Pia));
    }

    /// The invitation was being written while the organizer took the person off, or cancelled.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_invitation_written_at_the_same_moment_is_taken_back(bool cancelled)
    {
        using var w = new World();
        var ev = await w.InviteAsync("Evaluation", null, w.Budi);
        using (var db = w.T.Verify())
        {
            if (cancelled) await db.Meetings.ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, MeetingStatus.Cancelled));
            await NotifyInvitedAsync(db, Gateway(db), ev, w.Org.Id, [w.Andi.Id], null, default);
        }
        if (cancelled) Assert.All(w.Inbox(w.Andi).Concat(w.Inbox(w.Pia)), n => Assert.Equal(Deleted, n.Body));
        else Assert.Empty(w.Inbox(w.Andi).Concat(w.Inbox(w.Pia)));
        Assert.Equal(cancelled ? 1 : 0, w.Inbox(w.Pia).Count);
    }

    // ---------------------------------------------------------------- event deleted

    [Fact]
    public async Task A_deleted_event_reads_Message_deleted_for_everyone_and_other_events_stay()
    {
        using var w = new World();
        var ev = await w.InviteAsync("Evaluation", null, w.Andi, w.Budi);
        await w.RemindAsync(ev.MeetingId!.Value, w.Andi, w.Org);
        await w.InviteAsync("Other", null, w.Andi);

        using (var db = w.T.Verify())
            Assert.Equal(SaveResult.Ok, (await DeleteEventAsync(db, ev.Id, w.Org.Id, default)).Item1);

        foreach (var u in new[] { w.Org, w.Andi, w.Budi, w.Pia, w.Rio })
        {
            Assert.NotEmpty(w.Inbox(u));
            Assert.All(w.Inbox(u), n => Assert.Equal(n.Title.EndsWith("Evaluation"), n.Body == Deleted));
        }
        Assert.Equal(new[] { w.Org.Id, w.Andi.Id, w.Budi.Id, w.Pia.Id, w.Rio.Id }.ToHashSet(), w.Closing());
    }

    [Fact]
    public async Task Cancelling_from_Calls_does_the_same_and_the_cancellation_notice_stays_readable()
    {
        using var w = new World();
        var ev = await w.InviteAsync("Evaluation", null, w.Andi);
        var mid = ev.MeetingId!.Value;
        using (var db = w.T.Verify())
        {
            Assert.Equal(MeetingEndpoints.CancelResult.Applied, (await MeetingEndpoints.ApplyCancelAsync(db, mid, w.Org.Id, default)).Result);
            await MeetingEndpoints.PublishBestEffortAsync(Gateway(db), null, "meeting.cancelled", "Meeting cancelled: Evaluation", "has been cancelled",
                [w.Andi.Id], "high", $"/calls?tab=scheduled&meeting={mid}");
            await CalendarNotifications.RecheckAsync(db, mid, [w.Andi.Id], null);
        }
        Assert.Equal([("Meeting cancelled: Evaluation", "has been cancelled"), ("Meeting invite: Evaluation", Deleted)], w.Inbox(w.Andi));
    }

    [Fact]
    public async Task Deleting_a_whole_series_reaches_its_one_invitation()
    {
        using var w = new World();
        var ev = await w.InviteAsync("Weekly", "D;C:3", w.Andi, w.Budi);
        using (var db = w.T.Verify())
            Assert.Equal((SaveResult.Ok, 3), (await DeleteSeriesAsync(db, ev.Id, w.Org.Id, "all", default)) is var r ? (r.Item1, r.Count) : default);
        Assert.Equal(Deleted, Assert.Single(w.Inbox(w.Andi)).Body);
        Assert.Equal(Deleted, Assert.Single(w.Inbox(w.Pia)).Body);
    }

    [Fact]
    public async Task A_deleted_personal_event_clears_the_text_of_its_reminder()
    {
        using var w = new World();
        var ids = new List<Guid>();
        using (var db = w.T.Verify())
        {
            foreach (var title in new[] { "Dentist", "Gym" })
            {
                var e = new CalendarEvent { Id = Guid.NewGuid(), Title = title, OwnerId = w.Org.Id, Type = "pribadi", StartAt = DateTime.UtcNow.AddMinutes(10), EndAt = DateTime.UtcNow.AddMinutes(40), ReminderMinutes = 15, CreatedAt = DateTime.UtcNow };
                db.CalendarEvents.Add(e);
                ids.Add(e.Id);
            }
            db.SaveChanges();
            Assert.Equal(2, await MeetingReminderWorker.ProcessDueEventRemindersAsync(db, Gateway(db), default));
            Assert.Equal(SaveResult.Ok, (await DeleteEventAsync(db, ids[0], w.Org.Id, default)).Item1);
        }
        var inbox = w.Inbox(w.Org);
        Assert.Equal(("Reminder: Dentist", Deleted), inbox[0]);
        Assert.Contains("Gym", inbox[1].Body);
    }

    // ---------------------------------------------------------------- access to the details revoked

    [Theory]
    [InlineData(null)]
    [InlineData(DelegateLevel.View)]
    public async Task An_assistant_who_loses_access_loses_the_forwarded_invitations_of_that_person_only(string? newLevel)
    {
        using var w = new World();
        await w.InviteAsync("Evaluation", null, w.Andi, w.Budi);
        await w.InviteAsync("Own invitation", null, w.Pia);
        using (var db = w.T.Verify())
        {
            // Pia also assists Budi, and was told about both.
            Assert.Equal(CalendarDelegateEndpoints.GrantResult.Granted, await CalendarDelegateEndpoints.GrantAsync(db, Gateway(db), null, w.Budi.Id, w.Pia.Id.ToString(), DelegateLevel.Full, w.Budi.Id, default));
        }
        await w.InviteAsync("Second", null, w.Andi, w.Budi);

        using (var db = w.T.Verify())
        {
            if (newLevel is null) Assert.True(await CalendarDelegateEndpoints.RevokeAsync(db, null, null, w.Andi.Id, w.Pia.Id.ToString(), w.Andi.Id, default));
            else Assert.Equal(CalendarDelegateEndpoints.GrantResult.Changed, await CalendarDelegateEndpoints.GrantAsync(db, null, null, w.Andi.Id, w.Pia.Id.ToString(), newLevel, w.Andi.Id, default));
        }

        Assert.Equal(new[] { $"{w.Budi.Name} shared their calendar with you", $"Meeting invite for {w.Budi.Name}: Second", "Meeting invite: Own invitation" }.Order(),
            w.Inbox(w.Pia).Select(n => n.Title).Order());
        Assert.Equal(2, w.Inbox(w.Andi).Count);
        Assert.Equal(2, w.Inbox(w.Rio).Count);
    }

    [Fact]
    public async Task The_notice_that_a_calendar_was_shared_goes_when_the_sharing_ends()
    {
        using var w = new World();
        using var db = w.T.Verify();
        Task Grant(User owner) => CalendarDelegateEndpoints.GrantAsync(db, Gateway(db), null, owner.Id, w.Org.Id.ToString(), DelegateLevel.View, owner.Id, default);
        await Grant(w.Andi);
        await Grant(w.Budi);
        await CalendarDelegateEndpoints.RevokeAsync(db, Gateway(db), null, w.Andi.Id, w.Org.Id.ToString(), w.Andi.Id, default);
        Assert.Equal(new[] { $"{w.Andi.Name} stopped sharing their calendar", $"{w.Budi.Name} shared their calendar with you" }.Order(),
            w.Inbox(w.Org).Select(n => n.Title).Order());
    }

    // ---------------------------------------------------------------- iDesk Zoom bookings

    [Fact]
    public async Task Zoom_bookings_follow_the_same_rules()
    {
        using var w = new World();
        using var db = w.T.Verify();
        var sync = new IdeskCalendarSync(db, null!, Gateway(db), null);
        var start = DateTime.UtcNow.AddMinutes(10);
        IdeskBooking Booking(params User[] people) => new("b-1", null, "Budget", null, start, start.AddHours(1), null, null, null, null,
            [new(w.Org.Nik, "Org", "BOOKER"), .. people.Select(p => new IdeskBookingAttendee(p.Nik, p.Name, "ATTENDEE"))], null);

        await sync.ApplyBookingAsync(Booking(w.Andi, w.Budi), false);
        Assert.Equal(3, await MeetingReminderWorker.ProcessDueEventRemindersAsync(db, Gateway(db), default));
        Assert.Equal(2, w.Inbox(w.Andi).Count);

        await sync.ApplyBookingAsync(Booking(w.Budi), true);
        Assert.Equal(["Zoom meeting cancelled"], w.Inbox(w.Andi).Select(n => n.Title));
        Assert.Equal(2, w.Inbox(w.Budi).Count);
        Assert.DoesNotContain(w.Inbox(w.Budi), n => n.Body == Deleted);

        await sync.CancelBookingAsync("b-1");
        Assert.Equal(2, w.Inbox(w.Budi).Count(n => n.Body == Deleted));
        Assert.Contains(w.Inbox(w.Budi), n => n.Title == "Zoom meeting cancelled" && n.Body.Contains("Budget"));
        Assert.DoesNotContain(w.Inbox(w.Andi), n => n.Body == Deleted);
    }
}
