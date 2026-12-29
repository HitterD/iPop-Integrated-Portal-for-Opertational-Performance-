using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Calls;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications.Push;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using S = IPop.Infrastructure.Notifications.Push.PushDispatcher.Status;

namespace IPop.Tests;

/// Ring of a running meeting: one toast with Join/Decline, taken away when the ring ends, and never a second toast for the same
/// invitation. The rings themselves belong to Calls & Meetings; here they are a list.
public class MeetingRingPushTests
{
    private const string Ring = PushDispatcher.MeetingRingKind;
    private static readonly IDataProtectionProvider Dp = new EphemeralDataProtectionProvider();
    private static readonly DateTime Now = DateTime.UtcNow.AddSeconds(1);

    private sealed class Rings : List<MeetingRing>, IMeetingRings
    {
        public Task<MeetingRing?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult(Find(r => r.Id == id));
        public Task<IReadOnlyList<MeetingRing>> NewestAsync(Guid meeting, IReadOnlyCollection<Guid> users, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<MeetingRing>>([.. this.Where(r => r.MeetingId == meeting && users.Contains(r.UserId))
                .GroupBy(r => r.UserId).Select(g => g.MaxBy(r => r.StartedAt)!)]);
        public void End(MeetingRing ring, string reason, DateTime at) => this[FindIndex(r => r.Id == ring.Id)] = ring with { EndedAt = at, EndReason = reason };
    }

    private sealed class Outlets : IWebPushTransport, INativePushTransport
    {
        public List<(PushSubscription Sub, PushPayload P, TimeSpan Ttl)> Web { get; } = [];
        public List<PushPayload> Native { get; } = [];
        public PushSendOutcome Answer { get; set; } = PushSendOutcome.Accepted;
        public bool IsConfigured => true;
        public Task<PushSendOutcome> SendAsync(PushSubscription sub, string json, TimeSpan ttl, bool urgent, string? topic, CancellationToken ct)
        { Web.Add((sub, JsonSerializer.Deserialize<PushPayload>(json, PushDispatcher.Json)!, ttl)); return Task.FromResult(Answer); }
        public Task<PushSendOutcome> SendAsync(PushSubscription sub, PushPayload p, TimeSpan ttl, bool urgent, CancellationToken ct)
        { Native.Add(p); return Task.FromResult(PushSendOutcome.Accepted); }
        public string[] Kinds => [.. Web.Select(x => x.P.Kind)];
    }

    private sealed class World : IDisposable
    {
        public TestDb T { get; } = new();
        public Rings Rings { get; } = [];
        public Outlets Out { get; } = new();
        public User Me { get; }
        public Guid Meeting { get; } = Guid.NewGuid();
        public World() { Me = T.AddUser("Me"); T.SignIn(Me.Id); }

        public PushSubscription Device(string label = "Chrome · Windows", string? endpoint = null, string? ip = null)
        {
            var s = new PushSubscription
            {
                Id = Guid.NewGuid(), UserId = Me.Id, Endpoint = endpoint ?? $"https://fcm.googleapis.com/fcm/send/{Guid.NewGuid():N}", P256dh = "p", Auth = "a",
                Label = label, ClientIp = ip, CreatedAt = Now, LastSeenAt = Now,
            };
            T.Db.PushSubscriptions.Add(s); T.Db.SaveChanges();
            return s;
        }

        /// As Calls & Meetings does it: the ring and its push first, then the invitation.
        public MeetingRing Invite(DateTime? at = null, bool notice = true, string title = "Robusta sync")
        {
            var start = at ?? Now;
            var ring = new MeetingRing(Guid.NewGuid(), Meeting, Me.Id, title, "Robusta", "Yudi", start, start.AddSeconds(30));
            Rings.Add(ring);
            Change(ring, start);
            if (notice) Notice(start);
            return ring;
        }

        public void Change(MeetingRing ring, DateTime at)
        {
            PushDispatcher.StageMeetingRing(T.Db, ring.Id);
            var job = T.Db.ChangeTracker.Entries<PushJob>().Single(e => e.State == EntityState.Added).Entity;
            job.CreatedAt = job.NextAttemptAt = at;
            T.Db.SaveChanges();
        }

        public void Notice(DateTime at)
        {
            var client = T.AddNotificationClient($"c{Guid.NewGuid():N}", "x");
            var r = new NotificationRequest
            {
                Id = Guid.NewGuid(), ClientId = client.Id, IdempotencyKey = Guid.NewGuid().ToString(), Priority = "normal", EventType = "meeting.invited",
                Title = "Meeting invite: Robusta sync", Body = "body", TargetUrl = $"/calls?tab=scheduled&meeting={Meeting}", Status = "delivered",
                AcceptedAt = at, CreatedAt = at, UpdatedAt = at,
            };
            T.Db.NotificationRequests.Add(r);
            T.Db.NotificationDeliveries.Add(new NotificationDelivery { Id = Guid.NewGuid(), RequestId = r.Id, UserId = Me.Id, Status = "delivered", CreatedAt = at, UpdatedAt = at });
            var job = PushQueue.Add(T.Db, "notif", r.Id, [Me.Id], r.EventType, "normal");
            job.CreatedAt = job.NextAttemptAt = at;
            T.Db.SaveChanges();
        }

