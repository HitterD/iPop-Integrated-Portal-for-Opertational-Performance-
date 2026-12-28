using System.Collections.Concurrent;
using IPop.Application.Files;
using IPop.Infrastructure.Files;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace IPop.Tests.NasConnect;

/// A NAS that answers slowly: sign-ins it has not answered yet count for the brake too, so a rush can't pass DSM's 10.
/// The NAS answers when the test says so and the clock moves when the test moves it; Guard only stops a hung test.
public class NasBrakePlacesTests
{
    private const int People = 40, Ceiling = 9;
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    /// One slow NAS and everybody signing in to it.
    private sealed class SlowNas
    {
        public readonly FakeTimeProvider Clock = new();
        public readonly SynologySessionCache Cache;
        public readonly FakeNasGateway Gw = new();
        private readonly ConcurrentQueue<TaskCompletionSource<string>> _open = new();
        private readonly SemaphoreSlim _asked = new(0);

        public SlowNas(TimeSpan? jitter = null)
        {
            Cache = new SynologySessionCache(Clock, maxLoginJitter: jitter);
            Gw.OnAuth = (_, _, _, ct) =>
            {
                var answer = new TaskCompletionSource<string>();
                ct.Register(() => answer.TrySetCanceled(ct));
                _open.Enqueue(answer);
                _asked.Release();
                return answer.Task;
            };
        }

        /// The oldest question the NAS has not answered; waits until there is one.
        public async Task<TaskCompletionSource<string>> Next()
        {
            Assert.True(await _asked.WaitAsync(Guard), "no sign-in reached the NAS");
            Assert.True(_open.TryDequeue(out var answer));
            return answer!;
        }

        public Task<string> SignIn(SynologyAuth.Kind kind = SynologyAuth.Kind.Stored, CancellationToken ct = default, Guid? user = null, string password = "p") =>
            new SynologyAuth(Gw, Cache, NullLogger.Instance).LoginAsync("spj", "u", password, user ?? Guid.NewGuid(), kind, ct);

        public List<Task<string>> Rush(int people = People) => Enumerable.Range(0, people).Select(_ => SignIn()).ToList();
        public int UnderWay => Cache.Brake.UnderWay("spj");
    }

    private static async Task<NasFailure> Failure(Task<string> signIn) =>
        (await Assert.ThrowsAsync<SynoException>(() => signIn.WaitAsync(Guard))).Failure;

    [Fact]
    public Task A_rush_to_a_slow_nas_that_refuses_everyone_stays_below_dsm_auto_block() => Task.Run(async () =>
    {
        // Task.Run: outside xunit's synchronization context the sign-ins go on inside clock.Advance itself.
        var max = TimeSpan.FromSeconds(2);
        var nas = new SlowNas(jitter: max);
        var rush = nas.Rush();
        nas.Clock.Advance(max);   // every pause is over, the NAS has answered nobody

        Assert.Equal(Ceiling, nas.Gw.AuthCalls);

        for (var i = 0; i < Ceiling; i++) (await nas.Next()).SetException(FakeNasGateway.Refused(400));
        var failures = await Task.WhenAll(rush.Select(Failure));

        Assert.Equal(Ceiling, nas.Gw.AuthCalls);
        Assert.Equal(Ceiling, failures.Count(f => f == NasFailure.BadCredentials));
        Assert.Equal(People - Ceiling, failures.Count(f => f == NasFailure.Held));
        Assert.True(nas.Cache.Brake.IsHeld("spj", out _, out _));
        Assert.Equal(0, nas.UnderWay);
    });

    [Fact]
    public async Task Refusals_already_counted_leave_less_room()
    {
        var nas = new SlowNas();
        for (var i = 0; i < 5; i++) nas.Cache.Brake.RecordFailure("spj", NasFailure.BadCredentials, "earlier" + i);

        var rush = nas.Rush();

        Assert.Equal(Ceiling - 5, nas.Gw.AuthCalls);
        for (var i = 0; i < Ceiling - 5; i++) (await nas.Next()).SetException(FakeNasGateway.Refused(400));
        await Task.WhenAll(rush.Select(Failure));
        Assert.Equal(Ceiling - 5, nas.Gw.AuthCalls);
    }

    [Fact]
    public async Task With_good_passwords_everyone_gets_in_without_the_clock_moving()
    {
        var nas = new SlowNas();
        var rush = nas.Rush();
        for (var i = 0; i < People; i++)
        {
            var answer = await nas.Next();
            Assert.InRange(nas.UnderWay, 1, Ceiling);
            answer.SetResult("sid");
        }

        await Task.WhenAll(rush).WaitAsync(Guard);
        Assert.Equal(People, nas.Gw.AuthCalls);
        Assert.Equal(0, nas.UnderWay);
    }

