using IPop.Application.Auth;
using IPop.Application.News;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.News;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// A required-reading memo stops waiting in Needs action when it is confirmed or withdrawn (notification contract section 4).
public sealed class NewsMemoNeedsTests
{
    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string password, string hash) => password == hash;
    }

    private sealed class Silent : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class Recorder(bool fails = false) : INotificationNeeds
    {
        public List<(string Key, string Needs, CancellationToken Token)> Calls { get; } = [];
        public Task ResolveAsync(IReadOnlyCollection<Guid> userIds, string targetKey, string needs, CancellationToken ct)
        {
            Calls.Add((targetKey, needs, ct));
            if (fails) throw new InvalidOperationException("notifications down");
            return Task.CompletedTask;
        }
        public Task RequireAsync(IReadOnlyCollection<Guid> userIds, string targetKey, string needs, DateTime? until, CancellationToken ct) => Task.CompletedTask;
    }

    /// One request: the news service, the gateway and Needs share a database context, as in the API.
    private static NewsService News(TestDb t, INotificationNeeds? needs = null)
    {
        var db = t.Verify();
        return new NewsService(db, new NotificationGatewayService(db, new Hasher(), NullLogger<NotificationGatewayService>.Instance, new Silent()),
            needs: needs ?? new NotificationNeeds(db, NullLogger<NotificationNeeds>.Instance));
    }

    private static async Task<Guid> PublishMemoAsync(TestDb t, User hr, params User[] readers)
    {
        foreach (var r in readers) t.SignIn(r.Id);   // an account that never signed in gets no announcement
        var created = await News(t).CreateAsync(hr.Id, new CreateNewsRequest(Type: "memo", Title: "Aturan", Body: "Isi",
            RequiresAcknowledgement: true, Targets: [.. readers.Select(r => new NewsTargetInput("user", r.Id.ToString()))]), default);
        Assert.True(created.Success, created.Error);
        var published = await News(t).PublishAsync(hr.Id, created.News!.Id, default);
        Assert.True(published.Success, published.Error);
        return created.News.Id;
    }

    /// The people whose notification about this memo still waits for a confirmation, one entry per notification.
    private static async Task<List<Guid>> WaitingAsync(TestDb t, Guid memo)
    {
        await using var db = t.Verify();
        var key = NotificationTargetKey.For("news", memo);
        return await db.NotificationDeliveries.Where(d => d.TargetKey == key && d.Needs == "ack" && d.NeedsResolvedAt == null)
            .Select(d => d.UserId).ToListAsync();
    }

    [Fact]
    public async Task Acknowledge_ClosesOnlyThatReadersNotifications_ReadingDoesNot()
    {
        using var t = new TestDb();
        var hr = t.AddHr("HR1"); var ana = t.AddUser("A"); var budi = t.AddUser("B");
        var memo = await PublishMemoAsync(t, hr, ana, budi);
        Assert.True((await News(t).RemindAckAsync(hr.Id, memo, default)).Success);

        Assert.NotNull(await News(t).GetAsync(memo, ana.Id, default));
        await News(t).MarkReadAsync(ana.Id, memo, true, default);
        Assert.Equal(2, (await WaitingAsync(t, memo)).Count(id => id == ana.Id));   // the memo and its reminder

        Assert.True((await News(t).AcknowledgeAsync(ana.Id, memo, default)).Success);

        Assert.Equal([budi.Id, budi.Id], await WaitingAsync(t, memo));
    }

    [Fact]
    public async Task Acknowledge_Again_ClosesWhatAFailedAttemptLeftOpen()
    {
        using var t = new TestDb();
        var hr = t.AddHr("HR1"); var ana = t.AddUser("A");
        var memo = await PublishMemoAsync(t, hr, ana);
        Assert.True((await News(t, new Recorder(fails: true)).AcknowledgeAsync(ana.Id, memo, default)).Success);
        Assert.Equal([ana.Id], await WaitingAsync(t, memo));

        Assert.True((await News(t).AcknowledgeAsync(ana.Id, memo, default)).Success);

        Assert.Empty(await WaitingAsync(t, memo));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Withdrawing_TheMemo_ClosesItForEveryone_AndLeavesOtherMemos(bool delete)
    {
        using var t = new TestDb();
        var hr = t.AddHr("HR1"); var ana = t.AddUser("A"); var budi = t.AddUser("B");
        var memo = await PublishMemoAsync(t, hr, ana, budi);
        var other = await PublishMemoAsync(t, hr, ana);
        // Someone who has since left the audience was still asked.
        await using (var db = t.Verify()) await db.NewsTargets.Where(x => x.NewsPostId == memo && x.Value == budi.Nik).ExecuteDeleteAsync();

        var result = delete ? await News(t).DeleteAsync(hr.Id, memo, default) : await News(t).UnpublishAsync(hr.Id, memo, default);

        Assert.True(result.Success, result.Error);
        Assert.Empty(await WaitingAsync(t, memo));
        Assert.Equal([ana.Id], await WaitingAsync(t, other));
    }

    [Fact]
    public async Task PublishingAgain_DoesNotAskThoseWhoAlreadyConfirmed()
    {
        using var t = new TestDb();
        var hr = t.AddHr("HR1"); var ana = t.AddUser("A"); var budi = t.AddUser("B");
        var memo = await PublishMemoAsync(t, hr, ana, budi);
        Assert.True((await News(t).AcknowledgeAsync(ana.Id, memo, default)).Success);
        Assert.True((await News(t).UnpublishAsync(hr.Id, memo, default)).Success);

        Assert.True((await News(t).PublishAsync(hr.Id, memo, default)).Success);

        Assert.Equal([budi.Id], await WaitingAsync(t, memo));
    }

    [Fact]
    public async Task Needs_UseNoRequestToken_AndNeverFailTheAction()
    {
        using var t = new TestDb();
        var hr = t.AddHr("HR1"); var ana = t.AddUser("A");
        var memo = await PublishMemoAsync(t, hr, ana);
        var needs = new Recorder(fails: true);
        using var request = new CancellationTokenSource();

        Assert.True((await News(t, needs).AcknowledgeAsync(ana.Id, memo, request.Token)).Success);
        var unpublished = await News(t, needs).UnpublishAsync(hr.Id, memo, request.Token);
        Assert.True(unpublished.Success, unpublished.Error);
        Assert.True((await News(t, needs).DeleteAsync(hr.Id, memo, request.Token)).Success);

        Assert.True(needs.Calls.Count >= 3);
        Assert.All(needs.Calls, c => Assert.Equal((NotificationTargetKey.For("news", memo), "ack", CancellationToken.None), c));
    }
}
