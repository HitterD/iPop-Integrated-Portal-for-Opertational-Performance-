using IPop.Application.Auth;
using IPop.Application.Notifications;
using IPop.Application.Notifier;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications;
using IPop.Notifier.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static IPop.Api.Endpoints.NotificationGatewayEndpoints;

namespace IPop.Tests;

/// "Edits not saved", exactly as module Files publishes it: stored, grouped, what holds it back, and closed after the download.
public sealed class KeptEditNoticeTests : IDisposable
{
    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string password, string hash) => password == hash;
    }

    private sealed class Recorder : INotificationRealtimeBroadcaster
    {
        public List<NotificationDeliveryState> Sent { get; } = [];
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) { Sent.AddRange(deliveries); return Task.CompletedTask; }
    }

    private static readonly Guid Copy = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
    private static readonly string Key = $"kept-edit:{Copy}", Url = $"/notifications?open=kept-edit:{Copy}";
    private static readonly DateTime Until = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(30), DateTimeKind.Utc);
    private readonly TestDb t = new();
    private readonly User me, other;
    private readonly Recorder live = new();

    public KeptEditNoticeTests()
    {
        (me, other) = (t.AddUser("1"), t.AddUser("2"));
        me.PresenceLastSeenAt = DateTime.UtcNow;   // iPop is open: the live notification is sent
        t.Db.SaveChanges();
    }

    public void Dispose() => t.Dispose();

    private async Task<NotificationDelivery> Publish(User to, Guid? copy = null, string eventType = KeptEditNotice.EventType)
    {
        live.Sent.Clear();
        var id = copy ?? Copy;
        var r = await new NotificationGatewayService(t.Verify(), new Hasher(), NullLogger<NotificationGatewayService>.Instance, live)
            .PublishInternalAsync("files", eventType, "Edits not saved: Production plan Q1 2027.docx", "The file on the NAS is unchanged. Download your copy by 28 Jan.",
                new NotificationTarget(UserId: to.Id), new NotificationMeta(TargetKey: $"kept-edit:{id}", Needs: "download", NeedsUntil: Until),
                idempotencyKey: $"kept-edit:{id}:{to.Id}", priority: "high", targetUrl: $"/notifications?open=kept-edit:{id}");
        Assert.True(r.Success);
        return await t.Verify().NotificationDeliveries.Include(d => d.Request).SingleAsync(d => d.RequestId == r.RequestId);
    }

    private void Prefs(Action<NotificationPreference> set)
    {
        var p = new NotificationPreference { Id = Guid.NewGuid(), UserId = me.Id };
        set(p);
        t.Db.NotificationPreferences.Add(p);
        t.Db.SaveChanges();
    }

    [Theory]
    [InlineData("/notifications?open=kept-edit:0f8fad5b-d9cb-469f-a165-70867728950e", true)]
    [InlineData("/notifications?open=kept-edit:0F8FAD5B-D9CB-469F-A165-70867728950E&x=1", true)]
    [InlineData("/notifications?open=kept-edit:nonsense", false)]
    [InlineData("/notifications?open=task:0f8fad5b-d9cb-469f-a165-70867728950e", false)]
    [InlineData("/files?open=kept-edit:0f8fad5b-d9cb-469f-a165-70867728950e", false)]
    [InlineData("/notifications", false)]
    [InlineData(null, false)]
    public void IdOf_ReadsOnlyItsOwnLink(string? url, bool found) => Assert.Equal(found ? Copy : null, KeptEditNotice.IdOf(url));

    [Fact]
    public async Task EverybodyGetsTheirOwn_Once_WithTheDeadline()
    {
        foreach (var who in new[] { me, other, me })
        {
            var d = await Publish(who);
            Assert.Equal((who.Id, Key, "download", Url), (d.UserId, d.TargetKey, d.Needs, d.Request.TargetUrl));
            Assert.Equal((Until, "high", (string?)null), (d.NeedsUntil!.Value, d.Request.Priority, d.Level));
        }
        Assert.Equal(2, await t.Verify().NotificationDeliveries.CountAsync());

        var row = Assert.Single((await ListGroupsCore(t.Verify(), me.Id, "needs", null, null, null, null, null, 30, default)).Result!.Items);
        Assert.Equal((Key, "download", "system"), (row.Key, row.Needs, row.Category));
        Assert.Equal(Until, row.Latest.NeedsUntil!.Value);
        Assert.Equal(Key, (await GroupHistoryCore(t.Verify(), me.Id, Key, default))!.Items.Single().TargetKey);
        Assert.Null(await GroupHistoryCore(t.Verify(), me.Id, "kept-edit:" + Guid.NewGuid(), default));
    }

    [Fact]
    public async Task Downloaded_TheDeadlineIsGone_ForThatPersonOnly()
    {
        await Publish(me); await Publish(other);
        await new NotificationNeeds(t.Verify(), NullLogger<NotificationNeeds>.Instance).ResolveAsync([me.Id], Key, "download", CancellationToken.None);
        async Task<string?> Needs(User who) => (await ListGroupsCore(t.Verify(), who.Id, "all", null, null, null, null, null, 30, default)).Result!.Items.Single().Needs;
        Assert.Null(await Needs(me));
        Assert.Equal("download", await Needs(other));
    }

    [Fact]
    public async Task ImportantOnly_LetsItThrough_ButNoOtherFilesNotification()
    {
        Prefs(p => p.ImportantOnly = true);
        Assert.Null((await Publish(me)).QuietReason);
        Assert.Single(live.Sent);
        var shared = await Publish(me, Guid.NewGuid(), "files.shared");
        Assert.Equal(("important_only", "info"), (shared.QuietReason, shared.Level));
        Assert.Empty(live.Sent);
    }

    [Theory]
    [InlineData("muted")]
    [InlineData("quiet_hours")]
    public async Task MuteAndQuietHours_StillHoldIt(string why)
    {
        Prefs(p =>
        {
            if (why == "muted") p.MutedTypes = "system";
            else (p.QuietHoursEnabled, p.QuietStart, p.QuietEnd, p.AllowImportant) = (true, "00:00", "23:59", false);
        });
        Assert.Equal(why, (await Publish(me)).QuietReason);
        Assert.Empty(live.Sent);
    }

    /// Notifiers already installed: the pop-up of the Needs action tier, only because the priority is high.
    [Fact]
    public void Notifier_ShowsAPopUp_BecauseItIsHigh()
    {
        var kind = NotifierSettings.KindOf(KeptEditNotice.EventType, "high", Url);
        Assert.Equal("system", kind);
        Assert.Equal(NotifierSettings.Act, new NotifierSettings().TierFor(kind, KeptEditNotice.EventType, "high", false));
        Assert.Equal(NotifierSettings.Info, new NotifierSettings().TierFor(kind, KeptEditNotice.EventType, "normal", false));
        Assert.True(InboxThreads.CountsAsAction(Key, KeptEditNotice.EventType, true, InboxThreads.Owes("download", null, Until, "x", DateTime.UtcNow)));
        Assert.Equal(Url, OpenTarget.Safe(Url));
    }
}