        /// The worker loops for a while, a pass every second.
        public async Task RunAsync(DateTime from, int seconds = 1)
        {
            for (var i = 0; i < seconds; i++)
                foreach (var lane in Enum.GetValues<PushLane>()) await Worker().ProcessAsync(lane, from.AddSeconds(i), default);
        }

        /// False = Calls & Meetings has not registered its side.
        public bool Registered { get; set; } = true;
        public PushDispatcher Worker() => new(T.Verify(), Out, Dp, NullLogger<PushDispatcher>.Instance, native: Out, meetingRings: Registered ? Rings : null);
        public List<PushDelivery> Rows() => T.Verify().PushDeliveries.AsNoTracking().Include(d => d.Job).ToList();
        public void Dispose() => T.Dispose();
    }

    [Fact]
    public async Task Rings_WithJoinAndDecline_AndTheInvitationWaits()
    {
        using var w = new World();
        w.Device();
        var ring = w.Invite();

        await w.RunAsync(Now, 5);

        var (_, p, ttl) = Assert.Single(w.Out.Web);
        Assert.Equal(Ring, p.Kind);
        Assert.Equal(("Yudi invites you to a meeting", "Robusta sync · Robusta"), (p.Title, p.Body));
        Assert.Equal($"/calls?tab=scheduled&meeting={w.Meeting}&join=1", p.Url);
        Assert.Equal($"meeting:{w.Meeting}", p.Tag);
        Assert.True(p.RequireInteraction);
        Assert.InRange(ttl.TotalSeconds, 20, 30);
        Assert.Equal((ring.Id, w.Me.Id), PushDispatcher.ReadMeetingRingToken(Dp, p.ActionToken));
        Assert.DoesNotContain(p.ActionToken!, p.Url);
    }

    [Theory]
    [InlineData("joined")]
    [InlineData("declined")]
    [InlineData("cancelled")]
    [InlineData("removed")]
    public async Task Settled_ClosesTheToastOnce_AndNoInvitationToastFollows(string reason)
    {
        using var w = new World();
        w.Device(); w.Device("Edge · Windows");
        var ring = w.Invite();
        await w.RunAsync(Now, 2);
        w.Rings.End(ring, reason, Now.AddSeconds(5));
        w.Change(ring, Now.AddSeconds(5));

        await w.RunAsync(Now.AddSeconds(5), 60);

        Assert.Equal([Ring, Ring, "close", "close"], w.Out.Kinds);
        Assert.All(w.Out.Web.Skip(2), x => Assert.Equal($"meeting:{w.Meeting}", x.P.Tag));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]   // as Calls & Meetings does it: only ExpiresAt says so
    public async Task Missed_TakesTheRingAway_AndLeavesTheInvitation(bool endWritten)
    {
        using var w = new World();
        w.Device();
        var ring = w.Invite();
        await w.RunAsync(Now, 2);
        if (endWritten) w.Rings.End(ring, "expired", ring.ExpiresAt);

        await w.RunAsync(Now.AddSeconds(2), 60);

        Assert.Equal([Ring, "close", "notif"], w.Out.Kinds);
        Assert.NotEqual($"meeting:{w.Meeting}", w.Out.Web[2].P.Tag);   // a late close cannot take it away
        Assert.Equal(S.Accepted, w.Rows().Single(d => d.Kind == "notif").Status);
    }

    [Fact]
    public async Task RingAgain_KeepsTheNewToast()
    {
        using var w = new World();
        w.Device();
        var first = w.Invite();
        await w.RunAsync(Now, 2);
        w.Invite(Now.AddSeconds(25), notice: false);
        w.Rings.End(first, "expired", Now.AddSeconds(26));
        w.Change(first, Now.AddSeconds(26));

        await w.RunAsync(Now.AddSeconds(26), 20);
        Assert.Equal([Ring, Ring, "notif"], w.Out.Kinds);

        await w.RunAsync(Now.AddSeconds(46), 15);
        Assert.Equal([Ring, Ring, "notif", "close"], w.Out.Kinds);
    }

