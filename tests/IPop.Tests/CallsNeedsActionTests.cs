using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using IPop.Api.Calls;
using IPop.Api.Endpoints;
using IPop.Application.Auth;
using IPop.Application.Calls;
using IPop.Application.Notifications;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Calls;
using IPop.Infrastructure.Meetings;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// Needs action of Calls and Calendar (contract sections 4 and 14), through the real endpoints: an invitation waits until it is
/// answered, cancelled or taken back; a missed call until the person calls back. Reading alone closes nothing.
public sealed class CallsNeedsActionTests
{
    private static readonly DateTime At = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(2).AddHours(3), DateTimeKind.Utc);

    private static object Event(string title, string? repeat, params User[] people) =>
        new { title, startAt = At, endAt = At.AddHours(1), recurrence = repeat, attendeeIds = people.Select(p => p.Id) };

    private static object Meeting(string title, Guid? mail, params User[] people) =>
        new { title, startAt = At, endAt = At.AddHours(1), attendeeIds = people.Select(p => p.Id), sourceMailId = mail };

    // ---------------------------------------------------------------- invitations

    [Theory]
    [InlineData("accept")]
    [InlineData("maybe")]
    [InlineData("decline")]
    public async Task Answering_a_calendar_invitation_closes_it_for_that_person_only(string answer)
    {
        await using var h = await Host.StartAsync();
        var ev = await h.PostAsync("/api/calendar/events", h.Org, Event("Evaluation", null, h.Andi, h.Budi));
        await h.PostAsync("/api/calendar/events", h.Org, Event("Other", null, h.Andi));
        var key = $"event:{ev.GetProperty("id").GetGuid()}";
        Assert.True(h.Waits(h.Andi, key));

        await h.PostAsync($"/api/meetings/{ev.GetProperty("meetingId").GetGuid()}/rsvp", h.Andi, new { response = answer });

        Assert.False(h.Waits(h.Andi, key));
        Assert.True(h.Waits(h.Budi, key));
        Assert.Single(h.Open(h.Andi));   // the other meeting still waits
    }

    [Fact]
    public async Task Answering_an_invitation_from_Calls_closes_it_and_a_refused_answer_does_not()
    {
        await using var h = await Host.StartAsync();
        var id = (await h.PostAsync("/api/meetings", h.Org, Meeting("Evaluation", null, h.Andi))).GetProperty("id").GetGuid();
        Assert.True(h.Waits(h.Andi, $"meeting:{id}"));

        await h.SendAsync(HttpMethod.Post, $"/api/meetings/{id}/rsvp", h.Andi, new { response = "later" });
        Assert.True(h.Waits(h.Andi, $"meeting:{id}"));

        await h.PostAsync($"/api/meetings/{id}/rsvp", h.Andi, new { response = "accept" });
        Assert.Empty(h.Open(h.Andi));
    }

    [Fact]
    public async Task An_assistant_who_answers_closes_the_owners_invitation()
    {
        await using var h = await Host.StartAsync();
        h.T.Db.CalendarDelegates.Add(new CalendarDelegate { Id = Guid.NewGuid(), OwnerId = h.Andi.Id, DelegateId = h.Budi.Id, Level = DelegateLevel.Full, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        h.T.Db.SaveChanges();
        var id = (await h.PostAsync("/api/meetings", h.Org, Meeting("Evaluation", null, h.Andi))).GetProperty("id").GetGuid();

        await h.PostAsync($"/api/meetings/{id}/rsvp", h.Budi, new { response = "accept", onBehalfOf = h.Andi.Id.ToString() });

        Assert.Empty(h.Open(h.Andi));
    }

    [Fact]
    public async Task Cancelling_from_Calls_closes_the_invitation_wherever_it_was_sent_from()
    {
        await using var h = await Host.StartAsync();
        var ev = await h.PostAsync("/api/calendar/events", h.Org, Event("From Calendar", null, h.Andi, h.Budi));
        var other = (await h.PostAsync("/api/meetings", h.Org, Meeting("From Calls", null, h.Andi))).GetProperty("id").GetGuid();

        await h.PostAsync($"/api/meetings/{ev.GetProperty("meetingId").GetGuid()}/cancel", h.Org, new { });

        Assert.Equal([$"meeting:{other}"], h.Open(h.Andi));
        Assert.Empty(h.Open(h.Budi));
        await h.SendAsync(HttpMethod.Post, $"/api/meetings/{other}/cancel", h.Budi, new { });   // not the organizer: nothing changes
        Assert.Single(h.Open(h.Andi));
    }

    [Fact]
    public async Task Deleting_the_event_in_Calendar_closes_the_invitation()
    {
        await using var h = await Host.StartAsync();
        var id = (await h.PostAsync("/api/calendar/events", h.Org, Event("Evaluation", null, h.Andi))).GetProperty("id").GetGuid();

        await h.SendAsync(HttpMethod.Delete, $"/api/calendar/events/{id}", h.Org);

        Assert.Empty(h.Open(h.Andi));
    }

    /// The Notifier closes the invitation's popup only when the row is not unread any more.
    [Theory]
    [InlineData("calls")]
    [InlineData("calendar")]
    [InlineData("series")]
    [InlineData("following")]
    public async Task Cancelling_reads_the_invitations_but_not_the_cancellation_or_another_meeting(string from)
    {
        await using var h = await Host.StartAsync();
        h.T.Db.CalendarDelegates.Add(new CalendarDelegate { Id = Guid.NewGuid(), OwnerId = h.Andi.Id, DelegateId = h.Budi.Id, Level = DelegateLevel.Full, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        h.T.Db.SaveChanges();
        var ev = await h.PostAsync("/api/calendar/events", h.Org, Event("Evaluation", from is "series" or "following" ? "D;C:3" : null, h.Andi));
        await h.PostAsync("/api/meetings", h.Org, Meeting("Other", null, h.Andi));
        List<string> Unread(User u, string word)
        {
            using var db = h.T.Verify();
            return [.. db.NotificationDeliveries.Where(d => d.UserId == u.Id && d.Request.Title.Contains(word)).Where(NotificationViews.Unread).Select(d => d.Request.EventType)];
        }
        Assert.Equal(["meeting.invited"], Unread(h.Andi, "Evaluation"));
        Assert.Equal(["meeting.invited"], Unread(h.Budi, "Evaluation"));   // forwarded to the assistant

        var id = ev.GetProperty("id").GetGuid();
        if (from == "calls") await h.PostAsync($"/api/meetings/{ev.GetProperty("meetingId").GetGuid()}/cancel", h.Org, new { });
        else await h.SendAsync(HttpMethod.Delete, $"/api/calendar/events/{id}" + (from == "series" ? "?scope=all" : from == "following" ? "?scope=following" : ""), h.Org);

        Assert.Equal(["meeting.cancelled"], Unread(h.Andi, "Evaluation"));
        Assert.Empty(Unread(h.Budi, "Evaluation"));
        Assert.Equal(["meeting.invited"], Unread(h.Andi, "Other"));
        using var after = h.T.Verify();
        Assert.Contains(after.PushJobs, j => j.Kind == "close");   // tells every device, and takes toasts away
    }

    [Fact]
    public async Task Deleting_part_of_a_series_closes_only_the_invitations_of_the_cancelled_dates()
    {
        await using var h = await Host.StartAsync();
        var first = (await h.PostAsync("/api/calendar/events", h.Org, Event("Daily", "D;C:3", h.Andi))).GetProperty("id").GetGuid();
        Guid second;
        using (var db = h.T.Verify())
            second = db.CalendarEvents.Where(e => e.Title == "Daily").OrderBy(e => e.StartAt).Select(e => e.Id).Skip(1).First();

        await h.SendAsync(HttpMethod.Delete, $"/api/calendar/events/{second}?scope=following", h.Org);
        Assert.True(h.Waits(h.Andi, $"event:{first}"));

        await h.SendAsync(HttpMethod.Delete, $"/api/calendar/events/{first}?scope=all", h.Org);
        Assert.Empty(h.Open(h.Andi));
    }

    /// Installed Notifiers look again only on notificationsChanged. No push worker runs here (as with Workers:Outbound=false): the
    /// request itself must say it, and only once the invitation is no longer unread.
    [Theory]
    [InlineData("cancel in Calls")]
    [InlineData("cancel in Calendar")]
    [InlineData("cancel series")]
    [InlineData("cancel following")]
    [InlineData("taken off in Calls")]
    [InlineData("taken off in Calendar")]
    [InlineData("taken off a series")]
    [InlineData("accept")]
    [InlineData("decline")]
    public async Task An_invitation_that_is_no_longer_unread_is_told_to_its_person_after_the_change(string how)
    {
        Host? host = null;
        var stillUnread = new List<string>();
        var realtime = new Hearing((nik, evt) =>
        {
            if (evt != RealtimeEvents.NotificationsChanged || host is null) return;
            using var db = host.T.Verify();
            if (db.NotificationDeliveries.Where(d => d.User.Nik == nik && d.Request.EventType == "meeting.invited").Any(NotificationViews.Unread)) stillUnread.Add(nik);
        });
        await using var h = host = await Host.StartAsync(realtime: realtime);
        h.T.Db.CalendarDelegates.Add(new CalendarDelegate { Id = Guid.NewGuid(), OwnerId = h.Andi.Id, DelegateId = h.Budi.Id, Level = DelegateLevel.Full, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        h.T.Db.SaveChanges();
        var ev = await h.PostAsync("/api/calendar/events", h.Org, Event("Evaluation", how is "cancel series" or "cancel following" or "taken off a series" ? "D;C:3" : null, h.Andi));
        var (id, meeting) = (ev.GetProperty("id").GetGuid(), ev.GetProperty("meetingId").GetGuid());
        realtime.Sent.Clear();
        stillUnread.Clear();

        var alone = new { title = "Evaluation", startAt = At, endAt = At.AddHours(1), attendeeIds = Array.Empty<Guid>(), attendeeNiks = Array.Empty<string>() };
        await (how switch
        {
            "cancel in Calls" => h.PostAsync($"/api/meetings/{meeting}/cancel", h.Org, new { }),
            "cancel in Calendar" => (Task)h.SendAsync(HttpMethod.Delete, $"/api/calendar/events/{id}", h.Org),
            "cancel series" => h.SendAsync(HttpMethod.Delete, $"/api/calendar/events/{id}?scope=all", h.Org),
            "cancel following" => h.SendAsync(HttpMethod.Delete, $"/api/calendar/events/{id}?scope=following", h.Org),
            "taken off in Calls" => h.PutAsync($"/api/meetings/{meeting}", h.Org, alone),
            "taken off in Calendar" => h.PutAsync($"/api/calendar/events/{id}", h.Org, alone),
            "taken off a series" => h.PutAsync($"/api/calendar/events/{id}?scope=all", h.Org, alone),
            _ => h.PostAsync($"/api/meetings/{meeting}/rsvp", h.Andi, new { response = how }),
        });

        Assert.Contains((h.Andi.Nik, RealtimeEvents.NotificationsChanged), realtime.Sent);
        Assert.Empty(stillUnread);
        if (how is "accept" or "decline") return;   // the assistant's own copy still tells them about it
        Assert.Contains((h.Budi.Nik, RealtimeEvents.NotificationsChanged), realtime.Sent);
    }

    private sealed class Hearing(Action<string, string> heard) : IRealtime
    {
        public System.Collections.Concurrent.ConcurrentQueue<(string Nik, string Event)> Sent { get; } = [];
        public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default) => ToUsersAsync([nik], evt, payload, ct);
        public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default)
        { foreach (var n in niks) { Sent.Enqueue((n, evt)); heard(n, evt); } return Task.CompletedTask; }
    }

    private sealed class SeriesRealtime : IRealtime
    {
        public System.Collections.Concurrent.ConcurrentQueue<(string Nik, string Event, object? Payload)> Sent { get; } = [];
        public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default) { Sent.Enqueue((nik, evt, payload)); return Task.CompletedTask; }
        public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default)
        { foreach (var n in niks) Sent.Enqueue((n, evt, payload)); return Task.CompletedTask; }
    }

    /// The banner of a missed ring and the ring itself look again on meetingChanged; for a series it names no meeting.
    [Theory]
    [InlineData("following", true)]
    [InlineData("all", true)]
    [InlineData("following", false)]
    [InlineData("all", false)]
    public async Task Changing_or_deleting_a_series_tells_everyone_in_it_also_who_was_taken_off(string scope, bool delete)
    {
        var realtime = new SeriesRealtime();
        await using var h = await Host.StartAsync(realtime: realtime);
        var first = (await h.PostAsync("/api/calendar/events", h.Org, Event("Daily", "D;C:3", h.Andi))).GetProperty("id").GetGuid();
        realtime.Sent.Clear();
        if (delete) await h.SendAsync(HttpMethod.Delete, $"/api/calendar/events/{first}?scope={scope}", h.Org);
        else await h.PutAsync($"/api/calendar/events/{first}?scope={scope}", h.Org, new { title = "Daily", startAt = At, endAt = At.AddHours(1), attendeeIds = new[] { h.Budi.Id } });
        foreach (var who in delete ? new[] { h.Org, h.Andi } : [h.Org, h.Andi, h.Budi])
        {
            Assert.Contains((who.Nik, RealtimeEvents.MeetingChanged, (object?)Guid.Empty), realtime.Sent);
            Assert.Contains(realtime.Sent, s => s.Nik == who.Nik && s.Event == RealtimeEvents.CalendarChanged);
        }
        using var db = h.T.Verify();
        if (!delete) Assert.DoesNotContain(db.MeetingAttendees, a => a.UserId == h.Andi.Id);
    }

    // ---------------------------------------------------------------- the meeting moves

    [Theory]
    [InlineData(3)]
    [InlineData(-1)]
    public async Task Moving_a_meeting_from_Calls_moves_the_end_of_unanswered_invitations_only(int days)
    {
        await using var h = await Host.StartAsync();
        var mail = h.Mail(h.Org, h.Andi, h.Budi);
        var id = (await h.PostAsync("/api/meetings", h.Org, Meeting("Evaluation", mail, h.Andi, h.Budi))).GetProperty("id").GetGuid();
        var other = (await h.PostAsync("/api/meetings", h.Org, Meeting("Other", null, h.Andi))).GetProperty("id").GetGuid();
        await h.PostAsync($"/api/meetings/{id}/rsvp", h.Budi, new { response = "accept" });
        // A reminder and an earlier change under the meeting's own key: they ask for nothing, now or later.
        using (var db = h.T.Verify())
            foreach (var type in new[] { "meeting.reminder", "meeting.updated" })
                await Host.Gateway(db).PublishInternalAsync("meetings", type, type, "x", new NotificationTarget(UserIds: [h.Andi.Id, h.Budi.Id]),
                    new NotificationMeta(TargetKey: $"meeting:{id}"));

        await h.PutAsync($"/api/meetings/{id}", h.Org, new { title = "Evaluation", startAt = At.AddDays(days), endAt = At.AddDays(days).AddHours(2) });

        Assert.Equal([($"mail:{mail}", At.AddDays(days).AddHours(2)), ($"meeting:{other}", At.AddHours(1))], h.Until(h.Andi).OrderBy(x => x.Key));
        Assert.Empty(h.Open(h.Budi));   // answered: not asked again
        using var after = h.T.Verify();
        Assert.Equal(6, after.NotificationDeliveries.Count(d => d.TargetKey == $"meeting:{id}" && d.Needs == null));   // reminder + two changes, two people
        Assert.Equal(6, after.NotificationDeliveries.Count(d => d.TargetKey == $"meeting:{id}"));
    }

    [Fact]
    public async Task Moving_it_in_Calendar_moves_the_invitation_sent_from_Calendar_or_Calls()
    {
        await using var h = await Host.StartAsync();
        var ev = (await h.PostAsync("/api/calendar/events", h.Org, Event("From Calendar", null, h.Andi))).GetProperty("id").GetGuid();
        var id = (await h.PostAsync("/api/meetings", h.Org, Meeting("From Calls", null, h.Budi))).GetProperty("id").GetGuid();
        Guid row;
        using (var db = h.T.Verify()) row = db.CalendarEvents.Single(e => e.MeetingId == id).Id;
        var (start, end) = (At.AddDays(4), At.AddDays(4).AddHours(1));

        await h.PutAsync($"/api/calendar/events/{ev}", h.Org, new { title = "From Calendar", startAt = start, endAt = end });
        await h.PutAsync($"/api/calendar/events/{row}", h.Org, new { title = "From Calls", startAt = start, endAt = end });

        Assert.Equal([($"event:{ev}", end)], h.Until(h.Andi));
        Assert.Equal([($"meeting:{id}", end)], h.Until(h.Budi));
    }

    [Fact]
    public async Task Moving_a_whole_series_moves_its_invitation_with_its_own_date()
    {
        await using var h = await Host.StartAsync();
        var first = (await h.PostAsync("/api/calendar/events", h.Org, Event("Daily", "D;C:3", h.Andi))).GetProperty("id").GetGuid();
        Guid last;
        using (var db = h.T.Verify()) last = db.CalendarEvents.Where(e => e.Title == "Daily").OrderByDescending(e => e.StartAt).Select(e => e.Id).First();

        // Edited from the last date, two hours later: the invitation is about the first one.
        await h.PutAsync($"/api/calendar/events/{last}?scope=all", h.Org,
            new { title = "Daily", startAt = At.AddDays(2).AddHours(2), endAt = At.AddDays(2).AddHours(3) });

        Assert.Equal([($"event:{first}", At.AddHours(3))], h.Until(h.Andi));
    }

    [Fact]
    public async Task An_invitation_that_had_run_out_waits_again_when_the_meeting_is_postponed()
    {
        await using var h = await Host.StartAsync();
        var id = (await h.PostAsync("/api/meetings", h.Org, Meeting("Evaluation", null, h.Andi))).GetProperty("id").GetGuid();
        using var db = h.T.Verify();
        await db.NotificationDeliveries.ExecuteUpdateAsync(s => s.SetProperty(d => d.NeedsUntil, DateTime.UtcNow.AddMinutes(-5)));

        await MeetingNeeds.MovedAsync(db, NullService.Of<IRealtime>(), [id], null);

        Assert.Equal([($"meeting:{id}", At.AddHours(1))], h.Until(h.Andi));
    }

    // ---------------------------------------------------------------- an invitation sent by mail

    [Fact]
    public async Task A_mail_invitation_waits_from_the_moment_the_meeting_exists_until_it_is_answered_or_taken_back()
    {
        await using var h = await Host.StartAsync();
        var mail = h.Mail(h.Org, h.Andi, h.Budi);
        Assert.Empty(h.Open(h.Andi));   // the meeting is saved after the mail

        var id = (await h.PostAsync("/api/meetings", h.Org, Meeting("Evaluation", mail, h.Andi, h.Budi))).GetProperty("id").GetGuid();
        Assert.True(h.Waits(h.Andi, $"mail:{mail}"));
        using (var db = h.T.Verify()) Assert.Equal(At.AddHours(1), db.NotificationDeliveries.First(d => d.UserId == h.Andi.Id).NeedsUntil);

        await h.PostAsync($"/api/meetings/{id}/rsvp", h.Andi, new { response = "accept" });
        Assert.Empty(h.Open(h.Andi));
        Assert.True(h.Waits(h.Budi, $"mail:{mail}"));

        // Budi is taken off the meeting; the mail itself stays in the inbox, so its row stays too.
        await h.SendAsync(HttpMethod.Put, $"/api/meetings/{id}", h.Org,
            new { title = "Evaluation", startAt = At, endAt = At.AddHours(1), attendeeNiks = new[] { h.Andi.Id.ToString() } });
        Assert.Empty(h.Open(h.Budi));
    }

    [Fact]
    public async Task Taken_off_in_Calendar_or_cancelled_closes_a_mail_invitation_too()
    {
        await using var h = await Host.StartAsync();
        var mail = h.Mail(h.Org, h.Andi, h.Budi);
        var id = (await h.PostAsync("/api/meetings", h.Org, Meeting("Evaluation", mail, h.Andi, h.Budi))).GetProperty("id").GetGuid();
        Guid ev;
        using (var db = h.T.Verify()) ev = db.CalendarEvents.Single(e => e.MeetingId == id).Id;

        await h.SendAsync(HttpMethod.Put, $"/api/calendar/events/{ev}", h.Org, Event("Evaluation", null, h.Andi));
        Assert.Empty(h.Open(h.Budi));
        Assert.True(h.Waits(h.Andi, $"mail:{mail}"));

        await h.PostAsync($"/api/meetings/{id}/cancel", h.Org, new { });
        Assert.Empty(h.Open(h.Andi));
    }

    [Fact]
    public async Task Someone_elses_mail_never_becomes_an_invitation()
    {
        await using var h = await Host.StartAsync();
        var mail = h.Mail(h.Budi, h.Andi);

        await h.PostAsync("/api/meetings", h.Org, Meeting("Evaluation", mail, h.Andi));

        Assert.Empty(h.Open(h.Andi));
    }

    // ---------------------------------------------------------------- a failure never reaches the person

    [Fact]
    public async Task A_failure_to_close_it_does_not_fail_the_answer_the_cancellation_or_the_call()
    {
        await using var h = await Host.StartAsync(new Broken());
        var id = (await h.PostAsync("/api/meetings", h.Org, Meeting("Evaluation", h.Mail(h.Org, h.Andi), h.Andi))).GetProperty("id").GetGuid();
        await h.PostAsync("/api/calendar/events", h.Org, Event("Evaluation", null, h.Andi));
        await h.MissAsync(h.Org, h.Andi);

        await h.PostAsync($"/api/meetings/{id}/rsvp", h.Andi, new { response = "accept" });
        await h.PostAsync($"/api/meetings/{id}/cancel", h.Org, new { });
        await h.PostAsync("/api/calls", h.Andi, new { peerNik = h.Org.Id });
    }

    // ---------------------------------------------------------------- missed calls

    [Fact]
    public async Task Calling_back_closes_every_missed_call_of_that_person_and_no_other()
    {
        await using var h = await Host.StartAsync();
        var (one, two, other) = (await h.MissAsync(h.Org, h.Andi), await h.MissAsync(h.Org, h.Andi), await h.MissAsync(h.Budi, h.Andi));
        Assert.Equal(3, h.Open(h.Andi).Count);

        // Opening Recents only reads them; the caller trying again changes nothing either.
        await h.PostAsync("/api/calls/history/seen", h.Andi, new { });
        Assert.Equal(3, h.Open(h.Andi).Count);

        await h.PostAsync("/api/calls", h.Andi, new { peerNik = h.Org.Id });

        Assert.False(h.Waits(h.Andi, $"call:{one}"));
        Assert.False(h.Waits(h.Andi, $"call:{two}"));
        Assert.Equal([$"call:{other}"], h.Open(h.Andi));
    }

    [Fact]
    public async Task A_missed_group_call_closes_when_the_group_is_called_back_not_when_its_starter_is()
    {
        await using var h = await Host.StartAsync();
        var group = h.T.AddRoom("group", "Mekanik");
        foreach (var u in new[] { h.Org, h.Andi, h.Budi }) h.T.AddMember(group.Id, u.Id);
        var call = await h.MissGroupAsync(h.Org, group.Id);
        var direct = await h.MissAsync(h.Org, h.Andi);

        var back = await h.PostAsync("/api/calls", h.Andi, new { peerNik = h.Org.Id });
        Assert.Equal([$"call:{call}"], h.Open(h.Andi));
        Assert.False(h.Waits(h.Andi, $"call:{direct}"));
        await h.PostAsync("/api/calls/signal", h.Andi, new { callId = back.GetProperty("id").GetGuid(), action = "end" });

        await h.PostAsync($"/api/calls/group/{group.Id}", h.Andi, new { });
        Assert.Empty(h.Open(h.Andi));
        Assert.Equal([$"call:{call}"], h.Open(h.Budi));
    }

    [Fact]
    public async Task Calling_back_before_the_missed_call_row_is_written_leaves_nothing_waiting()
    {
        await using var h = await Host.StartAsync();
        var call = await h.MissAsync(h.Org, h.Andi, write: false);
        await h.PostAsync("/api/calls", h.Andi, new { peerNik = h.Org.Id });

        await h.WriteMissedAsync(call);

        using var db = h.T.Verify();
        var row = db.NotificationDeliveries.Single(d => d.UserId == h.Andi.Id);
        Assert.Equal(("call", $"call:{call}"), (row.Needs, row.TargetKey));
        Assert.NotNull(row.NeedsResolvedAt);
    }

    [Fact]
    public async Task A_missed_call_brings_its_group_back_from_Done()
    {
        await using var h = await Host.StartAsync();
        var call = await h.MissAsync(h.Org, h.Andi, write: false);
        using (var db = h.T.Verify())
        {
            await Host.Gateway(db).PublishInternalAsync("calls", "call.note", "Earlier", "About this call", new NotificationTarget(UserId: h.Andi.Id),
                new NotificationMeta(TargetKey: $"call:{call}"));
            await db.NotificationDeliveries.ExecuteUpdateAsync(s => s.SetProperty(d => d.DoneAt, DateTime.UtcNow));
        }

        await h.WriteMissedAsync(call);

        using var after = h.T.Verify();
        Assert.Equal(2, after.NotificationDeliveries.Count(d => d.UserId == h.Andi.Id && d.DoneAt == null));
        Assert.True(h.Waits(h.Andi, $"call:{call}"));
    }

    [Fact]
    public async Task Someone_who_already_answered_is_not_asked_again_by_the_mail()
    {
        await using var h = await Host.StartAsync();
        var mail = h.Mail(h.Org, h.Andi, h.Budi);
        var id = (await h.PostAsync("/api/meetings", h.Org, Meeting("Evaluation", null, h.Andi, h.Budi))).GetProperty("id").GetGuid();
        await h.PostAsync($"/api/meetings/{id}/rsvp", h.Andi, new { response = "accept" });
        using var db = h.T.Verify();
        await db.Meetings.ExecuteUpdateAsync(s => s.SetProperty(m => m.SourceMailId, mail));

        await MeetingNeeds.InvitedByMailAsync(db, new NotificationNeeds(db, NullLogger<NotificationNeeds>.Instance), id, [h.Andi.Id, h.Budi.Id], null);

        Assert.Empty(h.Open(h.Andi));
        Assert.True(h.Waits(h.Budi, $"mail:{mail}"));
    }

    [Fact]
    public async Task An_older_call_to_that_person_is_not_a_call_back()
    {
        await using var h = await Host.StartAsync();
        var before = await h.PostAsync("/api/calls", h.Andi, new { peerNik = h.Org.Id });
        await h.PostAsync("/api/calls/signal", h.Andi, new { callId = before.GetProperty("id").GetGuid(), action = "end" });

        var call = await h.MissAsync(h.Org, h.Andi);

        Assert.True(h.Waits(h.Andi, $"call:{call}"));
    }

    // ---------------------------------------------------------------- reminders

    [Theory]
    [InlineData("SJA Hall · Robusta", "/calls?tab=scheduled&meeting={id}&join=1")]   // this meeting, never whatever holds the room
    [InlineData("Lantai 3", "/calendar?event=")]
    public async Task A_meeting_reminder_belongs_to_its_meeting_whatever_it_links_to(string place, string link)
    {
        using var t = new TestDb();
        var org = t.AddUser("O1");
        var m = new Meeting { Id = Guid.NewGuid(), Title = "Evaluation", StartAt = DateTime.UtcNow.AddMinutes(10), EndAt = DateTime.UtcNow.AddHours(1), OrganizerId = org.Id, Status = MeetingStatus.Active, Location = place, CreatedAt = DateTime.UtcNow };
        var reminder = new MeetingReminder { Id = Guid.NewGuid(), MeetingId = m.Id, UserId = org.Id, SendAt = DateTime.UtcNow.AddMinutes(-1) };
        t.Db.Meetings.Add(m);
        t.Db.CalendarEvents.Add(new CalendarEvent { Id = Guid.NewGuid(), Title = m.Title, StartAt = m.StartAt, EndAt = m.EndAt, Type = "rapat", OwnerId = org.Id, MeetingId = m.Id, CreatedAt = DateTime.UtcNow });
        t.Db.MeetingReminders.Add(reminder);
        t.Db.SaveChanges();

        using var db = t.Verify();
        Assert.Equal(1, await MeetingReminderWorker.ProcessDueRemindersAsync(db, Host.Gateway(db), default));

        var row = t.Verify().NotificationDeliveries.Include(d => d.Request).Single();
        Assert.StartsWith(link.Replace("{id}", m.Id.ToString()), row.Request.TargetUrl);
        Assert.Equal(($"meeting:{m.Id}", (string?)null, $"meetings-reminder-{reminder.Id:N}"), (row.TargetKey, row.Needs, row.Request.IdempotencyKey));
    }

    // ---------------------------------------------------------------- harness

    private sealed class Broken : INotificationNeeds
    {
        public Task ResolveAsync(IReadOnlyCollection<Guid> userIds, string targetKey, string needs, CancellationToken ct) => throw new InvalidOperationException("down");
        public Task RequireAsync(IReadOnlyCollection<Guid> userIds, string targetKey, string needs, DateTime? until, CancellationToken ct) => throw new InvalidOperationException("down");
    }

    private sealed class Host(WebApplication app, HttpClient client, TestDb t) : IAsyncDisposable
    {
        public TestDb T { get; } = t;
        public User Org { get; } = t.AddUser("O1");
        public User Andi { get; } = t.AddUser("A1");
        public User Budi { get; } = t.AddUser("B1");

        public static NotificationGatewayService Gateway(IPopDbContext db) =>
            new(db, new Hasher(), NullLogger<NotificationGatewayService>.Instance, new Quiet(), new PushQueue());

        public static async Task<Host> StartAsync(INotificationNeeds? needs = null, IRealtime? realtime = null)
        {
            var t = new TestDb();
            var b = WebApplication.CreateBuilder();
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Services.AddScoped(_ => new IPopDbContext(t.Options));
            b.Services.AddScoped<ICallService>(sp => new CallService(sp.GetRequiredService<IPopDbContext>()));
            b.Services.AddScoped<INotificationGatewayService>(sp => Gateway(sp.GetRequiredService<IPopDbContext>()));
            b.Services.AddScoped<INotificationNeeds>(sp => needs ?? new NotificationNeeds(sp.GetRequiredService<IPopDbContext>(), NullLogger<NotificationNeeds>.Instance));
            b.Services.AddSingleton<IPermissionEvaluator, AllowAll>();
            b.Services.AddSingleton(realtime ?? NullService.Of<IRealtime>());
            b.Services.AddSingleton(NullService.Of<IPop.Application.MeetingRooms.IMeetingRecordingService>());
            b.Services.AddSingleton<ILiveKitTokenService, FakeLiveKit>();
            b.Services.AddSignalR();
            b.Services.AddSingleton<PushQueue>();
            b.Services.AddRateLimiter(o => o.AddFixedWindowLimiter(CallEndpoints.CallRateLimitPolicy, w => { w.PermitLimit = 1000; w.Window = TimeSpan.FromMinutes(1); }));
            b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
            b.Services.AddAuthorization(o => o.AddPolicy("AdminOnly", p => p.RequireRole("Admin")));
            var app = b.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseRateLimiter();
            app.MapCalendar();
            app.MapMeetings();
            app.MapCalls();
            await app.StartAsync();
            return new Host(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) }, t);
        }

        public async Task<string> SendAsync(HttpMethod method, string path, User who, object? body = null)
        {
            using var req = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
            req.Headers.Add("X-Test-Nik", who.Nik);
            using var res = await client.SendAsync(req);
            var text = await res.Content.ReadAsStringAsync();
            LastOk = res.IsSuccessStatusCode;
            return $"{(int)res.StatusCode} {text}";
        }

        private bool LastOk { get; set; }

        public async Task<JsonElement> PostAsync(string path, User who, object body)
        {
            var answer = await SendAsync(HttpMethod.Post, path, who, body);
            Assert.True(LastOk, $"{path}: {answer}");
            return JsonDocument.Parse(answer[(answer.IndexOf(' ') + 1)..]).RootElement;
        }

        /// What still waits for this person: the target keys.
        public List<string> Open(User u)
        {
            using var db = T.Verify();
            return db.NotificationDeliveries.Where(d => d.UserId == u.Id && d.Needs != null && d.NeedsResolvedAt == null).Select(d => d.TargetKey!).ToList();
        }

        /// The same with when each stops waiting.
        public List<(string Key, DateTime? Until)> Until(User u)
        {
            using var db = T.Verify();
            return db.NotificationDeliveries.Where(d => d.UserId == u.Id && d.Needs != null && d.NeedsResolvedAt == null)
                .Select(d => new { d.TargetKey, d.NeedsUntil }).AsEnumerable().Select(d => (d.TargetKey!, d.NeedsUntil)).ToList();
        }

        public async Task PutAsync(string path, User who, object body)
        {
            var answer = await SendAsync(HttpMethod.Put, path, who, body);
            Assert.True(LastOk, $"{path}: {answer}");
        }

        public bool Waits(User u, string key) => Open(u).Contains(key);

        /// A delivered mail and its notifications, as Mail sends them.
        public Guid Mail(User from, params User[] to)
        {
            var mail = new Mail { Id = Guid.NewGuid(), SenderId = from.Id, Subject = "Invitation", Body = "Come", Status = "sent" };
            T.Db.Mails.Add(mail);
            T.Db.SaveChanges();
            using var db = T.Verify();
            Gateway(db).PublishInternalAsync("mail", "mail.new", "New email", "Invitation", new NotificationTarget(UserIds: to.Select(u => u.Id).ToList()),
                targetUrl: $"/mail?mailId={mail.Id}").GetAwaiter().GetResult();
            return mail.Id;
        }

        /// The caller gives up; the missed-call row is written as the push worker does it.
        public async Task<Guid> MissAsync(User caller, User callee, bool write = true)
        {
            using var db = T.Verify();
            var calls = new CallService(db);
            var room = (await calls.CreateCallAsync(caller.Id, new CreateCallRequest(callee.Id.ToString()), default)).Room!;
            Assert.True((await calls.SignalAsync(caller.Id, new CallSignalRequest(room.Id, "end"), default)).Success);
            if (write) await WriteMissedAsync(room.Id);
            return room.Id;
        }

        public async Task<Guid> MissGroupAsync(User caller, Guid chatRoomId)
        {
            using var db = T.Verify();
            var calls = new CallService(db);
            var room = (await calls.StartGroupCallAsync(caller.Id, chatRoomId, default)).Room!;
            Assert.True((await calls.SignalAsync(caller.Id, new CallSignalRequest(room.Id, "end"), default)).Success);
            await WriteMissedAsync(room.Id);
            return room.Id;
        }

        public async Task WriteMissedAsync(Guid callId)
        {
            using var db = T.Verify();
            var creator = db.CallRooms.Where(r => r.Id == callId).Select(r => r.CreatorId).Single();
            await MissedCallNotifications.SyncAsync(db, (await new CallService(db).GetRoomAsync(callId, creator, default))!, default);
        }

        public async ValueTask DisposeAsync() { client.Dispose(); await app.StopAsync(); await app.DisposeAsync(); T.Dispose(); }
    }

    private class NullService : System.Reflection.DispatchProxy
    {
        public static T Of<T>() where T : class => Create<T, NullService>();
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? args)
        {
            var r = m!.ReturnType;
            if (r == typeof(void)) return null;
            if (r == typeof(Task)) return Task.CompletedTask;
            if (r.IsGenericType && r.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var t = r.GetGenericArguments()[0];
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(t).Invoke(null, [t.IsValueType ? Activator.CreateInstance(t) : null]);
            }
            if (r == typeof(ValueTask)) return ValueTask.CompletedTask;
            return r.IsValueType ? Activator.CreateInstance(r) : null;
        }
    }

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string password, string hash) => password == hash;
    }

    private sealed class Quiet : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class AllowAll : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class FakeLiveKit : ILiveKitTokenService
    {
        public string GenerateToken(string roomName, string identity, string name, TimeSpan? ttl = null,
            IReadOnlyList<string>? sources = null, bool canUpdateOwnMetadata = false) => "token";
        public string? PublicUrl => "ws://127.0.0.1:7880";
        public string? ServerUrl => PublicUrl;
        public string? ServerApiUrl => PublicUrl;
        public string GenerateAdminToken(string? room, TimeSpan? ttl = null, bool record = false) => "admin";
        public bool IsConfigured => true;
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Nik", out var nik)) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new("nik", nik.ToString()), new(ClaimTypes.Name, nik.ToString()) };
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), "test")));
        }
    }
}
