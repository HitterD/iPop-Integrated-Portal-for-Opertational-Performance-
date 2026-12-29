using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using IPop.Api.Calls;
using IPop.Api.Endpoints;
using IPop.Api.MeetingRooms;
using IPop.Application.Auth;
using IPop.Application.Calls;
using IPop.Application.Hall;
using IPop.Application.MeetingRooms;
using IPop.Application.Notifications;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Calls;
using IPop.Infrastructure.MeetingRooms;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Settings;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using static IPop.Tests.MeetingRoomServiceTests;

namespace IPop.Tests;

/// Inviting people really puts them on the meeting, rings them when it is running, and being invited is enough to walk in
/// (owner decisions 5, 6, 7 and 16 of 2026-12-29), through the real endpoints.
public sealed partial class MeetingInviteRingTests
{
    // ── who gets in without a passcode (every way in) ────────────────────────────

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]     // locked
    [InlineData(false, true)]     // said "can't go" before
    [InlineData(true, true)]
    public async Task An_invited_person_walks_in_without_a_passcode(bool locked, bool declined)
    {
        await using var h = await Host.StartAsync();
        var m = h.Book(-5, h.Andi);
        h.Edit(db =>
        {
            if (locked) db.Meetings.Single(x => x.Id == m.Id).RoomLockedAt = DateTime.UtcNow;
            if (declined) db.MeetingAttendees.Single(a => a.UserId == h.Andi.Id).RsvpStatus = "decline";
        });
        Assert.Equal("ready", (await h.OkAsync(h.Andi, $"meetings/{m.Id}/open")).GetProperty("state").GetString());
        Assert.StartsWith("200", await h.SendAsync(h.Andi, $"meetings/{m.Id}/join"));
        Assert.Null(await h.RoomJoinAsync(h.Andi, null));
        Assert.StartsWith("200", await h.SendAsync(h.Andi, "links/join", new { code = m.MeetingCode, passcode = m.RoomPassword }));
    }

    [Fact]
    public async Task A_locked_room_keeps_guests_and_link_holders_out_and_a_removed_person_stays_out()
    {
        await using var h = await Host.StartAsync();
        var m = h.Book(-5, h.Andi);
        Assert.StartsWith("200", await h.SendAsync(h.Budi, "links/join", new { code = m.MeetingCode, passcode = m.RoomPassword }));   // a guest pass
        h.Edit(db => db.Meetings.Single(x => x.Id == m.Id).RoomLockedAt = DateTime.UtcNow);
        Assert.Equal("room_locked", await h.RoomJoinAsync(h.Budi, null));
        Assert.Contains("\"locked\"", await h.SendAsync(h.Budi, "links/join", new { code = m.MeetingCode, passcode = m.RoomPassword }));
        Assert.StartsWith("409", await h.SendAsync(h.Budi, $"meetings/{m.Id}/join"));

        h.Remove(m, h.Andi);
        Assert.Contains("not_invited", await h.SendAsync(h.Andi, $"meetings/{m.Id}/join"));
        Assert.Contains("not_invited", await h.SendAsync(h.Andi, $"meetings/{m.Id}/open"));
        Assert.Contains("password_required", await h.SendAsync(h.Citra, $"meetings/{m.Id}/join"));
        Assert.StartsWith("404", await h.SendAsync(h.Andi, $"meetings/{Guid.NewGuid()}/join"));
    }

    [Fact]
    public async Task Joining_a_meeting_that_has_not_started_says_early_instead_of_asking_for_the_passcode_of_the_one_in_the_room()
    {
        await using var h = await Host.StartAsync();
        h.Book(-5, 30, h.Citra);                       // someone else's meeting holds the room
        var mine = h.Book(40, 30, h.Andi);
        var answer = await h.SendAsync(h.Andi, $"meetings/{mine.Id}/join");
        Assert.StartsWith("409", answer);
        Assert.Contains("\"early\"", answer);
        Assert.Equal(mine.Id, (await h.OkAsync(h.Andi, "kalosi/mine", get: true)).GetProperty("meetingId").GetGuid());
        Assert.Equal(JsonValueKind.Null, (await h.OkAsync(h.Budi, "kalosi/mine", get: true)).GetProperty("meetingId").ValueKind);
    }

    // ── inviting ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Inviting_puts_the_person_on_the_meeting_notifies_and_rings_them_with_no_passcode_or_nik_in_the_ring()
    {
        await using var h = await Host.StartAsync();
        var m = h.Book(-5, h.Andi);
        var r = (await h.OkAsync(h.Andi, $"meetings/{m.Id}/invite", new { userIds = new[] { h.Budi.Id } })).GetProperty("results")[0];
        Assert.Equal(("invited", true), (r.GetProperty("result").GetString(), r.GetProperty("rang").GetBoolean()));
        Assert.Null(await h.RoomJoinAsync(h.Budi, null));

        var ring = Assert.Single(h.Hub.Sent, s => s.Method == MeetingRingEvents.Ring);
        Assert.Equal($"user:{h.Budi.Id}", ring.Group);
        Assert.DoesNotContain(m.RoomPassword!, ring.Json);
        Assert.DoesNotContain("nik", ring.Json, StringComparison.OrdinalIgnoreCase);
        using var db = h.T.Verify();
        var note = db.NotificationDeliveries.Include(d => d.Request).Single(d => d.UserId == h.Budi.Id).Request;
        Assert.Equal(("meeting.invited", $"/calls?tab=scheduled&meeting={m.Id}"), (note.EventType, note.TargetUrl));
    }

    [Fact]
    public async Task A_guest_may_invite_only_while_inside_and_an_outsider_never()
    {
        await using var h = await Host.StartAsync();
        var m = h.Book(-5, h.Andi);
        h.Edit(db => db.MeetingRoomGuests.Add(new MeetingRoomGuest { MeetingId = m.Id, UserId = h.Budi.Id, AdmittedAt = DateTime.UtcNow }));
        var body = new { userIds = new[] { h.Citra.Id } };
        Assert.StartsWith("404", await h.SendAsync(h.Budi, $"meetings/{m.Id}/invite", body));
        h.Inside(m, h.Budi);
        Assert.StartsWith("200", await h.SendAsync(h.Budi, $"meetings/{m.Id}/invite", body));
        Assert.StartsWith("404", await h.SendAsync(h.T.AddUser("X1"), $"meetings/{m.Id}/invite", body));
    }

    [Fact]
    public async Task In_a_locked_room_only_the_organizer_invites()
    {
        await using var h = await Host.StartAsync();
        var m = h.Book(-5, h.Andi);
        h.Edit(db => db.Meetings.Single(x => x.Id == m.Id).RoomLockedAt = DateTime.UtcNow);
        var body = new { userIds = new[] { h.Citra.Id } };
        Assert.Contains("room_locked", await h.SendAsync(h.Andi, $"meetings/{m.Id}/invite", body));
        Assert.StartsWith("200", await h.SendAsync(h.Org, $"meetings/{m.Id}/invite", body));
        Assert.Null(await h.RoomJoinAsync(h.Citra, null));
    }

    [Fact]
    public async Task Only_the_organizer_brings_back_someone_who_was_taken_off()
    {
        await using var h = await Host.StartAsync();
        var m = h.Book(-5, h.Andi, h.Budi);
        h.Remove(m, h.Budi);
        var body = new { userIds = new[] { h.Budi.Id } };
        Assert.Contains("\"removed\"", await h.SendAsync(h.Andi, $"meetings/{m.Id}/invite", body));
        Assert.Equal("not_invited", await h.RoomJoinAsync(h.Budi, m.RoomPassword));
        Assert.DoesNotContain(h.Hub.Sent, s => s.Group == $"user:{h.Budi.Id}");
        Assert.Contains("\"invited\"", await h.SendAsync(h.Org, $"meetings/{m.Id}/invite", body));
        Assert.Null(await h.RoomJoinAsync(h.Budi, null));
    }

    [Fact]
    public async Task Inviting_again_asks_a_declined_person_anew_and_skips_who_is_inside_or_already_on_it()
    {
        await using var h = await Host.StartAsync();
        var m = h.Book(-5, h.Andi, h.Budi, h.Citra);
        h.Edit(db => db.MeetingAttendees.Single(a => a.UserId == h.Andi.Id).RsvpStatus = "decline");
        h.Inside(m, h.Budi);
        var results = (await h.OkAsync(h.Org, $"meetings/{m.Id}/invite", new { userIds = new[] { h.Andi.Id, h.Budi.Id, h.Citra.Id, Guid.NewGuid() } }))
            .GetProperty("results").EnumerateArray().Select(x => x.GetProperty("result").GetString()).ToList();
        Assert.Equal(["invited", "already_in", "already_invited", "not_found"], results);
        using var db = h.T.Verify();
        Assert.Equal("pending", db.MeetingAttendees.Single(a => a.UserId == h.Andi.Id).RsvpStatus);
        Assert.Equal(1, db.MeetingAttendees.Count(a => a.MeetingId == m.Id && a.UserId == h.Citra.Id));
    }

    // ── ringing ─────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("later")]
    [InlineData("busy")]
    [InlineData("quiet")]
    [InlineData("call")]
    [InlineData("other room")]
    [InlineData("no calls")]
    public async Task No_ring_only_the_notification(string why)
    {
        await using var h = await Host.StartAsync();
        var m = h.Book(why == "later" ? 30 : -5);
        h.Edit(db =>
        {
            var budi = db.Users.Single(u => u.Id == h.Budi.Id);
            if (why == "busy") (budi.PresenceManualStatus, budi.PresenceLastSeenAt) = ("busy", DateTime.UtcNow);
            if (why == "quiet") db.NotificationPreferences.Add(new NotificationPreference { Id = Guid.NewGuid(), UserId = budi.Id, QuietHoursEnabled = true, QuietStart = "00:00", QuietEnd = "23:59" });
            if (why == "call")
            {
                var call = new CallRoom { Id = Guid.NewGuid(), Kind = CallKind.User, Status = CallStatus.Active, CreatorId = budi.Id, CreatedAt = DateTime.UtcNow };
                call.Participants.Add(new CallParticipant { Id = Guid.NewGuid(), UserId = budi.Id, Status = CallParticipantStatus.Accepted, JoinedAt = DateTime.UtcNow });
                db.CallRooms.Add(call);
            }
        });
        if (why == "other room") h.Inside(h.Book(-5, 60, "SJA Hall · Robusta", h.Budi), h.Budi);
        if (why == "no calls") h.NoCalls.Add(h.Budi.Id);
        var r = (await h.OkAsync(h.Org, $"meetings/{m.Id}/invite", new { userIds = new[] { h.Budi.Id } })).GetProperty("results")[0];
        Assert.Equal(("invited", false), (r.GetProperty("result").GetString(), r.GetProperty("rang").GetBoolean()));
        Assert.DoesNotContain(h.Hub.Sent, s => s.Method == MeetingRingEvents.Ring);
        using var db = h.T.Verify();
        Assert.Equal(1, db.NotificationDeliveries.Count(d => d.UserId == h.Budi.Id));
    }

    [Fact]
    public async Task Declining_ends_the_ring_everywhere_tells_the_inviter_and_a_second_ring_waits_a_minute()
    {
        await using var h = await Host.StartAsync();
        var m = h.Book(-5, h.Andi);
        var body = new { userIds = new[] { h.Budi.Id } };
        await h.OkAsync(h.Andi, $"meetings/{m.Id}/invite", body);
        Assert.Equal(1, (await h.OkAsync(h.Budi, "rings", get: true)).GetArrayLength());

        Assert.StartsWith("204", await h.SendAsync(h.Budi, $"meetings/{m.Id}/ring/answer", new { action = "decline" }));
        Assert.Equal(0, (await h.OkAsync(h.Budi, "rings", get: true)).GetArrayLength());
        Assert.Contains(h.Hub.Sent, s => s.Group == $"user:{h.Budi.Id}" && s.Method == MeetingRingEvents.Ended && s.Json.Contains("declined"));
        Assert.Contains(h.Hub.Sent, s => s.Group == $"user:{h.Andi.Id}" && s.Method == MeetingRingEvents.Answered);
        using (var db = h.T.Verify()) Assert.Equal("decline", db.MeetingAttendees.Single(a => a.UserId == h.Budi.Id).RsvpStatus);

        var again = (await h.OkAsync(h.Andi, $"meetings/{m.Id}/invite", body)).GetProperty("results")[0];
        Assert.Equal(("invited", false), (again.GetProperty("result").GetString(), again.GetProperty("rang").GetBoolean()));
        h.Edit(db => { foreach (var r in db.MeetingRings) r.StartedAt = r.StartedAt.AddSeconds(-61); });
        Assert.True((await h.OkAsync(h.Andi, $"meetings/{m.Id}/invite", body)).GetProperty("results")[0].GetProperty("rang").GetBoolean());
    }

    [Fact]
    public async Task Joining_answers_the_ring_and_being_taken_off_or_a_cancelled_meeting_hides_it()
    {
        await using var h = await Host.StartAsync();
        var m = h.Book(-5);
        await h.OkAsync(h.Org, $"meetings/{m.Id}/invite", new { userIds = new[] { h.Andi.Id, h.Budi.Id, h.Citra.Id } });
        Assert.StartsWith("200", await h.SendAsync(h.Andi, $"meetings/{m.Id}/join"));
        Assert.Contains(h.Hub.Sent, s => s.Group == $"user:{h.Andi.Id}" && s.Method == MeetingRingEvents.Ended && s.Json.Contains("joined"));
        // In again, no ring open any more: the banner of a missed one still has to close on their other devices.
        var before = h.Hub.Sent.Count;
        Assert.StartsWith("200", await h.SendAsync(h.Andi, $"meetings/{m.Id}/join"));
        Assert.Contains(h.Hub.Sent.Skip(before), s => s.Group == $"user:{h.Andi.Id}" && s.Method == MeetingRingEvents.Ended && s.Json.Contains(m.Id.ToString()));

        h.Remove(m, h.Budi);
        Assert.Equal(0, (await h.OkAsync(h.Budi, "rings", get: true)).GetArrayLength());
        Assert.Equal(1, (await h.OkAsync(h.Citra, "rings", get: true)).GetArrayLength());
        h.Edit(db => db.Meetings.Single(x => x.Id == m.Id).Status = MeetingStatus.Cancelled);
        Assert.Equal(0, (await h.OkAsync(h.Citra, "rings", get: true)).GetArrayLength());
    }

    [Fact]
    public async Task Adding_someone_by_editing_a_running_meeting_rings_them()
    {
        await using var h = await Host.StartAsync();
        var m = h.Book(-5, h.Andi);
        var edit = new { title = m.Title, startAt = m.StartAt, endAt = m.EndAt, location = m.Location, attendeeNiks = new[] { h.Andi.Id.ToString(), h.Budi.Id.ToString() } };
        Assert.StartsWith("200", await h.SendAsync(h.Org, $"/api/meetings/{m.Id}", edit, HttpMethod.Put));
        Assert.Equal($"user:{h.Budi.Id}", Assert.Single(h.Hub.Sent, s => s.Method == MeetingRingEvents.Ring).Group);
    }

    [Fact]
    public async Task The_ring_and_its_push_are_saved_before_the_invitation_and_every_end_wakes_the_push()
    {
        await using var h = await Host.StartAsync();
        var m = h.Book(-5);
        await h.OkAsync(h.Org, $"meetings/{m.Id}/invite", new { userIds = new[] { h.Andi.Id, h.Budi.Id } });
        List<PushJob> Jobs() { using var db = h.T.Verify(); return [.. db.PushJobs.AsNoTracking().OrderBy(j => j.CreatedAt)]; }
        var jobs = Jobs();
        Assert.Equal(2, jobs.Count(j => j.Kind == PushDispatcher.MeetingRingKind));
        Assert.True(jobs.Where(j => j.Kind == PushDispatcher.MeetingRingKind).Max(j => j.CreatedAt) <= jobs.Where(j => j.Kind == "notif").Min(j => j.CreatedAt));

        Assert.StartsWith("200", await h.SendAsync(h.Org, $"/api/meetings/{m.Id}/cancel", new { }));
        using var db = h.T.Verify();
        Assert.All(db.MeetingRings, r => Assert.Equal("cancelled", r.EndReason));
        Assert.Equal(4, Jobs().Count(j => j.Kind == PushDispatcher.MeetingRingKind));
    }

    [Fact]
    public async Task Decline_from_a_toast_counts_once_also_when_late_and_never_for_someone_else()
    {
        await using var h = await Host.StartAsync();
        var m = h.Book(-5);
        await h.OkAsync(h.Org, $"meetings/{m.Id}/invite", new { userIds = new[] { h.Andi.Id, h.Budi.Id } });
        Guid Ring(User u) { using var db = h.T.Verify(); return db.MeetingRings.Single(r => r.UserId == u.Id).Id; }
        string Rsvp(User u) { using var db = h.T.Verify(); return db.MeetingAttendees.Single(a => a.UserId == u.Id).RsvpStatus; }
        void Expire() => h.Edit(db => { foreach (var r in db.MeetingRings) r.ExpiresAt = DateTime.UtcNow.AddSeconds(-60); });

        await h.WithSignalAsync(s => s.DeclineAsync(Ring(h.Andi), h.Budi.Id, default));
        Assert.Equal("pending", Rsvp(h.Andi));
        Expire();
        await h.WithSignalAsync(s => s.DeclineAsync(Ring(h.Andi), h.Andi.Id, default));
        Assert.Equal("decline", Rsvp(h.Andi));
        Assert.Single(h.Hub.Sent, s => s.Method == MeetingRingEvents.Answered);

        h.Edit(db => db.MeetingAttendees.Single(a => a.UserId == h.Andi.Id).RsvpStatus = "accept");   // changed their mind
        await h.WithSignalAsync(s => s.DeclineAsync(Ring(h.Andi), h.Andi.Id, default));
        Assert.Equal("accept", Rsvp(h.Andi));
    }

    [Theory]
    [InlineData("declined on the toast", new[] { "meeting-ring", "close" })]
    [InlineData("cancelled", new[] { "meeting-ring", "close" })]
    [InlineData("missed", new[] { "meeting-ring", "close", "notif" })]
    public async Task A_closed_browser_gets_one_ring_toast_and_the_invitation_only_when_it_was_missed(string how, string[] kinds)
    {
        await using var h = await Host.StartAsync();
        h.T.SignIn(h.Budi.Id);
        h.Edit(db => db.PushSubscriptions.Add(new PushSubscription
        {
            Id = Guid.NewGuid(), UserId = h.Budi.Id, Endpoint = $"https://fcm.googleapis.com/fcm/send/{Guid.NewGuid():N}", P256dh = "p", Auth = "a",
            Label = "Chrome · Windows", CreatedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow,
        }));
        var m = h.Book(-5);
        var push = new WebPush();
        async Task RunAsync(DateTime at)
        {
            for (var i = 0; i < 3; i++)
                foreach (var lane in Enum.GetValues<PushLane>())
                {
                    using var db = h.T.Verify();
                    await new PushDispatcher(db, push, Dp, NullLogger<PushDispatcher>.Instance, meetingRings: h.Rings(db)).ProcessAsync(lane, at.AddSeconds(i), default);
                }
        }
        await h.OkAsync(h.Org, $"meetings/{m.Id}/invite", new { userIds = new[] { h.Budi.Id } });
        var now = DateTime.UtcNow.AddSeconds(1);
        await RunAsync(now);
        var toast = Assert.Single(push.Sent);
        Assert.Equal($"/calls?tab=scheduled&meeting={m.Id}&join=1", toast.Url);
        Assert.DoesNotContain(m.RoomPassword!, JsonSerializer.Serialize(toast));

        if (how == "cancelled") await h.OkAsync(h.Org, $"/api/meetings/{m.Id}/cancel", new { });
        if (how == "declined on the toast")
        {
            var (ring, user) = PushDispatcher.ReadMeetingRingToken(Dp, toast.ActionToken)!.Value;
            await h.WithSignalAsync(s => s.DeclineAsync(ring, user, default));
            using var db = h.T.Verify();
            Assert.Equal("decline", db.MeetingAttendees.Single(a => a.UserId == h.Budi.Id).RsvpStatus);
        }
        await RunAsync(how == "missed" ? now.AddSeconds(32) : now.AddSeconds(4));
        await RunAsync(now.AddSeconds(40));
        Assert.Equal(kinds.Order(), push.Sent.Where(p => !p.Title.Contains("cancel", StringComparison.OrdinalIgnoreCase)).Select(p => p.Kind).Order());
    }

    private static readonly Microsoft.AspNetCore.DataProtection.IDataProtectionProvider Dp = new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider();

    private sealed class WebPush : IWebPushTransport
    {
        public List<PushPayload> Sent { get; } = [];
        public bool IsConfigured => true;
        public Task<PushSendOutcome> SendAsync(PushSubscription sub, string json, TimeSpan ttl, bool urgent, string? topic, CancellationToken ct)
        { Sent.Add(JsonSerializer.Deserialize<PushPayload>(json, PushDispatcher.Json)!); return Task.FromResult(PushSendOutcome.Accepted); }
    }

    // ── host ────────────────────────────────────────────────────────────────────

    private sealed partial class Host(WebApplication app, HttpClient client, TestDb t, FakeRoomAdmin liveKit, RecordingHub hub, HashSet<Guid> noCalls) : IAsyncDisposable
    {
        public TestDb T { get; } = t;
        public RecordingHub Hub { get; } = hub;
        public HashSet<Guid> NoCalls { get; } = noCalls;
        public User Org { get; } = t.AddUser("O1");
        public User Andi { get; } = t.AddUser("A1");
        public User Budi { get; } = t.AddUser("B1");
        public User Citra { get; } = t.AddUser("C1");

        public static async Task<Host> StartAsync()
        {
            var (t, lk, hub, noCalls) = (new TestDb(), new FakeRoomAdmin(), new RecordingHub(), new HashSet<Guid>());
            var occupancy = new RoomOccupancyTracker(DateTime.MinValue, TimeSpan.MaxValue);
            var b = WebApplication.CreateBuilder();
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            var s = b.Services;
            s.AddScoped(_ => new IPopDbContext(t.Options));
            s.AddSingleton<ILiveKitRoomAdmin>(lk);
            s.AddSingleton<ILiveKitTokenService, FakeTokens>();
            s.AddSingleton<RoomPasswordLimiter>();
            s.AddSingleton<RoomPeopleCache>();
            s.AddSingleton(occupancy);
            s.AddScoped<IMeetingRoomService>(sp => Rooms(sp.GetRequiredService<IPopDbContext>(), lk, sp.GetRequiredService<RoomPasswordLimiter>(), occupancy));
            s.AddScoped<IMeetingLinkService>(sp => new MeetingLinkService(sp.GetRequiredService<IPopDbContext>(), sp.GetRequiredService<IMeetingRoomService>(), lk,
                sp.GetRequiredService<RoomPasswordLimiter>(), occupancy));
            s.AddScoped<MeetingInvites>();
            s.AddScoped<MeetingRings>();
            s.AddScoped<IMeetingRings>(sp => sp.GetRequiredService<MeetingRings>());
            s.AddScoped<MeetingRingSignal>();
            s.AddSingleton<PushQueue>();
            s.AddSingleton<IPermissionEvaluator>(new Permissions(noCalls));
            s.AddSingleton<IHubContext<CallHub>>(hub);
            s.AddSingleton<IRealtime>(new RecordingRealtime());
            s.AddSingleton(NullService.Of<IMeetingRecordingService>());
            s.AddScoped<INotificationNeeds>(sp => new NotificationNeeds(sp.GetRequiredService<IPopDbContext>(), NullLogger<NotificationNeeds>.Instance, sp.GetRequiredService<IRealtime>()));
            s.AddScoped<INotificationGatewayService>(sp => new NotificationGatewayService(sp.GetRequiredService<IPopDbContext>(), new Hasher(),
                NullLogger<NotificationGatewayService>.Instance, new Quiet(), new PushQueue()));
            s.AddRateLimiter(MeetingInviteEndpoints.AddRateLimit);
            s.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
            s.AddAuthorization();
            var app = b.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseRateLimiter();
            app.MapGroup("/api/meeting-rooms").RequireAuthorization().MapMeetingLinks().MapMeetingInvites();
            app.MapMeetings();
            await app.StartAsync();
            var h = new Host(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) }, t, lk, hub, noCalls);
            SafeBookingTime.BookFromMidday(t, h.Org.Id);
            return h;
        }

        private static MeetingRoomService Rooms(IPopDbContext db, FakeRoomAdmin lk, RoomPasswordLimiter limiter, RoomOccupancyTracker occupancy) =>
            new(db, lk, new FakeTokens(), new DbSettings(db), limiter, new RoomMeetingCreator(db), occupancy);

        public Meeting Book(int startsIn, params User[] people) => Book(startsIn, 60, people);
        public Meeting Book(int startsIn, int minutes, params User[] people) => Book(startsIn, minutes, "SJA Hall · Kalosi", people);
        public Meeting Book(int startsIn, int minutes, string location, params User[] people)
        {
            var start = DateTime.UtcNow.AddMinutes(startsIn);
            var m = new Meeting
            {
                Id = Guid.NewGuid(), Title = "Weekly sync", StartAt = start, EndAt = start.AddMinutes(minutes), Location = location, Kind = MeetingKind.Room,
                OrganizerId = Org.Id, Status = MeetingStatus.Active, CreatedAt = DateTime.UtcNow.AddDays(-1),
            };
            MeetingEndpoints.SyncRoomPassword(m);
            foreach (var p in people) m.Attendees.Add(new MeetingAttendee { Id = Guid.NewGuid(), UserId = p.Id, RsvpStatus = "accept" });
            Edit(db => db.Meetings.Add(m));
            return m;
        }

        public void Edit(Action<IPopDbContext> change) { using var db = T.Verify(); change(db); db.SaveChanges(); }

        public void Remove(Meeting m, User u) => Edit(db =>
        {
            db.MeetingAttendees.RemoveRange(db.MeetingAttendees.Where(a => a.MeetingId == m.Id && a.UserId == u.Id));
            db.MeetingRemovedAttendees.Add(new MeetingRemovedAttendee { MeetingId = m.Id, UserId = u.Id, RemovedAt = DateTime.UtcNow });
        });

        public MeetingRings Rings(IPopDbContext db) => new(db, liveKit, new Permissions(NoCalls), new RoomPeopleCache());

        public async Task WithSignalAsync(Func<MeetingRingSignal, Task> act)
        {
            using var scope = app.Services.CreateScope();
            await act(scope.ServiceProvider.GetRequiredService<MeetingRingSignal>());
        }

        public void Inside(Meeting m, params User[] people) =>
            liveKit.Rooms[FakeRoomAdmin.Media(HallBooking.RoomKey(m.Location)!, m.Id)] =
                people.Select(p => new LiveKitParticipant(p.Id.ToString(), p.Name, [], new Dictionary<string, string>())).ToList();

        public async Task<string?> RoomJoinAsync(User u, string? passcode)
        {
            using var db = T.Verify();
            return (await Rooms(db, liveKit, new RoomPasswordLimiter(), new RoomOccupancyTracker(DateTime.MinValue, TimeSpan.MaxValue)).JoinAsync(u.Id, "kalosi", passcode, default)).Error;
        }

        /// "200 {json}". A path without a leading slash is under /api/meeting-rooms.
        public async Task<string> SendAsync(User who, string path, object? body = null, HttpMethod? method = null)
        {
            using var req = new HttpRequestMessage(method ?? HttpMethod.Post, path.StartsWith('/') ? path : "/api/meeting-rooms/" + path)
                { Content = body is null ? null : JsonContent.Create(body) };
            req.Headers.Add("X-Test-Nik", who.Nik);
            using var res = await client.SendAsync(req);
            return $"{(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}";
        }

        public async Task<JsonElement> OkAsync(User who, string path, object? body = null, bool get = false)
        {
            var answer = await SendAsync(who, path, body, get ? HttpMethod.Get : HttpMethod.Post);
            Assert.True(answer.StartsWith("200"), $"{path}: {answer}");
            return JsonDocument.Parse(answer[4..]).RootElement;
        }

        public async ValueTask DisposeAsync() { client.Dispose(); await app.DisposeAsync(); T.Dispose(); }
    }

    private sealed class Permissions(HashSet<Guid> noCalls) : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) =>
            Task.FromResult(!noCalls.Contains(userId));
    }

    private class NullService : System.Reflection.DispatchProxy
    {
        public static T Of<T>() where T : class => Create<T, NullService>();
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? args) =>
            m!.ReturnType == typeof(Task) ? Task.CompletedTask : throw new NotSupportedException(m.Name);
    }

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string hash, string password) => hash == password;
    }

    private sealed class Quiet : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(Request.Headers.TryGetValue("X-Test-Nik", out var nik)
            ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new Claim("nik", nik!)], "test")), "test"))
            : AuthenticateResult.NoResult());
    }
}
