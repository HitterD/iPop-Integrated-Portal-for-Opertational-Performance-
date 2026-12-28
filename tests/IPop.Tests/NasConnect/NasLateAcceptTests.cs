using IPop.Application.Files;
using IPop.Infrastructure.Files;
using IPop.Infrastructure.Persistence;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace IPop.Tests.NasConnect;

/// A slow NAS ACCEPTS a sign-in after the user moved to another NAS account or disconnected: its session must not open
/// Files again, and is closed on the NAS. The NAS answers when the test says so; Guard only stops a hung test.
public class NasLateAcceptTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private sealed class Scene : IDisposable
    {
        public readonly NasHarness H = new(new SynologySessionCache(new FakeTimeProvider()));
        public readonly Guid Me;
        public readonly List<string> Used = [];
        private readonly Dictionary<string, (TaskCompletionSource Asked, TaskCompletionSource<string> Answer)> _slow = [];

        public Scene()
        {
            Me = H.Tdb.AddUser("99642").Id;
            H.Gw.OnShares = (_, sid, _) => { lock (Used) Used.Add(sid); return Task.FromResult<IReadOnlyList<string>>(["/home"]); };
            H.Gw.OnAuth = (_, user, _, _) =>
            {
                if (!_slow.TryGetValue(user, out var s)) return Task.FromResult("sid-" + user);
                s.Asked.TrySetResult();
                return s.Answer.Task;
            };
        }

        /// From now on the NAS answers this account only when told to.
        public void Slow(string user) => _slow[user] = (new(TaskCreationOptions.RunContinuationsAsynchronously), new());
        public Task Asked(string user) => _slow[user].Asked.Task.WaitAsync(Guard);
        public void Accept(string user) => _slow[user].Answer.SetResult("sid-" + user);

        public Task<CredentialCheck> SignIn(string user, CancellationToken ct = default) => H.Svc().CheckCredentialAsync(Me, "spj", user, "pw", ct);
        public Task Disconnect() => H.Svc().ClearCredentialAsync(Me, "spj", default);
        public Task<IReadOnlyList<string>> List(CancellationToken ct = default) => H.Svc().ListSharesAsync(Me, "spj", ct);

        /// "old" is stored, has no session any more, and is on its way to the NAS for the returned request.
        public async Task<Task<IReadOnlyList<string>>> OldUnderWay(CancellationToken ct = default)
        {
            Assert.True((await SignIn("old")).Ok);
            H.Cache.Remove(Me, "spj");
            Slow("old");
            var request = List(ct);
            await Asked("old");
            return request;
        }

        public string? Session() => H.Cache.TryGet(Me, "spj", out var sid) ? sid : null;

        public string? StoredAccount()
        {
            using var db = H.Tdb.Verify();
            return db.SynologyCredentials.SingleOrDefault(c => c.UserId == Me)?.Username;
        }

        public async Task AssertDisconnected()
        {
            Assert.Null(StoredAccount());
            Assert.Null(Session());
            Used.Clear();
            Assert.Equal(NasFailure.NoCredential, (await Assert.ThrowsAsync<SynoException>(() => List().WaitAsync(Guard))).Failure);
            Assert.Empty(Used);
        }

        public void Dispose() => H.Dispose();
    }

    [Fact]
    public Task An_old_account_accepted_late_does_not_replace_the_new_one() => Task.Run(async () =>
    {
        using var s = new Scene();
        var request = await s.OldUnderWay();
        Assert.True((await s.SignIn("new")).Ok);

        s.Accept("old");

        Assert.NotEmpty(await request.WaitAsync(Guard));   // the waiting request goes on with the new account
        Assert.Equal(["sid-new"], s.Used);
        Assert.Equal(("new", "sid-new"), (s.StoredAccount(), s.Session()));
        Assert.Equal("sid-old", await s.H.Gw.NextClosed(Guard));
    });

    /// The new session is gone again: only the stored row tells that the accepted account is not the user's any more.
    [Fact]
    public Task An_old_account_accepted_late_signs_in_with_the_new_one_when_that_has_no_session() => Task.Run(async () =>
    {
        using var s = new Scene();
        var request = await s.OldUnderWay();
        Assert.True((await s.SignIn("new")).Ok);
        s.H.Cache.Remove(s.Me, "spj");

        s.Accept("old");

        Assert.NotEmpty(await request.WaitAsync(Guard));
        Assert.Equal(["sid-new"], s.Used);
        Assert.Equal("sid-new", s.Session());
        Assert.Equal("sid-old", await s.H.Gw.NextClosed(Guard));
    });

    [Fact]
    public Task A_sign_in_accepted_after_disconnecting_does_not_open_Files_again() => Task.Run(async () =>
    {
        using var s = new Scene();
        var request = await s.OldUnderWay();
        await s.Disconnect();

        s.Accept("old");

        Assert.Equal(NasFailure.NoCredential, (await Assert.ThrowsAsync<SynoException>(() => request.WaitAsync(Guard))).Failure);
        await s.AssertDisconnected();
        Assert.Equal("sid-old", await s.H.Gw.NextClosed(Guard));
    });

    /// The NAS accepts exactly while the row is being deleted: the row is still there, but the user has disconnected.
    [Fact]
    public Task A_sign_in_accepted_while_disconnecting_does_not_open_Files_again() => Task.Run(async () =>
    {
        using var s = new Scene();
        var request = await s.OldUnderWay();
        await using var db = new IPopDbContext(s.H.Tdb.Options);
        db.SavingChanges += (_, _) => s.Accept("old");

        await new FileAccessService(db, s.H.Gw, s.H.Protector, s.H.Cfg, s.H.Log, s.H.Cache).ClearCredentialAsync(s.Me, "spj", default);

        await Record.ExceptionAsync(() => request.WaitAsync(Guard));
        await s.AssertDisconnected();
    });

    [Fact]
    public Task A_typed_sign_in_accepted_after_disconnecting_is_not_stored() => Task.Run(async () =>
    {
        using var s = new Scene();
        s.Slow("typed");
        var typed = s.SignIn("typed");
        await s.Asked("typed");
        await s.Disconnect();

        s.Accept("typed");

        var r = await typed.WaitAsync(Guard);
        Assert.Equal((false, "no_credential"), (r.Ok, r.Code));
        await s.AssertDisconnected();
        Assert.Equal("sid-typed", await s.H.Gw.NextClosed(Guard));
    });

    [Fact]
    public Task Sign_in_on_all_sites_accepted_after_disconnecting_one_does_not_store_that_one() => Task.Run(async () =>
    {
        using var s = new Scene();
        s.Slow("typed");
        var all = s.H.Svc().ConnectSitesAsync(s.Me, ["spj", "krw"], "typed", "pw", default);
        await s.Asked("typed");
        await s.Disconnect();

        s.Accept("typed");

        var r = await all.WaitAsync(Guard);
        Assert.Equal("no_credential", r.Single(x => x.Server == "spj").Code);
        Assert.Equal("connected", r.Single(x => x.Server == "krw").Status);
        Assert.Null(s.Session());
        Assert.True(s.H.Cache.TryGet(s.Me, "krw", out var _));
    });

    [Fact]
    public Task An_account_typed_first_and_accepted_last_does_not_replace_the_one_typed_after_it() => Task.Run(async () =>
    {
        using var s = new Scene();
        s.Slow("first");
        var first = s.SignIn("first");
        await s.Asked("first");
        Assert.True((await s.SignIn("second")).Ok);

        s.Accept("first");

        Assert.True((await first.WaitAsync(Guard)).Ok);   // the site is connected, with the account the user typed last
        Assert.Equal(("second", "sid-second"), (s.StoredAccount(), s.Session()));
        Assert.Equal("sid-first", await s.H.Gw.NextClosed(Guard));
    });

    /// Disconnect and sign in again: the disconnect must not hold back what the user does after it.
    [Fact]
    public Task Signing_in_after_a_disconnect_works() => Task.Run(async () =>
    {
        using var s = new Scene();
        Assert.True((await s.SignIn("a")).Ok);
        await s.Disconnect();
        Assert.True((await s.SignIn("a")).Ok);
        Assert.NotEmpty(await s.List());
        Assert.Equal(("a", "sid-a"), (s.StoredAccount(), s.Session()));
        Assert.Empty(s.H.Gw.Closed);
    });

    /// Two tabs type the same sign-in; the NAS answers them in either order. Both succeed and Files works.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public Task Two_tabs_signing_in_together_both_succeed(int answeredFirst) => Task.Run(async () =>
    {
        using var s = new Scene();
        TaskCompletionSource<string>[] answers = [new(), new()];
        var asked = 0;
        s.H.Gw.OnAuth = (_, _, _, _) => answers[asked++].Task;
        var tabs = new[] { s.SignIn("me"), s.SignIn("me") };
        Assert.Equal(2, asked);

        foreach (var i in new[] { answeredFirst, 1 - answeredFirst })
        {
            answers[i].SetResult("sid-" + i);
            Assert.True((await tabs[i].WaitAsync(Guard)).Ok);
            Assert.NotEmpty(await s.List());
        }

        Assert.Equal("me", s.StoredAccount());
        Assert.NotNull(s.Session());
        Assert.DoesNotContain(s.Session(), s.H.Gw.Closed);
    });

    /// Two tabs open Files with the stored sign-in: one sign-in for both, nothing closed.
    [Fact]
    public Task Two_tabs_opening_Files_share_the_stored_sign_in() => Task.Run(async () =>
    {
        using var s = new Scene();
        var first = await s.OldUnderWay();
        var second = s.List();
        s.Accept("old");

        Assert.NotEmpty(await first.WaitAsync(Guard));
        Assert.NotEmpty(await second.WaitAsync(Guard));
        Assert.Equal(["sid-old", "sid-old"], s.Used);
        Assert.Equal("sid-old", s.Session());
        Assert.Equal(2, s.H.Gw.AuthCalls);   // the first typed one and one stored one
        Assert.Empty(s.H.Gw.Closed);
    });

    [Theory]
    [InlineData(false)]   // stored sign-in
    [InlineData(true)]    // typed sign-in
    public Task A_session_accepted_after_everyone_left_is_not_used_and_is_closed(bool typed) => Task.Run(async () =>
    {
        using var s = new Scene();
        using var cts = new CancellationTokenSource();
        Task request;
        if (typed) { s.Slow("old"); request = s.SignIn("old", cts.Token); await s.Asked("old"); }
        else request = await s.OldUnderWay(cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(Guard));

        s.Accept("old");

        Assert.Equal("sid-old", await s.H.Gw.NextClosed(Guard));
        Assert.Null(s.Session());
    });

    /// The first request left, the next one waits for the same sign-in: its session must stay open.
    [Fact]
    public Task A_sign_in_someone_else_still_waits_for_is_not_closed() => Task.Run(async () =>
    {
        using var s = new Scene();
        using var cts = new CancellationTokenSource();
        var left = await s.OldUnderWay(cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left.WaitAsync(Guard));
        var next = s.List();

        s.Accept("old");

        Assert.NotEmpty(await next.WaitAsync(Guard));
        Assert.Equal("sid-old", s.Session());
        Assert.Empty(s.H.Gw.Closed);
    });

    /// The service account (attachments) keeps its own rules: a session nobody waited for is left alone.
    [Fact]
    public Task A_service_session_is_never_closed() => Task.Run(async () =>
    {
        using var s = new Scene();
        using var cts = new CancellationTokenSource();
        s.Slow("svc");
        var auth = new SynologyAuth(s.H.Gw, s.H.Cache, s.H.Log);
        var left = auth.LoginAsync("ict", "svc", "pw", null, SynologyAuth.Kind.Service, cts.Token);
        await s.Asked("svc");
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left);

        s.Accept("svc");

        Assert.Equal("sid-svc", await auth.LoginAsync("ict", "svc", "pw", null, SynologyAuth.Kind.Service, default));
        Assert.Empty(s.H.Gw.Closed);
    });
}
