using IPop.Application.Files;
using IPop.Infrastructure.Files;
using IPop.Infrastructure.Persistence;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace IPop.Tests.NasConnect;

/// A slow NAS still has the OLD stored password while the user signs in with a new one: whatever the NAS then says about
/// the old one must not touch the new row or its session. The NAS answers when the test says so; Guard only stops a hung test.
public class NasStaleRefusalTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private sealed class Scene : IDisposable
    {
        public readonly NasHarness H = new(new SynologySessionCache(new FakeTimeProvider()));
        public readonly Guid Me;
        public readonly List<string> Sent = [];
        public readonly TaskCompletionSource<string> OldAnswer = new();
        public readonly List<string> Used = [];
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private Scene()
        {
            Me = H.Tdb.AddUser("99641").Id;
            H.Gw.OnShares = (_, sid, _) => { Used.Add(sid); return Task.FromResult<IReadOnlyList<string>>(["/home"]); };
        }

        /// "old" is stored, has no session any more, and is on its way to the NAS for the returned request.
        public static async Task<(Scene, Task<IReadOnlyList<string>>)> WithOldPasswordUnderWay(CancellationToken ct = default)
        {
            var s = new Scene();
            Assert.True((await s.H.Svc().SetCredentialAsync(s.Me, "spj", "u", "old", default)).Ok);
            s.H.Cache.Remove(s.Me, "spj");
            s.H.Gw.OnAuth = (_, _, password, _) =>
            {
                s.Sent.Add(password);
                if (password != "old") return Task.FromResult("sid-" + password);
                s._asked.TrySetResult();
                return s.OldAnswer.Task;
            };
            var request = s.List(ct);
            await s._asked.Task.WaitAsync(Guard);
            return (s, request);
        }

        public Task<IReadOnlyList<string>> List(CancellationToken ct = default) => H.Svc().ListSharesAsync(Me, "spj", ct);

        public async Task<string> State() => (await H.Svc().GetSiteStatusesAsync(Me, default)).Single(x => x.Server == "spj").State;

        public bool Invalid()
        {
            using var db = H.Tdb.Verify();
            return db.SynologyCredentials.Single(c => c.UserId == Me).IsInvalid;
        }

        /// The new password is stored as good, its session is live, and it also signs in again later.
        public async Task AssertNewSignInIntact()
        {
            Assert.False(Invalid());
            Assert.True(H.Cache.TryGet(Me, "spj", out var sid));
            Assert.Equal("sid-new", sid);
            Assert.Equal(SiteStates.Connected, await State());

            H.Cache.Remove(Me, "spj");
            Sent.Clear();
            Assert.NotEmpty(await List().WaitAsync(Guard));
            Assert.Equal(["new"], Sent);
        }

        public void Dispose() => H.Dispose();
    }

    [Theory]
    [InlineData(400)]   // wrong password
    [InlineData(401)]   // account disabled
    [InlineData(408)]   // password expired: remembered for 10 min, not marked
    public Task A_late_refusal_of_the_old_password_leaves_the_new_one_alone(int code) => Task.Run(async () =>
    {
        var (s, request) = await Scene.WithOldPasswordUnderWay();
        using var _ = s;
        Assert.True((await s.H.Svc().SetCredentialAsync(s.Me, "spj", "u", "new", default)).Ok);

        s.OldAnswer.SetException(FakeNasGateway.Refused(code));

        Assert.NotEmpty(await request.WaitAsync(Guard));      // the waiting request goes on with the new sign-in
        Assert.Equal(["sid-new"], s.Used);
        await s.AssertNewSignInIntact();
    });

    /// The old password is refused exactly between reading and writing the row for the new one.
    [Fact]
    public Task A_refusal_while_the_new_password_is_being_stored_leaves_it_alone() => Task.Run(async () =>
    {
        var (s, request) = await Scene.WithOldPasswordUnderWay();
        using var _ = s;
        await using var db = new IPopDbContext(s.H.Tdb.Options);
        db.SavingChanges += (_, _) =>
        {
            s.OldAnswer.SetException(FakeNasGateway.Refused(400));
            Record.ExceptionAsync(() => request.WaitAsync(Guard)).GetAwaiter().GetResult();
        };
        var svc = new FileAccessService(db, s.H.Gw, s.H.Protector, s.H.Cfg, s.H.Log, s.H.Cache);

        Assert.True((await svc.SetCredentialAsync(s.Me, "spj", "u", "new", default)).Ok);

        Assert.True(request.IsCompleted);
        await s.AssertNewSignInIntact();
    });

    /// The new row is written but its session is not known yet (or is gone again): only the row itself tells it is another password.
    [Fact]
    public Task A_refusal_does_not_mark_a_new_password_that_has_no_session() => Task.Run(async () =>
    {
        var (s, request) = await Scene.WithOldPasswordUnderWay();
        using var _ = s;
        Assert.True((await s.H.Svc().SetCredentialAsync(s.Me, "spj", "u", "new", default)).Ok);
        s.H.Cache.Remove(s.Me, "spj");

        s.OldAnswer.SetException(FakeNasGateway.Refused(400));

        await Assert.ThrowsAsync<SynoException>(() => request.WaitAsync(Guard));
        Assert.False(s.Invalid());
        Assert.NotEmpty(await s.List().WaitAsync(Guard));
        Assert.Equal("new", s.Sent[^1]);
    });

    [Fact]
    public Task A_refusal_after_the_caller_left_does_not_say_the_new_sign_in_failed() => Task.Run(async () =>
    {
        using var cts = new CancellationTokenSource();
        var (s, request) = await Scene.WithOldPasswordUnderWay(cts.Token);
        using var _ = s;
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(Guard));
        Assert.True((await s.H.Svc().SetCredentialAsync(s.Me, "spj", "u", "new", default)).Ok);

        s.OldAnswer.SetException(FakeNasGateway.Refused(400));

        await s.AssertNewSignInIntact();
    });

    [Theory]
    [InlineData(400, NasFailure.BadCredentials)]
    [InlineData(401, NasFailure.AccountDisabled)]
    public Task A_refused_password_that_is_still_the_stored_one_is_marked(int code, NasFailure failure) => Task.Run(async () =>
    {
        var (s, request) = await Scene.WithOldPasswordUnderWay();
        using var _ = s;
        s.OldAnswer.SetException(FakeNasGateway.Refused(code));

        Assert.Equal(failure, (await Assert.ThrowsAsync<SynoException>(() => request.WaitAsync(Guard))).Failure);
        Assert.True(s.Invalid());
        Assert.False(s.H.Cache.TryGet(s.Me, "spj", out var _));
        Assert.Equal(SiteStates.NeedsLogin, await s.State());
        await Assert.ThrowsAsync<SynoException>(() => s.List());
        Assert.Equal(["old"], s.Sent);
    });

    /// Nobody was left to mark the row: the next request does, with the same reason and without asking the NAS again.
    [Theory]
    [InlineData(400, NasFailure.BadCredentials)]
    [InlineData(401, NasFailure.AccountDisabled)]
    [InlineData(402, NasFailure.AccountDisabled)]
    public Task A_refusal_after_the_caller_left_is_not_asked_for_again(int code, NasFailure failure) => Task.Run(async () =>
    {
        using var cts = new CancellationTokenSource();
        var (s, request) = await Scene.WithOldPasswordUnderWay(cts.Token);
        using var _ = s;
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(Guard));
        s.OldAnswer.SetException(FakeNasGateway.Refused(code));

        var next = await Assert.ThrowsAsync<SynoException>(() => s.List().WaitAsync(Guard));
        Assert.Equal((failure, (int?)code), (next.Failure, next.Code));
        Assert.Equal(["old"], s.Sent);
        Assert.True(s.Invalid());
    });
}
