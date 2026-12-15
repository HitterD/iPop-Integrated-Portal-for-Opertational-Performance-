using IPop.Api.Endpoints;
using IPop.Application.Files;
using IPop.Infrastructure.Dashboard;
using IPop.Infrastructure.Files;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Xunit;

namespace IPop.Tests.NasConnect;

/// BIGIS #55 F/B6/B11: honest per-site status and structured 502s instead of 500s.
public class NasStatusTests
{
    private static async Task<Guid> StoredUser(NasHarness h, string nik, params string[] servers)
    {
        var user = h.Tdb.AddUser(nik);
        foreach (var s in servers.Length == 0 ? ["spj"] : servers)
        {
            await h.Svc().SetCredentialAsync(user.Id, s, "alice", "pw", default);
            h.Cache.Remove(user.Id, s);
            h.Cache.ForgetOutcome(user.Id, s);
        }
        h.Gw.Logins.Clear();
        return user.Id;
    }

    private static async Task<string> State(NasHarness h, Guid userId, string server) =>
        (await h.Svc().GetSiteStatusesAsync(userId, default)).Single(s => s.Server == server).State;

    [Fact]
    public async Task A_stored_row_alone_is_not_connected()
    {
        using var h = new NasHarness();
        var userId = await StoredUser(h, "97001");

        Assert.Equal(SiteStates.Unchecked, await State(h, userId, "spj"));
        Assert.Equal(SiteStates.NotSignedIn, await State(h, userId, "krw"));
        Assert.Equal(0, h.Gw.AuthCalls);                      // reading status never signs in

        await h.Svc().ListSharesAsync(userId, "spj", default);
        Assert.Equal(SiteStates.Connected, await State(h, userId, "spj"));
    }

    [Theory]
    [InlineData(400, SiteStates.NeedsLogin)]
    [InlineData(407, SiteStates.Blocked)]
    [InlineData(408, SiteStates.PasswordExpired)]
    [InlineData(403, SiteStates.OtpRequired)]
    public async Task Check_reports_the_cause(int dsm, string state)
    {
        using var h = new NasHarness();
        var userId = await StoredUser(h, "97002");
        h.Gw.OnAuth = (_, _, _, _) => throw FakeNasGateway.Refused(dsm);

        var s = await h.Svc().CheckSiteAsync(userId, "spj", default);

        Assert.Equal(state, s.State);
        Assert.Equal(state, await State(h, userId, "spj"));
        Assert.False(string.IsNullOrEmpty(s.Message));
    }

    [Fact]
    public async Task A_slow_site_and_a_held_site_are_told_apart()
    {
        using var h = new NasHarness();
        var userId = await StoredUser(h, "97003", "krw", "spj");
        h.Gw.OnAuth = (server, _, _, _) => server == "krw" ? throw new TaskCanceledException("timeout") : Task.FromResult("sid");

        Assert.Equal(SiteStates.Slow, (await h.Svc().CheckSiteAsync(userId, "krw", default)).State);
        for (var i = 0; i < NasLoginBrake.DistinctActorThreshold; i++) h.Cache.Brake.RecordFailure("spj", NasFailure.BadCredentials, "user" + i, interactive: false);
        Assert.Equal(SiteStates.Held, await State(h, userId, "spj"));
    }

    [Fact]
    public async Task Timeout_on_a_live_session_is_a_structured_unreachable_not_a_raw_exception()
    {
        using var h = new NasHarness();
        var userId = await StoredUser(h, "97004");
        await h.Svc().ListSharesAsync(userId, "spj", default);
        h.Gw.OnShares = (_, _, _) => throw new TaskCanceledException("HttpClient.Timeout");

        var ex = await Assert.ThrowsAsync<SynoException>(() => h.Svc().ListSharesAsync(userId, "spj", default));

        Assert.Equal(NasFailure.Unreachable, ex.Failure);
        Assert.Equal("unreachable", ex.FailureCode);
        Assert.Equal(SiteStates.Slow, await State(h, userId, "spj"));
    }

    [Fact]
    public async Task Transport_errors_escaping_an_endpoint_become_502()
    {
        var ctx = new DefaultEndpointFilterInvocationContext(new DefaultHttpContext());
        var result = await FileErrors.TransportFilter(ctx, _ => throw new HttpRequestException("connection refused"));

        var json = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(502, json.StatusCode);
        var body = System.Text.Json.JsonSerializer.Serialize(((IValueHttpResult)result!).Value);
        Assert.Contains("\"reason\":\"unreachable\"", body);
        Assert.DoesNotContain("HttpRequestException", body);
    }

    [Fact]
    public async Task Dashboard_counts_live_sites_not_rows()
    {
        using var h = new NasHarness();
        var userId = await StoredUser(h, "97005", "spj", "krw");
        var dash = new DashboardService(h.Tdb.Verify(), nasSessions: h.Cache);
        var rows = new List<(string, bool, string?)> { ("spj", false, "alice"), ("krw", false, "alice") };

        Assert.Equal(("ok", "0 of 2 connected, 2 not checked yet"), Pick(dash.NasDashboardStatus(rows, userId)));

        await h.Svc().ListSharesAsync(userId, "spj", default);
        h.Gw.OnAuth = (_, _, _, _) => throw FakeNasGateway.Refused(407);
        await h.Svc().CheckSiteAsync(userId, "krw", default);

        Assert.Equal(("warn", "1 of 2 connected"), Pick(dash.NasDashboardStatus(rows, userId)));
    }

    [Fact]
    public async Task Connect_sites_only_tries_the_named_sites()
    {
        using var h = new NasHarness();
        var user = h.Tdb.AddUser("97006");

        var r = await h.Svc().ConnectSitesAsync(user.Id, ["smg", "jtb", "nope"], "alice", "pw", default);

        Assert.Equal(["jtb", "smg"], r.Select(x => x.Server).OrderBy(x => x));
        Assert.Equal(["jtb", "smg"], h.Gw.Logins.Select(l => l.Server).OrderBy(x => x));   // SPJ/KRW never touched
    }

    private static (string, string) Pick(IPop.Application.Dashboard.DashboardStatusItem s) => (s.State, s.Note);
}
