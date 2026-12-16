using System.Net;
using System.Text;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests;

/// Owner rule (BIGIS #8): Remote help is for ICT and Administrators only. A regular user may only RECEIVE help: answer
/// the prompt, share their own PC (host), chat / send files inside their own session, see their own sessions. Every
/// endpoint is called over HTTP with a regular user, an outsider and an ICT person (RemoteAuthHost).
public class RemoteAuthorizationTests
{
    private const string Guid1 = "7f1c2d3e-4b5a-4c6d-8e9f-0a1b2c3d4e5f";

    private sealed record World(TestDb T, RemoteAuthHost Host, User Ict, User Regular, User Outsider, RemoteSession Session, RemoteMachine Machine, NotifierDevice Device) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { await Host.DisposeAsync(); T.Dispose(); }
    }

    private static async Task<World> SeedAsync()
    {
        var t = new TestDb();
        var dept = new Department { Id = Guid.NewGuid(), Code = "ICT-X", Name = "ICT" };
        t.Db.Departments.Add(dept);
        var ict = t.AddUser("ICT01");
        ict.DepartmentId = dept.Id;
        var regular = t.AddUser("USR01");
        var outsider = t.AddUser("USR02");
        await t.Db.SaveChangesAsync();
        await NotifierEndpoints.RegisterAsync(t.Db, regular.Id, new("dev-usr01xxxxxxxxxx", "PC-USR01", @"SJA\u", "Windows 11", "1.8.5", ["10.0.0.1"], Guid1), "10.0.0.1", DateTime.UtcNow, default);
        var device = await t.Db.NotifierDevices.SingleAsync(d => d.UserId == regular.Id);
        var machine = await t.Db.RemoteMachines.SingleAsync(m => m.Id == device.MachineId);
        var now = DateTime.UtcNow;
        var s = new RemoteSession { Id = Guid.NewGuid(), HelperId = ict.Id, TargetUserId = regular.Id, DeviceId = device.Id, Room = "remote-r", Status = "active", Mode = "control", Permissions = "control,clipboard", RequestedAt = now, StartedAt = now, AliveAt = now };
        t.Db.RemoteSessions.Add(s);
        await t.Db.SaveChangesAsync();
        return new World(t, await RemoteAuthHost.StartAsync(t), ict, regular, outsider, s, machine, device);
    }

    /// Endpoints only ICT / Admin may use: a regular user gets 403.
    public static TheoryData<string, string> HelperOnly => new()
    {
        { "POST", "/api/notifier/remote/sessions" },
        { "GET", "/api/notifier/remote/book" },
        { "PUT", "/api/notifier/remote/machines/{m}/favourite" },
        { "PUT", "/api/notifier/remote/machines/{m}/password" },
        { "DELETE", "/api/notifier/remote/machines/{m}/password" },
        { "PUT", "/api/notifier/remote/machines/{m}/settings" },
        { "POST", "/api/notifier/remote/machines/{m}/unlock" },
        { "GET", "/api/notifier/remote/policy" },
        { "PUT", "/api/notifier/remote/policy" },
        { "GET", "/api/notifier/remote/history" },
        { "GET", "/api/notifier/remote/history?csv=true" },
        { "GET", "/api/notifier/remote/log" },
        { "PUT", "/api/notifier/remote/devices/{d}/unattended" },
        { "GET", "/api/notifier/remote/helpers" },
        { "PUT", "/api/notifier/remote/helpers/{u}" },
        { "GET", "/api/notifier/remote/media" },
        { "POST", "/api/notifier/remote/media" },
        { "GET", "/api/notifier/devices" },
    };

    private static string Fill(string path, World w) => path.Replace("{m}", w.Machine.Id.ToString()).Replace("{d}", w.Device.Id.ToString()).Replace("{u}", w.Ict.Id.ToString());

    private static object? BodyFor(string path) => path switch
    {
        _ when path.EndsWith("/sessions") => new { target = "PC-USR01", mode = "control" },
        _ when path.EndsWith("/favourite") => new { on = true },
        _ when path.EndsWith("/password") => new { password = "a-long-enough-password" },
        _ when path.EndsWith("/unattended") => new { unattended = true },
        _ when path.Contains("/helpers/") => new { allowed = true },
        _ => null,
    };

    [Theory]
    [MemberData(nameof(HelperOnly))]
    public async Task A_regular_user_is_refused_every_helper_and_admin_endpoint(string method, string path)
    {
        await using var w = await SeedAsync();
        var res = await w.Host.Send(new HttpMethod(method), Fill(path, w), w.Regular.Nik, body: BodyFor(path));
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task The_harness_lets_ICT_in_so_the_403s_are_real()
    {
        await using var w = await SeedAsync();
        Assert.Equal(HttpStatusCode.OK, (await w.Host.Send(HttpMethod.Get, "/api/notifier/remote/book", w.Ict.Nik)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await w.Host.Send(HttpMethod.Get, "/api/notifier/remote/policy", w.Ict.Nik)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await w.Host.Send(HttpMethod.Get, "/api/notifier/devices", w.Ict.Nik)).StatusCode);
    }

    [Theory]
    [InlineData("GET", "/api/notifier/remote/book")]
    [InlineData("PUT", "/api/notifier/remote/machines/{m}/favourite")]
    [InlineData("GET", "/api/notifier/remote/history")]
    [InlineData("POST", "/api/notifier/remote/sessions")]
    public async Task An_ICT_person_an_Administrator_blocked_is_refused_the_PC_book_too(string method, string path)
    {
        await using var w = await SeedAsync();
        Assert.NotEqual(HttpStatusCode.Forbidden, (await w.Host.Send(new HttpMethod(method), Fill(path, w), w.Ict.Nik, body: BodyFor(path))).StatusCode);
        w.T.Db.RemoteHelperBlocks.Add(new RemoteHelperBlock { UserId = w.Ict.Id, SetById = w.Ict.Id, CreatedAt = DateTime.UtcNow });
        await w.T.Db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await w.Host.Send(new HttpMethod(method), Fill(path, w), w.Ict.Nik, body: BodyFor(path))).StatusCode);
    }

    [Fact]
    public async Task Me_says_a_regular_user_has_no_remote_tools()
    {
        await using var w = await SeedAsync();
        var me = await Json(await w.Host.Send(HttpMethod.Get, "/api/notifier/me", w.Regular.Nik));
        Assert.False(me.GetProperty("canRemote").GetBoolean());
        Assert.False(me.GetProperty("ictTools").GetBoolean());
        var ict = await Json(await w.Host.Send(HttpMethod.Get, "/api/notifier/me", w.Ict.Nik));
        Assert.True(ict.GetProperty("canRemote").GetBoolean());
    }

    /// A user who is neither the helper nor the target of a session can't touch it (404, nothing leaks).
    [Theory]
    [InlineData("GET", "/join")]
    [InlineData("GET", "")]
    [InlineData("POST", "/answer")]
    [InlineData("POST", "/alive")]
    [InlineData("POST", "/end")]
    [InlineData("GET", "/media/00000000-0000-0000-0000-000000000001")]
    public async Task Someone_elses_session_is_not_found(string method, string suffix)
    {
        await using var w = await SeedAsync();
        var body = suffix == "/answer" ? new { allow = true } : suffix == "/end" ? (object)new { files = "" } : null;
        var res = await w.Host.Send(new HttpMethod(method), $"/api/notifier/remote/sessions/{w.Session.Id}{suffix}", w.Outsider.Nik, body: body);
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Equal("active", (await w.T.Verify().RemoteSessions.SingleAsync()).Status);
    }

    [Fact]
    public async Task The_user_being_helped_joins_only_as_host_and_never_gets_helper_powers()
    {
        await using var w = await SeedAsync();
        var join = await Json(await w.Host.Send(HttpMethod.Get, $"/api/notifier/remote/sessions/{w.Session.Id}/join", w.Regular.Nik));
        Assert.Equal("host", join.GetProperty("role").GetString());
        Assert.Equal("helper:" + w.Ict.Id, join.GetProperty("helperIdentity").GetString());
        var video = TokenVideo(join.GetProperty("token").GetString()!);
        Assert.Equal(["screen_share"], video.GetProperty("canPublishSources").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("host:" + w.Regular.Id, TokenSub(join.GetProperty("token").GetString()!));
        // Their own history only ("Settings › Account").
        Assert.Equal(HttpStatusCode.OK, (await w.Host.Send(HttpMethod.Get, "/api/notifier/remote/log?scope=mine", w.Regular.Nik)).StatusCode);
    }

    [Fact]
    public async Task The_helper_token_can_send_data_but_never_publish_a_track()
    {
        await using var w = await SeedAsync();
        var join = await Json(await w.Host.Send(HttpMethod.Get, $"/api/notifier/remote/sessions/{w.Session.Id}/join", w.Ict.Nik));
        Assert.Equal("helper", join.GetProperty("role").GetString());
        var video = TokenVideo(join.GetProperty("token").GetString()!);
        Assert.False(video.GetProperty("canPublish").GetBoolean());
        Assert.True(video.GetProperty("canPublishData").GetBoolean());
    }

    [Fact]
    public async Task A_helper_who_is_no_longer_ICT_cannot_rejoin()
    {
        await using var w = await SeedAsync();
        var ict = await w.T.Db.Users.SingleAsync(u => u.Id == w.Ict.Id);
        ict.DepartmentId = null;
        await w.T.Db.SaveChangesAsync();
        var res = await w.Host.Send(HttpMethod.Get, $"/api/notifier/remote/sessions/{w.Session.Id}/join", w.Ict.Nik);
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Equal("ended", (await w.T.Verify().RemoteSessions.SingleAsync()).Status);
    }

    [Fact]
    public async Task Only_the_user_being_asked_can_answer_the_prompt()
    {
        await using var w = await SeedAsync();
        var s = await w.T.Db.RemoteSessions.SingleAsync();
        s.Status = "asking"; s.StartedAt = null;
        await w.T.Db.SaveChangesAsync();
        // The helper can't say Allow for the user.
        Assert.Equal(HttpStatusCode.NotFound, (await w.Host.Send(HttpMethod.Post, $"/api/notifier/remote/sessions/{s.Id}/answer", w.Ict.Nik, body: new { allow = true })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await w.Host.Send(HttpMethod.Post, $"/api/notifier/remote/sessions/{s.Id}/answer", w.Regular.Nik, body: new { allow = true })).StatusCode);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r)
    {
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static JsonElement TokenPayload(string jwt)
    {
        var p = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        p = p.PadRight(p.Length + (4 - p.Length % 4) % 4, '=');
        return JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(p))).RootElement.Clone();
    }

    private static JsonElement TokenVideo(string jwt) => TokenPayload(jwt).GetProperty("video");
    private static string TokenSub(string jwt) => TokenPayload(jwt).GetProperty("sub").GetString()!;
}