    [Fact]
    public async Task ServiceDown_NoRingAfterItEnded()
    {
        using var w = new World();
        w.Device();
        var ring = w.Invite(notice: false);
        w.Out.Answer = PushSendOutcome.FromStatus(503);
        await w.RunAsync(Now);
        w.Out.Answer = PushSendOutcome.Accepted;
        w.Rings.End(ring, "joined", Now.AddSeconds(2));

        await w.RunAsync(Now.AddSeconds(3), 60);

        Assert.DoesNotContain(Ring, w.Out.Kinds.Skip(1));
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("quiet")]
    [InlineData("muted")]
    [InlineData("call")]
    public async Task NotDisturbed(string why)
    {
        using var w = new World();
        w.Device();
        var free = w.T.AddUser("Free");
        if (why == "busy") (w.Me.PresenceManualStatus, w.Me.PresenceLastSeenAt) = ("busy", DateTime.UtcNow);
        else if (why == "call")
            w.T.Db.CallRooms.Add(new CallRoom
            {
                Id = Guid.NewGuid(), CreatorId = free.Id, Kind = CallKind.Group, Status = CallStatus.Active, StartedAt = Now, CreatedAt = Now, UpdatedAt = Now,
                Participants = [new() { Id = Guid.NewGuid(), UserId = w.Me.Id, Status = CallParticipantStatus.Accepted, JoinedAt = Now },
                    new() { Id = Guid.NewGuid(), UserId = free.Id, Status = CallParticipantStatus.Left, JoinedAt = Now }],
            });
        else
            w.T.Db.NotificationPreferences.Add(new NotificationPreference
            {
                Id = Guid.NewGuid(), UserId = w.Me.Id, MutedTypes = why == "muted" ? "meeting" : "", QuietHoursEnabled = why == "quiet",
                QuietStart = $"{Now.AddHours(6):HH:mm}", QuietEnd = $"{Now.AddHours(8):HH:mm}",   // WIB = UTC+7
            });
        w.T.Db.SaveChanges();

        Assert.Equal([w.Me.Id], await PushDispatcher.NotRungAsync(w.T.Db, [w.Me.Id, free.Id], Now, default));
        w.Invite(notice: false);
        await w.RunAsync(Now, 3);
        Assert.Empty(w.Out.Web);
    }

    [Fact]
    public async Task PcWithNotifier_GetsNoRingInTheBrowser_AnotherPcDoes()
    {
        using var w = new World();
        w.Device(ip: "10.0.0.5");
        var other = w.Device(ip: "10.0.0.9");
        w.T.Db.NotifierDevices.Add(new NotifierDevice { Id = Guid.NewGuid(), UserId = w.Me.Id, DeviceKey = "k", MachineName = "PC", RemoteIp = "10.0.0.5", FirstSeenAt = Now, LastSeenAt = Now });
        w.T.Db.SaveChanges();
        w.Invite();

        await w.RunAsync(Now, 60);

        Assert.All(w.Out.Web, x => Assert.Equal(other.Id, x.Sub.Id));
        Assert.Equal([Ring, "close", "notif"], w.Out.Kinds);
    }

    [Fact]
    public async Task AndroidApp_GetsTheInvitationAtOnce_NeverTheRing()
    {
        using var w = new World();
        w.Device("iPop app · Android", NativePush.EndpointOf("token"));
        w.Device("Chrome · Android");
        w.Invite();

        await w.RunAsync(Now, 3);

        Assert.Empty(w.Out.Web);
        Assert.Equal("notif", Assert.Single(w.Out.Native).Kind);
    }

    [Fact]
    public async Task InvitationWithoutARing_IsNotHeld()
    {
        using var w = new World();
        w.Device();
        var old = w.Invite(Now.AddMinutes(-10), notice: false);
        w.Rings.End(old, "declined", Now.AddMinutes(-10));   // an earlier ring says nothing about a new invitation
        w.Notice(Now);

        await w.RunAsync(Now, 2);

        Assert.Equal(["notif"], w.Out.Kinds);
    }

    [Theory]
    [InlineData("declined", 6)]
    [InlineData("declined", 29)]
    [InlineData("removed", 6)]
    public async Task InvitedAgainRightAfterAnswering_GetsTheNewInvitation_Once(string reason, int secondsLater)
    {
        using var w = new World();
        w.Device();
        var ring = w.Invite();
        await w.RunAsync(Now, 2);
        w.Rings.End(ring, reason, Now.AddSeconds(4));
        w.Change(ring, Now.AddSeconds(4));
        await w.RunAsync(Now.AddSeconds(4), 2);

        w.Notice(Now.AddSeconds(secondsLater));   // no second ring: the last one is less than a minute ago
        await w.RunAsync(Now.AddSeconds(secondsLater), 60);

        Assert.Equal([Ring, "close", "notif"], w.Out.Kinds);   // and nothing from the first invitation, which was answered
    }