    [Fact]
    public async Task Waiting_ends_after_the_limit_when_the_nas_never_answers()
    {
        var nas = new SlowNas();
        var rush = nas.Rush();
        nas.Clock.Advance(NasLoginBrake.MaxWait - TimeSpan.FromSeconds(1));
        Assert.All(rush, t => Assert.False(t.IsCompleted));

        nas.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.All(await Task.WhenAll(rush.Skip(Ceiling).Select(Failure)), f => Assert.Equal(NasFailure.Unreachable, f));

        Assert.Equal(Ceiling, nas.Gw.AuthCalls);
        Assert.Equal(Ceiling, nas.UnderWay);                                  // only the ones the NAS still has
        Assert.False(nas.Cache.IsUnreachable("spj", DateTime.UtcNow));        // busy is not down
        Assert.Equal(0, nas.Cache.Brake.RecentFailures("spj"));               // and not a refusal
        for (var i = 0; i < Ceiling; i++) (await nas.Next()).SetResult("sid");
        await Task.WhenAll(rush.Take(Ceiling)).WaitAsync(Guard);
        Assert.Equal(0, nas.UnderWay);
    }

    [Fact]
    public async Task When_a_hanging_sign_in_times_out_the_waiting_ones_hear_it_at_once()
    {
        Assert.True(NasLoginBrake.MaxWait > HttpSynologyGateway.LoginTimeout);
        var nas = new SlowNas();
        var rush = nas.Rush();

        for (var i = 0; i < Ceiling; i++) (await nas.Next()).SetException(new TaskCanceledException("the 20 s sign-in limit"));

        Assert.All(await Task.WhenAll(rush.Select(Failure)), f => Assert.Equal(NasFailure.Unreachable, f));
        Assert.Equal(Ceiling, nas.Gw.AuthCalls);
        Assert.Equal(0, nas.UnderWay);
    }

    public static TheoryData<string> Endings => new() { "ok", "refused", "blocked", "http", "timeout", "network", "bug" };

    [Theory, MemberData(nameof(Endings))]
    public async Task Every_way_a_sign_in_ends_gives_its_place_back(string ending)
    {
        foreach (var kind in new[] { SynologyAuth.Kind.Stored, SynologyAuth.Kind.Interactive })
        {
            var nas = new SlowNas();
            var signIn = nas.SignIn(kind);
            Assert.Equal(1, nas.UnderWay);

            var answer = await nas.Next();
            switch (ending)
            {
                case "ok": answer.SetResult("sid"); break;
                case "refused": answer.SetException(FakeNasGateway.Refused(400)); break;
                case "blocked": answer.SetException(FakeNasGateway.Refused(407)); break;
                case "http": answer.SetException(new SynoException("HTTP 503", failure: NasFailure.Other) { Cause = NasCause.Http(503) }); break;
                case "timeout": answer.SetException(new TaskCanceledException()); break;
                case "network": answer.SetException(new HttpRequestException("reset")); break;
                case "bug": answer.SetException(new InvalidOperationException()); break;
            }
            var error = await Record.ExceptionAsync(() => signIn.WaitAsync(Guard));

            Assert.Equal(ending == "ok", error is null);
            Assert.Equal(0, nas.UnderWay);
        }
    }

    // ── The caller leaves (Ctrl+K gives up after 4 s) while the NAS still has the password ──

