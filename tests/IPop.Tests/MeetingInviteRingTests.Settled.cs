using System.Collections.Concurrent;
using IPop.Application.Calendar;
using IPop.Application.MeetingRooms;
using IPop.Application.Notifications;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using IPop.Notifier.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// Getting into the meeting, or saying no, deals with its invitation on every device (release test of PR #392).
public sealed partial class MeetingInviteRingTests
{
    private static string CallsLink(Meeting m) => $"/calls?tab=scheduled&meeting={m.Id}";

    [Theory]
    [InlineData("card")]
    [InlineData("toast")]
    [InlineData("rsvp")]     // Notifications, Calls & Meetings, Calendar, mail and the Notifier
    public async Task Declining_reads_only_my_invitation_of_that_meeting_and_tells_my_devices(string from)
    {
        await using var h = await Host.StartAsync();
        var (m, other) = (h.Book(-5), h.Book(-5, 60, "SJA Hall · Robusta", h.Budi));
        await h.OkAsync(h.Org, $"meetings/{m.Id}/invite", new { userIds = new[] { h.Andi.Id, h.Budi.Id } });
        await h.PublishAsync("meeting.invited", CallsLink(other), h.Budi);
        await h.PublishAsync("meeting.reminder", CallsLink(m), h.Budi);
        await h.PublishAsync("meeting.updated", CallsLink(m), h.Budi);
        h.Realtime.Sent.Clear();

        if (from == "card") Assert.StartsWith("204", await h.SendAsync(h.Budi, $"meetings/{m.Id}/ring/answer", new { action = "decline" }));
        if (from == "rsvp") await h.OkAsync(h.Budi, $"/api/meetings/{m.Id}/rsvp", new { response = "decline" });
        if (from == "toast")
        {
            Guid ring;
            using (var db = h.T.Verify()) ring = db.MeetingRings.Single(r => r.UserId == h.Budi.Id).Id;
            await h.WithSignalAsync(s => s.DeclineAsync(ring, h.Budi.Id, default));
        }

        Assert.Equal("decline", h.Answer(m, h.Budi));
        Assert.Equal((true, false), h.Invitation(m, h.Budi));
        Assert.Equal((false, true), h.Invitation(m, h.Andi));
        Assert.Equal((false, true), h.Invitation(other, h.Budi));
        Assert.Equal(["meeting.reminder", "meeting.updated"], h.UnreadOf(m, h.Budi));
        Assert.Contains((h.Budi.Nik, RealtimeEvents.NotificationsChanged), h.Realtime.Sent);
        Assert.DoesNotContain((h.Andi.Nik, RealtimeEvents.NotificationsChanged), h.Realtime.Sent);
        Assert.Contains(h.Hub.Sent, s => s.Group == $"user:{h.Budi.Id}" && s.Method == MeetingRingEvents.Ended && s.Json.Contains("declined"));
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("maybe")]
    public async Task Saying_yes_or_maybe_outside_the_ring_ends_it_and_reads_the_invitation(string answer)
    {
        await using var h = await Host.StartAsync();
        var m = h.Book(-5);
        await h.OkAsync(h.Org, $"meetings/{m.Id}/invite", new { userIds = new[] { h.Andi.Id, h.Budi.Id } });
        await h.PublishAsync("meeting.reminder", CallsLink(m), h.Budi);

        await h.OkAsync(h.Budi, $"/api/meetings/{m.Id}/rsvp", new { response = answer });

        Assert.Equal(0, (await h.OkAsync(h.Budi, "rings", get: true)).GetArrayLength());
        Assert.Equal(1, (await h.OkAsync(h.Andi, "rings", get: true)).GetArrayLength());
        Assert.Equal($"user:{h.Budi.Id}", Assert.Single(h.Hub.Sent, s => s.Method == MeetingRingEvents.Ended).Group);
        Assert.DoesNotContain(h.Hub.Sent, s => s.Method == MeetingRingEvents.Answered);   // only a "no" is told to whoever invited
        Assert.Equal((true, false), h.Invitation(m, h.Budi));
        Assert.Equal(["meeting.reminder"], h.UnreadOf(m, h.Budi));
        using var db = h.T.Verify();
        Assert.True((await h.Rings(db).NewestAsync(m.Id, [h.Budi.Id], default)).Single().IsSettled);   // so no invitation toast follows
    }