    [Fact]
    public async Task AnsweredBeforeItsOwnInvitationWasSaved_ShowsNothingMore()
    {
        using var w = new World();
        w.Device();
        var ring = w.Invite(notice: false);
        await w.RunAsync(Now);
        w.Rings.End(ring, "joined", Now.AddSeconds(1));
        w.Change(ring, Now.AddSeconds(1));
        w.Notice(Now.AddSeconds(2));

        await w.RunAsync(Now.AddSeconds(2), 60);

        Assert.Equal([Ring, "close"], w.Out.Kinds);
    }

    [Fact]
    public async Task PasscodeInTheMeetingTitle_StaysOut()
    {
        using var w = new World();
        w.Device();
        w.Invite(title: "Sync passcode 483 920", notice: false);
        await w.RunAsync(Now, 2);
        Assert.DoesNotContain("483", Assert.Single(w.Out.Web).P.Body);
    }

    [Fact]
    public async Task WithoutCallsAndMeetings_NoRing_AndTheInvitationComesAtOnce()
    {
        using var w = new World { Registered = false };
        w.Device();
        w.Invite();

        await w.RunAsync(Now, 3);

        Assert.Equal(["notif"], w.Out.Kinds);
        Assert.All(w.T.Verify().PushJobs.AsNoTracking().ToList(), j => Assert.True(j.ExpandedAt is not null && j.LastError is null));
    }

    // ── Decline ───────────────────────────────────────────────────────────────

    private sealed class Answers : IMeetingRingAnswers
    {
        public List<(Guid, Guid)> Declined { get; } = [];
        public Task DeclineAsync(Guid ringId, Guid userId, CancellationToken ct) { Declined.Add((ringId, userId)); return Task.CompletedTask; }
    }

    private static string Token(IDataProtectionProvider dp, string purpose, Guid a, Guid b, TimeSpan life) =>
        dp.CreateProtector(purpose).ToTimeLimitedDataProtector().Protect($"{a:N}|{b:N}", life);

    private static async Task<WebApplication> HostAsync(World w, Answers? answers)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddScoped(_ => w.T.Verify());
        b.Services.AddSingleton(Dp).AddSingleton(new PushOptions()).AddSingleton(new FcmOptions()).AddSingleton<PushQueue>();
        b.Services.AddSingleton((ICallService)RemoteAuthHost.Noop.For(typeof(ICallService)));
        b.Services.AddSignalR();
        b.Services.AddAuthentication(); b.Services.AddAuthorization();
        b.Services.AddRateLimiter(o => o.AddPolicy("push-action", _ => System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("")));
        if (answers is not null) b.Services.AddSingleton<IMeetingRingAnswers>(answers);
        var app = b.Build();
        app.UseAuthentication(); app.UseAuthorization();
        app.MapPush();
        await app.StartAsync();
        return app;
    }

    private static async Task<HttpStatusCode> PostAsync(WebApplication app, string token, string action)
    {
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        return (await http.PostAsJsonAsync("/api/push/meeting-ring-action", new { token, action })).StatusCode;
    }

    [Fact]
    public async Task Decline_WithoutCallsAndMeetings_IsNotFound()
    {
        using var w = new World();
        await using var app = await HostAsync(w, null);
        var token = Token(Dp, PushDispatcher.MeetingRingActionPurpose, Guid.NewGuid(), w.Me.Id, TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.NotFound, await PostAsync(app, token, "decline"));
    }

    [Fact]
    public async Task Decline_OnlyWithATokenOfThatRing()
    {
        using var w = new World();
        var answers = new Answers();
        await using var app = await HostAsync(w, answers);
        Task<HttpStatusCode> Post(string token, string action = "decline") => PostAsync(app, token, action);

        var (ring, minute) = (Guid.NewGuid(), TimeSpan.FromMinutes(1));
        var good = Token(Dp, PushDispatcher.MeetingRingActionPurpose, ring, w.Me.Id, minute);
        Assert.Equal(HttpStatusCode.NoContent, await Post(good));
        Assert.Equal([(ring, w.Me.Id)], answers.Declined);

        Assert.Equal(HttpStatusCode.BadRequest, await Post(good, "join"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Post("x"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Post(Token(Dp, PushDispatcher.CallActionPurpose, ring, w.Me.Id, minute)));   // a call's token
        Assert.Equal(HttpStatusCode.Unauthorized, await Post(Token(Dp, PushDispatcher.MeetingRingActionPurpose, ring, w.Me.Id, TimeSpan.FromSeconds(-1))));
        Assert.Equal(HttpStatusCode.Unauthorized, await Post(Token(new EphemeralDataProtectionProvider(), PushDispatcher.MeetingRingActionPurpose, ring, w.Me.Id, minute)));
        Assert.Single(answers.Declined);
    }
}
