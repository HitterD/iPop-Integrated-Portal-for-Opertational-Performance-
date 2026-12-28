using IPop.Application.Auth;
using IPop.Application.News;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Auth;
using IPop.Infrastructure.News;
using IPop.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// B104: an announcement gets no row for an account that has never signed in. Signed in once, on any app, is enough for good.
public sealed class NotificationNeverSignedInTests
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

    private sealed class Tokens : ITokenService
    {
        public string CreateAccessToken(Guid userId, string nik, IEnumerable<string> roles, out DateTime expiresAt, Guid? sessionFamily = null)
        { expiresAt = DateTime.UtcNow.AddMinutes(15); return "access"; }
        public string CreateRefreshToken() => Guid.NewGuid().ToString("N");
        public string HashRefreshToken(string token) => token;
    }

    private static NotificationGatewayService Gateway(TestDb t) =>
        new(t.Verify(), new Hasher(), NullLogger<NotificationGatewayService>.Instance, new Silent());

    private static NewsService News(TestDb t) => new(t.Verify(), Gateway(t));

    private static AuthWorkflow Auth(TestDb t) => new(t.Verify(), new Hasher(), new Tokens(), clientAttempts: new ClientLoginAttempts());

    private static async Task<Guid> PublishMemoAsync(TestDb t, User hr)
    {
        var created = await News(t).CreateAsync(hr.Id, new CreateNewsRequest(Type: "memo", Title: "Aturan", Body: "Isi", RequiresAcknowledgement: true), default);
        Assert.True((await News(t).PublishAsync(hr.Id, created.News!.Id, default)).Success);
        return created.News.Id;
    }

    private static async Task<List<string>> ReceivedAsync(TestDb t, string eventType)
    {
        await using var db = t.Verify();
        return await db.NotificationDeliveries.Where(d => d.Request.EventType == eventType).OrderBy(d => d.User.Nik).Select(d => d.User.Nik).ToListAsync();
    }

    [Fact]
    public async Task Announcement_SkipsNeverSignedIn_KeepsExpiredSession_AndTheAckCountStaysTheWholeAudience()
    {
        using var t = new TestDb();
        var hr = t.AddHr("HR1"); t.SignIn(hr.Id);
        var expired = t.AddUser("EXPIRED"); t.SignIn(expired.Id, at: DateTime.UtcNow.AddDays(-400));
        t.AddUser("NEVER");

        var memo = await PublishMemoAsync(t, hr);

        Assert.Equal(["EXPIRED", "HR1"], await ReceivedAsync(t, "memo.mandatory"));
        Assert.Equal(3, (await News(t).GetAsync(memo, hr.Id, default))!.AckTotal);
        Assert.Equal(3, (await News(t).GetAckReportAsync(hr.Id, memo, default))!.Entries.Count);
    }

    [Fact]
    public async Task SessionCleanup_DoesNotForgetWhoSignedIn()
    {
        using var t = new TestDb();
        var hr = t.AddHr("HR1");
        var old = t.AddUser("OLD");
        t.SignIn(old.Id, at: DateTime.UtcNow.AddDays(-500));
        t.SignIn(old.Id, at: DateTime.UtcNow.AddDays(-400));
        var sp = new ServiceCollection().AddScoped(_ => t.Verify()).BuildServiceProvider();
        await new NotificationRetentionWorker(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<NotificationRetentionWorker>.Instance).RunPurgeAsync(default);
        Assert.Equal(1, await t.Verify().AuthSessions.CountAsync());

        await PublishMemoAsync(t, hr);

        Assert.Equal(["OLD"], await ReceivedAsync(t, "memo.mandatory"));
    }

    [Theory]
    [InlineData("web")]        // web, Android and Notifier: NIK + password
    [InlineData("password")]   // /connect/token closes its session at once
    [InlineData("link")]       // Notifier signed in through the browser
    public async Task EveryWayOfSigningIn_Counts(string way)
    {
        using var t = new TestDb();
        var hr = t.AddHr("HR1");
        var user = t.AddUser("U1", passwordHash: "Rahasia1", mustChange: false);
        var login = new LoginRequest("U1", "Rahasia1", null);
        var ok = way switch
        {
            "web" => (await Auth(t).LoginAsync(login, null, default)).Item1,
            "password" => (await Auth(t).PasswordGrantAsync(login, "idesk", null, default)).Item1,
            _ => await Auth(t).IssueSessionAsync(user.Id, "notifier:PC", null, "auth.notifier_link", default),
        };
        await Auth(t).LogoutAsync(new LogoutRequest(ok!.RefreshToken), default);

        await PublishMemoAsync(t, hr);

        Assert.Equal(["U1"], await ReceivedAsync(t, "memo.mandatory"));
    }

    [Fact]
    public async Task FirstSignInLater_NoOldAnnouncement_ButTheNextReminderArrives()
    {
        using var t = new TestDb();
        var hr = t.AddHr("HR1");
        var fresh = t.AddUser("NEW");
        var memo = await PublishMemoAsync(t, hr);
        t.SignIn(fresh.Id);
        Assert.Empty(await ReceivedAsync(t, "memo.mandatory"));

        Assert.True((await News(t).RemindAckAsync(hr.Id, memo, default)).Success);

        Assert.Equal(["NEW"], await ReceivedAsync(t, "memo.reminder"));
    }

    [Fact]
    public async Task Broadcast_FromAnotherApp_SkipsNeverSignedIn_AndTheClientLimitStillCountsTheAudience()
    {
        using var t = new TestDb();
        var client = t.AddNotificationClient("hr", "x", null, null, 0, 2, true);
        t.SignIn(t.AddUser("A").Id);
        t.AddUser("NEVER");
        NotificationEnqueueRequest Req(string key) => new(key, "normal", "payroll.ready", "Payroll", "Ready", new NotificationTarget(All: true));

        var sent = await Gateway(t).EnqueueAsync(client.Id, Req("1"), default);
        Assert.True(sent.Success);
        Assert.Equal(1, sent.DeliveryCount);

        t.AddUser("NEVER2");
        Assert.Equal(NotificationErrors.TooManyRecipients, (await Gateway(t).EnqueueAsync(client.Id, Req("2"), default)).ErrorCode);
    }

    [Fact]
    public async Task PersonalNotifications_StillWaitForTheFirstSignIn()
    {
        using var t = new TestDb();
        var never = t.AddUser("NEVER");

        await Gateway(t).PublishInternalAsync("projects", "task.assigned", "Task", "For you", new NotificationTarget(UserId: never.Id), "normal", null, default);

        Assert.Equal(["NEVER"], await ReceivedAsync(t, "task.assigned"));
    }
}