    [Theory]
    [InlineData("pending", "accept")]
    [InlineData("decline", "decline")]
    [InlineData("maybe", "maybe")]
    public async Task Getting_into_the_room_reads_the_invitation_and_only_no_answer_becomes_yes(string before, string after)
    {
        await using var h = await Host.StartAsync();
        var m = h.Book(-5);
        await h.OkAsync(h.Org, $"meetings/{m.Id}/invite", new { userIds = new[] { h.Andi.Id, h.Budi.Id } });
        await h.PublishAsync("meeting.reminder", CallsLink(m), h.Budi);
        h.Edit(db => db.MeetingAttendees.Single(a => a.MeetingId == m.Id && a.UserId == h.Budi.Id).RsvpStatus = before);

        // Pressing Join and even getting the token is not being in the room: the connection can still fail.
        Assert.StartsWith("204", await h.SendAsync(h.Budi, $"meetings/{m.Id}/ring/answer", new { action = "join" }));
        Assert.StartsWith("200", await h.SendAsync(h.Budi, $"meetings/{m.Id}/join"));
        Assert.Equal((false, true), h.Invitation(m, h.Budi));
        Assert.Equal(before, h.Answer(m, h.Budi));

        Assert.StartsWith("204", await h.SendAsync(h.Budi, $"meetings/{m.Id}/entered"));
        Assert.Equal((true, false), h.Invitation(m, h.Budi));
        Assert.Equal(after, h.Answer(m, h.Budi));
        Assert.Equal("pending", h.Answer(m, h.Andi));
        Assert.Equal((false, true), h.Invitation(m, h.Andi));
        Assert.Equal(["meeting.reminder"], h.UnreadOf(m, h.Budi));

        // In again (a reload): nothing more to close, so no push that shows nothing.
        var closes = h.Closes();
        Assert.StartsWith("204", await h.SendAsync(h.Budi, $"meetings/{m.Id}/entered"));
        Assert.Equal(closes, h.Closes());
    }

    [Fact]
    public async Task An_invitation_sent_from_Calendar_is_dealt_with_too_and_a_stranger_changes_nothing()
    {
        await using var h = await Host.StartAsync();
        var m = h.Book(-5, h.Budi);
        var ev = Guid.NewGuid();
        h.Edit(db => db.CalendarEvents.Add(new CalendarEvent { Id = ev, OwnerId = h.Org.Id, MeetingId = m.Id, Title = m.Title, StartAt = m.StartAt, EndAt = m.EndAt, Type = "meeting" }));
        await h.PublishAsync("meeting.invited", $"/calendar?event={ev}&date=2026-12-30", h.Budi);

        Assert.StartsWith("204", await h.SendAsync(h.Citra, $"meetings/{m.Id}/entered"));
        using (var db = h.T.Verify()) Assert.False(db.MeetingAttendees.Any(a => a.UserId == h.Citra.Id));
        Assert.Single(h.Unread(h.Budi));

        Assert.StartsWith("204", await h.SendAsync(h.Budi, $"meetings/{m.Id}/entered"));
        Assert.Empty(h.Unread(h.Budi));
    }

    [Fact]
    public async Task A_no_from_an_assistant_leaves_the_invitation_unread_for_its_owner()
    {
        await using var h = await Host.StartAsync();
        var m = h.Book(-5);
        await h.OkAsync(h.Org, $"meetings/{m.Id}/invite", new { userIds = new[] { h.Budi.Id }, ring = false });
        h.Edit(db => db.CalendarDelegates.Add(new CalendarDelegate { OwnerId = h.Budi.Id, DelegateId = h.Citra.Id, Level = DelegateLevel.Full }));
        await h.OkAsync(h.Citra, $"/api/meetings/{m.Id}/rsvp", new { response = "decline", onBehalfOf = h.Budi.Id.ToString() });
        Assert.Equal("decline", h.Answer(m, h.Budi));
        Assert.Equal((false, false), h.Invitation(m, h.Budi));
    }