    [Theory]
    [InlineData(SynologyAuth.Kind.Stored)]
    [InlineData(SynologyAuth.Kind.Interactive)]
    public Task A_sign_in_whose_caller_left_keeps_its_place_and_its_refusal_counts(SynologyAuth.Kind kind) => Task.Run(async () =>
    {
        var nas = new SlowNas();
        using var cts = new CancellationTokenSource();
        var signIn = nas.SignIn(kind, cts.Token);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => signIn.WaitAsync(Guard));
        Assert.Equal(1, nas.UnderWay);

        (await nas.Next()).SetException(FakeNasGateway.Refused(400));
        Assert.Equal(0, nas.UnderWay);
        Assert.Equal(1, nas.Cache.Brake.RecentFailures("spj"));
    });

    [Fact]
    public Task Searches_that_give_up_do_not_let_more_sign_ins_through() => Task.Run(async () =>
    {
        var nas = new SlowNas();
        using var cts = new CancellationTokenSource();
        var gaveUp = Enumerable.Range(0, Ceiling).Select(_ => nas.SignIn(ct: cts.Token)).ToList();
        cts.Cancel();
        foreach (var t in gaveUp) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t.WaitAsync(Guard));

        var rush = nas.Rush();
        Assert.Equal(Ceiling, nas.Gw.AuthCalls);

        for (var i = 0; i < Ceiling; i++) (await nas.Next()).SetException(FakeNasGateway.Refused(400));
        Assert.All(await Task.WhenAll(rush.Select(Failure)), f => Assert.Equal(NasFailure.Held, f));
        Assert.Equal(Ceiling, nas.Gw.AuthCalls);
    });

    [Fact]
    public async Task The_next_request_joins_the_sign_in_that_is_still_under_way()
    {
        var nas = new SlowNas();
        var me = Guid.NewGuid();
        using var cts = new CancellationTokenSource();
        var gaveUp = nas.SignIn(ct: cts.Token, user: me);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gaveUp.WaitAsync(Guard));

        var again = nas.SignIn(user: me);
        Assert.Equal(1, nas.Gw.AuthCalls);
        var newPassword = nas.SignIn(user: me, password: "changed");   // not the same sign-in
        Assert.Equal(2, nas.Gw.AuthCalls);

        (await nas.Next()).SetResult("first");
        (await nas.Next()).SetResult("second");
        Assert.Equal("first", await again.WaitAsync(Guard));
        Assert.Equal("second", await newPassword.WaitAsync(Guard));
    }

    /// The search gave up, then the NAS refused the stored password: the next request marks it, without sending it again.
    [Fact]
    public Task A_password_refused_after_the_caller_left_is_not_sent_again() => Task.Run(async () =>
    {
        var clock = new FakeTimeProvider();
        using var h = new NasHarness(new SynologySessionCache(clock));
        var me = h.Tdb.AddUser("99640").Id;
        await h.Svc().SetCredentialAsync(me, "spj", "u", "old", default);
        h.Cache.Remove(me, "spj");
        h.Gw.Logins.Clear();
        async Task<bool> Invalid()
        {
            await using var db = h.Tdb.Verify();
            return db.SynologyCredentials.Single(c => c.UserId == me).IsInvalid;
        }

        await LeaveThenRefuse();
        Assert.False(await Invalid());                            // nobody was left to mark it

        var next = await Assert.ThrowsAsync<SynoException>(() => h.Svc().ListSharesAsync(me, "spj", default).WaitAsync(Guard));
        Assert.Equal(NasFailure.BadCredentials, next.Failure);
        Assert.Equal(1, h.Gw.AuthCalls);
        Assert.Equal(1, h.Cache.Brake.RecentFailures("spj"));
        Assert.True(await Invalid());

        // The same password typed in again is sent; once accepted, the old refusal says nothing any more.
        h.Gw.OnAuth = null;
        Assert.True((await h.Svc().SetCredentialAsync(me, "spj", "u", "old", default)).Ok);
        h.Cache.Remove(me, "spj");
        Assert.NotEmpty(await h.Svc().ListSharesAsync(me, "spj", default));
        Assert.Equal(3, h.Gw.AuthCalls);

        async Task LeaveThenRefuse()
        {
            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = new TaskCompletionSource<string>();
            h.Gw.OnAuth = (_, _, _, _) => { asked.TrySetResult(); return answer.Task; };
            using var cts = new CancellationTokenSource();
            var search = h.Svc().ListSharesAsync(me, "spj", cts.Token);
            await asked.Task.WaitAsync(Guard);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search.WaitAsync(Guard));
            answer.SetException(FakeNasGateway.Refused(400));
        }
    });

    [Fact]
    public Task A_changed_password_is_sent_and_a_refusal_is_forgotten_after_a_while() => Task.Run(async () =>
    {
        var nas = new SlowNas();
        var me = Guid.NewGuid();
        var refused = nas.SignIn(user: me);
        (await nas.Next()).SetException(FakeNasGateway.Refused(400));
        Assert.Equal(NasFailure.BadCredentials, await Failure(refused));

        Assert.Equal(NasFailure.BadCredentials, await Failure(nas.SignIn(user: me)));
        Assert.Equal(1, nas.Gw.AuthCalls);

        var changed = nas.SignIn(user: me, password: "changed");
        Assert.Equal(2, nas.Gw.AuthCalls);
        (await nas.Next()).SetException(FakeNasGateway.Refused(400));
        Assert.Equal(NasFailure.BadCredentials, await Failure(changed));

        nas.Clock.Advance(TimeSpan.FromMinutes(6));
        var later = nas.SignIn(user: me, password: "changed");
        Assert.Equal(3, nas.Gw.AuthCalls);
        (await nas.Next()).SetResult("sid");
        Assert.Equal("sid", await later.WaitAsync(Guard));
    });

    // ── One user's six refusals pause only that user, but DSM counts them ──

    [Fact]
    public Task Refusals_of_a_user_who_is_paused_alone_still_take_room() => Task.Run(async () =>
    {
        var nas = new SlowNas();
        for (var i = 0; i < 6; i++) nas.Cache.Brake.RecordFailure("spj", NasFailure.BadCredentials, "one user");
        Assert.False(nas.Cache.Brake.IsHeld("spj", out _, out _));   // the others are not paused for it

        var rush = nas.Rush();
        Assert.Equal(Ceiling - 6, nas.Gw.AuthCalls);
        for (var i = 0; i < Ceiling - 6; i++) (await nas.Next()).SetException(FakeNasGateway.Refused(400));

        // Nine refusals: the rest is told so at once instead of waiting for room that can't come.
        var failures = await Task.WhenAll(rush.Select(Failure));
        Assert.Equal(People - (Ceiling - 6), failures.Count(f => f == NasFailure.Held));
        Assert.Equal(Ceiling - 6, nas.Gw.AuthCalls);
        Assert.Equal(0, nas.UnderWay);

        _ = nas.SignIn(SynologyAuth.Kind.Interactive);               // a typed-in password goes as before
        Assert.Equal(Ceiling - 6 + 1, nas.Gw.AuthCalls);
        (await nas.Next()).SetResult("sid");

        nas.Clock.Advance(NasLoginBrake.Window + TimeSpan.FromSeconds(1));
        _ = nas.SignIn();                                            // the refusals are out of the window
        Assert.Equal(Ceiling - 6 + 2, nas.Gw.AuthCalls);
    });

    // ── No place within the limit: the same user's next requests don't wait again ──

    [Fact]
    public Task After_waiting_in_vain_the_next_requests_of_that_user_are_answered_at_once() => Task.Run(async () =>
    {
        var nas = new SlowNas();
        var me = Guid.NewGuid();
        _ = nas.Rush(Ceiling);
        var first = nas.SignIn(user: me);
        nas.Clock.Advance(NasLoginBrake.MaxWait);
        Assert.Equal(NasFailure.Unreachable, await Failure(first));

        var second = nas.SignIn(user: me);
        var colleague = nas.SignIn();
        Assert.True(second.IsCompleted);                             // the clock has not moved
        Assert.Equal(NasFailure.Unreachable, await Failure(second));
        Assert.False(colleague.IsCompleted);                         // only this user is answered from memory
        Assert.False(nas.Cache.IsUnreachable("spj", DateTime.UtcNow));
        Assert.Equal(0, nas.Cache.Brake.RecentFailures("spj"));

        nas.Clock.Advance(TimeSpan.FromSeconds(6));
        var later = nas.SignIn(user: me);
        Assert.False(later.IsCompleted);                             // forgotten again: this one waits its turn
        for (var i = 0; i < Ceiling + 2; i++) (await nas.Next()).SetResult("sid");
        Assert.Equal("sid", await later.WaitAsync(Guard));
        Assert.Equal("sid", await colleague.WaitAsync(Guard));
    });

    [Fact]
    public async Task Someone_who_leaves_the_queue_takes_no_place()
    {
        var nas = new SlowNas();
        var first = nas.Rush(Ceiling);
        using var cts = new CancellationTokenSource();
        var left = nas.SignIn(ct: cts.Token);
        var stays = nas.SignIn();

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left.WaitAsync(Guard));
        for (var i = 0; i < Ceiling + 1; i++) (await nas.Next()).SetResult("sid");

        await Task.WhenAll([.. first, stays]).WaitAsync(Guard);
        Assert.Equal(Ceiling + 1, nas.Gw.AuthCalls);
        Assert.Equal(0, nas.UnderWay);
    }

    /// Places given, timed out and cancelled at the same moment, many times over: the count always returns to zero.
    [Fact]
    public async Task A_place_given_while_its_owner_gives_up_is_not_lost()
    {
        var brake = new NasLoginBrake();
        for (var round = 0; round < 500; round++)
        {
            var places = Enumerable.Range(0, Ceiling).Select(_ => brake.TakePlace("spj")).ToList();
            using var cts = new CancellationTokenSource();
            var waiting = Enumerable.Range(0, 4).Select(async _ =>
            {
                try { (await brake.WaitForPlaceAsync("spj", cts.Token))?.Dispose(); }
                catch (OperationCanceledException) { }
            }).ToList();
            await Task.WhenAll(Task.Run(() => places.ForEach(p => { p.Dispose(); p.Dispose(); })), Task.Run(cts.Cancel));
            await Task.WhenAll(waiting).WaitAsync(Guard);
            Assert.Equal(0, brake.UnderWay("spj"));
        }
    }

    [Fact]
    public async Task A_typed_in_password_does_not_wait_but_counts()
    {
        var nas = new SlowNas();
        _ = nas.Rush(Ceiling);

        var typed = nas.SignIn(SynologyAuth.Kind.Interactive);
        Assert.Equal(Ceiling + 1, nas.Gw.AuthCalls);
        Assert.Equal(Ceiling + 1, nas.UnderWay);

        for (var i = 0; i < Ceiling + 1; i++) (await nas.Next()).SetResult("sid");
        Assert.Equal("sid", await typed.WaitAsync(Guard));
    }
}