    [Theory]
    [InlineData("joined")]
    [InlineData("declined")]
    [InlineData("missed")]
    public async Task Two_devices_the_other_browser_and_the_Notifier_close_the_invitation_unless_it_was_missed(string how)
    {
        await using var h = await Host.StartAsync();
        h.T.SignIn(h.Budi.Id);
        h.Edit(db => db.PushSubscriptions.Add(new PushSubscription
        {
            Id = Guid.NewGuid(), UserId = h.Budi.Id, Endpoint = $"https://fcm.googleapis.com/fcm/send/{Guid.NewGuid():N}", P256dh = "p", Auth = "a",
            Label = "Chrome · Windows", CreatedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow,
        }));
        var push = new WebPush();
        async Task PushAsync()
        {
            for (var i = 0; i < 3; i++)
                foreach (var lane in Enum.GetValues<PushLane>())
                {
                    using var db = h.T.Verify();
                    await new PushDispatcher(db, push, Dp, NullLogger<PushDispatcher>.Instance, meetingRings: h.Rings(db)).ProcessAsync(lane, DateTime.UtcNow.AddSeconds(1 + i), default);
                }
        }
        var m = h.Book(-5);
        await h.OkAsync(h.Org, $"meetings/{m.Id}/invite", new { userIds = new[] { h.Budi.Id }, ring = false });
        await PushAsync();
        var toast = Assert.Single(push.Sent, p => p.Kind == "notif");
        var shown = Assert.Single(h.Unread(h.Budi));
        h.Realtime.Sent.Clear();

        if (how == "joined") Assert.StartsWith("204", await h.SendAsync(h.Budi, $"meetings/{m.Id}/entered"));
        if (how == "declined") await h.OkAsync(h.Budi, $"/api/meetings/{m.Id}/rsvp", new { response = "decline" });
        await PushAsync();

        var over = how != "missed";
        Assert.Equal(over, h.Realtime.Sent.Contains((h.Budi.Nik, RealtimeEvents.NotificationsChanged)));   // what the Notifier listens to
        Assert.Equal(over ? [toast.Tag] : [], push.Sent.Where(p => p.Kind == "close").Select(p => p.Tag));

        // The Notifier's own rule, on what the server now lists as unread.
        var key = new SyncKey(shown, null, DateTime.UtcNow);
        var answers = await PopupSync.ReadAsync([key], new HashSet<SyncKey>(), new HashSet<SyncKey>(),
            (status, _) => Task.FromResult<SyncPage?>(new SyncPage(status == "unread" ? [.. h.Unread(h.Budi).Select(id => new SyncRow(id, CallsLink(m), DateTime.UtcNow))] : [], false)),
            ids => Task.FromResult<IReadOnlyCollection<Guid>?>(ids));
        Assert.Equal(over, PopupSync.Closes(answers![key].State));
        Assert.Equal(over, new ToastRecord { Ids = [shown], At = key.At }.GoneBy(answers.ToDictionary(a => a.Key, a => a.Value)));
    }

    private sealed class RecordingRealtime : IRealtime
    {
        public ConcurrentBag<(string Nik, string Event)> Sent { get; } = [];
        public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default) => ToUsersAsync([nik], evt, payload, ct);
        public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default)
        { foreach (var n in niks) Sent.Add((n, evt)); return Task.CompletedTask; }
    }

    private sealed partial class Host
    {
        public RecordingRealtime Realtime => (RecordingRealtime)app.Services.GetRequiredService<IRealtime>();

        public async Task PublishAsync(string type, string url, User to)
        {
            using var scope = app.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<INotificationGatewayService>()
                .PublishInternalAsync("meetings", type, "T", "B", new NotificationTarget(UserIds: [to.Id]), targetUrl: url);
        }

        public string Answer(Meeting m, User u) { using var db = T.Verify(); return db.MeetingAttendees.Single(a => a.MeetingId == m.Id && a.UserId == u.Id).RsvpStatus; }

        /// The invitation to this meeting: read, and still in Needs action.
        public (bool Read, bool Waits) Invitation(Meeting m, User u)
        {
            using var db = T.Verify();
            var d = db.NotificationDeliveries.Single(d => d.UserId == u.Id && d.TargetKey == $"meeting:{m.Id}" && d.Request.EventType == "meeting.invited");
            return (d.Status == NotificationStatus.Read && d.ReadAt != null, d.Needs == NotificationNeed.Rsvp && d.NeedsResolvedAt == null);
        }

        public List<string> UnreadOf(Meeting m, User u)
        {
            using var db = T.Verify();
            return [.. db.NotificationDeliveries.Where(d => d.UserId == u.Id && d.TargetKey == $"meeting:{m.Id}").Where(NotificationViews.Unread).Select(d => d.Request.EventType).Order()];
        }

        public List<Guid> Unread(User u) { using var db = T.Verify(); return [.. db.NotificationDeliveries.Where(d => d.UserId == u.Id).Where(NotificationViews.Unread).Select(d => d.RequestId)]; }

        public int Closes() { using var db = T.Verify(); return db.PushJobs.Count(j => j.Kind == "close"); }
    }
}
